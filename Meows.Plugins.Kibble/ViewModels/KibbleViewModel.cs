using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Meows.Bot;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Kibble.Services;

namespace Meows.Plugins.Kibble.ViewModels;

public sealed class KibbleSettings
{
    public string? BotRoot { get; set; }

    public string? LastSourceFolder { get; set; }

    public IntakeStamp Stamp { get; set; } = IntakeStamp.KeepSource;

    public GridSort Sort { get; set; } = GridSort.NameAscending;

    public PageOrder PageOrder { get; set; } = PageOrder.ByName;

    public BundleMode BundleMode { get; set; } = BundleMode.AsComic;

    public bool LazyLoad { get; set; }

    public int PageSize { get; set; } = 200;

    public ComicNaming Naming { get; set; } = ComicNaming.Folder;

    /// <summary>
    /// On by default. These files were being refused anyway, so this only decides where one ends
    /// up, never whether it gets queued.
    /// </summary>
    public bool DuplicatesToFolder { get; set; } = true;
}

/// <summary>
/// A file the folder scan found, plus what the scan already knows about it. A plain record
/// rather than a view model, so a folder of thousands costs a list of small structs instead of
/// thousands of tiles, thumbnails and bindings.
/// </summary>
public sealed record PendingFile(string Path, string Name, long Size, DateTime Modified);

/// <summary>What a send does when several files are picked.</summary>
public enum BundleMode
{
    /// <summary>Zip them into one .cbz, so they post as a single comic.</summary>
    AsComic,

    /// <summary>Move them in as they are, so each one posts on its own.</summary>
    AsFiles,
}

/// <summary>How the folder you opened is laid out in the middle column.</summary>
public enum GridSort
{
    NameAscending,
    NameDescending,
    NewestFirst,
    OldestFirst,
}

/// <summary>A sort with words on it, so the dropdown does not show an enum name.</summary>
/// <summary>
/// What every dropdown row here has in common, so one data template draws all four of them.
/// </summary>
public interface ILabelledOption
{
    TranslatedString Label { get; }
}

public sealed record SortOption(GridSort Value, string Key) : ILabelledOption
{
    public TranslatedString Label { get; } = MeowsText.Entry(Key);

    public override string ToString() => Label.Value;
}

/// <summary>A naming rule with words on it.</summary>
public sealed record NamingOption(ComicNaming Value, string Key) : ILabelledOption
{
    public TranslatedString Label { get; } = MeowsText.Entry(Key);

    public override string ToString() => Label.Value;
}

/// <summary>A page order with words on it.</summary>
public sealed record PageOrderOption(PageOrder Value, string Key) : ILabelledOption
{
    public TranslatedString Label { get; } = MeowsText.Entry(Key);

    public override string ToString() => Label.Value;
}

public sealed class KibbleViewModel : ObservableObject, IDisposable, IHandoffTarget, ISearchable, IUndoTarget, IGlanceable
{
    private const int ThumbnailWidth = 150;
    private const int PreviewWidth = 720;

    private readonly IMeowsHost _host;
    private KibbleSettings _settings;
    private BotWorkspace? _workspace;
    private CancellationTokenSource? _thumbnailCts;
    private Task _thumbnailPass = Task.CompletedTask;

    private IncomingFileViewModel? _selected;
    private Bitmap? _previewImage;
    private string _archiveName = "";

    /// <summary>Everything highlighted in the grid. One entry is a plain send, more is a comic.</summary>
    private readonly List<IncomingFileViewModel> _selection = [];

    /// <summary>Every file still waiting, sorted. Incoming shows a prefix of this.</summary>
    private readonly List<PendingFile> _pending = [];

    /// <summary>How many of them we have actually built tiles for.</summary>
    private int _loadedTarget;

    /// <summary>The folder's own name, which every naming rule falls back to.</summary>
    private string _folderName = "";

    /// <summary>Whether the last selection was already a comic, so a random tag holds still.</summary>
    private bool _wasBundle;
    private string _sourceFolder = "";
    private string? _statusMessage;
    private string? _errorMessage;
    private string? _blockedReason;

    /// <summary>
    /// Every send that can still be put back, oldest first, one entry per batch. Undo takes the
    /// last. Seeded from the journal when the tab opens, so it reaches back past the last action
    /// and past the window being closed: as far as the queue still holds what was sent.
    /// </summary>
    private readonly List<UndoBatch> _undoable = [];

    /// <summary>How far back the journal is read for sends still worth undoing.</summary>
    private const int UndoDepth = 30;

    /// <summary>
    /// Text worked out in code rather than bound with {m:Tr} has to be read again when the
    /// language changes. Nothing moves, but everything reads differently.
    /// </summary>
    private readonly LanguageWatch _language;

    public KibbleViewModel(IMeowsHost host)
    {
        _host = host;
        _settings = host.LoadSettings<KibbleSettings>() ?? new KibbleSettings();
        _sourceFolder = _settings.LastSourceFolder ?? "";

        SendToCommand = new RelayCommand(SendTo, CanSend);
        KeepNewestCommand = new RelayCommand(p => KeepAll(p as DestinationViewModel, newestFirst: true), CanKeepAll);
        KeepOldestCommand = new RelayCommand(p => KeepAll(p as DestinationViewModel, newestFirst: false), CanKeepAll);
        LoadMoreCommand = new RelayCommand(LoadMore, () => HasMore);
        ChooseComicCommand = new RelayCommand(() => BundleMode = BundleMode.AsComic);
        ChooseFilesCommand = new RelayCommand(() => BundleMode = BundleMode.AsFiles);
        SkipCommand = new RelayCommand(SkipSelected, () => Selected is not null);
        RefreshCommand = new RelayCommand(() => LoadFolder(SourceFolder), () => SourceFolder.Length > 0);
        UndoCommand = new RelayCommand(UndoLastBatch, () => _undoable.Count > 0);
        ShrinkAndSendCommand = new RelayCommand(() => _ = ShrinkAndSendAsync(), () => CanShrinkBlocked);
        HoldCommand = new RelayCommand(HoldBlocked, () => CanHoldBlocked);
        OpenSourceCommand = new RelayCommand(() => OpenInExplorer(SourceFolder), () => SourceFolder.Length > 0);
        OpenHeldCommand = new RelayCommand(p => OpenHeld(p as DestinationViewModel));
        BackCommand = new RelayCommand(Back, () => _back.Count > 0);

        Reload();
        SeedUndoFromJournal();
        _language = new LanguageWatch(OnEverythingChanged);
        ReopenLastFolder();
    }

    /// <summary>Counts folder loads, so a reopen that finishes late knows a newer folder came first.</summary>
    private int _folderLoads;

    private bool _disposed;

    /// <summary>
    /// The folder open last time, opened again. Listed off the UI thread when there is one: a
    /// folder of thirty thousand pictures on a drive that has gone to sleep took seconds to list,
    /// and every one of them was spent before Meows' window could appear. The tab is there at
    /// once and fills when the listing arrives. Without a UI thread to come back to, as in a test,
    /// there is no window waiting either, and it is opened in place as before.
    /// </summary>
    private void ReopenLastFolder()
    {
        var folder = _sourceFolder;
        if (folder.Length == 0)
            return;

        if (SynchronizationContext.Current is null)
        {
            if (Directory.Exists(folder))
                LoadFolder(folder, remember: false);
            return;
        }

        _ = ReopenAsync(folder);
    }

    private async Task ReopenAsync(string folder)
    {
        var ticket = _folderLoads;
        StatusMessage = _host.Text.Format("kibble.status.opening", folder);

        List<PendingFile>? listed = null;
        Exception? failed = null;
        try
        {
            listed = await Task.Run(() => Directory.Exists(folder) ? ListFolder(folder) : null);
        }
        catch (Exception ex)
        {
            failed = ex;
        }

        // Closed meanwhile, or another folder was opened while this one was being listed.
        if (_disposed || ticket != _folderLoads)
            return;

        if (failed is not null)
        {
            ErrorMessage = _host.Text.Format("kibble.error.read", folder, failed.Message);
            return;
        }

        if (listed is null)
        {
            // Gone since last time: the tab opens as if nothing had been picked, as it did.
            StatusMessage = _host.Text["kibble.status.start"];
            return;
        }

        OpenFolder(folder, remember: false, listed);
    }

