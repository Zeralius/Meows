using System.Collections.ObjectModel;
using System.Diagnostics;
using Meows.Disk;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Scent.Services;

namespace Meows.Plugins.Scent.ViewModels;

public sealed class ScentSettings
{
    public int SortIndex { get; set; }

    public int FilterIndex { get; set; }
}

/// <summary>One installed program, as the list shows it.</summary>
public sealed class ProgramViewModel(InstalledProgram program, Update? update, DateTime? opened, bool isListed = true) : ObservableObject
{
    private long? _bytes;

    public InstalledProgram Program { get; } = program;

    public Update? Update { get; } = update;

    public DateTime? Opened { get; } = opened;

    /// <summary>False for one only winget knows, which has no entry of its own to uninstall by.</summary>
    public bool IsListed { get; } = isListed;

    public string? Folder { get; } = Installed.OwnFolder(program.Location);

    public string Name => Program.Name;

    public string Detail => string.Join(" · ", new[] { Program.Publisher, Program.Version }.Where(s => !string.IsNullOrWhiteSpace(s)));

    /// <summary>Measured, or nothing while it has not been.</summary>
    public long? Bytes
    {
        get => _bytes;
        set
        {
            if (SetField(ref _bytes, value))
                OnPropertyChanged(nameof(SizeText));
        }
    }

    public string SizeText => Bytes is { } bytes ? FolderSize.Humanise(bytes) : Folder is null ? MeowsText.Current["scent.size.unknown"] : "…";

    public string OpenedText => Opened is { } when
        ? MeowsText.Current.Format("scent.opened", when.ToString("d"))
        : MeowsText.Current["scent.opened.unknown"];

    public string UpdateText => Update is { } update ? MeowsText.Current.Format("scent.update.to", update.Available) : "";

    public bool HasUpdate => Update is not null;

    internal void Reread() => OnEverythingChanged();
}

/// <summary>
/// The installed programs with the columns Windows leaves out: what each really holds, measured,
/// when it was last opened by hand, and whether winget has a newer one. Uninstalling is the
/// program's own uninstaller's work and updating is winget's; this starts them, one at a time,
/// when told to.
/// </summary>
public sealed class ScentViewModel : LookingViewModel, ISearchable, IGlanceable
{
    public static readonly IReadOnlyList<string> Sorts = ["scent.sort.size", "scent.sort.opened", "scent.sort.name"];

    public static readonly IReadOnlyList<string> Filters = ["scent.filter.all", "scent.filter.updates", "scent.filter.year"];

    private readonly ScentSettings _settings;
    private IReadOnlyList<ProgramViewModel> _all = [];
    private ProgramViewModel? _selected;
    private ProgramViewModel? _asking;
    private string? _noUpdates;
    private int _games;

    public ScentViewModel(IMeowsHost host) : base(host, "scent")
    {
        _settings = host.LoadSettings<ScentSettings>() ?? new ScentSettings();
        UninstallCommand = new RelayCommand(() => Ask(Selected), () => Selected is { IsListed: true } && !IsLooking);
        ConfirmUninstallCommand = new RelayCommand(Uninstall);
        CancelUninstallCommand = new RelayCommand(() => Ask(null));
        UpdateCommand = new RelayCommand(Install, () => Selected?.Update is { CanInstall: true } && !IsLooking);
        RevealCommand = new RelayCommand(Reveal, () => Selected?.Folder is not null);
    }

    public ObservableCollection<ProgramViewModel> Programs { get; } = [];

    public RelayCommand UninstallCommand { get; }

    public RelayCommand ConfirmUninstallCommand { get; }

    public RelayCommand CancelUninstallCommand { get; }

    public RelayCommand UpdateCommand { get; }

    public RelayCommand RevealCommand { get; }

    public IReadOnlyList<string> SortChoices => Sorts.Select(k => MeowsText.Current[k]).ToList();

    public IReadOnlyList<string> FilterChoices => Filters.Select(k => MeowsText.Current[k]).ToList();

