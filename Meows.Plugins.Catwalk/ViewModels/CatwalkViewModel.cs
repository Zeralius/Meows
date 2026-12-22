using System.Collections.ObjectModel;
using Avalonia.Threading;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Catwalk.Services;

namespace Meows.Plugins.Catwalk.ViewModels;

public sealed class CatwalkSettings
{
    /// <summary>Folders with projects in them. The hub's projects are found without one.</summary>
    public List<string> Roots { get; set; } = [];

    public int FilterIndex { get; set; }

    public bool ShowEveryStep { get; set; }

    /// <summary>Answers begun and not sent, by question.</summary>
    public Dictionary<string, string> Drafts { get; set; } = [];
}

/// <summary>
/// Catwalk: how far every game is from its release, what is missing for it, and what the agents
/// working on it want to know. Everything in a project is only read. The one thing it changes is
/// a question on the Workload Hub, and only by the button.
/// </summary>
public sealed class CatwalkViewModel : ObservableObject, IDisposable, ISearchable, IGlanceable
{
    private static readonly string[] Filters = ["catwalk.filter.all", "catwalk.filter.plan", "catwalk.filter.questions"];

    private static readonly TimeSpan Between = TimeSpan.FromMinutes(2);

    private readonly IMeowsHost _host;
    private readonly Hub _hub;
    private readonly HttpClient? _ownHttp;
    private readonly CatwalkSettings _settings;
    private readonly LanguageWatch _language;
    private readonly IBackgroundTask _looking;
    private readonly ProjectViewModel _all = new("");
    private readonly Dictionary<string, ProjectViewModel> _projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, QuestionViewModel> _questions = [];
    private readonly CancellationTokenSource _closing = new();

    private IReadOnlyList<BoardProject> _board = [];
    private bool? _hubAnswers;
    private bool _isDisposed;
    private bool _isSending;
    private bool _isFilling;
    private bool _showRelease;
    private int _checking;
    private ProjectViewModel? _selected;
    private QuestionViewModel? _question;
    private Question? _lastAnswered;
    private string _lastAnswer = "";
    private string? _errorMessage;
    private string? _registerFile;
    private DateTime? _lookedAt;

    public CatwalkViewModel(IMeowsHost host) : this(host, null)
    {
    }

