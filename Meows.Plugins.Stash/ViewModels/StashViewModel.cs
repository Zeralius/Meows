using System.Collections.ObjectModel;
using Avalonia.Threading;
using Meows.Disk;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Stash.Services;

namespace Meows.Plugins.Stash.ViewModels;

public sealed class StashSettings
{
    public string? Library { get; set; }

    /// <summary>The folder assets were last copied into.</summary>
    public string? Target { get; set; }

    public int KindIndex { get; set; }

    public int ShowIndex { get; set; }
}

/// <summary>One file found, with what the catalogue says of its pack.</summary>
public sealed class AssetViewModel(Asset asset, Pack pack) : ObservableObject
{
    public Asset Asset { get; } = asset;

    public Pack Pack { get; } = pack;

    public string Name => Asset.Name;

    /// <summary>The pack as the catalogue names it, or the folder it lies in.</summary>
    public string PackName => Pack.Name.Length > 0 ? Pack.Name : Path.GetDirectoryName(Asset.Path)?.Replace('\\', '/') ?? "";

    public string Where => Asset.Line;

    public bool IsUsable => Pack.Standing == Standing.Usable;

    public bool IsNever => Pack.Standing == Standing.Never;

    public string StandingText => MeowsText.Current[Pack.Standing switch
    {
        Standing.Usable => "stash.standing.usable",
        Standing.CheckFirst => "stash.standing.check",
        Standing.Never => "stash.standing.never",
        _ => "stash.standing.unlisted",
    }];

    internal void Reread() => OnEverythingChanged();
}

/// <summary>
/// Stash: a search over an asset library's index, the licence beside every hit, and a copy into a
/// project that also writes the line in its licence register. The library is only read. What the
/// catalogue forbids cannot be copied, and what it is unsure of asks first.
/// </summary>
public sealed class StashViewModel : ObservableObject, IDisposable, ISearchable, IGlanceable
{
    /// <summary>How many hits are shown. More than anyone reads, and the count says how many there were.</summary>
    public const int Shown = 300;

    public static readonly IReadOnlyList<string> Kinds =
        ["stash.kind.all", "stash.kind.models", "stash.kind.pictures", "stash.kind.sounds", "stash.kind.fonts", "stash.kind.packages"];

    public static readonly IReadOnlyList<string> Shows = ["stash.show.usable", "stash.show.check", "stash.show.all"];

    private readonly IMeowsHost _host;
    private readonly StashSettings _settings;
    private readonly LanguageWatch _language;
    private readonly DispatcherTimer _typing;
    private Catalogue _catalogue = Catalogue.Empty;
    private CancellationTokenSource? _search;
    private IBackgroundTask? _copy;
    private IReadOnlyList<AssetViewModel> _asking = [];
    private string _query = "";
    private string _usedFor = "";
    private string? _status;
    private string? _errorMessage;
    private bool _hasCatalogue = true;
    private bool _hasSearched;
    private bool _isCopying;
    private bool _isDisposed;

    public StashViewModel(IMeowsHost host)
    {
        _host = host;
        _settings = host.LoadSettings<StashSettings>() ?? new StashSettings();

        PickLibraryCommand = new RelayCommand(() => _ = PickLibraryAsync());
        PickTargetCommand = new RelayCommand(() => _ = PickTargetAsync());
        RevealCommand = new RelayCommand(Reveal, () => Chosen.Count > 0);
        CopyCommand = new RelayCommand(Copy, () => CanCopy);
        ConfirmCopyCommand = new RelayCommand(ConfirmCopy);
        CancelCopyCommand = new RelayCommand(() => Ask([]));

        // Every letter is a new search over the whole index, so it waits for a pause in the typing.
        _typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _typing.Tick += (_, _) =>
        {
            _typing.Stop();
            _ = SearchAsync();
        };

        Chosen.CollectionChanged += (_, _) => ChosenChanged();
        _language = new LanguageWatch(() =>
        {
            foreach (var asset in Assets)
                asset.Reread();
            _status = null;
            OnEverythingChanged();
        });
    }

    public ObservableCollection<AssetViewModel> Assets { get; } = [];

    /// <summary>The rows picked in the list, which the list itself fills.</summary>
    public ObservableCollection<object> Chosen { get; } = [];

    public RelayCommand PickLibraryCommand { get; }

    public RelayCommand PickTargetCommand { get; }

    public RelayCommand RevealCommand { get; }

    public RelayCommand CopyCommand { get; }

