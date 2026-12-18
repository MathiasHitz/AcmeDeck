using AcmeDeck.Models;
using AcmeDeck.Services;

namespace AcmeDeck.ViewModels;

/// <summary>
/// One certificate to be requested when several bindings are taken over at once.
/// </summary>
public sealed class TakeOverGroup
{
    public required IisSite Site { get; init; }
    public required List<string> Hosts { get; init; }
    public required List<BindingItemViewModel> Bindings { get; init; }
    public CertificateDetails? Current { get; init; }
    public KeyType KeyType { get; init; }

    /// <summary>Set when win-acme would issue but leave a binding unchanged.</summary>
    public string? BlockReason { get; init; }

    /// <summary>Bindings of the same name with different capitalization; blocks unless AcmeDeck fixes them first.</summary>
    public string? CaseConflict { get; init; }

    /// <summary>Bindings of these names with capital letters, changed to lower case if the user agrees.</summary>
    public List<BindingRename> CaseRenames { get; init; } = [];

    /// <summary>Names that are also bound in another site, which gets the certificate for them.</summary>
    public string? Note { get; init; }

    /// <summary>All names go to another site's certificate; nothing to request here.</summary>
    public bool IsSharedOnly { get; init; }

    /// <summary>Subject of the current certificate if it stays in the list, otherwise the first name without www.</summary>
    public string? CommonName
    {
        get
        {
            if (Hosts.Count < 2)
            {
                return null;
            }
            var subject = Current?.Subject.Split(',').Select(p => p.Trim())
                .FirstOrDefault(p => p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))?[3..];
            return Hosts.FirstOrDefault(h => string.Equals(h, subject, StringComparison.OrdinalIgnoreCase))
                   ?? Hosts.FirstOrDefault(h => !h.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                   ?? Hosts[0];
        }
    }

    public NewCertificateRequest ToRequest(string? contactEmail) => new()
    {
        SiteId = Site.Id,
        Hosts = Hosts,
        CommonName = CommonName,
        Validation = ValidationMethod.SelfHosting,
        KeyType = KeyType,
        ContactEmail = string.IsNullOrWhiteSpace(contactEmail) ? null : contactEmail.Trim(),
    };
}

