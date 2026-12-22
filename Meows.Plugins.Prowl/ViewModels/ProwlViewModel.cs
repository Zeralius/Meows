using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using Avalonia.Threading;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Prowl.Services;

namespace Meows.Plugins.Prowl.ViewModels;

public sealed class ProwlSettings
{
    public List<Target> Targets { get; set; } = [];

    public int Minutes { get; set; } = 5;
}

/// <summary>
/// Prowl: whether the servers you look after answer. One look every few minutes while Meows runs,
/// and a warning that stays up for as long as something is down and goes by itself when it is back.
/// </summary>
public sealed class ProwlViewModel : ObservableObject, IDisposable, ISearchable, IGlanceable
{
    private static readonly int[] Intervals = [1, 5, 15, 60];

    private const string OfflineKey = "offline";

    /// <summary>A second knock before calling something down: one lost packet is not an outage.</summary>
    private readonly TimeSpan _beforeSecondKnock;

    private readonly IMeowsHost _host;
    private readonly Func<Address, bool, CancellationToken, Task<Finding>> _check;
    private readonly Func<bool> _isConnected;
    private readonly ProwlSettings _settings;
    private readonly LanguageWatch _language;

    private IBackgroundTask? _watch;
    private TargetViewModel? _selected;
    private string _newName = "";
    private string _newAddress = "";
    private string? _errorMessage;
    private DateTime? _lookedAt;
    private bool _isOffline;
    private bool _isDisposed;

    public ProwlViewModel(IMeowsHost host) : this(host, Prober.CheckAsync, NetworkInterface.GetIsNetworkAvailable, TimeSpan.FromSeconds(3))
    {
    }

    /// <summary>With the knocking done by somebody else, which is how a test has a server go down.</summary>
    public ProwlViewModel(IMeowsHost host, Func<Address, bool, CancellationToken, Task<Finding>> check, Func<bool> isConnected, TimeSpan beforeSecondKnock)
    {
        _host = host;
        _check = check;
        _isConnected = isConnected;
        _beforeSecondKnock = beforeSecondKnock;
        _settings = host.LoadSettings<ProwlSettings>() ?? new ProwlSettings();

        CheckCommand = new RelayCommand(CheckNow, () => Targets.Count > 0);
        AddCommand = new RelayCommand(Add, () => NewAddress.Trim().Length > 0);
        AddServerCommand = new RelayCommand(AddServer, () => CanAddServer);
        RemoveCommand = new RelayCommand(Remove, () => Selected is not null);
        OpenCommand = new RelayCommand(Open, () => Selected is { } s && Services.Address.Parse(s.Address)?.Kind == CheckKind.Web);

        foreach (var target in _settings.Targets)
            Targets.Add(Shown(target));

        _language = new LanguageWatch(() =>
        {
            foreach (var target in Targets)
            {
                target.Reread();
                Say(target);
            }
            OnEverythingChanged();
        });

        Watch();
    }

    public ObservableCollection<TargetViewModel> Targets { get; } = [];

    public RelayCommand CheckCommand { get; }

    public RelayCommand AddCommand { get; }

    public RelayCommand AddServerCommand { get; }

    public RelayCommand RemoveCommand { get; }

    public RelayCommand OpenCommand { get; }