    public RelayCommand ConfirmCopyCommand { get; }

    public RelayCommand CancelCopyCommand { get; }

    public IReadOnlyList<string> KindChoices => Kinds.Select(k => MeowsText.Current[k]).ToList();

    public IReadOnlyList<string> ShowChoices => Shows.Select(k => MeowsText.Current[k]).ToList();

    public string? Library => _settings.Library;

    public bool HasLibrary => LibraryIndex.IsLibrary(Library);

    public string LibraryText => Library ?? _host.Text["stash.library.none"];

    public bool IsCatalogueMissing => HasLibrary && !_hasCatalogue;

    public string Query
    {
        get => _query;
        set
        {
            if (!SetField(ref _query, value ?? ""))
                return;
            _typing.Stop();
            _typing.Start();
        }
    }

    public int KindIndex
    {
        get => _settings.KindIndex;
        set
        {
            if (value < 0 || value >= Kinds.Count || value == _settings.KindIndex)
                return;
            _settings.KindIndex = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SearchAsync();
        }
    }

    public int ShowIndex
    {
        get => _settings.ShowIndex;
        set
        {
            if (value < 0 || value >= Shows.Count || value == _settings.ShowIndex)
                return;
            _settings.ShowIndex = value;
            SaveSettings();
            OnPropertyChanged();
            _ = SearchAsync();
        }
    }

    private Standing Worst => ShowIndex switch { 0 => Standing.Usable, 1 => Standing.Unlisted, _ => Standing.Never };

    public string Status
    {
        get => _status ?? _host.Text["stash.status.ready"];
        private set => SetField(ref _status, value);
    }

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

    public bool IsEmpty => Assets.Count == 0;

    public string EmptyText => _host.Text[!HasLibrary ? "stash.empty.nolibrary" : _hasSearched ? "stash.empty.none" : "stash.empty.type"];

    private IReadOnlyList<AssetViewModel> Picked => [.. Chosen.OfType<AssetViewModel>()];

    public bool HasOne => Picked.Count == 1;

    public string ChosenText => Picked switch
    {
        [] => _host.Text["stash.chosen.none"],
        [var one] => one.Where,
        var many => _host.Text.Format("stash.chosen.many", many.Count),
    };

    public string LicenceText => Picked is [var one]
        ? one.Pack.Licence.Length > 0 ? one.Pack.Licence : _host.Text["stash.licence.unknown"]
        : "";

    public string CreditText => Picked is [var one] ? one.Pack.Credit : "";

    public bool HasCredit => CreditText.Length > 0;

    public string? Target => _settings.Target;

    public string TargetText => Target ?? _host.Text["stash.target.none"];

    /// <summary>The project the target belongs to: the nearest folder above it that is one.</summary>
    public string? Project => Target is null ? null : ProjectOf(Target);

    public string ProjectText => Target is null ? ""
        : IsTargetInLibrary ? _host.Text["stash.target.inlibrary"]
        : Project is { } project
            ? _host.Text.Format("stash.target.project", Path.GetFileName(project), Path.GetRelativePath(project, Register.PathFor(project)))
            : _host.Text["stash.target.noproject"];

    private bool IsTargetInLibrary => Target is { } target && Library is { } library && Taking.IsInside(target, library);

    public string UsedFor
    {
        get => _usedFor;
        set => SetField(ref _usedFor, value ?? "");
    }

    public bool CanCopy => HasLibrary && Target is not null && !IsTargetInLibrary && Chosen.Count > 0 && !_isCopying;

    public bool IsAsking => _asking.Count > 0;

    public string AskDetail => _host.Text.Format("stash.ask.detail", PackNames(_asking));

