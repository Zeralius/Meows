using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Tongue.Services;

namespace Meows.Plugins.Tongue.ViewModels;

public sealed class TongueSettings
{
    public List<string> Folders { get; set; } = [];
}

/// <summary>One picture found.</summary>
public sealed class HitViewModel(Entry entry, IReadOnlyList<string> words)
{
    public Entry Entry { get; } = entry;

    public string Name => Path.GetFileName(Entry.Path);

    public string Where => $"{Path.GetDirectoryName(Entry.Path)} · {Entry.Changed.ToLocalTime():d}";

    public string Snippet { get; } = Words.Around(entry.Text, words);
}

/// <summary>
/// Tongue: the words in pictures and scans, made searchable. The folders are looked through every
/// few minutes while Meows runs, one picture at a time, and only pictures that are new or changed are
/// read. Nothing in the folders is ever written.
/// </summary>
public sealed class TongueViewModel : ObservableObject, IDisposable, ISearchable, IGlanceable
{
    public const int Shown = 200;

    private readonly IMeowsHost _host;
    private readonly TongueSettings _settings;
    private readonly LanguageWatch _language;
    private readonly DispatcherTimer _typing;
    private readonly TextIndex _index;
    private readonly Lazy<ITextReader> _reader;
    private readonly SemaphoreSlim _one = new(1, 1);

    private IBackgroundTask? _watch;
    private IBackgroundTask? _look;
    private CancellationTokenSource? _search;
    private readonly Lazy<Task> _loading;
    private HitViewModel? _selected;
    private Bitmap? _preview;
    private string _query = "";
    private string? _status;
    private string? _errorMessage;
    private int _total;
    private bool _isDisposed;

    public TongueViewModel(IMeowsHost host) : this(host, NoReader.Best)
    {
    }

    /// <summary>With somebody else doing the reading.</summary>
    public TongueViewModel(IMeowsHost host, Func<ITextReader> reader)
    {
        _host = host;
        _reader = new Lazy<ITextReader>(reader);
        _settings = host.LoadSettings<TongueSettings>() ?? new TongueSettings();
        _index = new TextIndex(Path.Combine(host.DataDirectory, "texts.jsonl"));
        _loading = new Lazy<Task>(() => Task.Run(_index.Load));
        foreach (var folder in _settings.Folders)
            Folders.Add(folder);

        AddFolderCommand = new RelayCommand(() => _ = PickFolderAsync());
        AddScreenshotsCommand = new RelayCommand(() => AddFolder(Screenshots!), () => CanAddScreenshots);
        RemoveFolderCommand = new RelayCommand(folder => RemoveFolder(folder as string));
        LookCommand = new RelayCommand(LookNow, () => Folders.Count > 0);
        OpenCommand = new RelayCommand(() => Do(Explorer.Open), () => Selected is not null);
        RevealCommand = new RelayCommand(() => Do(Explorer.Reveal), () => Selected is not null);

        _typing = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _typing.Tick += (_, _) =>
        {
            _typing.Stop();
            _ = SearchAsync();
        };
        _language = new LanguageWatch(() =>
        {
            _status = null;
            OnEverythingChanged();
        });
        Watch();
    }

    public ObservableCollection<string> Folders { get; } = [];

    public ObservableCollection<HitViewModel> Results { get; } = [];

    public RelayCommand AddFolderCommand { get; }

    public RelayCommand AddScreenshotsCommand { get; }

    public RelayCommand RemoveFolderCommand { get; }

    public RelayCommand LookCommand { get; }

    public RelayCommand OpenCommand { get; }

    public RelayCommand RevealCommand { get; }

