using Meows.Plugins.Abstractions;
using Meows.Plugins.Catwalk.Services;

namespace Meows.Plugins.Catwalk.ViewModels;

/// <summary>
/// One question on screen. It lives as long as the question does: a look at the hub changes what
/// is inside it and never replaces it, so an answer being typed stays where it is.
/// </summary>
public sealed class QuestionViewModel(Question question, string draft, Action<QuestionViewModel> drafted) : ObservableObject
{
    private Question _question = question;
    private string _answer = draft;

    public Question Question
    {
        get => _question;
        set
        {
            if (_question == value)
                return;
            _question = value;
            OnEverythingChanged();
        }
    }

    public string Key => Question.Key;

    public string Title => Question.Title;

    public string Detail => Question.Detail ?? "";

    public bool HasDetail => Detail.Length > 0;

    public string Project => Question.Project;

    public bool Blocks => Question.Blocks;

    /// <summary>A question a session ended on can only be answered in that session.</summary>
    public bool IsReply => Question.Kind == QuestionKind.Reply;

    public bool IsAnsweredHere => !IsReply;

    public bool HasFile => !string.IsNullOrEmpty(Question.File);

    public string KindText => MeowsText.Current["catwalk.kind." + Question.Kind.ToString().ToLowerInvariant()];

    public string Line => MeowsText.Current.Format(Blocks ? "catwalk.question.line.blocks" : "catwalk.question.line",
        Project, KindText, Question.Since.ToLocalTime().ToString("d"));

    public string AnswerHint => MeowsText.Current["catwalk.answer.hint." + Question.Kind.ToString().ToLowerInvariant()];

    public string SendText => MeowsText.Current[Question.Kind == QuestionKind.Decide ? "catwalk.answer.send" : "catwalk.answer.done"];

    public string Answer
    {
        get => _answer;
        set
        {
            if (SetField(ref _answer, value ?? ""))
                drafted(this);
        }
    }

    /// <summary>A chore can simply be done. A decision or a test without a word says nothing to whoever asked.</summary>
    public bool CanSend => IsAnsweredHere && (Question.Kind == QuestionKind.Do || !string.IsNullOrWhiteSpace(Answer));

    internal void Reread() => OnEverythingChanged();
}
