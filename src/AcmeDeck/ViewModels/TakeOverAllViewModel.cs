using System.Collections.ObjectModel;
using System.Windows;
using AcmeDeck.Infrastructure;
using AcmeDeck.Models;
using AcmeDeck.Services;
using AcmeDeck.Views;

namespace AcmeDeck.ViewModels;

public sealed class TakeOverRow : ObservableObject
{
    private bool _isSelected;
    private bool _isDone;
    private CheckLevel _level = CheckLevel.Info;
    private string _message = "";

    public TakeOverRow(TakeOverGroup group)
    {
        Group = group;
        if (group.BlockReason != null)
        {
            _level = CheckLevel.Error;
            _message = group.BlockReason;
        }
        else if (group.CaseConflict != null)
        {
            _level = CheckLevel.Error;
            _message = group.CaseConflict;
        }
        else
        {
            _isSelected = !group.IsSharedOnly;
            if (group.Note != null)
            {
                _message = group.Note;
            }
        }
    }

    public TakeOverGroup Group { get; }
    public string SiteName => Group.Site.Name;
    public string HostsText => string.Join(", ", Group.Hosts);
    public string KeyTypeText => Group.KeyType == KeyType.Ec ? "ECDSA" : "RSA";

    public string CurrentText => Group.Current == null
        ? "No certificate"
        : $"{Group.Current.Issuer}\n{(Group.Current.DaysLeft < 0 ? "expired" : $"until {Group.Current.NotAfter:dd.MM.yyyy}")}";

    private bool _fixCapitalization;

    /// <summary>Blocked rows and rows already taken over cannot be selected.</summary>
    public bool CanSelect => Group.BlockReason == null && (Group.CaseConflict == null || _fixCapitalization) &&
                             !Group.IsSharedOnly && !_isDone;

    /// <summary>The user agreed to lower-case the bindings first, which lifts a capitalization block.</summary>
    public void SetFixCapitalization(bool fix)
    {
        if (_fixCapitalization == fix)
        {
            return;
        }
        _fixCapitalization = fix;
        if (Group.CaseConflict != null && Group.BlockReason == null && !_isDone)
        {
            if (fix)
            {
                SetResult(CheckLevel.Info, "Capitalization is fixed in IIS first: " +
                                           string.Join(", ", Group.CaseRenames.Select(r => r.Binding.Host).Distinct()) + " → lower case.");
            }
            else
            {
                SetResult(CheckLevel.Error, Group.CaseConflict);
            }
        }
        OnPropertyChanged(nameof(CanSelect));
        if (!CanSelect)
        {
            IsSelected = false;
        }
        else if (fix && Group.CaseConflict != null)
        {
            IsSelected = true;
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value && CanSelect))
            {
                SelectionChanged?.Invoke();
            }
        }
    }

    public bool IsDone
    {
        get => _isDone;
        set
        {
            if (SetProperty(ref _isDone, value))
            {
                OnPropertyChanged(nameof(CanSelect));
            }
        }
    }

    public CheckLevel Level
    {
        get => _level;
        set => SetProperty(ref _level, value);
    }

    public string Message
    {
        get => _message;
        set
        {
            SetProperty(ref _message, value);
            OnPropertyChanged(nameof(HasMessage));
        }
    }

    public bool HasMessage => !string.IsNullOrEmpty(_message);

    public Action? SelectionChanged { get; set; }

    public void SetResult(CheckLevel level, string message)
    {
        Level = level;
        Message = message;
    }
}

/// <summary>
/// Takes over all bindings whose certificates come from other tools in one go:
/// one certificate per site and current certificate, issued one after the other.
/// </summary>
public sealed class TakeOverAllViewModel : ObservableObject
{
    /// <summary>Let's Encrypt: certificates per registered domain and week.</summary>
    private const int CertificatesPerDomainAndWeek = 50;

    private readonly WacsEnvironment _environment;
    private readonly AppSettings _settings;
    private string? _contactEmail;
    private bool _acceptTerms;
    private bool _isChecking;
    private string _checkNote = "";
    private bool _fixCapitalization;

