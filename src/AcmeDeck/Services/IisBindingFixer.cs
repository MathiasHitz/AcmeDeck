using AcmeDeck.Models;

namespace AcmeDeck.Services;

/// <summary>One IIS binding whose host name gets the lower-case spelling.</summary>
public sealed record BindingRename(IisSite Site, IisBinding Binding)
{
    public string OldInformation => Binding.Information;

    public string NewInformation => OldInformation[..(OldInformation.LastIndexOf(':') + 1)] + Binding.Host.ToLowerInvariant();

    public string Display => $"{Site.Name}: {Binding.Protocol} {OldInformation} → {NewInformation}";
}

/// <summary>
/// Changes host names in IIS bindings to lower case. win-acme 2.2.9 matches
/// bindings case-sensitively when it installs a certificate, so "Shop.example.com"
/// next to "shop.example.com" (or a capitalized HTTPS binding while AcmeDeck passes
/// lower-case names) leaves the HTTPS binding unchanged. Host names are not
/// case-sensitive, so the lower-case spelling changes nothing for visitors.
/// Uses appcmd.exe and makes an IIS configuration backup first.
/// </summary>
public static class IisBindingFixer
{
    public static string AppCmdPath => Path.Combine(Environment.SystemDirectory, "inetsrv", "appcmd.exe");

    /// <summary>Bindings of these names in this site that contain capital letters.</summary>
    public static List<BindingRename> Plan(IisSite site, IEnumerable<string> hosts)
    {
        var names = new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase);
        return site.Bindings
            .Where(b => b.IsWeb && b.Host.Length > 0 && names.Contains(b.Host) &&
                        !string.Equals(b.Host, b.Host.ToLowerInvariant(), StringComparison.Ordinal))
            .Select(b => new BindingRename(site, b))
            .ToList();
    }

    public static List<BindingRename> Plan(IEnumerable<IisSite> sites, IEnumerable<string> hosts)
    {
        var list = hosts.ToList();
        return sites.SelectMany(s => Plan(s, list)).ToList();
    }

    public static string NewBackupName() => $"AcmeDeck-{DateTime.Now:yyyyMMdd-HHmmss}";

    public static List<string> BackupArguments(string name) => ["add", "backup", name];

    public static List<string> RenameArguments(BindingRename rename) =>
    [
        "set", "site", rename.Site.Name,
        $"/bindings.[protocol='{rename.Binding.Protocol}',bindingInformation='{rename.OldInformation}'].bindingInformation:{rename.NewInformation}",
    ];

    /// <summary>
    /// Backs up the IIS configuration, renames the bindings and reads the
    /// configuration again to confirm. Returns null on success, otherwise the reason.
    /// </summary>
    public static async Task<string?> ApplyAsync(IReadOnlyList<BindingRename> renames,
        Func<string, IReadOnlyList<string>, Task<WacsRunResult>> run, Action<string> log, Func<List<IisSite>> readSites)
    {
        if (renames.Count == 0)
        {
            return null;
        }
        log("Changing host names in IIS bindings to lower case:");
        foreach (var rename in renames)
        {
            log("  " + rename.Display);
        }
        var backup = NewBackupName();
        var result = await run(AppCmdPath, BackupArguments(backup));
        if (result.Cancelled)
        {
            return "The operation was cancelled.";
        }
        if (result.ExitCode != 0)
        {
            return $"The IIS configuration backup failed (exit code {result.ExitCode}), so nothing was changed.";
        }
        foreach (var rename in renames)
        {
            result = await run(AppCmdPath, RenameArguments(rename));
            if (result.Cancelled)
            {
                return $"The operation was cancelled. To undo the changes made so far: appcmd restore backup \"{backup}\"";
            }
        }

        var sites = readSites();
        var missing = renames.Where(r => !sites.Any(s => s.Id == r.Site.Id && s.Bindings.Any(b =>
                b.Protocol == r.Binding.Protocol && string.Equals(b.Information, r.NewInformation, StringComparison.Ordinal))))
            .ToList();
        if (missing.Count > 0)
        {
            return "These IIS bindings could not be changed: " + string.Join("; ", missing.Select(m => m.Display)) +
                   $". Nothing was requested. The IIS configuration before the change is saved as backup '{backup}'.";
        }
        log($"Done. The IIS configuration before the change is saved as backup '{backup}' " +
            $"(undo: %windir%\\system32\\inetsrv\\appcmd restore backup \"{backup}\").");
        log("");
        return null;
    }
}
