using System.Collections.ObjectModel;
using Avalonia.Threading;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Bristle.Services;
using Meows.Plugins.Vet.Services;
using Meows.Plugins.Vet.ViewModels;

namespace Meows.Plugins.Bristle.ViewModels;

/// <summary>One number of a disk, now and before.</summary>
public sealed record FactRow(string Name, string Now, string Before);

public sealed class DiskViewModel
{
    public DiskViewModel(DiskHealth disk, IReadOnlyList<DayReading> history, DateTime now, IMeowsText text)
    {
        Disk = disk;
        var earlier = History.Earlier(history, disk.Id, now, Verdicts.Days);
        var first = History.Earlier(history, disk.Id, now, null);
        Remarks = Verdicts.On(disk, earlier);
        Level = Remarks[0].Level;
        Lines = Remarks.Select(r => text.Format(r.Key, [.. r.With.Select(w => w is DateTime at ? at.ToString("d", VetViewModel.Culture) : w)])).ToList();
        BeforeTitle = first?.At.ToString("d", VetViewModel.Culture) ?? "";

        KindText = text[disk.IsMechanical switch { true => "bristle.kind.mechanical", false => "bristle.kind.solid", _ => "bristle.kind.unknown" }];
        var facts = new List<FactRow>();
        void Fact(string key, Func<DiskHealth, string?> of)
        {
            if (of(disk) is { } value)
                facts.Add(new FactRow(text[key], value, first is { } f ? of(f.Disk) ?? "" : ""));
        }
        string? Number(long? value) => value?.ToString("N0", VetViewModel.Culture);
        Fact("bristle.fact.temperature", d => d.Temperature is { } t ? $"{t} °C" : null);
        Fact("bristle.fact.hours", d => d.Hours is { } h ? text.Format("bristle.fact.hours.value", Number(h)!, (h / 8766.0).ToString("0.0", VetViewModel.Culture)) : null);
        Fact("bristle.fact.used", d => d.Used is { } u ? $"{u} %" : null);
        Fact("bristle.fact.written", d => d.BytesWritten is { } w ? Checkup.Humanise(w) : null);
        Fact("bristle.fact.reallocated", d => Number(d.Reallocated));
        Fact("bristle.fact.pending", d => Number(d.Pending));
        Fact("bristle.fact.uncorrectable", d => Number(d.Uncorrectable));
        Fact("bristle.fact.cable", d => Number(d.CableErrors));
        Facts = facts;
    }

    public DiskHealth Disk { get; }

    public IReadOnlyList<Remark> Remarks { get; }

    public Level Level { get; }

    public IReadOnlyList<string> Lines { get; }

    public IReadOnlyList<FactRow> Facts { get; }

    public string BeforeTitle { get; }

    public string KindText { get; }

    public string Name => Disk.Letters.Length > 0 ? $"{Disk.Letters}  {Disk.Model}" : Disk.Model;

    public string Detail => $"{KindText} · {Checkup.Humanise(Disk.Size)}";

    public bool IsBad => Level >= Level.Watch;

    public bool IsNote => Level == Level.Note;

    public string Glyph => Level switch { Level.Silent => "?", Level.Good => "✓", Level.Note => "i", Level.Watch => "!", _ => "✕" };
}

/// <summary>
/// Bristle: every disk's own health record, read a few times a day and kept once a day, so that what
/// is said is whether a number is moving. It reads and says; it changes nothing on a disk.
/// </summary>
public sealed class BristleViewModel : ObservableObject, IDisposable, ISearchable, IGlanceable
{
    private readonly IMeowsHost _host;
    private readonly Func<IReadOnlyList<DiskHealth>> _read;
    private readonly LanguageWatch _language;
    private readonly IBackgroundTask _watch;
    private readonly HashSet<string> _said = [];

    private IReadOnlyList<DayReading> _history;
    private DiskViewModel? _selected;
    private string? _errorMessage;
    private bool _isDisposed;

    public BristleViewModel(IMeowsHost host) : this(host, DiskReader.ReadAll)
    {
    }

    /// <summary>With the disks handed in, since a test cannot ask this PC for a dying one.</summary>
    public BristleViewModel(IMeowsHost host, Func<IReadOnlyList<DiskHealth>> read)
    {
        _host = host;
        _read = read;
        _history = History.Load(host.DataDirectory);
        LookCommand = new RelayCommand(() => _host.Background.Run(_host.Text["bristle.task"], c => LookAsync(c.Token)));
        Show();
        _language = new LanguageWatch(() =>
        {
            Show();
            Say();
            OnEverythingChanged();
        });
        _watch = host.Background.Schedule(host.Text["bristle.task"], TimeSpan.FromHours(6), c => LookAsync(c.Token));
    }