    public TargetViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!SetField(ref _selected, value))
                return;
            OnPropertyChanged(nameof(HasSelected));
            RemoveCommand.RaiseCanExecuteChanged();
            OpenCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasSelected => Selected is not null;

    public string NewName
    {
        get => _newName;
        set => SetField(ref _newName, value ?? "");
    }

    public string NewAddress
    {
        get => _newAddress;
        set
        {
            if (SetField(ref _newAddress, value ?? ""))
                AddCommand.RaiseCanExecuteChanged();
        }
    }

    public IReadOnlyList<string> IntervalChoices => Intervals.Select(m => _host.Text.Format(m == 1 ? "prowl.every.one" : "prowl.every", m)).ToList();

    public int IntervalIndex
    {
        get => Math.Max(0, Array.IndexOf(Intervals, _settings.Minutes));
        set
        {
            if (value < 0 || value >= Intervals.Length || Intervals[value] == _settings.Minutes)
                return;
            _settings.Minutes = Intervals[value];
            SaveSettings();
            OnPropertyChanged();
            Watch();
        }
    }

    public bool IsEmpty => Targets.Count == 0;

    /// <summary>The server from the Settings tab, when it has a host to check and is not on the list yet.</summary>
    public bool CanAddServer => ServerAddress is { } server && !Has(server);

    private string? ServerAddress => _host.Reach.IsSet ? Address.OfServer(_host.Reach.Where) : null;

    public string Summary
    {
        get
        {
            if (IsEmpty)
                return _host.Text["prowl.summary.none"];
            if (_isOffline)
                return _host.Text["prowl.offline"];
            var down = Targets.Count(t => t.IsDown);
            return down == 0
                ? _host.Text.Format(Targets.Any(t => t.Last is null) ? "prowl.summary.looking" : "prowl.summary.up", Targets.Count)
                : _host.Text.Format("prowl.summary.down", down, Targets.Count);
        }
    }

    public string Status => _lookedAt is { } at ? _host.Text.Format("prowl.status.read", at.ToString("t")) : _host.Text["prowl.status.ready"];

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetField(ref _errorMessage, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    private TargetViewModel Shown(Target target) => new(target, () =>
    {
        SaveSettings();
        CheckNow();
    });

    private bool Has(string address) => _settings.Targets.Any(t => string.Equals(t.Address, address, StringComparison.OrdinalIgnoreCase));

    /// <summary>One schedule while there is something to watch, none while there is not.</summary>
    private void Watch()
    {
        _watch?.Cancel();
        _watch = Targets.Count == 0 ? null
            : _host.Background.Schedule(_host.Text["prowl.task"], TimeSpan.FromMinutes(Math.Max(1, _settings.Minutes)), c => LookAsync(c.Token));
    }

    private void CheckNow() => _host.Background.Run(_host.Text["prowl.task"], c => LookAsync(c.Token));

    /// <summary>One look at everything, a few at a time.</summary>
    public async Task LookAsync(CancellationToken token)
    {
        var targets = await Dispatcher.UIThread.InvokeAsync(() => Targets.Select(t => (Row: t, Address: Address.Parse(t.Address), Own: t.OwnCertificate)).ToList());
        var found = new Finding?[targets.Count];
        await Parallel.ForAsync(0, targets.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token }, async (i, stop) =>
        {
            if (targets[i].Address is not { } address)
                return;
            var first = await _check(address, targets[i].Own, stop).ConfigureAwait(false);
            if (first.Trouble is Trouble.NoAnswer or Trouble.NoSuchHost or Trouble.BadAnswer)
            {
                await Task.Delay(_beforeSecondKnock, stop).ConfigureAwait(false);
                first = await _check(address, targets[i].Own, stop).ConfigureAwait(false);
            }
            found[i] = first;
        }).ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() => Take(targets.Select((t, i) => (t.Row, found[i])).ToList()));
    }

    private void Take(IReadOnlyList<(TargetViewModel Row, Finding? Found)> look)
    {
        if (_isDisposed)
            return;
        var now = DateTime.Now;
        _lookedAt = now;

        // Nothing at all answering says more about this end than about every server at once.
        var silent = look.Where(l => l.Found is not null).ToList() is { Count: > 0 } asked &&
                     asked.All(l => l.Found!.Trouble is Trouble.NoAnswer or Trouble.NoSuchHost) &&
                     (asked.Count > 1 || !_isConnected());
        _isOffline = silent;
        if (silent)
        {
            _host.Notifications.SetCondition(OfflineKey, NotificationSeverity.Warning, _host.Text["prowl.offline"], _host.Text["prowl.offline.detail"]);
        }
        else
        {
            _host.Notifications.ClearCondition(OfflineKey);
            foreach (var (row, found) in look)
            {
                // Taken off the list, or replaced, while it was being asked.
                if (found is null || !Targets.Contains(row))
                    continue;
                if (row.Take(found, now))
                    _host.Store.Record(found.IsUp ? "back" : "down", row.Name, found.IsUp ? null : row.DetailText);
                Say(row);
            }
        }
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Status));
    }

    /// <summary>Puts up what is wrong with one of them, and takes down what no longer is.</summary>
    private void Say(TargetViewModel row)
    {
        var down = "down:" + row.Target.Id;
        var certificate = "certificate:" + row.Target.Id;
        if (row.IsDown)
            _host.Notifications.SetCondition(down, NotificationSeverity.Error, _host.Text.Format("prowl.down", row.Name),
                _host.Text.Format("prowl.down.detail", row.DetailText, row.Since?.ToString("g") ?? ""),
                new NotificationAction(_host.Text["prowl.check"], CheckNow));
        else
            _host.Notifications.ClearCondition(down);

        if (row.CertificateEndsSoon)
            _host.Notifications.SetCondition(certificate, NotificationSeverity.Warning, _host.Text.Format("prowl.certificate.soon", row.Name, row.CertificateLeft!),
                _host.Text["prowl.certificate.soon.detail"]);
        else
            _host.Notifications.ClearCondition(certificate);
    }

    private void Add()
    {
        if (Address.Parse(NewAddress) is null)
        {
            ErrorMessage = _host.Text["prowl.error.address"];
            return;
        }
        if (AddTarget(NewName.Trim(), NewAddress.Trim()))
        {
            NewName = "";
            NewAddress = "";
        }
    }

    private void AddServer()
    {
        if (ServerAddress is { } server)
            AddTarget(_host.Text["prowl.server.name"], server);
    }

    private bool AddTarget(string name, string address)
    {
        if (Has(address))
        {
            ErrorMessage = _host.Text["prowl.error.twice"];
            return false;
        }
        ErrorMessage = null;
        var target = new Target { Name = name, Address = address };
        _settings.Targets.Add(target);
        Targets.Add(Shown(target));
        Selected = Targets[^1];
        ListChanged();
        return true;
    }

    private void Remove()
    {
        if (Selected is not { } row)
            return;
        _settings.Targets.Remove(row.Target);
        Targets.Remove(row);
        Selected = null;
        _host.Notifications.ClearCondition("down:" + row.Target.Id);
        _host.Notifications.ClearCondition("certificate:" + row.Target.Id);
        if (Targets.Count == 0)
        {
            _isOffline = false;
            _host.Notifications.ClearCondition(OfflineKey);
        }
        ListChanged();
    }

    private void ListChanged()
    {
        SaveSettings();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(CanAddServer));
        CheckCommand.RaiseCanExecuteChanged();
        AddServerCommand.RaiseCanExecuteChanged();
        Watch();
    }

    private void Open()
    {
        try
        {
            if (Selected is { } row && Address.Parse(row.Address) is { Url: { } url })
                Explorer.Open(url.AbsoluteUri);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        return Targets.Where(t => SearchWords.Match(words, t.Name, t.Address)).Take(limit)
            .Select(t => new SearchHit(t.Name, t.StateText, () => Selected = t)).ToList();
    }

    /// <summary>Home's line: red with what is down, and otherwise that everything answers.</summary>
    public Glance? Glance()
    {
        if (IsEmpty || Targets.All(t => t.Last is null) && !_isOffline)
            return null;
        if (_isOffline)
            return new Glance(_host.Text["prowl.offline"], IsTrouble: true);
        var down = Targets.Where(t => t.IsDown).Select(t => t.Name).ToList();
        if (down.Count > 0)
            return new Glance(_host.Text.Format("prowl.glance.down", string.Join(", ", down)), IsTrouble: true);
        return Targets.FirstOrDefault(t => t.CertificateEndsSoon) is { } soon
            ? new Glance(_host.Text.Format("prowl.certificate.soon", soon.Name, soon.CertificateLeft!), IsTrouble: true)
            : new Glance(Summary);
    }

    private void SaveSettings()
    {
        try
        {
            _host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            _host.Log($"Could not save Prowl settings: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _language.Dispose();
        _watch?.Cancel();
    }
}
