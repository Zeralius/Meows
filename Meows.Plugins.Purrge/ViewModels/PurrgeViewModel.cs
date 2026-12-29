using Meows.Disk;
using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Purrge.Services;

namespace Meows.Plugins.Purrge.ViewModels;

public sealed class PurrgeSettings
{
    public string? LastRoot { get; set; }

    public long MinimumBytes { get; set; } = 4096;

    public bool SkipSystemFolders { get; set; } = true;

    public AgeBasis AgeBasis { get; set; } = AgeBasis.Modified;

    /// <summary>Which of the two jobs the tab was last doing.</summary>
    public bool CompareMode { get; set; }

    public string? CompareSource { get; set; }

    public string? CompareCopy { get; set; }

    /// <summary>Whether a copy with the same size and date is taken as identical without being read.</summary>
    public bool TrustTimestamps { get; set; }

    /// <summary>The third job: pictures that look alike. Only one of this and <see cref="CompareMode"/> is ever on.</summary>
    public bool LookalikeMode { get; set; }

    /// <summary>How many of 64 bits two pictures may differ in and still count as looking alike.</summary>
    public int LookalikeThreshold { get; set; } = Services.LookalikeScanner.DefaultThreshold;

    /// <summary>Whether look-alikes also looks at videos, which needs ffmpeg and takes far longer.</summary>
    public bool LookalikeVideos { get; set; }

    /// <summary>The fourth job: renaming. Only one of the modes is ever on.</summary>
    public bool GroomMode { get; set; }

    /// <summary>The rename last set up, kept so the tab opens on it.</summary>
    public Services.GroomRule GroomRule { get; set; } = new();

    /// <summary>The last rename carried out, kept until it is undone or replaced.</summary>
    public Services.GroomRun? LastGroomRun { get; set; }
}

public sealed class PurrgeViewModel : ObservableObject, IDisposable, IHandoffTarget, ISearchable, IActionTarget, IGlanceable
{
    private const int ThumbnailWidth = 96;
    private const int PreviewWidth = 720;

    private readonly IMeowsHost _host;
    private readonly DuplicateScanner _scanner = new();
    private PurrgeSettings _settings;

    private IBackgroundTask? _scanTask;
    private CancellationTokenSource? _thumbnailCts;
    private FolderNodeViewModel? _selectedFolder;
    private DuplicateSetViewModel? _selectedSet;
    private DuplicateFileViewModel? _selectedFile;
    private Bitmap? _previewImage;
    private bool _isScanning;
    private string? _statusMessage;
    private string? _errorMessage;
    private string _scanRoot = "";

    /// <summary>
    /// Text worked out in code rather than bound with {m:Tr} has to be read again when the
    /// language changes. Nothing moves, but everything reads differently.
    /// </summary>
    private readonly LanguageWatch _language;

