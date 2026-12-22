using Meows.Plugins.Abstractions;
using Meows.Plugins.Catwalk.Services;

namespace Meows.Plugins.Catwalk.ViewModels;

public sealed class StepViewModel(Step step) : ObservableObject
{
    public string Text => step.Text;

    /// <summary>Who does it and how far it is, in front of the step.</summary>
    public string Mark => step.State == StepState.Partly
        ? (step.Owner.Length > 0 ? step.Owner + " · " : "") + MeowsText.Current["catwalk.step.partly"]
        : step.Owner;

    public bool HasMark => Mark.Length > 0;
}

public sealed record StepGroup(string Section, IReadOnlyList<StepViewModel> Steps);

/// <summary>Something to look at: a licence or a store picture.</summary>
public sealed record CheckLine(string Text, string Detail, bool IsTrouble)
{
    public bool HasDetail => Detail.Length > 0;
}

/// <summary>One line of the list on the left. The first one stands for every project at once.</summary>
public sealed class ProjectViewModel(string path) : ObservableObject
{
    private string _name = "";
    private ReleasePlan? _plan;
    private bool _isPaused;
    private int _open;
    private int _blocking;

    /// <summary>Empty for the line that means all of them.</summary>
    public string Path { get; } = path;

    public bool IsAll => Path.Length == 0;

    public string Name
    {
        get => IsAll ? MeowsText.Current["catwalk.all"] : _name;
        set => SetField(ref _name, value);
    }

    public ReleasePlan? Plan
    {
        get => _plan;
        set
        {
            if (SetField(ref _plan, value))
                OnEverythingChanged();
        }
    }

    public bool HasPlan => Plan is not null;

    public bool IsPaused
    {
        get => _isPaused;
        set
        {
            if (SetField(ref _isPaused, value))
                OnPropertyChanged(nameof(Line));
        }
    }

    public int Open => _open;

    public int Blocking => _blocking;

    public bool HasQuestions => _open > 0;

    public bool IsHeldUp => _blocking > 0 && !IsPaused;

    public string Line
    {
        get
        {
            var parts = new List<string>();
            if (IsPaused)
                parts.Add(MeowsText.Current["catwalk.paused"]);
            if (Plan is { } plan)
                parts.Add(MeowsText.Current.Format("catwalk.steps", plan.Done, plan.Steps.Count));
            parts.Add(_open == 0 ? MeowsText.Current["catwalk.questions.none"]
                : _open == 1 ? MeowsText.Current["catwalk.questions.one"]
                : MeowsText.Current.Format("catwalk.questions.many", _open));
            return string.Join(" · ", parts);
        }
    }

    internal void Count(IReadOnlyCollection<Question> questions)
    {
        _open = questions.Count;
        _blocking = questions.Count(q => q.Blocks);
        OnEverythingChanged();
    }

    internal void Reread() => OnEverythingChanged();
}