/// <summary>
/// Groups bindings that can be taken over into the certificates to request:
/// bindings of one site that serve the same certificate today get one new
/// certificate together, like a single take over would do.
/// </summary>
public static class TakeOverPlanner
{
    public static List<TakeOverGroup> Plan(IEnumerable<BindingItemViewModel> bindings, IReadOnlyList<CertificateItemViewModel> existing)
    {
        var all = bindings.ToList();
        var candidates = all.Where(b => b.CanTakeOver).ToList();
        var otherHttps = all.Select(b => (b.Site.Id, b.Binding.Host)).Distinct().ToList();
        // Names a binding of its own asks for; another group may not take them as an extra name
        var bindingHosts = new HashSet<string>(candidates.Select(b => b.Binding.Host), StringComparer.OrdinalIgnoreCase);
        // Host name -> site whose certificate includes it
        var claimed = new Dictionary<string, IisSite>(StringComparer.OrdinalIgnoreCase);
        var groups = new List<TakeOverGroup>();

        foreach (var group in candidates
                     .GroupBy(b => (b.Site.Id, Key: b.Certificate?.Thumbprint?.ToUpperInvariant() ?? "binding:" + b.Binding.Host.ToLowerInvariant()))
                     .OrderBy(g => g.First().Site.Name, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(g => g.Min(b => b.Binding.Host), StringComparer.OrdinalIgnoreCase))
        {
            var site = group.First().Site;
            var current = group.First().Certificate;
            var own = group.Select(b => b.Binding.Host).ToList();
            var siteHosts = new HashSet<string>(site.HostNames, StringComparer.OrdinalIgnoreCase);

            // Other names of the current certificate: only bindings of this site that no other group,
            // no other site's HTTPS binding and no existing renewal stands for
            var extra = (current?.DnsNames ?? [])
                .Where(h => siteHosts.Contains(h) &&
                            !own.Contains(h, StringComparer.OrdinalIgnoreCase) &&
                            !bindingHosts.Contains(h) &&
                            !otherHttps.Any(o => o.Id != site.Id && string.Equals(o.Host, h, StringComparison.OrdinalIgnoreCase)) &&
                            !IsCovered(h, existing));
            var names = own.Concat(extra)
                .Where(h => HostNameRules.WhyInvalid(h) == null)
                .Select(h => h.ToLowerInvariant())
                .Distinct()
                .OrderBy(h => h.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                .ThenBy(h => h, StringComparer.Ordinal)
                .ToList();
            // The same name bound in a second site (e.g. port 443 and 1451): win-acme installs the
            // certificate in one site only, the other binding needs the certificate once by hand
            var shared = names.Where(claimed.ContainsKey).ToList();
            var hosts = names.Except(shared).ToList();
            var block = hosts.Count > 0 ? BlockReason(site, hosts) : null;
            var caseConflict = hosts.Count > 0 ? CaseConflictReason(site, hosts) : null;
            if (block == null)
            {
                // A blocked certificate is not issued, so it cannot take names from other sites
                foreach (var host in hosts)
                {
                    claimed[host] = site;
                }
            }
            if (names.Count == 0)
            {
                continue;
            }
            groups.Add(new TakeOverGroup
            {
                Site = site,
                Hosts = hosts.Count > 0 ? hosts : shared,
                Bindings = group.ToList(),
                Current = current,
                KeyType = current?.HasEcKey == true ? KeyType.Ec : KeyType.Rsa,
                BlockReason = block,
                CaseConflict = caseConflict,
                CaseRenames = hosts.Count > 0 ? IisBindingFixer.Plan(site, hosts) : [],
                Note = shared.Count > 0 ? SharedNote(shared, claimed) : null,
                IsSharedOnly = hosts.Count == 0,
            });
        }
        return groups;
    }

    private static string SharedNote(IReadOnlyList<string> shared, IReadOnlyDictionary<string, IisSite> claimed)
    {
        var owners = shared.Select(h => claimed[h].Name).Distinct().ToList();
        var names = string.Join(", ", shared);
        return $"{names} {(shared.Count == 1 ? "is" : "are")} also bound in site '{string.Join("', '", owners)}', which gets the " +
               $"certificate for {(shared.Count == 1 ? "it" : "them")}. After the take over, select that certificate once for " +
               "the binding in this site in IIS Manager; win-acme then replaces it at every renewal.";
    }

    private static bool IsCovered(string host, IReadOnlyList<CertificateItemViewModel> existing) =>
        existing.Any(e => e.EffectiveHosts.Contains(host, StringComparer.OrdinalIgnoreCase) ||
                          e.Renewal.IncludeHosts.Contains(host, StringComparer.OrdinalIgnoreCase) ||
                          (e.Certificate?.DnsNames.Contains(host, StringComparer.OrdinalIgnoreCase) ?? false));

    private static string? CaseConflictReason(IisSite site, IReadOnlyList<string> hosts)
    {
        foreach (var host in hosts)
        {
            if (site.CaseConflict(host) is { } spellings)
            {
                return IisSite.CaseConflictText(host, spellings);
            }
        }
        return null;
    }

    private static string? BlockReason(IisSite site, IReadOnlyList<string> hosts)
    {
        var ccs = site.Bindings.FirstOrDefault(b => b.IsHttps && b.UsesCentralCertStore &&
                                                    hosts.Contains(b.Host, StringComparer.OrdinalIgnoreCase));
        return ccs != null
            ? $"The HTTPS binding of {ccs.Host} uses the IIS Central Certificate Store, which win-acme leaves unchanged. " +
              "Clear 'Use Centralized Certificate Store' in IIS Manager first (keep the current certificate selected)."
            : null;
    }
}
