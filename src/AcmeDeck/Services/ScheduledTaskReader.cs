using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AcmeDeck.Infrastructure;

namespace AcmeDeck.Services;

public sealed class ScheduledTaskInfo
{
    public required string Name { get; init; }
    public string TaskPath { get; init; } = "\\";
    public string State { get; init; } = "";
    public bool Enabled { get; init; }
    public string? ExecutablePath { get; init; }
    public string? Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? RunAs { get; init; }
    public DateTime? LastRun { get; init; }
    public int? LastResult { get; init; }
    public DateTime? NextRun { get; init; }

    public string FullName => TaskPath.TrimEnd('\\') + "\\" + Name;

    /// <summary>0x41303 = SCHED_S_TASK_HAS_NOT_RUN</summary>
    public bool HasRun => LastResult is not null and not 0x41303 && LastRun is { Year: > 2000 };

    public bool LastRunFailed => HasRun && LastResult != 0;

    public string LastResultText => !HasRun ? "Not run yet" :
        LastResult == 0 ? "Success (0x0)" : $"Error (0x{LastResult:X})";
}

/// <summary>
/// The Windows service "Task Scheduler" (Schedule) does not run, so no scheduled
/// task can be read, created or started. Some server images ship with it disabled.
/// </summary>
public sealed class TaskSchedulerUnavailableException(string status, string startType)
    : Exception(BuildMessage(status, startType))
{
    public string Status { get; } = status;
    public string StartType { get; } = startType;
    public bool Disabled => string.Equals(StartType, "Disabled", StringComparison.OrdinalIgnoreCase);

    private static string BuildMessage(string status, string startType) =>
        string.Equals(startType, "Disabled", StringComparison.OrdinalIgnoreCase)
            ? "The Windows service 'Task Scheduler' is disabled. No scheduled task runs on this server, so no certificate " +
              "is renewed automatically. 'Enable service' sets it to start automatically; Windows applies that only at " +
              "the next restart of the server."
            : $"The Windows service 'Task Scheduler' is not running ({status}). No scheduled task runs on this server, " +
              "so no certificate is renewed automatically until it runs.";
}

/// <summary>
/// Queries the Task Scheduler through the ScheduledTasks PowerShell module.
/// Unlike schtasks.exe its output is not localized, which matters on German servers.
/// </summary>
public static class ScheduledTaskReader
{
    private const string Script = """
        $ErrorActionPreference = 'Stop'
        $ProgressPreference = 'SilentlyContinue'
        try {
        $svc = Get-Service -Name Schedule -ErrorAction SilentlyContinue
        if ($svc -and [string]$svc.Status -ne 'Running') {
            ConvertTo-Json -InputObject ([pscustomobject]@{ ServiceStatus = [string]$svc.Status; ServiceStartType = [string]$svc.StartType }) -Compress
            exit 0
        }
        $tasks = Get-ScheduledTask | Where-Object {
            $_.TaskName -like '* renew (*)' -or ($_.Actions | Where-Object { $_.Execute -like '*wacs.exe*' })
        }
        $result = foreach ($t in $tasks) {
            $i = $t | Get-ScheduledTaskInfo
            $a = $t.Actions | Select-Object -First 1
            [pscustomobject]@{
                Name = $t.TaskName
                TaskPath = $t.TaskPath
                State = [string]$t.State
                Enabled = [bool]$t.Settings.Enabled
                Execute = $a.Execute
                Arguments = $a.Arguments
                WorkingDirectory = $a.WorkingDirectory
                RunAs = $t.Principal.UserId
                LastRun = if ($i.LastRunTime) { $i.LastRunTime.ToString('o') } else { $null }
                LastResult = $i.LastTaskResult
                NextRun = if ($i.NextRunTime) { $i.NextRunTime.ToString('o') } else { $null }
            }
        }
        ConvertTo-Json -InputObject ([pscustomobject]@{ Tasks = @($result) }) -Depth 4 -Compress
        } catch {
            # A plain message instead of PowerShell's CLIXML error stream
            $msg = $_.Exception.Message
            if ([string]$_.FullyQualifiedErrorId -match 'HRESULT (0x[0-9a-fA-F]+)') { $msg = $msg.Trim().TrimEnd('.') + " ($($matches[1]))" }
            [Console]::Out.Write((ConvertTo-Json -InputObject ([pscustomobject]@{ Error = $msg }) -Compress))
            exit 3
        }
        """;