    /// <summary>
    /// Everything, not just what the bot can post. A file it cannot use is exactly what you want
    /// to see and deal with, rather than have quietly hidden.
    ///
    /// EnumerateFiles off a DirectoryInfo hands back the size and timestamp that the directory
    /// walk already read, so nothing here asks the filesystem twice. On a couple of thousand files
    /// that alone is the difference between 17ms and 284ms.
    /// </summary>
    private static List<PendingFile> ListFolder(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles()
            .Select(info => new PendingFile(info.FullName, info.Name, info.Length, info.LastWriteTime))
            .ToList();

    /// <summary>One send, however many files it moved, and the words for putting it back.</summary>
    private sealed record UndoBatch(IReadOnlyList<IntakeResult> Results, string Group, DateTime At);

    /// <summary>The Undo button's label: how many steps back it can go, when that is more than one.</summary>
    public string UndoLabel => _undoable.Count > 1
        ? _host.Text.Format("kibble.undo.count", _undoable.Count)
        : _host.Text["kibble.undo"];

    /// <summary>What the next Undo would put back, for the tooltip.</summary>
    public string UndoHint
    {
        get
        {
            if (_undoable.Count == 0)
                return _host.Text["kibble.status.nothingtoundo"];

            var batch = _undoable[^1];
            var name = batch.Results.Count == 1
                ? Path.GetFileName(batch.Results[0].Destination ?? batch.Results[0].SourcePath)
                : _host.Text.Format("kibble.undo.files", batch.Results.Count);
            var when = batch.At.Date == DateTime.Today ? batch.At.ToString("HH:mm") : batch.At.ToString("d MMM HH:mm");

            return _host.Text.Format("kibble.undo.hint", name, batch.Group, when);
        }
    }

    /// <summary>How many sends Undo can currently reach back through.</summary>
    public int UndoableCount => _undoable.Count;

    private void Remember(IEnumerable<IntakeResult> results, string group)
    {
        _undoable.Add(new UndoBatch(results.ToList(), group, DateTime.Now));
        RaiseUndoState();
    }

    private void RaiseUndoState()
    {
        UndoCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(UndoLabel));
        OnPropertyChanged(nameof(UndoHint));
        OnPropertyChanged(nameof(UndoableCount));
    }

    /// <summary>
    /// Reads the journal back for sends whose file is still where Kibble put it, so Undo reaches
    /// past a restart. A file the bot has since posted has moved on to the archive and is left
    /// alone; a file already put back is skipped the same way. One record per file, grouped by
    /// the batch id written at send time; records from before that id existed stand alone.
    /// </summary>
    private void SeedUndoFromJournal()
    {
        List<StoredEvent> recorded;
        try
        {
            recorded = _host.Store.Recent(UndoDepth * 4, "sent")
                .Concat(_host.Store.Recent(UndoDepth * 4, "set-aside"))
                .Concat(_host.Store.Recent(UndoDepth * 4, "held"))
                .OrderByDescending(e => e.At)
                .ThenByDescending(e => e.Id)
                .ToList();
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Warning, $"Could not read Kibble's journal for undo: {ex.Message}");
            return;
        }

        var batches = new List<UndoBatch>();
        var byBatch = new Dictionary<string, List<IntakeResult>>(StringComparer.Ordinal);

        foreach (var stored in recorded)
        {
            if (batches.Count >= UndoDepth)
                break;

            var result = Intake.FromJournal(stored.Kind, stored.Subject, stored.Data);
            if (result is null || !Intake.CanUndo(result))
                continue;

            var group = stored.Data.GetValueOrDefault("group") ?? "";
            if (stored.Data.TryGetValue("batch", out var id) && id.Length > 0)
            {
                if (byBatch.TryGetValue(id, out var open))
                {
                    open.Add(result);
                    continue;
                }

                var members = new List<IntakeResult> { result };
                byBatch[id] = members;
                batches.Add(new UndoBatch(members, group, stored.At));
            }
            else
            {
                batches.Add(new UndoBatch([result], group, stored.At));
            }
        }