    public int SortIndex
    {
        get => _settings.SortIndex;
        set
        {
            if (value < 0 || value >= Sorts.Count || value == _settings.SortIndex)
                return;
            _settings.SortIndex = value;
            Save();
            OnPropertyChanged();
            Rebuild();
        }
    }

    public int FilterIndex
    {
        get => _settings.FilterIndex;
        set
        {
            if (value < 0 || value >= Filters.Count || value == _settings.FilterIndex)
                return;
            _settings.FilterIndex = value;
            Save();
            OnPropertyChanged();
            Rebuild();
        }
    }

    public ProgramViewModel? Selected
    {
        get => _selected;
        set
        {
            if (SetField(ref _selected, value))
                CommandsChanged();
        }
    }

    public string Summary => _all.Count == 0 ? "" : T("summary", _all.Count(p => p.IsListed), FolderSize.Humanise(TotalBytes), _all.Count(p => p.HasUpdate));

    /// <summary>Two entries can name the same folder, and it is only there once.</summary>
    private long TotalBytes => _all.Where(p => p.Bytes is not null).DistinctBy(p => p.Folder, StringComparer.OrdinalIgnoreCase).Sum(p => p.Bytes!.Value);

    public string GamesLine => _games == 0 ? "" : T("games", _games);

    public bool HasGames => _games > 0;

    public string NoUpdatesLine => _noUpdates switch { null => "", "winget" => T("nowinget"), var why => T("noupdates", why) };

    public bool HasNoUpdatesLine => _noUpdates is not null;

    public bool IsEmpty => Programs.Count == 0;

    public string EmptyText => T(_all.Count > 0 ? "empty.filter" : HasLooked && !IsLooking ? "empty.none" : "empty");

    public bool IsAsking => _asking is not null;

    public string AskTitle => _asking is null ? "" : T("ask.title", _asking.Name);