    public TakeOverAllViewModel(WacsEnvironment environment, AppSettings settings, IEnumerable<BindingItemViewModel> bindings,
        IReadOnlyList<CertificateItemViewModel> existing)
    {
        _environment = environment;
        _settings = settings;
        _contactEmail = settings.ContactEmail;
        // Blocked certificates last, they need a fix in IIS first
        foreach (var group in TakeOverPlanner.Plan(bindings, existing)
                     .OrderBy(g => g.BlockReason != null || g.CaseConflict != null || g.IsSharedOnly))
        {
            var row = new TakeOverRow(group) { SelectionChanged = OnSelectionChanged };
            Rows.Add(row);
        }
        CheckCommand = new AsyncRelayCommand(CheckAsync, () => !IsChecking && _settings.OnlineChecks && Rows.Any(r => r.CanSelect));
        StartCommand = new AsyncRelayCommand(StartAsync, () => !IsChecking && SelectedCount > 0 && AcceptTerms && _environment.WacsFound);
        SelectAllCommand = new RelayCommand(() => SetAll(true));
        SelectNoneCommand = new RelayCommand(() => SetAll(false));
    }

    public ObservableCollection<TakeOverRow> Rows { get; } = [];

    public bool ShowFixCapitalization => Rows.Any(r => r.Group.BlockReason == null && r.Group.CaseRenames.Count > 0 && !r.IsDone);

    public string FixCapitalizationText
    {
        get
        {
            var count = Rows.Where(r => r.Group.BlockReason == null && !r.IsDone).Sum(r => r.Group.CaseRenames.Count);
            return $"Change host names with capital letters to lower case in IIS first ({count} binding{(count == 1 ? "" : "s")}; " +
                   "an IIS configuration backup is made first). Needed for names spelled differently in their bindings.";
        }
    }

    public bool FixCapitalization
    {
        get => _fixCapitalization;
        set
        {
            if (SetProperty(ref _fixCapitalization, value))
            {
                foreach (var row in Rows)
                {
                    row.SetFixCapitalization(value);
                }
                OnSelectionChanged();
            }
        }
    }
    public Window? Owner { get; set; }

    /// <summary>Number of certificates issued, for the caller to refresh and inform.</summary>
    public int TakenOver { get; private set; }