    private static string PackNames(IEnumerable<AssetViewModel> assets) =>
        string.Join(", ", assets.Select(a => a.PackName).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));

    public static string? ProjectOf(string folder)
    {
        for (var at = new DirectoryInfo(folder); at is not null; at = at.Parent)
            if (Path.Exists(Path.Combine(at.FullName, ".git")) || Register.In(at.FullName) is not null)
                return at.FullName;
        return null;
    }

    private void ChosenChanged()
    {
        OnPropertyChanged(nameof(HasOne));
        OnPropertyChanged(nameof(ChosenText));
        OnPropertyChanged(nameof(LicenceText));
        OnPropertyChanged(nameof(CreditText));
        OnPropertyChanged(nameof(HasCredit));
        CommandsChanged();
    }

    private void CommandsChanged()
    {
        RevealCommand.RaiseCanExecuteChanged();
        CopyCommand.RaiseCanExecuteChanged();
    }

    private async Task PickLibraryAsync()
    {
        if (await PickAsync("stash.library.pick.title", Library) is { } folder)
            await UseLibraryAsync(folder);
    }

    private async Task PickTargetAsync()
    {
        if (await PickAsync("stash.target.pick.title", Target) is { } folder)
            UseTarget(folder);
    }

    private async Task<string?> PickAsync(string title, string? startIn)
    {
        try
        {
            var picked = await _host.Pick.Folder(new PickOptions { Title = _host.Text[title], StartIn = startIn });
            return string.IsNullOrWhiteSpace(picked) ? null : picked;
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Warning, $"Could not pick: {ex.Message}");
            return null;
        }
    }

    public Task UseLibraryAsync(string folder)
    {
        if (!LibraryIndex.IsLibrary(folder))
        {
            ErrorMessage = _host.Text.Format("stash.library.invalid", folder);
            return Task.CompletedTask;
        }
        ErrorMessage = null;
        _settings.Library = folder;
        SaveSettings();
        OnPropertyChanged(nameof(Library));
        OnPropertyChanged(nameof(LibraryText));
        OnPropertyChanged(nameof(HasLibrary));
        TargetChanged();
        return SearchAsync();
    }

    public void UseTarget(string folder)
    {
        _settings.Target = folder;
        SaveSettings();
        TargetChanged();
    }

    private void TargetChanged()
    {
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(TargetText));
        OnPropertyChanged(nameof(ProjectText));
        CommandsChanged();
    }

    /// <summary>
    /// Searches for what is typed now. A search still going is stopped, and one that finishes late
    /// is dropped. The catalogue is read again each time, so a licence corrected in it counts at once.
    /// </summary>
    public async Task SearchAsync()
    {
        _typing.Stop();
        _search?.Cancel();
        if (_isDisposed)
            return;

        var query = Query.Trim();
        if (!HasLibrary || query.Length == 0)
        {
            Show(new Found([], 0), searched: false);
            return;
        }

        var mine = _search = new CancellationTokenSource();
        var (library, kind, worst) = (Library!, (AssetKind)KindIndex, Worst);
        Status = _host.Text["stash.status.searching"];
        try
        {
            var (catalogue, found) = await Task.Run(() =>
            {
                var file = Path.Combine(library, LibraryIndex.CatalogueFile);
                var read = File.Exists(file) ? Catalogue.Parse(File.ReadAllText(file)) : null;
                return (read, LibraryIndex.Search(library, read ?? Catalogue.Empty, query, kind, worst, Shown, mine.Token));
            }, mine.Token);
            if (mine.IsCancellationRequested)
                return;

            _catalogue = catalogue ?? Catalogue.Empty;
            _hasCatalogue = catalogue is not null;
            OnPropertyChanged(nameof(IsCatalogueMissing));
            ErrorMessage = null;
            Show(found, searched: true);
        }
        catch (Exception) when (mine.IsCancellationRequested)
        {
            // Something newer is being searched for.
        }
        catch (Exception ex)
        {
            Show(new Found([], 0), searched: false);
            ErrorMessage = _host.Text.Format("stash.error.search", (ex as AggregateException)?.InnerException?.Message ?? ex.Message);
        }
    }

    private void Show(Found found, bool searched)
    {
        _hasSearched = searched;
        Chosen.Clear();
        Assets.Clear();
        foreach (var asset in found.Assets)
            Assets.Add(new AssetViewModel(asset, _catalogue.For(asset.Path)));
        Status = !searched ? _host.Text["stash.status.ready"]
            : found.Total > found.Assets.Count ? _host.Text.Format("stash.status.foundmore", found.Total, found.Assets.Count)
            : _host.Text.Format("stash.status.found", found.Total);
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void Reveal()
    {
        if (Picked is not [var asset, ..] || Library is null)
            return;
        try
        {
            Explorer.Reveal(Path.GetFullPath(Path.Combine(Library, asset.Asset.Path)));
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private void Copy()
    {
        if (!CanCopy)
            return;
        var picked = Picked;
        var never = picked.Where(a => a.IsNever).ToList();
        if (never.Count > 0)
        {
            ErrorMessage = _host.Text.Format("stash.copy.never", PackNames(never));
            return;
        }
        ErrorMessage = null;
        if (picked.Any(a => !a.IsUsable))
            Ask(picked);
        else
            _ = CopyAsync(picked);
    }

    private void Ask(IReadOnlyList<AssetViewModel> assets)
    {
        _asking = [.. assets.Where(a => !a.IsUsable)];
        OnPropertyChanged(nameof(IsAsking));
        OnPropertyChanged(nameof(AskDetail));
    }

    private void ConfirmCopy()
    {
        if (!IsAsking)
            return;
        Ask([]);
        if (CanCopy)
            _ = CopyAsync(Picked);
    }

    /// <summary>Copies the files, then writes one register line per pack for those that arrived.</summary>
    private Task CopyAsync(IReadOnlyList<AssetViewModel> assets)
    {
        var (library, target, project, usedFor) = (Library!, Target!, Project, UsedFor.Trim());
        var done = new TaskCompletionSource();
        SetCopying(true);

        _copy = _host.Background.Run(_host.Text["stash.copy.task"], async context =>
        {
            var took = new List<(AssetViewModel Asset, Took Result)>();
            string? failed = null;
            string? register = null;
            try
            {
                for (var i = 0; i < assets.Count; i++)
                {
                    context.Report(assets[i].Name);
                    context.ReportProgress((double)i / assets.Count);
                    took.Add((assets[i], await Task.Run(() => Taking.TakeAsync(library, assets[i].Asset, target, context.Token), context.Token)));
                }
            }
            catch (OperationCanceledException)
            {
                // What was copied before the stop is there and still gets its line.
            }
            catch (Exception ex)
            {
                failed = _host.Text.Format("stash.error.copy", ex.Message);
            }

            var copied = took.Where(t => t.Result == Took.Copied).Select(t => t.Asset).ToList();
            if (copied.Count > 0 && project is not null)
            {
                try
                {
                    var where = Path.GetRelativePath(project, target).Replace('\\', '/');
                    Register.Write(project, [.. copied.GroupBy(a => (a.PackName, a.Pack)).Select(g =>
                        new Taken(g.Key.Pack, g.Key.PackName, [.. g.Select(a => Taking.SafeName(a.Asset))], where, usedFor))], DateTime.Today);
                    register = Register.PathFor(project);
                }
                catch (Exception ex)
                {
                    failed = _host.Text.Format("stash.error.register", ex.Message);
                }
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SetCopying(false);
                ErrorMessage = failed;
                Status = Summary(took.Select(t => t.Result).ToList(), register);
                if (copied.Count > 0)
                    _host.Store.Record("copied", project is null ? target : Path.GetFileName(project), string.Join(", ", copied.Select(a => a.Name).Take(20)));
                TargetChanged();
                done.TrySetResult();
            });
        });
        return done.Task;
    }

    private void SetCopying(bool value)
    {
        _isCopying = value;
        CommandsChanged();
    }

    private string Summary(IReadOnlyList<Took> took, string? register)
    {
        var parts = new List<string> { _host.Text.Format("stash.copied", took.Count(t => t == Took.Copied)) };
        foreach (var (result, key) in new[]
                 {
                     (Took.AlreadyThere, "stash.copied.there"), (Took.NameTaken, "stash.copied.taken"),
                     (Took.NotFound, "stash.copied.missing"), (Took.CannotOpen, "stash.copied.closed"),
                 })
            if (took.Count(t => t == result) is > 0 and var count)
                parts.Add(_host.Text.Format(key, count));
        if (register is not null)
            parts.Add(_host.Text.Format("stash.copied.noted", register));
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Ctrl+K reaching into this tab: the files found last. The library itself takes a second to
    /// read through, which is too long to do at every letter typed into a search for everything.
    /// </summary>
    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        return
        [
            .. Assets.Where(a => SearchWords.Match(words, a.Where)).Take(limit).Select(a => new SearchHit(a.Name, $"{a.StandingText} · {a.PackName}", () =>
            {
                Chosen.Clear();
                if (Assets.Contains(a))
                    Chosen.Add(a);
            })),
        ];
    }

    /// <summary>Home's line: only when the chosen library is not where it was, a drive unplugged or a folder moved.</summary>
    public Glance? Glance() => Library is null || HasLibrary ? null : new Glance(_host.Text.Format("stash.glance.gone", Library), IsTrouble: true);

    private void SaveSettings()
    {
        try
        {
            _host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            _host.Log($"Could not save Stash settings: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        _typing.Stop();
        _language.Dispose();
        _search?.Cancel();
        _copy?.Cancel();
    }
}