    /// <summary>With another way to reach the hub, which is how a test is one.</summary>
    public CatwalkViewModel(IMeowsHost host, HttpClient? http)
    {
        _host = host;
        _settings = host.LoadSettings<CatwalkSettings>() ?? new CatwalkSettings();
        _hub = new Hub(http ?? (_ownHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) }));

        RefreshCommand = new RelayCommand(() => _host.Background.Run(_host.Text["catwalk.task"], c => LookAsync(c.Token)));
        AddRootCommand = new RelayCommand(() => _ = AddRootAsync());
        RemoveRootCommand = new RelayCommand(p => RemoveRoot(p as string));
        SendCommand = new RelayCommand(() => _ = SendAsync(), () => !_isSending && Question?.CanSend == true);
        TakeBackCommand = new RelayCommand(() => _ = TakeBackAsync(), () => !_isSending && _lastAnswered is not null);
        OpenSessionCommand = new RelayCommand(OpenSession, () => Question is { IsReply: true });
        OpenQuestionFileCommand = new RelayCommand(OpenQuestionFile, () => Question?.HasFile == true);
        OpenPlanCommand = new RelayCommand(() => Open(PlanFile), () => Selected?.HasPlan == true);
        OpenRegisterCommand = new RelayCommand(() => Open(_registerFile), () => _registerFile is not null);
        OpenFolderCommand = new RelayCommand(() => Open(Selected?.Path), () => Selected is { IsAll: false });

        _language = new LanguageWatch(() =>
        {
            foreach (var project in _projects.Values.Append(_all))
                project.Reread();
            foreach (var question in _questions.Values)
                question.Reread();
            ShowPlan();
            Check();
            OnEverythingChanged();
        });

        Projects.Add(_all);
        Selected = _all;
        _looking = _host.Background.Schedule(_host.Text["catwalk.task"], Between, c => LookAsync(c.Token));
    }

    public ObservableCollection<ProjectViewModel> Projects { get; } = [];

    public ObservableCollection<QuestionViewModel> Questions { get; } = [];

    public ObservableCollection<string> NextSteps { get; } = [];

    public ObservableCollection<StepGroup> OpenSteps { get; } = [];

    public ObservableCollection<CheckLine> LicenceLines { get; } = [];

    public ObservableCollection<CheckLine> ArtLines { get; } = [];

    public RelayCommand RefreshCommand { get; }

    public RelayCommand AddRootCommand { get; }

    public RelayCommand RemoveRootCommand { get; }

    public RelayCommand SendCommand { get; }

    public RelayCommand TakeBackCommand { get; }

    public RelayCommand OpenSessionCommand { get; }

    public RelayCommand OpenQuestionFileCommand { get; }

    public RelayCommand OpenPlanCommand { get; }

    public RelayCommand OpenRegisterCommand { get; }

    public RelayCommand OpenFolderCommand { get; }

    public IReadOnlyList<string> Roots => _settings.Roots.ToList();

    public IReadOnlyList<string> FilterChoices => Filters.Select(k => MeowsText.Current[k]).ToList();

    public int FilterIndex
    {
        get => _settings.FilterIndex;
        set
        {
            if (value < 0 || value >= Filters.Length || value == _settings.FilterIndex)
                return;
            _settings.FilterIndex = value;
            SaveSettings();
            OnPropertyChanged();
            Arrange();
        }
    }

    public ProjectViewModel? Selected
    {
        get => _selected;
        set
        {
            // A list being refilled lets go of its selection for a moment. That is not a choice.
            if (_isFilling || value is null || !SetField(ref _selected, value))
                return;
            if (!value.HasPlan)
                ShowRelease = false;
            else if (!value.HasQuestions)
                ShowRelease = true;
            ShowQuestions();
            ShowPlan();
            Check();
            OnPropertyChanged(nameof(HasPlan));
            OnPropertyChanged(nameof(EmptyText));
            OpenPlanCommand.RaiseCanExecuteChanged();
            OpenFolderCommand.RaiseCanExecuteChanged();
        }
    }

    public QuestionViewModel? Question
    {
        get => _question;
        set
        {
            if (_isFilling || !SetField(ref _question, value))
                return;
            OnPropertyChanged(nameof(HasQuestion));
            RaiseQuestionCommands();
        }
    }

    public bool HasQuestion => Question is not null;

    public bool HasPlan => Selected?.HasPlan == true;

    /// <summary>The right side: the release, or the questions.</summary>
    public bool ShowRelease
    {
        get => _showRelease;
        set
        {
            if (!SetField(ref _showRelease, value))
                return;
            OnPropertyChanged(nameof(ShowsQuestions));
        }
    }

    public bool ShowsQuestions
    {
        get => !ShowRelease;
        set => ShowRelease = !value;
    }

    public bool ShowEveryStep
    {
        get => _settings.ShowEveryStep;
        set
        {
            if (value == _settings.ShowEveryStep)
                return;
            _settings.ShowEveryStep = value;
            SaveSettings();
            OnPropertyChanged();
            ShowPlan();
        }
    }

    public string Summary
    {
        get
        {
            var games = _projects.Values.Count(p => p.HasPlan);
            return _host.Text.Format("catwalk.summary", games, _all.Open, _all.Blocking);
        }
    }

    public string Status => _hubAnswers switch
    {
        null => _host.Text["catwalk.status.looking"],
        false => _host.Text["catwalk.status.nohub"],
        _ => _host.Text.Format("catwalk.status.read", _lookedAt?.ToString("t") ?? ""),
    };

    /// <summary>What to say where there is no question to show.</summary>
    public string EmptyText => _host.Text[_hubAnswers switch
    {
        null => "catwalk.status.looking",
        false => "catwalk.empty.nohub",
        _ => "catwalk.empty.questions",
    }];

    public bool IsEmpty => Questions.Count == 0;

    public string PlanText => Selected?.Plan is { } plan
        ? _host.Text.Format("catwalk.plan", plan.Title.Length > 0 ? plan.Title : Selected.Name, plan.Done, plan.Steps.Count, plan.Steps.Count(s => s.State != StepState.Done && s.NeedsAPerson))
        : "";

    public double PlanProgress => Selected?.Plan is { Steps.Count: > 0 } plan ? 100.0 * plan.Done / plan.Steps.Count : 0;

    public bool HasNextSteps => NextSteps.Count > 0;

    public bool HasNoOpenSteps => OpenSteps.Count == 0;

    public bool HasArt => ArtLines.Count > 0;

    public string AnsweredText => _lastAnswered is { } q ? _host.Text.Format("catwalk.answered", q.Project, q.Title) : "";

    public bool HasAnswered => _lastAnswered is not null;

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

    private string? PlanFile => Selected is { HasPlan: true } p ? Path.Combine(p.Path, Services.Projects.PlanName) : null;

    /// <summary>One look: the hub's board, then every plan under the folders and the hub's projects.</summary>
    public async Task LookAsync(CancellationToken token)
    {
        var board = await _hub.Board(token).ConfigureAwait(false);
        var roots = await Dispatcher.UIThread.InvokeAsync(() => _settings.Roots.ToList());
        var plans = Services.Projects.Read(roots, (board ?? []).Select(b => b.Path).Where(p => p.Length > 0), token);
        await Dispatcher.UIThread.InvokeAsync(() => Show(board, plans));
    }

    private void Show(IReadOnlyList<BoardProject>? board, IReadOnlyList<PlannedProject> plans)
    {
        if (_isDisposed)
            return;
        _hubAnswers = board is not null;
        _lookedAt = DateTime.Now;
        // A hub that is away for a moment has not withdrawn its questions, but showing them would
        // offer an answer that cannot be sent.
        _board = board ?? [];

        var plansBefore = Selected?.Plan;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _board)
        {
            var project = ProjectAt(entry.Path.Length > 0 ? entry.Path : entry.Name);
            seen.Add(project.Path);
            project.Name = entry.Name;
            project.IsPaused = entry.Paused;
            project.Plan = null;
            project.Count(entry.Asks.ToList());
        }
        foreach (var planned in plans)
        {
            var known = _projects.TryGetValue(planned.Path, out var project) && seen.Contains(planned.Path);
            project ??= ProjectAt(planned.Path);
            if (!known)
            {
                project.Name = planned.Folder;
                project.IsPaused = false;
                project.Count([]);
            }
            seen.Add(planned.Path);
            project.Plan = planned.Plan;
        }
        foreach (var gone in _projects.Keys.Where(p => !seen.Contains(p)).ToList())
            _projects.Remove(gone);

        Recount();
        Arrange();
        ShowQuestions();
        if (!SamePlan(plansBefore, Selected?.Plan))
        {
            ShowPlan();
            Check();
        }
        OnPropertyChanged(nameof(HasPlan));
        OpenPlanCommand.RaiseCanExecuteChanged();
    }

    private static bool SamePlan(ReleasePlan? a, ReleasePlan? b) =>
        a is null ? b is null : b is not null && a.Title == b.Title && a.Steps.SequenceEqual(b.Steps) && a.Next.SequenceEqual(b.Next);

    private ProjectViewModel ProjectAt(string path)
    {
        path = path.TrimEnd('\\', '/');
        if (!_projects.TryGetValue(path, out var project))
            _projects[path] = project = new ProjectViewModel(path);
        return project;
    }

    /// <summary>What everything adds up to. A project put aside keeps its questions out of the total, as the hub does.</summary>
    private void Recount()
    {
        _all.Count(_board.Where(b => !b.Paused).SelectMany(b => b.Asks).ToList());
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void Arrange()
    {
        var shown = _projects.Values.Where(p => FilterIndex switch
            {
                1 => p.HasPlan,
                2 => p.HasQuestions,
                _ => p.HasPlan || p.HasQuestions,
            })
            .OrderBy(p => p.IsPaused).ThenByDescending(p => p.IsHeldUp).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .Prepend(_all).ToList();
        Fill(Projects, shown);
        var keep = shown.Contains(_selected!) ? _selected : _all;
        if (keep == _selected)
            OnPropertyChanged(nameof(Selected));
        else
            Selected = keep;
    }

    private void ShowQuestions()
    {
        var asked = Selected is null or { IsAll: true }
            ? _board.Where(b => !b.Paused).SelectMany(b => b.Asks)
            : _board.Where(b => string.Equals((b.Path.Length > 0 ? b.Path : b.Name).TrimEnd('\\', '/'), Selected.Path, StringComparison.OrdinalIgnoreCase)).SelectMany(b => b.Asks);

        var open = _board.SelectMany(b => b.Asks).Select(q => q.Key).ToHashSet();
        foreach (var gone in _questions.Keys.Where(k => !open.Contains(k)).ToList())
            _questions.Remove(gone);

        var rows = new List<QuestionViewModel>();
        foreach (var question in asked.DistinctBy(q => q.Key)
                     .OrderByDescending(q => q.Kind == QuestionKind.Reply).ThenByDescending(q => q.Blocks).ThenByDescending(q => q.Since))
        {
            if (_questions.TryGetValue(question.Key, out var row))
                row.Question = question;
            else
                _questions[question.Key] = row = new QuestionViewModel(question, _settings.Drafts.GetValueOrDefault(question.Key, ""), Drafted);
            rows.Add(row);
        }

        Fill(Questions, rows);
        if (Question is not null && rows.Contains(Question))
            OnPropertyChanged(nameof(Question));
        else
            Question = rows.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
        RaiseQuestionCommands();
    }

    /// <summary>Makes a list what it should be, touching it only when it is not.</summary>
    private void Fill<T>(ObservableCollection<T> list, List<T> wanted)
    {
        if (list.SequenceEqual(wanted))
            return;
        _isFilling = true;
        try
        {
            list.Clear();
            foreach (var item in wanted)
                list.Add(item);
        }
        finally
        {
            _isFilling = false;
        }
    }

    private void Drafted(QuestionViewModel question)
    {
        if (question.Answer.Length > 0)
            _settings.Drafts[question.Key] = question.Answer;
        else
            _settings.Drafts.Remove(question.Key);
        SendCommand.RaiseCanExecuteChanged();
    }

    private void RaiseQuestionCommands()
    {
        SendCommand.RaiseCanExecuteChanged();
        OpenSessionCommand.RaiseCanExecuteChanged();
        OpenQuestionFileCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Sends the answer in front, and only that one.</summary>
    public async Task SendAsync()
    {
        if (_isSending || Question is not { CanSend: true } question)
            return;
        var answer = question.Answer.Trim();
        await Asking(async token =>
        {
            var result = await _hub.Answer(question.Question.Id, answer, token);
            if (_isDisposed)
                return;
            if (result == AnswerResult.Failed)
            {
                ErrorMessage = _host.Text["catwalk.error.notsent"];
                return;
            }

            if (result == AnswerResult.Gone)
            {
                // The words stay in the settings under this question, in case it comes back.
                ErrorMessage = _host.Text.Format("catwalk.error.gone", question.Title);
            }
            else
            {
                _settings.Drafts.Remove(question.Key);
                SaveSettings();
                _lastAnswered = question.Question;
                _lastAnswer = answer;
                _host.Store.Record("answered", question.Title, question.Project);
            }
            Remove(question.Question);
        });
    }

    private async Task TakeBackAsync()
    {
        if (_lastAnswered is not { } question)
            return;
        await Asking(async token =>
        {
            var result = await _hub.Reopen(question.Id, token);
            if (_isDisposed)
                return;
            if (result != AnswerResult.Sent)
            {
                ErrorMessage = _host.Text["catwalk.error.notback"];
                return;
            }
            _settings.Drafts[question.Key] = _lastAnswer;
            SaveSettings();
            _lastAnswered = null;
            _board = _board.Select(b => b.Name == question.Project ? b with { Asks = [.. b.Asks, question] } : b).ToList();
            CountAgain();
        });
    }

    private async Task Asking(Func<CancellationToken, Task> ask)
    {
        ErrorMessage = null;
        _isSending = true;
        SendCommand.RaiseCanExecuteChanged();
        TakeBackCommand.RaiseCanExecuteChanged();
        try
        {
            await ask(_closing.Token);
        }
        catch (OperationCanceledException)
        {
            // The tab was closed.
        }
        finally
        {
            _isSending = false;
            SendCommand.RaiseCanExecuteChanged();
            TakeBackCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(AnsweredText));
            OnPropertyChanged(nameof(HasAnswered));
        }
    }

    private void Remove(Question question)
    {
        // The next one down takes its place, so a row of them can be worked through.
        var at = Question is null ? 0 : Questions.IndexOf(Question);
        _board = _board.Select(b => b with { Asks = b.Asks.Where(q => q.Key != question.Key).ToList() }).ToList();
        CountAgain();
        if (Questions.Count > 0)
            Question = Questions[Math.Clamp(at, 0, Questions.Count - 1)];
    }

    private void CountAgain()
    {
        foreach (var entry in _board)
            ProjectAt(entry.Path.Length > 0 ? entry.Path : entry.Name).Count(entry.Asks.ToList());
        Recount();
        Arrange();
        ShowQuestions();
    }

    private void ShowPlan()
    {
        NextSteps.Clear();
        OpenSteps.Clear();
        if (Selected?.Plan is { } plan)
        {
            foreach (var step in plan.Next)
                NextSteps.Add(step);
            foreach (var group in plan.Steps.Where(s => s.State != StepState.Done && (ShowEveryStep || s.NeedsAPerson)).GroupBy(s => s.Section))
                OpenSteps.Add(new StepGroup(group.Key, group.Select(s => new StepViewModel(s)).ToList()));
        }
        OnPropertyChanged(nameof(PlanText));
        OnPropertyChanged(nameof(PlanProgress));
        OnPropertyChanged(nameof(HasNextSteps));
        OnPropertyChanged(nameof(HasNoOpenSteps));
    }

    /// <summary>Licences and store pictures of the project in front. Looked at when it is, because it walks the project's files.</summary>
    private void Check()
    {
        var turn = ++_checking;
        LicenceLines.Clear();
        ArtLines.Clear();
        _registerFile = null;
        OpenRegisterCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasArt));
        if (Selected is not { Plan: { } plan } project)
            return;

        LicenceLines.Add(new CheckLine(_host.Text["catwalk.checking"], "", false));
        _host.Background.Run(_host.Text.Format("catwalk.task.check", project.Name), async context =>
        {
            var licences = Licences.Read(project.Path, context.Token);
            var art = StoreArt.Read(project.Path, plan.ForSteam, plan.ForItch, context.Token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (turn == _checking && !_isDisposed)
                    ShowChecks(licences, art);
            });
        });
    }

    private void ShowChecks(LicenceReport licences, IReadOnlyList<Art> art)
    {
        LicenceLines.Clear();
        ArtLines.Clear();
        foreach (var finding in licences.Findings)
        {
            var key = "catwalk.licence." + finding.Concern.ToString().ToLowerInvariant();
            LicenceLines.Add(new CheckLine(_host.Text.Format(key, finding.What, finding.Count), finding.Detail, finding.Concern != LicenceConcern.NotNamed));
        }
        if (licences.Findings.Count == 0)
            LicenceLines.Add(new CheckLine(_host.Text["catwalk.licence.fine"], "", false));

        foreach (var picture in art)
        {
            // Some, but not enough of them.
            var few = picture is { State: ArtState.Missing, Found: not ("" or "0") };
            var key = "catwalk.art.state." + (few ? "few" : picture.State.ToString().ToLowerInvariant());
            ArtLines.Add(new CheckLine($"{picture.Store}: {_host.Text[picture.Key]} ({picture.Wanted})", _host.Text.Format(key, picture.Found), picture.State != ArtState.There));
        }

        _registerFile = licences.Register;
        OpenRegisterCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(HasArt));
    }

    private void OpenSession()
    {
        // The link comes from another program. Only the one kind it is meant to be is followed.
        if (Question?.Question.Link is { } link && link.StartsWith("claude://", StringComparison.OrdinalIgnoreCase))
            Open(link);
        else
            ErrorMessage = _host.Text["catwalk.error.nolink"];
    }

    private void OpenQuestionFile()
    {
        if (Question?.Question is not { File: { Length: > 0 } file } question || question.ProjectPath.Length == 0)
            return;
        try
        {
            // Shown in its folder rather than started: the name was written by an agent, and a
            // program would run.
            var root = Path.GetFullPath(question.ProjectPath).TrimEnd('\\') + "\\";
            var path = Path.GetFullPath(Path.Combine(root, file));
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && (File.Exists(path) || Directory.Exists(path)))
                Explorer.Reveal(path);
            else
                ErrorMessage = _host.Text.Format("catwalk.error.nofile", file);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private void Open(string? target)
    {
        try
        {
            if (target is not null)
                Explorer.Open(target);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private async Task AddRootAsync()
    {
        try
        {
            var picked = await _host.Pick.Folder(new PickOptions { Title = _host.Text["catwalk.roots.pick"] });
            if (string.IsNullOrWhiteSpace(picked) || _settings.Roots.Contains(picked, StringComparer.OrdinalIgnoreCase))
                return;
            _settings.Roots.Add(picked);
            RootsChanged();
        }
        catch (Exception ex)
        {
            _host.Log(LogLevel.Warning, $"Could not pick: {ex.Message}");
        }
    }

    private void RemoveRoot(string? root)
    {
        if (root is not null && _settings.Roots.Remove(root))
            RootsChanged();
    }

    private void RootsChanged()
    {
        SaveSettings();
        OnPropertyChanged(nameof(Roots));
        RefreshCommand.Execute(null);
    }

    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        var projects = _projects.Values.Where(p => SearchWords.Match(words, p.Name, p.Plan?.Title))
            .Select(p => new SearchHit(p.Name, p.Line, () =>
            {
                FilterIndex = 0;
                Selected = p;
            }));
        var questions = _board.SelectMany(b => b.Asks).Where(q => SearchWords.Match(words, q.Title, q.Project))
            .Select(q => new SearchHit(q.Title, q.Project, () => GoTo(q)));
        return projects.Concat(questions).Take(limit).ToList();
    }

    private void GoTo(Question question)
    {
        FilterIndex = 0;
        Selected = _projects.Values.FirstOrDefault(p => p.Name == question.Project) ?? _all;
        ShowRelease = false;
        if (Questions.FirstOrDefault(q => q.Key == question.Key) is { } row)
            Question = row;
    }

    /// <summary>Home's line: how much waits for an answer. Work to do, not something wrong, so never red.</summary>
    public Glance? Glance() =>
        _all.Open == 0 ? null : new Glance(_host.Text.Format(_all.Blocking > 0 ? "catwalk.glance.blocks" : "catwalk.glance", _all.Open, _all.Blocking));

    private void SaveSettings()
    {
        try
        {
            _host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            _host.Log($"Could not save Catwalk settings: {ex.Message}");
        }
    }

    public void Dispose()
    {
        // The view and whoever made it may both say goodbye.
        if (_isDisposed)
            return;
        _isDisposed = true;
        SaveSettings();
        _language.Dispose();
        _looking.Cancel();
        _closing.Cancel();
        _closing.Dispose();
        _ownHttp?.Dispose();
    }
}