    protected override async Task LookAsync(IBackgroundContext context)
    {
        var (programs, opened) = await Task.Run(() => (InstalledPrograms.Read(), LastOpened.Read()), context.Token);
        await Ui(() => Show(programs, opened, [], null));

        context.Report("winget");
        var (updates, reason) = await Updates.ReadAsync(context.Token);
        IReadOnlyList<ProgramViewModel> rows = [];
        await Ui(() =>
        {
            Show(programs, opened, updates, reason);
            rows = _all;
        });

        var measured = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Count; i++)
        {
            context.Token.ThrowIfCancellationRequested();
            if (rows[i].Folder is not { } folder || !Directory.Exists(folder))
                continue;
            context.Report(rows[i].Name);
            context.ReportProgress((double)i / rows.Count);
            if (!measured.TryGetValue(folder, out var bytes))
                measured[folder] = bytes = await Task.Run(() => FolderSize.Of(folder), context.Token);
            var row = rows[i];
            await Ui(() => row.Bytes = bytes);
        }
        await Ui(() =>
        {
            Rebuild();
            var at = DateTime.Now;
            Say(() => T("status.looked", at.ToString("t")));
        });
    }

    /// <summary>Puts what was read on screen. Games a launcher installed are the launcher's, and the Games plugin's.</summary>
    public void Show(IReadOnlyList<InstalledProgram> programs, IReadOnlyList<Opened> opened, IReadOnlyList<Update> updates, string? noUpdates)
    {
        var mine = programs.Where(p => p.Launcher is null).ToList();
        _games = programs.Count - mine.Count;
        _noUpdates = noUpdates;
        var (matched, others) = Updates.Match(mine, updates);
        _all =
        [
            .. mine.Select(p => new ProgramViewModel(p, matched.GetValueOrDefault(p), LastOpened.Of(p, opened))),
            .. others.Select(u => new ProgramViewModel(new InstalledProgram(u.Name, null, u.Version, null, null, null, true), u, null, isListed: false)),
        ];
        Rebuild();
        OnPropertyChanged(nameof(GamesLine));
        OnPropertyChanged(nameof(HasGames));
        OnPropertyChanged(nameof(NoUpdatesLine));
        OnPropertyChanged(nameof(HasNoUpdatesLine));
    }

    private void Rebuild()
    {
        var yearAgo = DateTime.Now.AddYears(-1);
        IEnumerable<ProgramViewModel> shown = FilterIndex switch
        {
            1 => _all.Where(p => p.HasUpdate),
            // Only what is known to be long ago. Not known is not the same.
            2 => _all.Where(p => p.Opened < yearAgo),
            _ => _all,
        };
        shown = SortIndex switch
        {
            1 => shown.OrderBy(p => p.Opened is null).ThenBy(p => p.Opened).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => shown.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => shown.OrderByDescending(p => p.Bytes ?? -1).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase),
        };

        var keep = Selected?.Program;
        var rows = shown.ToList();
        Programs.Clear();
        foreach (var row in rows)
            Programs.Add(row);
        Selected = keep is null ? null : Programs.FirstOrDefault(p => p.Program == keep);
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void Ask(ProgramViewModel? program)
    {
        _asking = program;
        OnPropertyChanged(nameof(IsAsking));
        OnPropertyChanged(nameof(AskTitle));
    }

    /// <summary>
    /// Starts the program's own uninstaller, the way Windows does. Where its entry does not lead
    /// to one, Windows' list of apps is opened instead of guessing.
    /// </summary>
    private void Uninstall()
    {
        if (_asking is not { } program)
            return;
        Ask(null);
        try
        {
            if (CommandLine.Uninstaller(program.Program.UninstallString) is not var (exe, arguments))
            {
                Explorer.Open("ms-settings:appsfeatures");
                Say(() => T("status.settings"));
                return;
            }
            Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
            Host.Store.Record("uninstalling", program.Name, program.Program.Version);
            Say(() => T("status.uninstalling", program.Name));
        }
        catch (Exception ex)
        {
            ErrorMessage = T("error.uninstall", program.Name, ex.Message);
        }
    }

    private void Install()
    {
        if (Selected is not { Update: { CanInstall: true } update } program)
            return;
        Do(T("update.task", program.Name), async context =>
        {
            await Ui(() => Say(() => T("status.updating", program.Name)));
            var run = await Updates.InstallAsync(update.Id, context.Token);
            await Ui(() =>
            {
                if (!run.Succeeded)
                {
                    Say(() => T("status.ready"));
                    ErrorMessage = T("error.update", program.Name, run.FailureReason ?? Updates.LastWords(run));
                    return;
                }
                Host.Store.Record("updated", program.Name, $"{update.Version} → {update.Available}");
                _all = [.. _all.Where(p => p != program || p.IsListed).Select(p => p != program ? p
                    : new ProgramViewModel(p.Program with { Version = update.Available }, null, p.Opened) { Bytes = p.Bytes })];
                Rebuild();
                Say(() => T("status.updated", program.Name, update.Available));
            });
        });
    }

    private void Reveal()
    {
        try
        {
            if (Selected?.Folder is { } folder && Directory.Exists(folder))
                Explorer.Open(folder);
            else if (Selected?.Folder is { } gone)
                ErrorMessage = T("error.gone", gone);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    protected override void CommandsChanged()
    {
        UninstallCommand.RaiseCanExecuteChanged();
        UpdateCommand.RaiseCanExecuteChanged();
        RevealCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(EmptyText));
    }

    protected override void LanguageChanged()
    {
        foreach (var program in _all)
            program.Reread();
    }

    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        return
        [
            .. _all.Where(p => SearchWords.Match(words, p.Name, p.Program.Publisher)).Take(limit).Select(p => new SearchHit(p.Name, p.Detail, () =>
            {
                FilterIndex = 0;
                Selected = Programs.FirstOrDefault(r => r.Program == p.Program);
            })),
        ];
    }

    public Glance? Glance() => _all.Count(p => p.HasUpdate) is > 0 and var count ? new Glance(T("glance", count)) : null;

    private void Save()
    {
        try
        {
            Host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            Host.Log($"Could not save Scent settings: {ex.Message}");
        }
    }
}
