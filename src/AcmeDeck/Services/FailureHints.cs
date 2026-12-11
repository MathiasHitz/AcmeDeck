using System.Text.RegularExpressions;

namespace AcmeDeck.Services;

/// <summary>
/// Turns the typical Let's Encrypt validation errors from the win-acme output
/// into a sentence that says what to check.
/// </summary>
public static partial class FailureHints
{
    // "detail":"185.66.110.32: Invalid response from http://host/.well-known/acme-challenge/x: 404"
    [GeneratedRegex(@"(?<ip>[0-9a-fA-F.:]+): Invalid response from https?://(?<host>[^/:]+)[^ ]*?: (?<status>\d{3})")]
    private static partial Regex InvalidResponse();

    // "detail":"203.0.113.25: Fetching http://host/...: Timeout during connect (likely firewall problem)"
    [GeneratedRegex(@"(?<ip>[0-9a-fA-F.:]+): Fetching https?://(?<host>[^/:]+)[^ ]*?: (?<reason>Timeout during connect|Connection refused|Timeout after connect)")]
    private static partial Regex ConnectFailure();

    [GeneratedRegex(@"DNS problem: (?<reason>NXDOMAIN|SERVFAIL|query timed out)[^""]*? looking up (?:A|AAAA|CAA) for (?<host>[^ ;""]+)")]
    private static partial Regex DnsProblem();

    public static List<string> Explain(IEnumerable<string> lines)
    {
        var hints = new List<string>();
        foreach (var line in lines)
        {
            if (InvalidResponse().Match(line) is { Success: true } m)
            {
                Add(hints, $"{m.Groups["host"].Value}: Let's Encrypt reached {m.Groups["ip"].Value} on port 80, but did not get the code from " +
                           $"win-acme (answer {m.Groups["status"].Value}). The name points to another server, or port 80 of that address " +
                           "is forwarded to another device such as a NAS or proxy.");
            }
            else if (ConnectFailure().Match(line) is { Success: true } c)
            {
                Add(hints, $"{c.Groups["host"].Value}: Let's Encrypt could not connect to port 80 of {c.Groups["ip"].Value}. " +
                           "A firewall blocks it, it is only open for some countries or addresses, or the router does not forward it.");
            }
            else if (DnsProblem().Match(line) is { Success: true } d)
            {
                Add(hints, $"{d.Groups["host"].Value}: Let's Encrypt could not resolve this name ({d.Groups["reason"].Value}). " +
                           "Check the DNS record.");
            }
        }
        return hints;
    }

    public static string Append(string message, IEnumerable<string> lines)
    {
        var hints = Explain(lines);
        return hints.Count == 0 ? message : message + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, hints);
    }

    private static void Add(List<string> hints, string hint)
    {
        if (!hints.Contains(hint))
        {
            hints.Add(hint);
        }
    }
}