        // Newest first as read, oldest first as kept, so the last entry is the next to undo.
        batches.Reverse();
        _undoable.Clear();
        _undoable.AddRange(batches);
        RaiseUndoState();
    }

    public ObservableCollection<DestinationViewModel> Destinations { get; } = new();

    public ObservableCollection<IncomingFileViewModel> Incoming { get; } = new();

    public RelayCommand SendToCommand { get; }

    /// <summary>Queues the whole folder, newest first, into the group it names.</summary>
    public RelayCommand KeepNewestCommand { get; }

    /// <summary>Queues the whole folder, oldest first, into the group it names.</summary>
    public RelayCommand KeepOldestCommand { get; }

    public RelayCommand SkipCommand { get; }

    public RelayCommand RefreshCommand { get; }

    public RelayCommand UndoCommand { get; }

    /// <summary>The way out of a refusal for a picture that is merely too big.</summary>
    public RelayCommand ShrinkAndSendCommand { get; }

    // ---- Where you were before -----------------------------------------------------------

    /// <summary>
    /// The folders this tab has been showing, most recent last.
    ///
    /// Opening a group's Held_Back is the one navigation here that happens by accident: it is a
    /// small button on a destination card, it replaces the folder being sorted, and every
    /// Held_Back is called Held_Back, so there was no way back and no way to tell which one you
    /// had landed in. The stack answers the first half and <see cref="Describe"/> the second.
    /// </summary>
    private readonly List<string> _back = [];

    public RelayCommand BackCommand { get; }

    public bool CanGoBack => _back.Count > 0;

    /// <summary>Names the folder it would return to, so the button says where it goes.</summary>
    public string BackLabel => _back.Count == 0
        ? _host.Text["kibble.back"]
        : _host.Text.Format("kibble.back.to", WhatItIs(_back[^1]));

    private void Back()
    {
        if (_back.Count == 0)
            return;

        var to = _back[^1];
        _back.RemoveAt(_back.Count - 1);

        if (!Directory.Exists(to))
        {
            // Gone since it was left. Say so rather than loading nothing, and keep stepping
            // back so a folder that was deleted does not strand the button.
            ErrorMessage = _host.Text.Format("kibble.error.missing", to);
            RaiseBack();
            return;
        }

        LoadFolder(to, remember: false);
    }

    private void RaiseBack()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(BackLabel));
        BackCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// What a folder is, in words: the group's name when it is that group's Held_Back, and the
    /// folder's own name otherwise. Every Held_Back is called Held_Back, so the folder name
    /// alone says nothing about which one it is.
    /// </summary>
    private string WhatItIs(string folder)
    {
        var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var group = GroupHoldingBack(folder);
        return group is null ? name : _host.Text.Format("kibble.held.of", group);
    }

    /// <summary>The group whose Held_Back this folder is, or null when it is not one.</summary>
    private string? GroupHoldingBack(string folder) =>
        Destinations.FirstOrDefault(d => string.Equals(
            d.HeldBackFolder.TrimEnd(Path.DirectorySeparatorChar),
            folder.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase))?.Name;

    /// <summary>Whether what is on screen is some group's Held_Back, which the header says out loud.</summary>
    public bool IsInHeldBack => SourceFolder.Length > 0 && GroupHoldingBack(SourceFolder) is not null;

    /// <summary>"Held back for Alpha", for the strip above the grid.</summary>
    public string HeldBackText => GroupHoldingBack(SourceFolder) is { } group
        ? _host.Text.Format("kibble.held.here", group)
        : "";

    /// <summary>The way out of any refusal the bot would fail on: into Held_Back, to decide later.</summary>
    public RelayCommand HoldCommand { get; }

    /// <summary>The refusal behind <see cref="BlockedReason"/>, and the group it was for, so the ways out know where to go.</summary>
    private (IntakeResult Result, DestinationViewModel Destination, IncomingFileViewModel File)? _blocked;

    public bool CanShrinkBlocked => _blocked is { Result.Outcome: IntakeOutcome.TooBig, File.Path: var p } && MediaRules.KindOf(p) == MediaKind.Photo;

    public bool CanHoldBlocked => _blocked is { Result.WouldFail: true } && !SourceIsHeldBack;

    private void RaiseBlockedWays()
    {
        OnPropertyChanged(nameof(CanShrinkBlocked));
        OnPropertyChanged(nameof(CanHoldBlocked));
        ShrinkAndSendCommand.RaiseCanExecuteChanged();
        HoldCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Shrinks the refused picture where it sits, then sends the result to the group that
    /// refused it. The original goes to the Recycle Bin once the smaller file is proven, which
    /// is Portion's rule and the same code.
    /// </summary>
    private async Task ShrinkAndSendAsync()
    {
        if (_blocked is not { } blocked || _workspace is null || !CanShrinkBlocked)
            return;

        var (result, destination, file) = blocked;
        StatusMessage = _host.Text.Format("kibble.status.shrinking", file.FileName);

        var (shrunk, error) = await Task.Run(() => Intake.ShrinkInPlace(file.Path, destination.Group));
        if (shrunk is null)
        {
            BlockedReason = _host.Text.Format("kibble.error.shrink", error);
            return;
        }

        _host.Store.Record("shrunk", file.Path, _host.Text.Format("kibble.journal.shrunk", destination.Name),
            new Dictionary<string, string> { ["result"] = shrunk, ["group"] = destination.Name });

        var sent = Intake.Send(shrunk, _workspace, destination.Group, Stamp, Duplicates);
        if (!sent.Moved)
        {
            // Smaller, but still refused: the shrunk file stays in the folder and the reason says why.
            BlockedReason = sent.Detail;
            Restore([shrunk]);
            Take([file]);
            return;
        }

        _blocked = null;
        BlockedReason = null;
        Remember([sent], destination.Name);
        Journal(sent, destination.Name, Guid.NewGuid().ToString("N"));

        var next = NextAfter(file);
        Take([file]);
        Selected = next;
        destination.Refresh();

        StatusMessage = _host.Text.Format("kibble.status.shrunk", destination.Name, destination.RunwayText);
        _host.Log($"Shrunk {file.FileName} and queued it into {destination.Name} as {Path.GetFileName(shrunk)}");
        RaiseGridState();
    }

    /// <summary>Moves the refused file into the group's Held_Back folder. Undo brings it back.</summary>
    private void HoldBlocked()
    {
        if (_blocked is not { } blocked || _workspace is null || !CanHoldBlocked)
            return;

        var (_, destination, file) = blocked;
        var held = Intake.Hold(file.Path, _workspace, destination.Group);
        if (!held.Moved)
        {
            BlockedReason = held.Detail;
            return;
        }

        _blocked = null;
        BlockedReason = null;
        Remember([held], destination.Name);
        Journal(held, destination.Name, Guid.NewGuid().ToString("N"));

        var next = NextAfter(file);
        Take([file]);
        Selected = next;
        destination.Refresh();

        StatusMessage = _host.Text.Format("kibble.status.held", destination.Name);
        _host.Log($"Held back {file.FileName} for {destination.Name}: {Path.GetFileName(held.Destination!)}");
        RaiseGridState();
    }

    public RelayCommand OpenSourceCommand { get; }

    /// <summary>
    /// A group's Held_Back folder opened as the folder to sort, which closes the loop: what
    /// was held back yesterday comes round again, and a picture that has since been made
    /// smaller elsewhere, or a video re-encoded, goes into the queue like anything else.
    /// </summary>
    public RelayCommand OpenHeldCommand { get; }

    private void OpenHeld(DestinationViewModel? destination)
    {
        if (destination is null || !Directory.Exists(destination.HeldBackFolder))
            return;
        LoadFolder(destination.HeldBackFolder);
    }

    /// <summary>Whether the folder on screen is some group's Held_Back, in which case holding back again is going nowhere.</summary>
    private bool SourceIsHeldBack =>
        _workspace is not null && Destinations.Any(d => string.Equals(
            d.HeldBackFolder.TrimEnd(Path.DirectorySeparatorChar),
            SourceFolder.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<StampOption> StampOptions { get; } =
    [
        new(IntakeStamp.KeepSource, "kibble.stamp.keep"),
        new(IntakeStamp.QueuedNow, "kibble.stamp.queued"),
    ];

    public StampOption SelectedStamp
    {
        get => StampOptions.First(o => o.Value == _settings.Stamp);
        set
        {
            if (value is null || _settings.Stamp == value.Value)
                return;
            _settings.Stamp = value.Value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(StampHint));
        }
    }

    private IntakeStamp Stamp => _settings.Stamp;

    /// <summary>
    /// Spelled out because it decides posting order, and getting it wrong does not show up
    /// until the queue behaves oddly weeks later.
    /// </summary>
    public string StampHint =>
        _host.Text[Stamp == IntakeStamp.KeepSource ? "kibble.stamp.hint.keep" : "kibble.stamp.hint.queued"];

    public bool HasWorkspace => _workspace?.LooksValid == true;

    public string BotRootText => _workspace?.Root ?? _host.Text["kibble.nobotfolder"];

    public string SourceFolder
    {
        get => _sourceFolder;
        private set
        {
            if (!SetField(ref _sourceFolder, value))
                return;
            OnPropertyChanged(nameof(HasSource));
            RefreshCommand.RaiseCanExecuteChanged();
            OpenSourceCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasSource => SourceFolder.Length > 0;

    public string StatusMessage
    {
        get => _statusMessage ?? MeowsText.Current["kibble.status.start"];
        private set => SetField(ref _statusMessage, value);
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

    /// <summary>Why the selected file cannot go to the highlighted group, if it cannot.</summary>
    public string? BlockedReason
    {
        get => _blockedReason;
        private set
        {
            if (!SetField(ref _blockedReason, value))
                return;
            if (value is null)
                _blocked = null;
            OnPropertyChanged(nameof(IsBlocked));
            RaiseBlockedWays();
        }
    }

    public bool IsBlocked => !string.IsNullOrEmpty(BlockedReason);

    public IncomingFileViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!SetField(ref _selected, value))
                return;
            OnPropertyChanged(nameof(HasSelection));
            BlockedReason = null;
            SendToCommand.RaiseCanExecuteChanged();
            SkipCommand.RaiseCanExecuteChanged();
            _ = LoadPreviewAsync(value);
        }
    }

    public bool HasSelection => _selected is not null;

    /// <summary>
    /// Comes from the grid. Ctrl and shift ranges are the list control's job, and
    /// reimplementing them here would only get them subtly wrong.
    /// </summary>
    public void SetSelection(IEnumerable<IncomingFileViewModel> files)
    {
        // Keep the order things were picked in. Whatever the list control reports, anything
        // already picked holds its place and only genuinely new files go on the end, so the
        // page numbers do not shuffle when you add one more.
        var now = files.ToList();
        var live = now.ToHashSet();
        var ordered = _selection.Where(live.Contains).ToList();
        foreach (var file in now)
            if (!ordered.Contains(file))
                ordered.Add(file);

        _selection.Clear();
        _selection.AddRange(ordered);
        NumberThePicked();
        SuggestName();
        _wasBundle = IsBundle;
        BlockedReason = null;
        OnPropertyChanged(nameof(SelectionCount));
        OnPropertyChanged(nameof(IsBundle));
        OnPropertyChanged(nameof(BundleText));
        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(SendVerb));
    }

    public IReadOnlyList<SortOption> SortOptions { get; } =
    [
        new(GridSort.NameAscending, "kibble.sort.nameasc"),
        new(GridSort.NameDescending, "kibble.sort.namedesc"),
        new(GridSort.NewestFirst, "kibble.sort.newest"),
        new(GridSort.OldestFirst, "kibble.sort.oldest"),
    ];

    public SortOption SelectedSort
    {
        get => SortOptions.First(o => o.Value == _settings.Sort);
        set
        {
            if (value is null || _settings.Sort == value.Value)
                return;
            _settings.Sort = value.Value;
            SaveSettings();
            OnPropertyChanged();
            ApplySort();
        }
    }

    /// <summary>
    /// With this off the whole folder is built at once, which is what makes a folder of
    /// thousands crawl: every file gets a tile and a decoded thumbnail whether it is looked at
    /// or not.
    /// </summary>
    public bool LazyLoad
    {
        get => _settings.LazyLoad;
        set
        {
            if (_settings.LazyLoad == value)
                return;
            _settings.LazyLoad = value;
            SaveSettings();
            OnPropertyChanged();
            ReloadWindow();
        }
    }

    /// <summary>Whether a file the group already has is set aside instead of refused.</summary>
    public bool DuplicatesToFolder
    {
        get => _settings.DuplicatesToFolder;
        set
        {
            if (_settings.DuplicatesToFolder == value)
                return;
            _settings.DuplicatesToFolder = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    private DuplicateHandling Duplicates =>
        DuplicatesToFolder ? DuplicateHandling.MoveAside : DuplicateHandling.Refuse;

    public IReadOnlyList<int> PageSizes { get; } = [100, 200, 500, 1000];

    public int PageSize
    {
        get => _settings.PageSize;
        set
        {
            if (_settings.PageSize == value || value <= 0)
                return;
            _settings.PageSize = value;
            SaveSettings();
            OnPropertyChanged();
            if (LazyLoad)
                ReloadWindow();
        }
    }

    /// <summary>How many tiles a load builds at a time. Everything, when lazy load is off.</summary>
    private int Batch => LazyLoad ? Math.Max(1, _settings.PageSize) : int.MaxValue;

    /// <summary>
    /// How many tiles to show. With batching off that is all of them; keeping the rule here
    /// saves every caller remembering it.
    /// </summary>
    private int ClampTarget(long desired)
    {
        if (!LazyLoad)
            return _pending.Count;

        var floor = Math.Min(Batch, _pending.Count);
        return (int)Math.Clamp(desired, floor, _pending.Count);
    }

    public bool HasMore => Incoming.Count < _pending.Count;

    public string LoadMoreText
    {
        get
        {
            var rest = _pending.Count - Incoming.Count;
            return rest <= 0 ? "" : _host.Text.Format("kibble.loadmore", Math.Min(Batch, rest), rest);
        }
    }

    public IReadOnlyList<PageOrderOption> PageOrderOptions { get; } =
    [
        new(PageOrder.ByName, "kibble.pageorder.byname"),
        new(PageOrder.AsPicked, "kibble.pageorder.aspicked"),
    ];

    public PageOrderOption SelectedPageOrder
    {
        get => PageOrderOptions.First(o => o.Value == _settings.PageOrder);
        set
        {
            if (value is null || _settings.PageOrder == value.Value)
                return;
            _settings.PageOrder = value.Value;
            SaveSettings();
            OnPropertyChanged();
            NumberThePicked();
        }
    }

    /// <summary>
    /// Comic or separate files. Only applies with several picked, but it is remembered, so it
    /// can be set before picking starts.
    /// </summary>
    public BundleMode BundleMode
    {
        get => _settings.BundleMode;
        set
        {
            if (_settings.BundleMode == value)
                return;
            _settings.BundleMode = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsComicMode));
            OnPropertyChanged(nameof(IsFileMode));
            OnPropertyChanged(nameof(SendVerb));
            OnPropertyChanged(nameof(BundleText));
            BlockedReason = null;
            NumberThePicked();
        }
    }

    public bool IsComicMode => BundleMode == BundleMode.AsComic;

    public bool IsFileMode => BundleMode == BundleMode.AsFiles;

    public RelayCommand LoadMoreCommand { get; }

    public RelayCommand ChooseComicCommand { get; }

    public RelayCommand ChooseFilesCommand { get; }

    public int SelectionCount => _selection.Count;

    /// <summary>
    /// Numbers the picked tiles 1, 2, 3 in the order they will appear in the comic, so the page
    /// order is visible before it is committed.
    /// </summary>
    private void NumberThePicked()
    {
        foreach (var file in Incoming)
            file.PageNumber = 0;

        // Only a comic has pages. Sending files in as themselves has an order, but it is just
        // the order the grid is already showing, so a number on each tile would say nothing.
        if (_selection.Count < Intake.MinBundle || IsFileMode)
            return;

        var page = 1;
        foreach (var file in PagesInOrder())
            file.PageNumber = page++;
    }

    /// <summary>The pick in the order it would be written into the archive.</summary>
    private IEnumerable<IncomingFileViewModel> PagesInOrder() =>
        _settings.PageOrder == PageOrder.ByName
            ? _selection.OrderBy(f => f.FileName, Comparer<string>.Create(MediaRules.CompareNatural))
            : _selection;

    /// <summary>
    /// The pick in the order the grid is showing it, which the sort dropdown decides. Separate
    /// files are queued in this order, so what you see is what the bot gets.
    /// </summary>
    private IEnumerable<IncomingFileViewModel> GridOrder() =>
        Incoming.Where(_selection.Contains);

    /// <summary>Two or more picked means the next send makes a comic out of them.</summary>
    public bool IsBundle => _selection.Count >= Intake.MinBundle;

    public string SelectionText =>
        _selection.Count > 1 ? _host.Text.Format("kibble.selected", _selection.Count) : "";

    /// <summary>What the destination buttons are about to do, so the left column stays honest.</summary>
    public string SendVerb => IsBundle
        ? IsComicMode
            ? _host.Text["kibble.sendverb.comic"]
            : _host.Text.Format("kibble.sendverb.files", _selection.Count)
        : _host.Text["kibble.sendverb.to"];

    public string BundleText => IsBundle
        ? _host.Text.Format(IsComicMode ? "kibble.bundle.comic" : "kibble.bundle.separate", _selection.Count)
        : "";

    public IReadOnlyList<NamingOption> NamingOptions { get; } =
    [
        new(ComicNaming.Folder, "kibble.naming.folder"),
        new(ComicNaming.Weighted, "kibble.naming.weighted"),
        new(ComicNaming.RandomTag, "kibble.naming.randomtag"),
    ];

    public NamingOption SelectedNaming
    {
        get => NamingOptions.First(o => o.Value == _settings.Naming);
        set
        {
            if (value is null || _settings.Naming == value.Value)
                return;
            _settings.Naming = value.Value;
            SaveSettings();
            OnPropertyChanged();

            // Show what the rule gives straight away, rather than at the next click.
            _wasBundle = false;
            SuggestName();
        }
    }

    /// <summary>
    /// Fills the name box from whichever rule is chosen. Weighted follows the pick and is
    /// recomputed whenever it changes. A random tag deliberately does not: it is fixed when the
    /// pick first becomes a comic, because a name that reshuffles while you add files is
    /// useless.
    /// </summary>
    private void SuggestName()
    {
        if (_settings.Naming == ComicNaming.Folder)
        {
            if (!_wasBundle)
                ArchiveName = _folderName;
            return;
        }

        if (!IsBundle)
        {
            ArchiveName = _folderName;
            return;
        }

        if (_settings.Naming == ComicNaming.Weighted)
            ArchiveName = ComicName.Weighted(_selection.Select(f => f.FileName), _folderName);
        else if (!_wasBundle)
            ArchiveName = ComicName.WithRandomTag(_folderName);
    }

    /// <summary>Name for the archive. Defaults to the folder you opened, since that is usually the set.</summary>
    public string ArchiveName
    {
        get => _archiveName;
        set => SetField(ref _archiveName, value);
    }

    public Bitmap? PreviewImage
    {
        get => _previewImage;
        private set
        {
            var old = _previewImage;
            if (!SetField(ref _previewImage, value))
                return;
            OnPropertyChanged(nameof(HasPreviewImage));
            old?.Dispose();
        }
    }

    public bool HasPreviewImage => _previewImage is not null;

    public string RemainingText => _pending.Count switch
    {
        0 => _host.Text["kibble.remaining.none"],
        1 => _host.Text["kibble.remaining.one"],
        _ => _host.Text.Format("kibble.remaining.many", _pending.Count),
    };

    public bool IsEmpty => _pending.Count == 0;

    public string SummaryText
    {
        get
        {
            if (Destinations.Count == 0)
                return "";
            var dry = Destinations.Count(d => d.IsDry);
            var low = Destinations.Count(d => d.IsLow);
            if (dry == 0 && low == 0)
                return _host.Text.Format("kibble.summary.stocked", Destinations.Count);
            var parts = new List<string>();
            if (dry > 0) parts.Add(_host.Text.Format("kibble.summary.dry", dry));
            if (low > 0) parts.Add(_host.Text.Format("kibble.summary.low", low));
            return string.Join(", ", parts);
        }
    }

    public void SetBotRoot(string path)
    {
        _settings.BotRoot = path;
        BotLocation.Remember(path);
        SaveSettings();
        Reload();
    }

    // ---- Handed a folder by another plugin ------------------------------------------------------

    /// <summary>A folder to go through, from Chonk usually. Files are not taken: Kibble sorts a folder.</summary>
    public bool Accepts(Handoff handoff) =>
        (handoff.Verb == KibblePlugin.ShowVerb && handoff.Note is { Length: > 0 }) ||
        (handoff.Verb == HandoffVerbs.Folder && handoff.Paths.Count == 1 && Directory.Exists(handoff.Paths[0]));

    /// <summary>
    /// On the Home card: how the queues stand, red while one has run dry and the bot will post
    /// nothing for that group until something is sent.
    /// </summary>
    public Glance? Glance() =>
        Destinations.Count == 0 ? null : new Glance(SummaryText, Destinations.Any(d => d.IsDry));

    /// <summary>
    /// Ctrl+K reaching into the grid: everything waiting in the folder, not only the tiles built
    /// so far. Landing on a file builds the window down to it. The destinations are not offered,
    /// because the only thing to do with one is send, and a search must never send.
    /// </summary>
    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        var hits = new List<SearchHit>();

        foreach (var file in _pending)
        {
            if (hits.Count >= limit)
                break;
            if (!SearchWords.Match(words, file.Name))
                continue;

            var path = file.Path;
            hits.Add(new SearchHit(file.Name, _folderName, () => ShowFile(path)));
        }

        return hits;
    }

    /// <summary>Selects a waiting file, building tiles down to it first if it is past the window.</summary>
    private void ShowFile(string path)
    {
        var index = _pending.FindIndex(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return;

        if (index >= Incoming.Count)
        {
            _loadedTarget = ClampTarget(index + 1);
            Rebuild();
        }

        var tile = Incoming.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        if (tile is null)
            return;

        SetSelection([tile]);
        Selected = tile;
    }

    public void Receive(Handoff handoff)
    {
        if (!Accepts(handoff))
            return;

        // From Ctrl+K while Kibble was off: the file, in its folder if that is not the one open.
        if (handoff.Verb == KibblePlugin.ShowVerb)
        {
            var path = handoff.Note!;
            var folder = Path.GetDirectoryName(path);
            if (folder is not null && !string.Equals(folder, SourceFolder, StringComparison.OrdinalIgnoreCase))
                LoadFolder(folder);
            ShowFile(path);
            return;
        }

        LoadFolder(handoff.Paths[0]);
        handoff.Answer(_pending.Count == 1
            ? _host.Text["kibble.reply.one"]
            : _host.Text.Format("kibble.reply.many", _pending.Count));
    }

    public void LoadFolder(string folder) => LoadFolder(folder, remember: true);

    /// <param name="remember">
    /// Whether the folder being left goes on the back stack. False when stepping back, which
    /// would otherwise put the folder being left on the stack and make Back bounce between two.
    /// </param>
    public void LoadFolder(string folder, bool remember)
    {
        _folderLoads++;
        OpenFolder(folder, remember, listed: null);
    }

    /// <param name="listed">The folder's files when they were listed already, off the UI thread.</param>
    private void OpenFolder(string folder, bool remember, List<PendingFile>? listed)
    {
        ErrorMessage = null;
        CancelThumbnails();
        ClearIncoming();

        if (!Directory.Exists(folder))
        {
            ErrorMessage = _host.Text.Format("kibble.error.missing", folder);
            return;
        }

        // Remembered before it is replaced, and only when it is really somewhere else: Refresh
        // loads the same folder again and is not a place you can go back from.
        if (remember && _sourceFolder.Length > 0 &&
            !string.Equals(_sourceFolder.TrimEnd(Path.DirectorySeparatorChar), folder.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            _back.Add(_sourceFolder);
        }

        SourceFolder = folder;
        _settings.LastSourceFolder = folder;
        SaveSettings();
        _folderName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        _wasBundle = false;
        ArchiveName = _folderName;

        try
        {
            _pending.Clear();
            _pending.AddRange(listed ?? ListFolder(folder));
            SortPending();
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("kibble.error.read", folder, ex.Message);
            return;
        }

        _loadedTarget = ClampTarget(Batch);
        Rebuild();

        Selected = Incoming.FirstOrDefault();
        StatusMessage = Describe(folder);
        RaiseBack();
        OnPropertyChanged(nameof(IsInHeldBack));
        OnPropertyChanged(nameof(HeldBackText));
        RaiseGridState();
    }

    private string Describe(string folder)
    {
        var where = WhatItIs(folder);
        return HasMore
            ? _host.Text.Format("kibble.describe.showing", Incoming.Count, _pending.Count, where)
            : _host.Text.Format("kibble.describe.all", _pending.Count, where);
    }

    /// <summary>
    /// Builds tiles for the first <see cref="_loadedTarget"/> waiting files. Existing tiles are
    /// reused rather than rebuilt, so a thumbnail decoded once is not decoded again after a sort
    /// or another batch.
    /// </summary>
    private void Rebuild()
    {
        var want = _pending.Take(Math.Min(_loadedTarget, _pending.Count)).ToList();
        var existing = Incoming.ToDictionary(f => f.Path);

        Incoming.Clear();
        foreach (var file in want)
        {
            if (existing.Remove(file.Path, out var already))
                Incoming.Add(already);
            else
                Incoming.Add(new IncomingFileViewModel(file.Path, file.Size, file.Modified));
        }

        foreach (var dropped in existing.Values)
            dropped.Dispose();

        if (Selected is null || !Incoming.Contains(Selected))
            Selected = Incoming.FirstOrDefault();

        RaiseWindowState();
        _thumbnailPass = LoadThumbnailsAsync();
    }

    /// <summary>Tops the window back up after files leave it, without disturbing the rest.</summary>
    private void TopUp()
    {
        var target = Math.Min(_loadedTarget, _pending.Count);
        while (Incoming.Count < target)
        {
            var next = _pending[Incoming.Count];
            Incoming.Add(new IncomingFileViewModel(next.Path, next.Size, next.Modified));
        }

        RaiseWindowState();

        // Tiles that slide in to replace sent ones are brand new and have nothing decoded yet.
        // Both places that add tiles start the decode, so no caller can forget to.
        _thumbnailPass = LoadThumbnailsAsync();
    }

    private void LoadMore()
    {
        _loadedTarget = ClampTarget((long)_loadedTarget + Batch);
        TopUp();
    }

    /// <summary>Lazy load switched on or off, or the batch size changed.</summary>
    private void ReloadWindow()
    {
        _loadedTarget = ClampTarget(Batch);
        SetSelection([]);
        Rebuild();
    }

    private void SortPending()
    {
        var sorted = _settings.Sort switch
        {
            GridSort.NameDescending => _pending.OrderByDescending(f => f.Name, Comparer<string>.Create(MediaRules.CompareNatural)),
            GridSort.NewestFirst => _pending.OrderByDescending(f => f.Modified),
            GridSort.OldestFirst => _pending.OrderBy(f => f.Modified),
            _ => _pending.OrderBy(f => f.Name, Comparer<string>.Create(MediaRules.CompareNatural)),
        };

        var ordered = sorted.ToList();
        _pending.Clear();
        _pending.AddRange(ordered);
    }

    private void RaiseWindowState()
    {
        OnPropertyChanged(nameof(HasMore));
        OnPropertyChanged(nameof(LoadMoreText));
        LoadMoreCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Sorts everything waiting, not just what is on screen, then rebuilds the window. Tiles
    /// are reused where possible so decoded thumbnails survive. The pick is cleared: carrying a
    /// numbered multi-file pick across a reorder would leave the numbers pointing at nothing.
    /// </summary>
    private void ApplySort()
    {
        if (_pending.Count == 0)
            return;

        SortPending();
        SetSelection([]);
        Rebuild();
    }

    /// <summary>Sends the selection to a destination, by click or by number key.</summary>
    private void SendTo(object? parameter)
    {
        if (_workspace is null || Selected is null)
            return;

        var destination = parameter as DestinationViewModel
                          ?? (parameter is int i ? Destinations.ElementAtOrDefault(i - 1) : null);
        if (destination is null)
            return;

        if (IsBundle)
        {
            if (IsComicMode)
                SendBundle(destination);
            else
                SendSeparately(destination);
            return;
        }

        var file = Selected;
        var result = Intake.Send(file.Path, _workspace, destination.Group, Stamp, Duplicates);

        if (!result.Moved)
        {
            // Leave it in the grid. It is still yours to deal with, and for a refusal the bot
            // would fail on there are two ways to deal with it right here.
            _blocked = (result, destination, file);
            BlockedReason = result.Detail;
            RaiseBlockedWays();
            _host.Log(LogLevel.Warning, $"Not sent: {file.FileName} to {destination.Name}: {result.Detail}");
            return;
        }

        Remember([result], destination.Name);
        Journal(result, destination.Name, Guid.NewGuid().ToString("N"));

        var next = NextAfter(file);
        Take([file]);
        Selected = next;

        destination.Refresh();

        if (result.Outcome == IntakeOutcome.MovedToDuplicates)
        {
            // Not worded as a send. The queue count has not moved, and saying "sent" when it
            // has not is just confusing.
            StatusMessage = _host.Text.Format("kibble.status.duplicate", destination.Name);
            _host.Log($"Set aside {Path.GetFileName(result.Destination!)}: {result.Detail}");
        }
        else
        {
            StatusMessage = _host.Text.Format("kibble.status.sent", destination.Name, destination.RunwayText)
                            + (result.Detail is { } renamed ? " " + renamed : "");
            _host.Log($"Queued {Path.GetFileName(result.Destination!)} into {destination.Name}{(result.Detail is null ? "" : $" ({result.Detail})")}");
        }
        RaiseGridState();
    }

    /// <summary>
    /// Zips the picked files into one comic in the group's queue. The bot posts a .cbz as a
    /// single comic in batches of ten pages, so this makes a page set one post instead of
    /// several unrelated ones.
    /// </summary>
    private void SendBundle(DestinationViewModel destination)
    {
        var files = PagesInOrder().ToList();

        // Already in page order here, so the archive is written exactly as the numbered tiles
        // promised rather than being sorted a second time behind your back.
        var result = Intake.SendAsComic(
            files.Select(f => f.Path).ToList(), _workspace!, destination.Group, Stamp, ArchiveName,
            PageOrder.AsPicked);

        if (!result.Moved)
        {
            // Same as a refused single file. Everything stays picked and in the grid.
            BlockedReason = result.Detail;
            _host.Log(LogLevel.Warning, $"Not sent: comic to {destination.Name}: {result.Detail}");
            return;
        }

        Remember([result], destination.Name);
        Journal(result, destination.Name, Guid.NewGuid().ToString("N"));

        var next = NextAfterAll(files);
        Take(files);

        SetSelection([]);
        Selected = next;

        destination.Refresh();
        StatusMessage = _host.Text.Format("kibble.status.sentcomic",
            files.Count, Path.GetFileName(result.Destination!), destination.RunwayText)
            + (result.Detail is { } leftovers ? " " + leftovers : "");
        if (result.Detail is not null)
            _host.Log(LogLevel.Warning, $"Comic {Path.GetFileName(result.Destination!)}: {result.Detail}");
        _host.Log($"Queued comic {Path.GetFileName(result.Destination!)} ({files.Count} pages) into {destination.Name}");
        RaiseGridState();
    }

    /// <summary>
    /// Moves the pick into the queue as separate files, in the order the grid shows them. A
    /// refused file stays behind while the rest go, which is the right outcome: the others were
    /// fine and that one still needs a decision.
    /// </summary>
    private void SendSeparately(DestinationViewModel destination)
    {
        var files = GridOrder().ToList();
        var results = Intake.SendMany(
            files.Select(f => f.Path).ToList(), _workspace!, destination.Group, Stamp, Duplicates);

        var sent = new List<IncomingFileViewModel>();
        var refused = new List<string>();

        for (var i = 0; i < files.Count; i++)
        {
            if (results[i].Moved)
                sent.Add(files[i]);
            else
                refused.Add(_host.Text.Format("kibble.refused.line", files[i].FileName, results[i].Detail));
        }

        if (sent.Count == 0)
        {
            BlockedReason = string.Join("\n", refused);
            _host.Log(LogLevel.Warning, $"Nothing sent to {destination.Name}: {refused.Count} refused");
            return;
        }

        var batch = Guid.NewGuid().ToString("N");
        Remember(results.Where(r => r.Moved), destination.Name);
        foreach (var moved in results.Where(r => r.Moved))
            Journal(moved, destination.Name, batch);

        var next = NextAfterAll(sent);
        Take(sent);

        SetSelection([]);
        Selected = next;

        destination.Refresh();
        BlockedReason = refused.Count > 0 ? string.Join("\n", refused) : null;
        StatusMessage = refused.Count == 0
            ? _host.Text.Format("kibble.status.sentfiles", sent.Count, destination.Name, destination.RunwayText)
            : _host.Text.Format("kibble.status.sentsome", sent.Count, destination.Name, refused.Count);
        _host.Log($"Queued {sent.Count} file(s) into {destination.Name}" +
                  (refused.Count > 0 ? $", {refused.Count} refused" : ""));
        RaiseGridState();
    }

    /// <summary>
    /// Queues the whole folder into a group, newest or oldest first. Unlike <see cref="SendTo"/>
    /// this covers everything the scan found rather than just the selection, and it does not
    /// follow the grid sort: the direction is the point of the button.
    /// </summary>
    private void KeepAll(DestinationViewModel? destination, bool newestFirst)
    {
        if (_workspace is null || destination is null || _pending.Count == 0)
            return;

        var ordered = (newestFirst
                ? _pending.OrderByDescending(f => f.Modified)
                : _pending.OrderBy(f => f.Modified))
            .ToList();
        var results = Intake.SendMany(
            ordered.Select(f => f.Path).ToList(), _workspace, destination.Group, Stamp, Duplicates);

        var sentPaths = new List<string>();
        var refused = new List<string>();

        for (var i = 0; i < ordered.Count; i++)
        {
            if (results[i].Moved)
                sentPaths.Add(ordered[i].Path);
            else
                refused.Add(_host.Text.Format("kibble.refused.line", ordered[i].Name, results[i].Detail));
        }

        if (sentPaths.Count == 0)
        {
            BlockedReason = string.Join("\n", refused);
            _host.Log(LogLevel.Warning, $"Nothing kept for {destination.Name}: {refused.Count} refused");
            return;
        }

        var batch = Guid.NewGuid().ToString("N");
        Remember(results.Where(r => r.Moved), destination.Name);
        foreach (var moved in results.Where(r => r.Moved))
            Journal(moved, destination.Name, batch);

        TakePaths(sentPaths);

        SetSelection([]);
        Selected = Incoming.FirstOrDefault();

        destination.Refresh();
        BlockedReason = refused.Count > 0 ? string.Join("\n", refused) : null;
        StatusMessage = refused.Count == 0
            ? _host.Text.Format("kibble.status.sentfiles", sentPaths.Count, destination.Name, destination.RunwayText)
            : _host.Text.Format("kibble.status.sentsome", sentPaths.Count, destination.Name, refused.Count);
        _host.Log($"Queued {sentPaths.Count} file(s) into {destination.Name}" +
                  (refused.Count > 0 ? $", {refused.Count} refused" : ""));
        RaiseGridState();
    }

    private bool CanKeepAll(object? parameter) =>
        _workspace is not null && _pending.Count > 0 && parameter is DestinationViewModel;

    /// <summary>
    /// Removes sent paths wherever they are tracked. Take covers the tiles on screen, but a
    /// lazy window means most of a KeepAll batch never had a tile: those have to leave
    /// <see cref="_pending"/> directly or they would come back on the next scroll.
    /// </summary>
    private void TakePaths(IReadOnlyList<string> paths)
    {
        var gone = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pending.RemoveAll(f => gone.Contains(f.Path));

        var tiles = Incoming.Where(t => gone.Contains(t.Path)).ToList();
        foreach (var tile in tiles)
        {
            Incoming.Remove(tile);
            tile.Dispose();
        }

        _selection.RemoveAll(t => gone.Contains(t.Path));

        _loadedTarget = ClampTarget(Incoming.Count);
        TopUp();
    }

    /// <summary>
    /// What went where, written to the shared store. This is the record IDEAS.md said nothing
    /// kept: it outlives the undo list, the tab, and the window.
    /// </summary>
    private void Journal(IntakeResult result, string group, string batch)
    {
        var kind = result.Outcome switch
        {
            IntakeOutcome.MovedToDuplicates => "set-aside",
            IntakeOutcome.MovedToHeld => "held",
            _ => "sent",
        };
        var detail = result.Outcome switch
        {
            IntakeOutcome.MovedToDuplicates => _host.Text.Format("kibble.journal.duplicate", group),
            IntakeOutcome.MovedToHeld => _host.Text.Format("kibble.journal.held", group),
            _ => _host.Text.Format("kibble.journal.sent", group),
        };

        // Enough for the record to be turned back into a result after a restart: the batch it
        // went in, and for a comic the pages it was built from with the times they had.
        var data = new Dictionary<string, string>
        {
            ["group"] = group,
            ["destination"] = result.Destination ?? "",
            ["batch"] = batch,
        };
        if (result.Bundled is { Count: > 0 } pages)
            data["pages"] = Intake.PagesToJournal(pages);

        _host.Store.Record(kind, result.SourcePath, detail, data);
    }

    private bool CanSend(object? parameter) => _workspace is not null && Selected is not null;

    private void SkipSelected()
    {
        if (Selected is null)
            return;
        Selected = NextAfter(Selected);
    }

    /// <summary>Keeps you moving forwards through the grid rather than jumping to the top.</summary>
    private IncomingFileViewModel? NextAfter(IncomingFileViewModel current)
    {
        var index = Incoming.IndexOf(current);
        if (index < 0)
            return Incoming.FirstOrDefault();
        return Incoming.ElementAtOrDefault(index + 1) ?? Incoming.ElementAtOrDefault(index - 1);
    }

    /// <summary>Where to land after a bundle leaves, following the last page rather than the first.</summary>
    private IncomingFileViewModel? NextAfterAll(IReadOnlyList<IncomingFileViewModel> removed)
    {
        var taken = removed.ToHashSet();
        var last = removed.Select(f => Incoming.IndexOf(f)).Where(i => i >= 0).DefaultIfEmpty(-1).Max();

        for (var i = last + 1; i < Incoming.Count; i++)
            if (!taken.Contains(Incoming[i]))
                return Incoming[i];

        for (var i = Math.Min(last, Incoming.Count - 1); i >= 0; i--)
            if (!taken.Contains(Incoming[i]))
                return Incoming[i];

        return null;
    }

    /// <summary>
    /// Files that have gone for good. Removed from the waiting list as well as the grid, and
    /// the window is topped up from what is left, so a batch of a hundred stays a hundred while
    /// working through a folder of thousands.
    /// </summary>
    private void Take(IReadOnlyList<IncomingFileViewModel> files)
    {
        var gone = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pending.RemoveAll(f => gone.Contains(f.Path));

        foreach (var file in files)
        {
            Incoming.Remove(file);
            file.Dispose();
        }

        _loadedTarget = ClampTarget(_loadedTarget - files.Count);
        TopUp();
    }

    /// <summary>Puts undone files back among the waiting, in their sorted place.</summary>
    private void Restore(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            if (_pending.Any(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
                continue;

            try
            {
                var info = new FileInfo(path);
                _pending.Add(new PendingFile(info.FullName, info.Name, info.Length, info.LastWriteTime));
            }
            catch (Exception)
            {
                // Gone from under us. Nothing to put back.
            }
        }

        SortPending();

        // Make sure what came back is actually on screen. Undoing and seeing nothing return
        // would look exactly like the undo having failed.
        var deepest = paths
            .Select(path => _pending.FindIndex(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)))
            .DefaultIfEmpty(-1)
            .Max();

        _loadedTarget = ClampTarget(Math.Max(_loadedTarget, deepest + 1));
        Rebuild();
    }

    private void UndoLastBatch()
    {
        if (_undoable.Count == 0)
            return;

        var batch = _undoable[^1];
        _undoable.RemoveAt(_undoable.Count - 1);

        var restored = 0;
        var elsewhere = 0;
        foreach (var result in batch.Results)
        {
            if (!Intake.Undo(result))
                continue;

            // A bundle went in as many files and came back as many, so put all of them back
            // in the grid rather than just the one the result is named after.
            var paths = result.Bundled is { Count: > 0 } bundled
                ? bundled.Select(b => b.Path).ToList()
                : [result.SourcePath];

            _host.Store.Record("undone", result.SourcePath, _host.Text.Format("kibble.journal.undone", batch.Group),
                new Dictionary<string, string> { ["group"] = batch.Group, ["destination"] = result.Destination ?? "" });

            // Only what belongs to the folder on screen goes back into the grid. A send from
            // before the restart may have come from somewhere else entirely, and it is put back
            // there, not here.
            var here = paths.Where(IsInSourceFolder).ToList();
            if (here.Count > 0)
                Restore(here);
            restored += here.Count;
            elsewhere += paths.Count - here.Count;
        }

        RaiseUndoState();

        foreach (var destination in Destinations)
            destination.Refresh();

        StatusMessage = (restored, elsewhere) switch
        {
            (0, 0) => _host.Text["kibble.status.nothingtoundo"],
            (_, 0) => _host.Text.Format("kibble.status.undone", restored),
            (0, _) => _host.Text.Format("kibble.status.undone.elsewhere", elsewhere,
                Path.GetDirectoryName(batch.Results[0].SourcePath)),
            _ => _host.Text.Format("kibble.status.undone.mixed", restored, elsewhere),
        };
        RaiseGridState();
    }

    /// <summary>
    /// The History tab asking whether one of Kibble's lines can be reversed: a send, a set-aside
    /// or a hold whose file is still where Kibble put it.
    /// </summary>
    public bool CanUndo(StoredEvent stored) =>
        Intake.FromJournal(stored.Kind, stored.Subject, stored.Data) is { } result && Intake.CanUndo(result);

    /// <summary>The History tab reversing one line. The same put-back Undo does, for exactly that file.</summary>
    public string? Undo(StoredEvent stored)
    {
        if (Intake.FromJournal(stored.Kind, stored.Subject, stored.Data) is not { } result)
            return _host.Text["kibble.putback.notmine"];
        if (!Intake.CanUndo(result))
            return _host.Text["kibble.putback.gone"];
        if (!Intake.Undo(result))
            return _host.Text["kibble.putback.failed"];

        var group = stored.Data.GetValueOrDefault("group") ?? "";
        _host.Store.Record("undone", result.SourcePath, _host.Text.Format("kibble.journal.undone", group),
            new Dictionary<string, string> { ["group"] = group, ["destination"] = result.Destination ?? "" });

        // The same send may be sitting on Undo's own stack; it has nothing to reverse now.
        foreach (var batch in _undoable.ToList())
        {
            if (batch.Results.Any(r => string.Equals(r.Destination, result.Destination, StringComparison.OrdinalIgnoreCase)))
                _undoable.Remove(batch);
        }
        RaiseUndoState();

        var paths = result.Bundled is { Count: > 0 } bundled ? bundled.Select(b => b.Path).ToList() : [result.SourcePath];
        var here = paths.Where(IsInSourceFolder).ToList();
        if (here.Count > 0)
            Restore(here);
        foreach (var destination in Destinations)
            destination.Refresh();
        RaiseGridState();
        return null;
    }

    private bool IsInSourceFolder(string path) =>
        SourceFolder.Length > 0 &&
        string.Equals(
            Path.GetDirectoryName(path)?.TrimEnd(Path.DirectorySeparatorChar),
            SourceFolder.TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private void Reload()
    {
        ErrorMessage = null;
        foreach (var d in Destinations)
            d.Refresh();
        Destinations.Clear();

        var root = BotLocation.Resolve(_settings.BotRoot);
        if (root is null)
        {
            _workspace = null;
            ErrorMessage = _host.Text["kibble.error.nobot"];
            RaiseWorkspaceState();
            return;
        }

        _workspace = new BotWorkspace(root);
        if (!_workspace.LooksValid)
        {
            ErrorMessage = $"{root} has no bot.py / config.json.";
            RaiseWorkspaceState();
            return;
        }

        try
        {
            var config = _workspace.LoadConfig();
            var index = 1;
            var built = config.Groups.Select(group => new DestinationViewModel(group, _workspace, index++)).ToList();

            // Driest first, so the group that needs feeding is the one under your thumb. Each one
            // read its queue folder when it was made; renumbered rather than made again, which
            // read every queue a second time.
            var position = 1;
            foreach (var d in built.OrderBy(d => d.Days ?? double.MaxValue))
            {
                d.Renumber(position++);
                Destinations.Add(d);
            }

            _host.Log($"Loaded {Destinations.Count} destination(s) from {_workspace.ConfigPath}");
            NotifyIfStarving();
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("kibble.error.config", ex.Message);
        }

        RaiseWorkspaceState();
    }

    /// <summary>
    /// A dry group is invisible from outside, because the bot quietly starts re-posting the
    /// archive instead. Worth saying out loud.
    /// </summary>
    private void NotifyIfStarving()
    {
        var dry = Destinations.Where(d => d.IsDry).Select(d => d.Name).ToList();
        if (dry.Count == 0)
        {
            _host.Notifications.ClearCondition("dry-groups");
            return;
        }

        _host.Notifications.SetCondition(
            "dry-groups",
            NotificationSeverity.Warning,
            dry.Count == 1 ? _host.Text["kibble.dry.one"] : _host.Text.Format("kibble.dry.many", dry.Count),
            _host.Text.Format("kibble.dry.detail", string.Join(", ", dry)));
    }

    /// <summary>The decode pass currently running, so a test can wait for it instead of sleeping.</summary>
    public Task ThumbnailPass => _thumbnailPass;

    private async Task LoadThumbnailsAsync()
    {
        CancelThumbnails();
        _thumbnailCts = new CancellationTokenSource();
        var token = _thumbnailCts.Token;

        try
        {
            foreach (var file in Incoming.ToList())
            {
                if (token.IsCancellationRequested)
                    return;
                await file.LoadThumbnailAsync(ThumbnailWidth, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Opening another folder mid-load. Expected.
        }
    }

    private async Task LoadPreviewAsync(IncomingFileViewModel? file)
    {
        if (file is null)
        {
            PreviewImage = null;
            return;
        }

        var path = file.Path;
        var bitmap = await Task.Run(() => MediaRules.Thumbnail(path, PreviewWidth)).ConfigureAwait(true);

        if (Selected?.Path != path)
        {
            bitmap?.Dispose();
            return;
        }

        PreviewImage = bitmap;
    }

    private void OpenInExplorer(string path)
    {
        try
        {
            Explorer.Open(path);
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("kibble.error.open", path, ex.Message);
        }
    }

    // ---- Looking at a file properly -------------------------------------------------------

    /// <summary>
    /// The tile, or whatever is selected when the request came from a key rather than a
    /// click. A right click on a tile that is not selected is about that tile, not the one that
    /// happened to be selected before.
    /// </summary>
    private IncomingFileViewModel? FileFor(object? parameter) =>
        parameter as IncomingFileViewModel ?? Selected;

    /// <summary>Opens the file in whatever Windows opens it with: the photo app, a PDF reader, a player.</summary>
    public void Open(object? parameter)
    {
        if (FileFor(parameter) is not { } file)
            return;

        try
        {
            Explorer.Open(file.Path);
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("kibble.error.open", file.FileName, ex.Message);
        }
    }

    /// <summary>
    /// Windows' own "Open with" dialog for the file. The shell exposes it through rundll32,
    /// which is how Explorer's own menu entry reaches it too.
    /// </summary>
    public void OpenWith(object? parameter)
    {
        if (FileFor(parameter) is not { } file)
            return;

        try
        {
            Explorer.OpenWith(file.Path);
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("kibble.error.open", file.FileName, ex.Message);
        }
    }

    public bool CanReachScruff => _host.Handoff.CanReach(KnownPlugins.Scruff);

    /// <summary>
    /// The whole selection to Scruff, or the tile under the menu when it is not part of one. A
    /// phone photo with GPS in it should be cleaned before it is queued, and Scruff is the tool.
    /// </summary>
    public void CleanWithScruff(object? parameter)
    {
        var files = _selection.Count > 1 && parameter is IncomingFileViewModel clicked && _selection.Contains(clicked)
            ? _selection.Select(f => f.Path).ToList()
            : FileFor(parameter) is { } one ? [one.Path] : [];

        if (files.Count == 0)
            return;

        var handoff = Handoff.Files(files) with { Reply = outcome => StatusMessage = outcome };
        if (!_host.Handoff.Send(KnownPlugins.Scruff, handoff))
            ErrorMessage = _host.Text.Format("kibble.error.handoff", "Scruff");
    }

    /// <summary>Explorer, with the file selected rather than merely its folder open.</summary>
    public void Reveal(object? parameter)
    {
        if (FileFor(parameter) is not { } file)
            return;

        try
        {
            Explorer.Reveal(file.Path);
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("kibble.error.open", file.FileName, ex.Message);
        }
    }

    private void ClearIncoming()
    {
        foreach (var file in Incoming)
            file.Dispose();
        Incoming.Clear();
        _pending.Clear();
        _loadedTarget = 0;
        RaiseWindowState();
        SetSelection([]);
        Selected = null;
        PreviewImage = null;
        RaiseGridState();
    }

    private void CancelThumbnails()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;
    }

    private void RaiseGridState()
    {
        OnPropertyChanged(nameof(RemainingText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SummaryText));
        KeepNewestCommand.RaiseCanExecuteChanged();
        KeepOldestCommand.RaiseCanExecuteChanged();
        RaiseWindowState();
    }

    private void RaiseWorkspaceState()
    {
        OnPropertyChanged(nameof(HasWorkspace));
        OnPropertyChanged(nameof(BotRootText));
        OnPropertyChanged(nameof(SummaryText));
        KeepNewestCommand.RaiseCanExecuteChanged();
        KeepOldestCommand.RaiseCanExecuteChanged();
    }

    private void SaveSettings()
    {
        try
        {
            _host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Warning, $"Could not save Kibble settings: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _language.Dispose();
        CancelThumbnails();
        PreviewImage = null;
        foreach (var file in Incoming)
            file.Dispose();
    }

    // ---- picking, through the host's dialogs rather than a TopLevel of our own ----

    private RelayCommand? _pickFolderCommand;

    public RelayCommand PickFolderCommand => _pickFolderCommand ??= new RelayCommand(() => _ = PickFolderAsync());

    private async Task PickFolderAsync()
    {
        try
        {
            var picked = await _host.Pick.Folder(new PickOptions { Title = _host.Text["kibble.dialog.openfolder"] });
            if (string.IsNullOrWhiteSpace(picked))
                return;
            LoadFolder(picked);
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Warning, $"Could not pick: {ex.Message}");
        }
    }

    private RelayCommand? _chooseBotCommand;

    public RelayCommand ChooseBotCommand => _chooseBotCommand ??= new RelayCommand(() => _ = ChooseBotAsync());

    private async Task ChooseBotAsync()
    {
        try
        {
            var picked = await _host.Pick.Folder(new PickOptions { Title = _host.Text["kibble.dialog.botfolder"] });
            if (string.IsNullOrWhiteSpace(picked))
                return;
            SetBotRoot(picked);
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Warning, $"Could not pick: {ex.Message}");
        }
    }
}