    public ObservableCollection<DiskViewModel> Disks { get; } = [];

    public RelayCommand LookCommand { get; }

    public DiskViewModel? Selected
    {
        get => _selected;
        set
        {
            if (SetField(ref _selected, value))
                OnPropertyChanged(nameof(HasSelected));
        }
    }

    public bool HasSelected => Selected is not null;

    public bool IsEmpty => Disks.Count == 0;

    public string Summary => GlanceOf(_history, _host.Text)?.Text ?? _host.Text["bristle.summary.none"];

    public string Status => _history.Count == 0
        ? _host.Text["bristle.status.none"]
        : _host.Text.Format("bristle.status.read", _history[^1].At.ToString("g", VetViewModel.Culture), _history[0].At.ToString("d", VetViewModel.Culture));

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

    public async Task LookAsync(CancellationToken token)
    {
        IReadOnlyList<DiskHealth> disks;
        try
        {
            disks = await Task.Run(_read, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() => ErrorMessage = _host.Text.Format("bristle.error.read", ex.Message));
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => Take(new DayReading(DateTime.Now, disks)));
    }

    /// <summary>Takes a reading in: kept, shown, and said out loud when a disk got worse.</summary>
    public void Take(DayReading reading)
    {
        if (_isDisposed || reading.Disks.Count == 0)
            return;
        reading = History.Distinct(reading);
        var before = Disks.ToDictionary(d => d.Disk.Id, d => d.Level, StringComparer.Ordinal);
        _history = History.With(_history, reading);
        try
        {
            History.Save(_host.DataDirectory, _history);
            ErrorMessage = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = _host.Text.Format("bristle.error.save", ex.Message);
        }

        Show();
        Say();
        foreach (var disk in Disks.Where(d => d.IsBad && d.Level > before.GetValueOrDefault(d.Disk.Id)))
            _host.Store.Record("worse", disk.Name, disk.Lines[0]);
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private static IReadOnlyList<DiskViewModel> Judged(IReadOnlyList<DayReading> history, IMeowsText text)
    {
        if (history.Count == 0)
            return [];
        var last = history[^1];
        return [.. last.Disks.Select(d => new DiskViewModel(d, history, last.At, text)).OrderByDescending(d => d.IsBad).ThenBy(d => d.Disk.Letters.Length == 0).ThenBy(d => d.Name, StringComparer.Ordinal)];
    }

    private void Show()
    {
        var keep = Selected?.Disk.Id;
        Disks.Clear();
        foreach (var disk in Judged(_history, _host.Text))
            Disks.Add(disk);
        Selected = Disks.FirstOrDefault(d => d.Disk.Id == keep) ?? Disks.FirstOrDefault();
    }

    private void Say()
    {
        var bad = Disks.Where(d => d.IsBad).ToDictionary(d => "disk:" + d.Disk.Id, StringComparer.Ordinal);
        foreach (var gone in _said.Where(k => !bad.ContainsKey(k)).ToList())
        {
            _host.Notifications.ClearCondition(gone);
            _said.Remove(gone);
        }
        foreach (var (key, disk) in bad)
        {
            _said.Add(key);
            _host.Notifications.SetCondition(key, disk.Level == Level.Failing ? NotificationSeverity.Error : NotificationSeverity.Warning,
                _host.Text.Format(disk.Level == Level.Failing ? "bristle.notify.failing" : "bristle.notify.watch", disk.Name),
                string.Join(" ", disk.Lines) + " " + _host.Text["bristle.notify.backup"]);
        }
    }

    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        return Disks.Where(d => SearchWords.Match(words, d.Name)).Take(limit)
            .Select(d => new SearchHit(d.Name, d.Lines[0], () => Selected = d)).ToList();
    }

    public static Glance? GlanceOf(IReadOnlyList<DayReading> history, IMeowsText text)
    {
        var disks = Judged(history, text);
        if (disks.Count == 0)
            return null;
        if (disks.FirstOrDefault(d => d.IsBad) is { } bad)
            return new Glance($"{bad.Name}: {bad.Lines[0]}", IsTrouble: true);
        var telling = disks.Count(d => d.Level != Level.Silent);
        return new Glance(text.Format("bristle.glance.good", telling, disks.Count));
    }

    public Glance? Glance() => GlanceOf(_history, _host.Text);

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _language.Dispose();
        _watch.Cancel();
    }
}