    public AsyncRelayCommand CheckCommand { get; }
    public AsyncRelayCommand StartCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }

    public int SelectedCount => Rows.Count(r => r.IsSelected);
    public string StartText => SelectedCount == 1 ? "Take over 1 certificate" : $"Take over {SelectedCount} certificates";
    public bool OnlineChecksDisabled => !_settings.OnlineChecks;

    public string SummaryText
    {
        get
        {
            var bindings = Rows.Sum(r => r.Group.Bindings.Count);
            var text = $"{bindings} binding{(bindings == 1 ? "" : "s")} not managed by win-acme, grouped into {Rows.Count} " +
                       $"certificate{(Rows.Count == 1 ? "" : "s")}: bindings of a site that share a certificate today get one " +
                       "new certificate together. The certificates are issued one after the other with SelfHosting " +
                       "validation and keep the key type of the current certificate.";
            var largest = Rows.Where(r => r.IsSelected)
                .GroupBy(r => RegisteredDomain(r.Group.Hosts[0]), StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();
            if (largest != null && largest.Count() > CertificatesPerDomainAndWeek)
            {
                text += $" Let's Encrypt issues at most {CertificatesPerDomainAndWeek} certificates per domain and week, " +
                        $"{largest.Count()} are selected for {largest.Key}. Take the rest over next week.";
            }
            return text;
        }
    }

    public string? ContactEmail
    {
        get => _contactEmail;
        set => SetProperty(ref _contactEmail, value);
    }

    public bool AcceptTerms
    {
        get => _acceptTerms;
        set => SetProperty(ref _acceptTerms, value);
    }

    public bool IsChecking
    {
        get => _isChecking;
        private set => SetProperty(ref _isChecking, value);
    }

    public string CheckNote
    {
        get => _checkNote;
        private set => SetProperty(ref _checkNote, value);
    }

    private void SetAll(bool selected)
    {
        foreach (var row in Rows)
        {
            row.IsSelected = selected;
        }
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(StartText));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(ShowFixCapitalization));
        OnPropertyChanged(nameof(FixCapitalizationText));
    }

    /// <summary>
    /// Public DNS and port 80 for all names. Certificates with a name that clearly
    /// fails are deselected, since one such name makes its whole certificate fail.
    /// </summary>
    private async Task CheckAsync()
    {
        var rows = Rows.Where(r => r.CanSelect).ToList();
        IsChecking = true;
        CheckNote = "Checking public DNS and port 80…";
        foreach (var row in rows)
        {
            row.SetResult(CheckLevel.Info, "Checking…");
        }
        try
        {
            var serverIp = await OnlineChecks.GetPublicIPv4Async();
            var dns = new Dictionary<TakeOverRow, List<DnsCheckResult>>();
            await Task.WhenAll(rows.Select(async row =>
            {
                var results = await Task.WhenAll(row.Group.Hosts.Select(h => OnlineChecks.CheckHostAsync(h, serverIp)));
                lock (dns)
                {
                    dns[row] = OnlineChecks.RateTogether(results);
                }
            }));

            var targets = dns.Values.SelectMany(list => list)
                .Where(r => r.Addresses.Count > 0)
                .Select(r => (r.Host, (IReadOnlyList<string>)r.Addresses))
                .ToList();
            var probes = targets.Count > 0 ? await Port80Probe.CheckAsync(targets, serverIp) : [];
            var general = probes.Where(p => string.IsNullOrEmpty(p.Host)).Select(p => p.Message).ToList();

            foreach (var row in rows)
            {
                var findings = dns[row].Select(r => (r.Level, Message: $"{r.Host}: {r.Message}"))
                    .Concat(probes.Where(p => row.Group.Hosts.Contains(p.Host, StringComparer.OrdinalIgnoreCase))
                        .Select(p => (p.Level, p.Message)))
                    .ToList();
                var level = findings.Count == 0 ? CheckLevel.Ok : findings.Max(f => f.Level);
                var problems = findings.Where(f => f.Level is CheckLevel.Warning or CheckLevel.Error).Select(f => f.Message).ToList();
                // Only claim port 80 when every name got through to this server
                var portTested = row.Group.Hosts.All(h => probes.Any(p => p.Level == CheckLevel.Ok &&
                                                                         string.Equals(p.Host, h, StringComparison.OrdinalIgnoreCase)));
                var text = problems.Count > 0
                    ? string.Join("\n", problems)
                    : portTested
                        ? "DNS and port 80 look fine."
                        : "DNS looks fine. Port 80 could not be tested from this server, Let's Encrypt's validation is the final check.";
                if (problems.Count == 0 && !portTested && level == CheckLevel.Ok)
                {
                    level = CheckLevel.Info;
                }
                row.SetResult(level, row.Group.Note != null ? text + "\n" + row.Group.Note : text);
                if (level == CheckLevel.Error)
                {
                    row.IsSelected = false;
                }
            }
            var deselected = rows.Count(r => r.Level == CheckLevel.Error);
            CheckNote = string.Join(" ", general.Prepend(serverIp != null ? $"This server reaches the internet as {serverIp}." : "")
                .Append(deselected > 0
                    ? $"{deselected} certificate{(deselected == 1 ? " was" : "s were")} deselected because a name points elsewhere or port 80 does not reach this server."
                    : "No certificate has a name that clearly fails. The final word is Let's Encrypt's own validation.")
                .Where(t => t.Length > 0)
                .Select(t => t.TrimEnd().EndsWith('.') ? t.TrimEnd() : t.TrimEnd() + "."));
        }
        catch (Exception ex)
        {
            CheckNote = "The check failed: " + ex.Message;
        }
        finally
        {
            IsChecking = false;
        }
    }

    private Task StartAsync()
    {
        if (_environment.WacsPath == null)
        {
            return Task.CompletedTask;
        }
        var rows = Rows.Where(r => r.IsSelected).ToList();
        var email = ContactEmail;
        var env = _environment;
        var results = new Dictionary<TakeOverRow, RunOutcome>();
        var renames = FixCapitalization ? rows.SelectMany(r => r.Group.CaseRenames).ToList() : [];

        RunWindow.Run(Owner, "Take over certificates", env.WacsPath, async ctx =>
        {
            if (renames.Count > 0 && await ctx.FixCapitalizationAsync(renames) is { } fixError)
            {
                return new RunOutcome(false, fixError);
            }
            for (var i = 0; i < rows.Count; i++)
            {
                if (ctx.Token.IsCancellationRequested)
                {
                    break;
                }
                var row = rows[i];
                ctx.Status($"Certificate {i + 1} of {rows.Count}: {row.HostsText}");
                if (i > 0)
                {
                    ctx.Log("");
                }
                ctx.Log($"=== {i + 1}/{rows.Count}  {row.SiteName}: {row.HostsText}");
                var id = WacsCommands.NewId();
                var result = await ctx.WacsAsync(WacsCommands.Create(row.Group.ToRequest(email), id));
                var outcome = MainViewModel.Evaluate(env, id, 0, result, "Taken over.");
                lock (results)
                {
                    results[row] = outcome;
                }
                if (!outcome.Success)
                {
                    ctx.Log("");
                    ctx.Log("Failed: " + outcome.Message);
                }
            }
            var summary = Summarize(rows, results);
            if (summary.Success && await MainViewModel.EnsureScheduledTaskAsync(ctx, env) is { } taskProblem)
            {
                summary = summary with { Message = summary.Message + " " + taskProblem, Level = CheckLevel.Warning };
            }
            return summary;
        });

        foreach (var (row, outcome) in results)
        {
            if (outcome.Success)
            {
                row.IsSelected = false;
                row.IsDone = true;
                row.SetResult(CheckLevel.Ok, "Taken over, the certificate is now managed by win-acme.");
            }
            else
            {
                row.SetResult(CheckLevel.Error, outcome.Message);
            }
        }
        TakenOver += results.Values.Count(o => o.Success);
        if (TakenOver > 0 && string.IsNullOrWhiteSpace(_settings.ContactEmail) && !string.IsNullOrWhiteSpace(email))
        {
            _settings.ContactEmail = email.Trim();
            _settings.Save();
        }
        OnSelectionChanged();
        return Task.CompletedTask;
    }

    internal static RunOutcome Summarize(IReadOnlyList<TakeOverRow> rows, IReadOnlyDictionary<TakeOverRow, RunOutcome> results)
    {
        var ok = results.Values.Count(o => o.Success);
        var failed = results.Where(r => !r.Value.Success).Select(r => r.Key.HostsText).ToList();
        var skipped = rows.Count - results.Count;
        var text = $"{ok} of {rows.Count} certificate{(rows.Count == 1 ? "" : "s")} taken over.";
        if (failed.Count > 0)
        {
            text += $" Failed: {string.Join("; ", failed)}. The reasons are shown in the list after closing this window.";
        }
        if (skipped > 0)
        {
            text += $" {skipped} not started because the run was cancelled.";
        }
        var level = ok == rows.Count ? CheckLevel.Ok : ok > 0 ? CheckLevel.Warning : CheckLevel.Error;
        return new RunOutcome(ok > 0, text, level);
    }

    /// <summary>
    /// Approximation for the rate limit hint: the last two labels. Good enough for
    /// a warning, public suffixes like co.uk are rare on these servers.
    /// </summary>
    private static string RegisteredDomain(string host)
    {
        var labels = host.Split('.');
        return labels.Length <= 2 ? host : string.Join('.', labels[^2..]);
    }
}