    /// <summary>Where Windows puts what Win+Print takes.</summary>
    public string? Screenshots { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");

    public bool CanAddScreenshots => Screenshots is { } folder && Directory.Exists(folder) && !Folders.Contains(folder, StringComparer.OrdinalIgnoreCase);

    public bool HasNoFolders => Folders.Count == 0;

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

    public HitViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!SetField(ref _selected, value))
                return;
            OnPropertyChanged(nameof(HasSelected));
            OnPropertyChanged(nameof(SelectedText));
            OpenCommand.RaiseCanExecuteChanged();
            RevealCommand.RaiseCanExecuteChanged();
            _ = PreviewAsync(value);
        }
    }

    public bool HasSelected => Selected is not null;

    public string SelectedText => Selected?.Entry.Text ?? "";

    public Bitmap? Preview
    {
        get => _preview;
        private set
        {
            var old = _preview;
            if (SetField(ref _preview, value))
                old?.Dispose();
        }
    }

    public string Summary => HasNoFolders ? _host.Text["tongue.summary.none"] : _host.Text.Format("tongue.summary", _index.Count);

    public string Status
    {
        get => _status ?? _host.Text["tongue.status.ready"];
        private set => SetField(ref _status, value);
    }

    /// <summary>What stands where the results would.</summary>
    public string EmptyText => _host.Text[HasNoFolders ? "tongue.empty.folders" : Query.Trim().Length == 0 ? "tongue.empty.type" : "tongue.empty.none"];

    public bool IsEmpty => Results.Count == 0;

    public string FoundText => _total > Results.Count ? _host.Text.Format("tongue.found.more", _total, Results.Count) : _host.Text.Format("tongue.found", _total);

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

    private void Watch()
    {
        _watch?.Cancel();
        _watch = Folders.Count == 0 ? null
            : _host.Background.Schedule(_host.Text["tongue.task"], TimeSpan.FromMinutes(10), LookAsync);
    }

    /// <summary>Starts over with the folders as they are now; what was read already stays read.</summary>
    private void LookNow()
    {
        _look?.Cancel();
        _look = _host.Background.Run(_host.Text["tongue.task"], LookAsync);
    }

    private async Task PickFolderAsync()
    {
        try
        {
            if (await _host.Pick.Folder(new PickOptions { Title = _host.Text["tongue.folder.pick"] }) is { Length: > 0 } folder)
                AddFolder(folder);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    public void AddFolder(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (Folders.Any(f => f.Equals(folder, StringComparison.OrdinalIgnoreCase) || Pictures.IsUnder(folder, f)))
        {
            ErrorMessage = _host.Text["tongue.error.twice"];
            return;
        }
        ErrorMessage = null;
        // A folder above ones already here takes them in.
        foreach (var inside in Folders.Where(f => Pictures.IsUnder(f, folder)).ToList())
            Folders.Remove(inside);
        Folders.Add(folder);
        FoldersChanged();
    }

    private void RemoveFolder(string? folder)
    {
        if (folder is null || !Folders.Remove(folder))
            return;
        _look?.Cancel();
        FoldersChanged();
        _ = ForgetAsync(folder);
    }

    /// <summary>Its words go with it, from the disk too. After the look going on has stopped, or that would add one more.</summary>
    internal async Task ForgetAsync(string folder)
    {
        await _one.WaitAsync();
        try
        {
            await Task.Run(async () =>
            {
                await _loading.Value;
                _index.Forget(p => Pictures.IsUnder(p, folder) && !_settings.Folders.Any(f => Pictures.IsUnder(p, f)));
                _index.Save();
            });
        }
        catch (Exception ex)
        {
            ErrorMessage = _host.Text.Format("tongue.error.save", ex.Message);
        }
        finally
        {
            _one.Release();
        }
        OnPropertyChanged(nameof(Summary));
        await SearchAsync();
    }

    private void FoldersChanged()
    {
        _settings.Folders = [.. Folders];
        try
        {
            _host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            _host.Log($"Could not save Tongue settings: {ex.Message}");
        }
        OnPropertyChanged(nameof(HasNoFolders));
        OnPropertyChanged(nameof(CanAddScreenshots));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(EmptyText));
        AddScreenshotsCommand.RaiseCanExecuteChanged();
        LookCommand.RaiseCanExecuteChanged();
        Watch();
    }

    private Task LookAsync(IBackgroundContext context) => LookAsync(context.Token, context.ReportProgress);

    /// <summary>One pass over the folders: reads what is new or changed, and forgets what is gone.</summary>
    public async Task LookAsync(CancellationToken token, Action<double?>? progress = null)
    {
        await _one.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _loading.Value.ConfigureAwait(false);
            Post(() => OnPropertyChanged(nameof(Summary)));
            if (!_reader.Value.IsAvailable)
            {
                Post(() => ErrorMessage = _host.Text["tongue.error.language"]);
                return;
            }

            var folders = await Dispatcher.UIThread.InvokeAsync(() => Folders.ToList());
            var cloud = 0;
            var fresh = new List<FileInfo>();
            foreach (var folder in folders)
            {
                // A drive that is not plugged in keeps its words.
                if (!Directory.Exists(folder))
                    continue;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var picture in Pictures.In(folder, token))
                {
                    seen.Add(picture.FullName);
                    if (picture.Length is 0 or > Pictures.Largest || _index.Has(picture))
                        continue;
                    if (Pictures.IsInTheCloud(picture.Attributes))
                        cloud++;
                    else
                        fresh.Add(picture);
                }
                _index.Forget(p => Pictures.IsUnder(p, folder) && !seen.Contains(p));
            }

            var saved = Environment.TickCount64;
            var done = 0;
            // The newest first: what was photographed today is what is looked for today.
            foreach (var picture in fresh.OrderByDescending(f => f.LastWriteTimeUtc))
            {
                token.ThrowIfCancellationRequested();
                await ReadAsync(picture, token).ConfigureAwait(false);
                done++;
                progress?.Invoke((double)done / fresh.Count);
                if (done % 5 == 0 || done == fresh.Count)
                    Post(() =>
                    {
                        Status = _host.Text.Format("tongue.status.reading", done, fresh.Count);
                        OnPropertyChanged(nameof(Summary));
                    });
                if (Environment.TickCount64 - saved > 30_000)
                {
                    _index.Save();
                    saved = Environment.TickCount64;
                }
                // Room to breathe for whatever else the PC is doing.
                await Task.Delay(30, token).ConfigureAwait(false);
            }

            _index.Save();
            Post(() =>
            {
                Status = cloud > 0
                    ? _host.Text.Format("tongue.status.cloud", DateTime.Now.ToString("t"), cloud)
                    : _host.Text.Format("tongue.status.read", DateTime.Now.ToString("t"));
                OnPropertyChanged(nameof(Summary));
                if (done > 0 && Query.Trim().Length > 0)
                    _ = SearchAsync();
            });
        }
        catch (OperationCanceledException)
        {
            // Stopped part way: what was read so far is kept for next time.
            Quietly(_index.Save);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Post(() => ErrorMessage = _host.Text.Format("tongue.error.save", ex.Message));
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task ReadAsync(FileInfo picture, CancellationToken token)
    {
        try
        {
            var text = await _reader.Value.ReadAsync(picture.FullName, token).ConfigureAwait(false);
            _index.Put(new Entry(picture.FullName, picture.Length, picture.LastWriteTimeUtc, text));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still being written, or gone again. The next pass sees.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _index.Put(new Entry(picture.FullName, picture.Length, picture.LastWriteTimeUtc, "", Failed: true));
            _host.Log($"Tongue could not read a picture: {ex.Message}");
        }
    }

    private void Quietly(Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex)
        {
            _host.Log($"Could not save Tongue's texts: {ex.Message}");
        }
    }

    private void Post(Action work) => Dispatcher.UIThread.Post(() =>
    {
        if (!_isDisposed)
            work();
    });

    public async Task SearchAsync()
    {
        _typing.Stop();
        _search?.Cancel();
        if (_isDisposed)
            return;
        var mine = _search = new CancellationTokenSource();
        var query = Query;
        try
        {
            await _loading.Value;
            var words = Words.Plain(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var (hits, total) = await Task.Run(() =>
            {
                var found = _index.Search(query, Shown, mine.Token);
                return (found.Entries.Select(e => new HitViewModel(e, words)).ToList(), found.Total);
            }, mine.Token);
            if (mine.IsCancellationRequested || _isDisposed)
                return;
            var keep = Selected?.Entry.Path;
            Results.Clear();
            foreach (var hit in hits)
                Results.Add(hit);
            _total = total;
            Selected = Results.FirstOrDefault(r => r.Entry.Path == keep) ?? Results.FirstOrDefault();
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(EmptyText));
            OnPropertyChanged(nameof(FoundText));
        }
        catch (OperationCanceledException)
        {
            // Something newer is being searched for.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = ex.Message;
        }
    }

    private async Task PreviewAsync(HitViewModel? hit)
    {
        Preview = null;
        if (hit is null || Path.GetExtension(hit.Entry.Path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return;
        var picture = await Task.Run(() =>
        {
            try
            {
                using var stream = File.OpenRead(hit.Entry.Path);
                return Bitmap.DecodeToWidth(stream, 720);
            }
            catch (Exception)
            {
                return null;
            }
        });
        if (Selected == hit && !_isDisposed)
            Preview = picture;
        else
            picture?.Dispose();
    }

    private void Do(Action<string> with)
    {
        try
        {
            if (Selected is { } hit)
                with(hit.Entry.Path);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>Ctrl+K reaching into the pictures.</summary>
    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = Words.Plain(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return _index.Search(query, limit).Entries.Select(e => new HitViewModel(e, words)).Select(h => new SearchHit(h.Name, h.Snippet, () =>
        {
            Query = query;
            _ = SearchAsync().ContinueWith(_ => Post(() => Selected = Results.FirstOrDefault(r => r.Entry.Path == h.Entry.Path) ?? Selected), TaskScheduler.Default);
        })).ToList();
    }

    public Glance? Glance() => HasNoFolders || _index.Count == 0 ? null : new Glance(Summary);

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _typing.Stop();
        _language.Dispose();
        _search?.Cancel();
        _look?.Cancel();
        _watch?.Cancel();
        Preview = null;
    }
}