    public PurrgeViewModel(IMeowsHost host)
    {
        _host = host;
        _settings = host.LoadSettings<PurrgeSettings>() ?? new PurrgeSettings();
        _scanRoot = _settings.LastRoot ?? "";

        Roots = FolderNodeViewModel.CreateRoots();

        ScanCommand = new RelayCommand(StartScan, () => !IsScanning && ScanRoot.Length > 0);
        CancelScanCommand = new RelayCommand(() => _scanTask?.Cancel(), () => IsScanning);
        KeepOldestCommand = new RelayCommand(() => _ = KeepAsync(keepOldest: true), CanAct);
        KeepNewestCommand = new RelayCommand(() => _ = KeepAsync(keepOldest: false), CanAct);
        KeepAllOldestCommand = new RelayCommand(() => AskKeepAll(keepOldest: true), CanActOnAll);
        KeepAllNewestCommand = new RelayCommand(() => AskKeepAll(keepOldest: false), CanActOnAll);
        ConfirmKeepAllCommand = new RelayCommand(() => _ = KeepAllAsync(), () => _pendingKeepAll is not null);
        CancelKeepAllCommand = new RelayCommand(() => PendingKeepAll = null);
        DeleteSelectedCommand = new RelayCommand(() => _ = DeleteSelectedAsync(), CanDeleteSelected);
        RevealCommand = new RelayCommand(RevealSelected, () => SelectedFile is not null);
        SelectFileCommand = new RelayCommand(SelectFile);
        Compare = new CompareViewModel(host, () => _settings, SaveSettings);
        Lookalikes = new LookalikeViewModel(host, () => _settings, SaveSettings);
        Groom = new GroomViewModel(host, () => _settings, SaveSettings);
        if (_settings.GroomMode)
            Groom.Folder = _scanRoot;
        FindLookalikesCommand = new RelayCommand(() => Lookalikes.Start(ScanRoot), () => ScanRoot.Length > 0 && !Lookalikes.IsRunning);
        Lookalikes.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LookalikeViewModel.IsRunning))
                FindLookalikesCommand.RaiseCanExecuteChanged();
        };
        UseAsSourceCommand = new RelayCommand(() => Compare.Source = ScanRoot, () => ScanRoot.Length > 0);
        UseAsCopyCommand = new RelayCommand(() => Compare.Copy = ScanRoot, () => ScanRoot.Length > 0);

        _language = new LanguageWatch(() =>
        {
            OnEverythingChanged();
            Compare.Reread();
            Lookalikes.Reread();
            foreach (var set in Sets)
                set.Reread();
            Groom.Reread();
        });
    }

    /// <summary>The other thing this tab does: check that a copy is really a copy.</summary>
    public CompareViewModel Compare { get; }

    /// <summary>And the third: pictures that look alike without being the same bytes.</summary>
    public LookalikeViewModel Lookalikes { get; }

    /// <summary>And the fourth: tidying the names in the folder picked in the tree.</summary>
    public GroomViewModel Groom { get; }

    /// <summary>Looks for look-alikes under the folder picked in the tree.</summary>
    public RelayCommand FindLookalikesCommand { get; }

    public RelayCommand UseAsSourceCommand { get; }

    public RelayCommand UseAsCopyCommand { get; }

    /// <summary>
    /// Duplicates or Compare. One tab, two questions about the same kind of tree, and the mode
    /// is remembered so the tab opens on whichever was in use.
    /// </summary>
    public bool IsCompareMode
    {
        get => _settings.CompareMode;
        set { if (value) SetMode(compare: true, lookalike: false, groom: false); }
    }

    public bool IsLookalikeMode
    {
        get => _settings.LookalikeMode;
        set { if (value) SetMode(compare: false, lookalike: true, groom: false); }
    }

    public bool IsGroomMode
    {
        get => _settings.GroomMode;
        set { if (value) SetMode(compare: false, lookalike: false, groom: true); }
    }

    public bool IsDuplicatesMode
    {
        get => !_settings.CompareMode && !_settings.LookalikeMode && !_settings.GroomMode;
        set
        {
            if (value)
                SetMode(compare: false, lookalike: false, groom: false);
        }
    }

    /// <summary>
    /// A radio button going off is only ever the other half of one going on, so a mode is only
    /// ever switched on here, never off; turning Compare off from code means turning another on.
    /// </summary>
    private void SetMode(bool compare, bool lookalike, bool groom)
    {
        if (_settings.CompareMode == compare && _settings.LookalikeMode == lookalike && _settings.GroomMode == groom)
            return;
        _settings.CompareMode = compare;
        _settings.LookalikeMode = lookalike;
        _settings.GroomMode = groom;
        SaveSettings();
        if (groom)
            Groom.Folder = ScanRoot;
        OnPropertyChanged(nameof(IsCompareMode));
        OnPropertyChanged(nameof(IsLookalikeMode));
        OnPropertyChanged(nameof(IsGroomMode));
        OnPropertyChanged(nameof(IsDuplicatesMode));
    }

    public ObservableCollection<FolderNodeViewModel> Roots { get; }

    public ObservableCollection<DuplicateSetViewModel> Sets { get; } = new();

    public RelayCommand ScanCommand { get; }

    public RelayCommand CancelScanCommand { get; }

    public RelayCommand KeepOldestCommand { get; }

    public RelayCommand KeepNewestCommand { get; }

    /// <summary>Keep oldest, in every set the scan found, after asking.</summary>
    public RelayCommand KeepAllOldestCommand { get; }

    public RelayCommand KeepAllNewestCommand { get; }

    public RelayCommand ConfirmKeepAllCommand { get; }

    public RelayCommand CancelKeepAllCommand { get; }

    public RelayCommand DeleteSelectedCommand { get; }

    public RelayCommand RevealCommand { get; }

    public RelayCommand SelectFileCommand { get; }

    /// <summary>
    /// The dropdown holds these rather than the bare enum, because the enum's names are what
    /// the combo would otherwise show and they are English. Each carries a bindable label that
    /// changes with the language, so an open window follows a language switch.
    /// </summary>
    public IReadOnlyList<AgeBasisOption> AgeBasisOptions { get; } =
    [
        new(AgeBasis.Modified, "purrge.basis.modified"),
        new(AgeBasis.Created, "purrge.basis.created"),
    ];

    public AgeBasisOption? SelectedAgeBasis
    {
        get => AgeBasisOptions.FirstOrDefault(o => o.Value == AgeBasis);
        set
        {
            if (value is not null)
                AgeBasis = value.Value;
        }
    }

    public AgeBasis AgeBasis
    {
        get => _settings.AgeBasis;
        set
        {
            if (_settings.AgeBasis == value)
                return;
            _settings.AgeBasis = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(KeepOldestLabel));
            OnPropertyChanged(nameof(KeepNewestLabel));
            OnPropertyChanged(nameof(KeepAllOldestLabel));
            OnPropertyChanged(nameof(KeepAllNewestLabel));
            OnPropertyChanged(nameof(AgeBasisHint));
            OnPropertyChanged(nameof(SelectedAgeBasis));
        }
    }

    /// <summary>On the button itself, since the two timestamps disagree after a copy.</summary>
    public string KeepOldestLabel => _host.Text.Format("purrge.keepoldest", BasisWord);

    public string KeepNewestLabel => _host.Text.Format("purrge.keepnewest", BasisWord);

    public string KeepAllOldestLabel => _host.Text.Format("purrge.keepall.oldest", BasisWord);

    public string KeepAllNewestLabel => _host.Text.Format("purrge.keepall.newest", BasisWord);

    public string AgeBasisHint =>
        _host.Text[AgeBasis == AgeBasis.Modified ? "purrge.hint.modified" : "purrge.hint.created"];

    private string BasisWord => _host.Text[AgeBasis == AgeBasis.Created ? "purrge.created" : "purrge.modified"];

    public string ScanRoot
    {
        get => _scanRoot;
        private set
        {
            if (!SetField(ref _scanRoot, value))
                return;
            ScanCommand.RaiseCanExecuteChanged();
            UseAsSourceCommand.RaiseCanExecuteChanged();
            FindLookalikesCommand.RaiseCanExecuteChanged();
            UseAsCopyCommand.RaiseCanExecuteChanged();
            if (IsGroomMode)
                Groom.Folder = value;
        }
    }

    public FolderNodeViewModel? SelectedFolder
    {
        get => _selectedFolder;
        set
        {
            if (!SetField(ref _selectedFolder, value) || value is null || value.Path.Length == 0)
                return;
            ScanRoot = value.Path;
        }
    }

    public DuplicateSetViewModel? SelectedSet
    {
        get => _selectedSet;
        set
        {
            if (!SetField(ref _selectedSet, value))
                return;
            SelectedFile = value?.Files.FirstOrDefault();
            RaiseActionState();
        }
    }

    public DuplicateFileViewModel? SelectedFile
    {
        get => _selectedFile;
        set
        {
            var previous = _selectedFile;
            if (!SetField(ref _selectedFile, value))
                return;
            if (previous is not null)
                previous.IsSelected = false;
            if (value is not null)
                value.IsSelected = true;
            OnPropertyChanged(nameof(HasSelectedFile));
            RaiseActionState();
            _ = LoadPreviewAsync(value);
        }
    }

    public bool HasSelectedFile => _selectedFile is not null;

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

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!SetField(ref _isScanning, value))
                return;
            ScanCommand.RaiseCanExecuteChanged();
            CancelScanCommand.RaiseCanExecuteChanged();
            RaiseActionState();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage ?? MeowsText.Current["purrge.status.start"];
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

    public bool HasResults => Sets.Count > 0;

    public string ResultSummary
    {
        get
        {
            if (Sets.Count == 0)
                return "";
            var recoverable = Sets.Sum(s => s.RedundantBytes);
            var copies = Sets.Sum(s => s.Count - 1);
            return _host.Text.Format("purrge.summary", Sets.Count, copies, DuplicateSetViewModel.Format(recoverable));
        }
    }

    /// <summary>How many files the whole-scan buttons are about to take, across every set.</summary>
    public string PendingAllText
    {
        get
        {
            var sets = Sets.Count(s => s.Count > 1);
            if (sets == 0)
                return "";
            return _host.Text.Format("purrge.keepall.pending", Sets.Sum(s => Math.Max(0, s.Count - 1)), sets);
        }
    }

    /// <summary>How many files the button is about to take. No surprises.</summary>
    public string PendingActionText
    {
        get
        {
            if (SelectedSet is null || SelectedSet.Count < 2)
                return "";
            return _host.Text.Format("purrge.pending", SelectedSet.Count - 1);
        }
    }

    private void SelectFile(object? parameter)
    {
        if (parameter is not DuplicateFileViewModel file)
            return;

        var owner = Sets.FirstOrDefault(s => s.Files.Contains(file));
        if (owner is not null && !ReferenceEquals(owner, _selectedSet))
        {
            _selectedSet = owner;
            OnPropertyChanged(nameof(SelectedSet));
        }

        SelectedFile = file;
        RaiseActionState();
    }

    private bool CanAct() => !IsScanning && !_isRemoving && SelectedSet is { Count: > 1 };

    private bool CanActOnAll() => !IsScanning && !_isRemoving && Sets.Any(s => s.Count > 1);

    /// <summary>Never let the last copy go. A set always keeps one.</summary>
    private bool CanDeleteSelected() => !IsScanning && !_isRemoving && SelectedFile is not null && SelectedSet is { Count: > 1 };

    /// <summary>
    /// Runs through the shell, so it survives a tab switch, shows up in the task panel, and
    /// gets cancelled for us if the plugin is switched off halfway through.
    /// </summary>
    private void StartScan()
    {
        ErrorMessage = null;
        PendingKeepAll = null;
        CancelThumbnails();
        ClearSets();

        var root = ScanRoot;
        var copiesOf = _copiesOf;
        _copiesOf = null;
        if (copiesOf is null)
        {
            _settings.LastRoot = root;
            SaveSettings();
        }
        IsScanning = true;

        var options = new Services.ScanOptions(_settings.MinimumBytes, _settings.SkipSystemFolders, copiesOf);
        var roots = copiesOf is null
            ? [root]
            : copiesOf.Select(Path.GetPathRoot).Where(r => r is not null).Select(r => r!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        _scanTask = _host.Background.Run(
            copiesOf is null
                ? _host.Text.Format("purrge.task.scan", Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar)))
                : _host.Text.Format("purrge.task.copies", copiesOf.Count),
            async context =>
            {
                var total = 0;
                var progress = new Progress<Services.ScanProgress>(p =>
                {
                    switch (p.Phase)
                    {
                        case ScanPhase.Enumerating:
                            context.Report(_host.Text.Format("purrge.progress.listing", p.FilesSeen.ToString("N0")));
                            context.ReportProgress(null);
                            break;
                        case ScanPhase.Hashing:
                            if (total == 0)
                                total = p.Candidates;
                            context.Report(_host.Text.Format("purrge.progress.comparing", p.Detail));
                            context.ReportProgress(total == 0 ? null : (double)(total - p.Candidates) / total);
                            break;
                        default:
                            context.Report(p.Detail);
                            break;
                    }
                });

                try
                {
                    var found = await _scanner.ScanAsync(roots, options, progress, context.Token);
                    await Dispatcher.UIThread.InvokeAsync(() => ApplyResults(found, copiesOf));
                }
                catch (OperationCanceledException)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => StatusMessage = _host.Text["purrge.status.cancelled"]);
                    throw;
                }
                catch (Exception ex)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => ErrorMessage = ex.Message);
                    throw;
                }
                finally
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        IsScanning = false;
                        // A rule waiting on a walk that ended without results hears why.
                        _ruleWaiting?.TrySetResult(ErrorMessage ?? StatusMessage ?? "");
                        _ruleWaiting = null;
                    });
                }
            });

        _host.Log($"Scanning {root} for duplicates");
    }

    private void ApplyResults(IReadOnlyList<DuplicateSet> found, IReadOnlyList<string>? copiesOf = null)
    {
        foreach (var set in found)
            Sets.Add(new DuplicateSetViewModel(set));

        if (copiesOf is not null)
        {
            // The answer to "is there another copy": how many of the asked files have one.
            var withCopies = copiesOf.Count(p => found.Any(s => s.Files.Any(f => string.Equals(f.Path, Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase))));
            var answer = withCopies == 0
                ? _host.Text.Format("purrge.copies.none", copiesOf.Count)
                : _host.Text.Format("purrge.copies.some", withCopies, copiesOf.Count);
            StatusMessage = answer;
            _host.Log($"Copies asked for {copiesOf.Count} file(s): {answer}");
            _askedBy?.Answer(answer);
            _askedBy = null;
            RaiseResultState();
            _ = LoadThumbnailsAsync();
            return;
        }

        StatusMessage = Sets.Count == 0
            ? _host.Text["purrge.status.none"]
            : _host.Text.Format("purrge.status.done", ResultSummary);
        if (_scanner.CloudOnly > 0)
            StatusMessage += " " + _host.Text.Format("purrge.status.cloud", _scanner.CloudOnly.ToString("N0"));
        _host.Log($"Scan finished: {(Sets.Count == 0 ? "no duplicates" : ResultSummary)}");

        if (Sets.Count > 0)
            _host.Notifications.Post(NotificationSeverity.Info, _host.Text["purrge.notify.finished"], ResultSummary);

        // The tab that sent the folder gets one sentence back, and its status line says it.
        _askedBy?.Answer(Sets.Count == 0 ? _host.Text["purrge.status.none"] : ResultSummary);
        _askedBy = null;

        RaiseResultState();
        _ = LoadThumbnailsAsync();
    }

    private async Task KeepAsync(bool keepOldest)
    {
        if (SelectedSet is not { Count: > 1 } set)
            return;

        var survivor = keepOldest ? set.Oldest(AgeBasis) : set.Newest(AgeBasis);
        if (survivor is null)
            return;

        var doomed = set.Files.Where(f => !ReferenceEquals(f, survivor)).ToList();
        await RemoveAsync(set, doomed,
            _host.Text.Format(keepOldest ? "purrge.what.keptoldest" : "purrge.what.keptnewest", set.Count));
    }

    private async Task DeleteSelectedAsync()
    {
        if (SelectedSet is not { Count: > 1 } set || SelectedFile is null)
            return;

        await RemoveAsync(set, [SelectedFile], _host.Text["purrge.what.deletedone"]);
    }

    // ---- Every set at once ---------------------------------------------------------------------

    /// <summary>Which of the two whole-scan buttons is waiting on its question; null when none is.</summary>
    private bool? _pendingKeepAll;

    /// <summary>Set while a removal is under way, so nothing else is removed on top of it.</summary>
    private bool _isRemoving;

    public bool? PendingKeepAll
    {
        get => _pendingKeepAll;
        private set
        {
            if (!SetField(ref _pendingKeepAll, value))
                return;
            OnPropertyChanged(nameof(IsAskingKeepAll));
            OnPropertyChanged(nameof(KeepAllPrompt));
            OnPropertyChanged(nameof(KeepAllDetail));
            ConfirmKeepAllCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsAskingKeepAll => _pendingKeepAll is not null;

    public string KeepAllPrompt => _pendingKeepAll is not { } oldest
        ? ""
        : _host.Text.Format(oldest ? "purrge.keepall.ask.oldest" : "purrge.keepall.ask.newest", Sets.Count(s => s.Count > 1));

    public string KeepAllDetail
    {
        get
        {
            if (_pendingKeepAll is null)
                return "";
            var files = Sets.Sum(s => Math.Max(0, s.Count - 1));
            var bytes = Sets.Sum(s => s.RedundantBytes);
            return _host.Text.Format("purrge.keepall.detail", files, DuplicateSetViewModel.Format(bytes), BasisWord);
        }
    }

    /// <summary>Hundreds of files on one click is worth one question first.</summary>
    private void AskKeepAll(bool keepOldest)
    {
        if (CanActOnAll())
            PendingKeepAll = keepOldest;
    }

    /// <summary>
    /// The per-set keep, over every set. Each set is checked on its own the way the single keep
    /// checks it: a set that changed since the scan is left whole and counted, and the rest go to
    /// the bin in one shell operation.
    /// </summary>
    private async Task KeepAllAsync()
    {
        if (_pendingKeepAll is not { } keepOldest)
            return;
        PendingKeepAll = null;
        ErrorMessage = null;

        var basis = AgeBasis;
        var plan = new List<(DuplicateSetViewModel Set, List<DuplicateFileViewModel> Doomed, DuplicateFileViewModel Survivor)>();
        foreach (var set in Sets.Where(s => s.Count > 1))
        {
            var survivor = keepOldest ? set.Oldest(basis) : set.Newest(basis);
            if (survivor is not null)
                plan.Add((set, set.Files.Where(f => !ReferenceEquals(f, survivor)).ToList(), survivor));
        }
        if (plan.Count == 0)
            return;

        _isRemoving = true;
        RaiseActionState();
        try
        {
            var safe = await Task.Run(() => plan
                .Where(p => StillAsScanned(p.Survivor.File) && p.Doomed.All(d => StillAsScanned(d.File)))
                .ToList());
            var skipped = plan.Count - safe.Count;

            var paths = safe.SelectMany(p => p.Doomed).Select(d => d.FullPath).ToList();
            var outcome = paths.Count == 0 ? null : await Task.Run(() => RecycleBin.Send(paths));

            // Only rows for files that actually went, as with a single set.
            var gone = await Task.Run(() => safe
                .Select(p => (p.Set, Gone: p.Doomed.Where(d => !File.Exists(d.FullPath)).ToList()))
                .ToList());

            var what = _host.Text.Format(keepOldest ? "purrge.what.keptalloldest" : "purrge.what.keptallnewest", safe.Count);
            SelectedFile = null;
            foreach (var (set, removed) in gone)
            {
                foreach (var file in removed)
                    _host.Store.Record("recycled", file.FullPath, what, new Dictionary<string, string> { ["size"] = file.File.Size.ToString() });
                set.Remove(removed);
                if (set.Count < 2)
                {
                    Sets.Remove(set);
                    set.Dispose();
                }
            }
            _selectedSet = null;
            SelectedSet = Sets.FirstOrDefault();
            RaiseResultState();

            var problems = new List<string>();
            if (skipped > 0)
                problems.Add(_host.Text.Format("purrge.keepall.skipped", skipped));
            if (outcome?.FailureReason is not null)
                problems.Add(outcome.FailureReason);
            if (problems.Count > 0)
                ErrorMessage = string.Join(" ", problems);

            // What is gone, not what Windows reported: it calls a run it broke off halfway zero.
            var deleted = gone.Sum(g => g.Gone.Count);
            StatusMessage = _host.Text.Format("purrge.status.removed", what, deleted);
            _host.Log(LogLevel.Warning, $"Purrge {what}: {deleted} deleted, {outcome?.Failed ?? 0} failed, {skipped} set(s) left alone as changed since the scan");
        }
        finally
        {
            _isRemoving = false;
            RaiseActionState();
        }
    }

    /// <summary>
    /// One removal at a time. A second one started while the first copy is still on its way to the
    /// bin would count that copy as the one that stays, and take the last.
    /// </summary>
    private async Task RemoveAsync(DuplicateSetViewModel set, IReadOnlyList<DuplicateFileViewModel> doomed, string what)
    {
        if (_isRemoving)
            return;
        _isRemoving = true;
        RaiseActionState();
        try
        {
            await RemoveNowAsync(set, doomed, what);
        }
        finally
        {
            _isRemoving = false;
            RaiseActionState();
        }
    }

    private async Task RemoveNowAsync(DuplicateSetViewModel set, IReadOnlyList<DuplicateFileViewModel> doomed, string what)
    {
        ErrorMessage = null;
        var paths = doomed.Select(d => d.FullPath).ToList();

        // The scan may be hours old. The copies only go if every one of them is still what was
        // hashed, and at least one copy that stays still is too; otherwise the last copy of
        // something could go to the bin on the strength of a match that no longer holds.
        var keeping = set.Files.Where(f => !doomed.Contains(f)).ToList();
        var (stale, kept) = await Task.Run(() =>
            (doomed.Where(d => !StillAsScanned(d.File)).ToList(), keeping.Any(k => StillAsScanned(k.File))));
        if (stale.Count > 0 || !kept)
        {
            ErrorMessage = _host.Text["purrge.changed"];
            _host.Log(LogLevel.Warning, $"Purrge {what}: refused, the set changed since the scan");
            return;
        }

        var outcome = await Task.Run(() => RecycleBin.Send(paths));

        // Only remove rows for files that actually went. A partial failure should show.
        var gone = doomed.Where(d => !File.Exists(d.FullPath)).ToList();
        if (ReferenceEquals(SelectedFile, null) || gone.Contains(SelectedFile))
            SelectedFile = null;

        set.Remove(gone);
        if (set.Count < 2)
        {
            Sets.Remove(set);
            set.Dispose();
            SelectedSet = Sets.FirstOrDefault();
        }
        else
        {
            SelectedFile = set.Files.FirstOrDefault();
        }

        RaiseResultState();

        if (outcome.FailureReason is not null)
            ErrorMessage = outcome.FailureReason;

        StatusMessage = _host.Text.Format("purrge.status.removed", what, outcome.Deleted);
        _host.Log(LogLevel.Warning, $"Purrge {what}: {outcome.Deleted} deleted, {outcome.Failed} failed");

        foreach (var file in gone)
            _host.Store.Record("recycled", file.FullPath, what, new Dictionary<string, string> { ["size"] = file.File.Size.ToString() });
    }

    private static bool StillAsScanned(DuplicateFile file) => DuplicateFile.StillThere(file.Path, file.Size, file.ModifiedUtc);

    private async Task LoadThumbnailsAsync()
    {
        CancelThumbnails();
        _thumbnailCts = new CancellationTokenSource();
        var token = _thumbnailCts.Token;

        try
        {
            foreach (var file in Sets.SelectMany(s => s.Files).Take(600))
            {
                if (token.IsCancellationRequested)
                    return;
                await file.LoadThumbnailAsync(ThumbnailWidth, token);
            }
        }
        catch (OperationCanceledException)
        {
            // Another scan started. Expected.
        }
    }

    private async Task LoadPreviewAsync(DuplicateFileViewModel? file)
    {
        if (file is null)
        {
            PreviewImage = null;
            return;
        }

        var path = file.FullPath;
        var bitmap = await Task.Run(() => PreviewSupport.Decode(path, PreviewWidth));

        if (SelectedFile?.FullPath != path)
        {
            bitmap?.Dispose();
            return;
        }

        PreviewImage = bitmap;
    }

    private void RevealSelected()
    {
        if (SelectedFile is null)
            return;

        try
        {
            Explorer.Reveal(SelectedFile.FullPath);
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("purrge.error.explorer", ex.Message);
        }
    }

    private void ClearSets()
    {
        foreach (var set in Sets)
            set.Dispose();
        Sets.Clear();
        SelectedSet = null;
        SelectedFile = null;
        PreviewImage = null;
        RaiseResultState();
    }

    private void CancelThumbnails()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = null;
    }

    private void RaiseResultState()
    {
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultSummary));
        RaiseActionState();
    }

    private void RaiseActionState()
    {
        OnPropertyChanged(nameof(PendingActionText));
        OnPropertyChanged(nameof(PendingAllText));
        KeepOldestCommand.RaiseCanExecuteChanged();
        KeepNewestCommand.RaiseCanExecuteChanged();
        KeepAllOldestCommand.RaiseCanExecuteChanged();
        KeepAllNewestCommand.RaiseCanExecuteChanged();
        DeleteSelectedCommand.RaiseCanExecuteChanged();
        RevealCommand.RaiseCanExecuteChanged();
    }

    // ---- Handed a folder by another plugin ------------------------------------------------------

    /// <summary>A folder, from Chonk usually: find the duplicates in it, now.</summary>
    public bool Accepts(Handoff handoff) =>
        (handoff.Verb == HandoffVerbs.Folder && handoff.Paths.Count == 1 && Directory.Exists(handoff.Paths[0]))
        || (handoff.Verb == HandoffVerbs.Files && handoff.Paths.Count > 0 && handoff.Paths.All(File.Exists));

    /// <summary>
    /// On the Home card: what the last scan found, when it found anything. "No duplicates" is not
    /// news, so it says nothing then.
    /// </summary>
    public Glance? Glance() => Sets.Count == 0 ? null : new Glance(ResultSummary);

    /// <summary>
    /// Ctrl+K reaching into the results: every copy in every set by name or folder, and every
    /// finding of the last compare. Landing on one switches to that mode and selects it.
    /// </summary>
    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        var hits = new List<SearchHit>();

        foreach (var set in Sets)
        {
            foreach (var file in set.Files)
            {
                if (hits.Count >= limit)
                    return hits;
                if (!SearchWords.Match(words, file.FileName, file.Folder))
                    continue;

                var chosenSet = set;
                var chosenFile = file;
                hits.Add(new SearchHit(file.FileName, $"{set.Header} · {file.Folder}", () =>
                {
                    IsDuplicatesMode = true;
                    SelectedSet = chosenSet;
                    SelectedFile = chosenFile;
                }));
            }
        }

        foreach (var finding in Compare.Findings)
        {
            if (hits.Count >= limit)
                break;
            if (!SearchWords.Match(words, finding.RelativePath))
                continue;

            var chosen = finding;
            hits.Add(new SearchHit(finding.FileName, $"{finding.KindText} · {finding.RelativePath}", () =>
            {
                IsCompareMode = true;
                Compare.Selected = chosen;
            }));
        }

        return hits;
    }

    /// <summary>Whoever handed over the folder being scanned, waiting to hear what was found.</summary>
    private Handoff? _askedBy;

    public void Receive(Handoff handoff)
    {
        if (!Accepts(handoff) || IsScanning)
            return;

        IsDuplicatesMode = true;
        _askedBy = handoff.WantsReply ? handoff : null;
        if (handoff.Verb == HandoffVerbs.Files)
        {
            // "Is there another copy of these?" The drives they sit on are walked, only their
            // sizes are opened, and the answer names how many of them have one.
            _copiesOf = handoff.Paths.ToList();
            ScanRoot = string.Join("; ", _copiesOf.Select(Path.GetPathRoot).Where(r => r is not null).Distinct(StringComparer.OrdinalIgnoreCase));
            StartScan();
            return;
        }

        _copiesOf = null;
        ScanRoot = handoff.Paths[0];
        StartScan();
    }

    /// <summary>Set by a Files handoff for the scan that follows: the files whose copies are wanted.</summary>
    private IReadOnlyList<string>? _copiesOf;

    /// <summary>A rule waiting to hear what the walk it asked for found.</summary>
    private TaskCompletionSource<string>? _ruleWaiting;

    /// <summary>
    /// A rule's "look for duplicates": the folder the event was about, or the folder of the file
    /// it was about, walked the way the Scan button walks it. The answer is the summary the tab
    /// ends on. A walk already running is not interrupted; the rule is told so.
    /// </summary>
    public async Task<string> Perform(ActionRequest request, CancellationToken token)
    {
        if (request.Action != PurrgePlugin.ScanAction)
            throw new ActionDeclinedException(_host.Text.Format("purrge.action.unknown", request.Action));

        var path = request.Path;
        var folder = Directory.Exists(path) ? path
            : File.Exists(path) ? Path.GetDirectoryName(path)
            : null;
        if (folder is null)
            throw new ActionDeclinedException(_host.Text.Format("purrge.action.gone", path));
        if (IsScanning)
            throw new ActionDeclinedException(_host.Text["purrge.action.busy"]);

        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        IsDuplicatesMode = true;
        _askedBy = new Handoff(HandoffVerbs.Folder, [folder]) { Reply = found => done.TrySetResult(found) };
        _ruleWaiting = done;
        _copiesOf = null;
        ScanRoot = folder;
        StartScan();

        await using (token.Register(() => done.TrySetCanceled(token)))
            return await done.Task;
    }

    private void SaveSettings()
    {
        try
        {
            _host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Warning, $"Could not save Purrge settings: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _language.Dispose();
        Compare.Dispose();
        Lookalikes.Dispose();
        _scanTask?.Dispose();
        CancelThumbnails();
        PreviewImage = null;
        foreach (var set in Sets)
            set.Dispose();
    }
}