    public static async Task<List<ScheduledTaskInfo>> FindWinAcmeTasksAsync()
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        // Force UTF-8 output so task names with umlauts survive
        psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(
            "[Console]::OutputEncoding = [Text.Encoding]::UTF8\n" + Script)));

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw new TimeoutException("Reading the scheduled tasks took too long.");
        }
        var output = await outputTask;
        var error = await errorTask;
        return Parse(output, error, process.ExitCode);
    }

    internal static List<ScheduledTaskInfo> Parse(string output, string error, int exitCode)
    {
        JsonNode? json = null;
        try
        {
            json = string.IsNullOrWhiteSpace(output) ? null : JsonNode.Parse(output.Trim());
        }
        catch (System.Text.Json.JsonException)
        {
            // handled below
        }
        if (json is JsonObject obj && obj.GetString("ServiceStatus") is { } status)
        {
            throw new TaskSchedulerUnavailableException(status, obj.GetString("ServiceStartType") ?? "");
        }
        if (json is JsonObject failed && failed.GetString("Error") is { } message)
        {
            throw new InvalidOperationException(Explain(message));
        }
        if (exitCode != 0 || json == null && !string.IsNullOrWhiteSpace(output))
        {
            throw new InvalidOperationException(Explain(CleanError(error)));
        }

        var result = new List<ScheduledTaskInfo>();
        var list = json is JsonObject wrapper ? wrapper["Tasks"] : json;
        var items = list is JsonArray array ? array.OfType<JsonNode>() : list == null ? [] : [list];
        foreach (var item in items)
        {
            result.Add(new ScheduledTaskInfo
            {
                Name = item.GetString("Name") ?? "?",
                TaskPath = item.GetString("TaskPath") ?? "\\",
                State = item.GetString("State") ?? "",
                Enabled = item.GetBool("Enabled") ?? false,
                ExecutablePath = item.GetString("Execute")?.Trim('"'),
                Arguments = item.GetString("Arguments"),
                WorkingDirectory = item.GetString("WorkingDirectory"),
                RunAs = item.GetString("RunAs"),
                LastRun = ParseLocal(item.GetString("LastRun")),
                LastResult = item.GetInt("LastResult"),
                NextRun = ParseLocal(item.GetString("NextRun")),
            });
        }
        return result;
    }

    private static string Explain(string message)
    {
        var text = "Reading the scheduled tasks failed: " + message.Trim().TrimEnd('.') + ".";
        if (message.Contains("0x80070032", StringComparison.OrdinalIgnoreCase))
        {
            text += " The Windows Task Scheduler does not answer. Usually its service is disabled or the server needs a restart.";
        }
        return text;
    }

    /// <summary>
    /// PowerShell writes errors as CLIXML when its error stream is redirected.
    /// Keeps only the error text, without line breaks codes and position markers.
    /// </summary>
    internal static string CleanError(string error)
    {
        var text = error.Trim();
        if (text.StartsWith("#< CLIXML", StringComparison.Ordinal))
        {
            try
            {
                var xml = XElement.Parse(text["#< CLIXML".Length..].Trim());
                text = string.Concat(xml.Descendants().Where(e => e.Name.LocalName == "S" && (string?)e.Attribute("S") == "Error")
                    .Select(e => e.Value));
            }
            catch (System.Xml.XmlException)
            {
                // keep the raw text
            }
        }
        text = text.Replace("_x000D__x000A_", "\n").Replace("\r", "");
        // The first line holds "Command : message"; the rest is position info
        var first = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        first = Regex.Replace(first, @"\s+", " ");
        var hresult = Regex.Match(text, @"HRESULT (0x[0-9A-Fa-f]{8})");
        return hresult.Success && !first.Contains(hresult.Groups[1].Value, StringComparison.OrdinalIgnoreCase)
            ? first.TrimEnd('.') + $" ({hresult.Groups[1].Value})"
            : first;
    }

    private static DateTime? ParseLocal(string? s) =>
        DateTime.TryParse(s, null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) && d.Year > 2000
            ? d.ToLocalTime()
            : null;
}
