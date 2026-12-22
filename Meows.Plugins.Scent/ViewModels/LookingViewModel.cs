using Avalonia.Threading;
using Meows.Plugins.Abstractions;

namespace Meows.Plugins.Scent.ViewModels;

/// <summary>
/// What the three pages share: one look at the machine at a time, in the background, begun the
/// first time the page is seen and not before, so that switching Scent on costs the start nothing.
/// </summary>
public abstract class LookingViewModel : ObservableObject, IDisposable
{
    private readonly string _prefix;
    private readonly LanguageWatch _language;
    private IBackgroundTask? _task;
    private Func<string>? _status;
    private string? _errorMessage;
    private bool _isLooking;
    private bool _hasLooked;

    /// <param name="host">The page's own host.</param>
    /// <param name="prefix">What the page's strings start with: <c>scent</c> for <c>scent.task</c>.</param>
    protected LookingViewModel(IMeowsHost host, string prefix)
    {
        Host = host;
        _prefix = prefix;
        LookCommand = new RelayCommand(Look, () => !IsLooking);
        _language = new LanguageWatch(() =>
        {
            LanguageChanged();
            OnEverythingChanged();
        });
    }

    protected IMeowsHost Host { get; }

    public RelayCommand LookCommand { get; }

    /// <summary>Kept as how to say it, so a change of language changes it too.</summary>
    public string Status => (_status ?? (() => T("status.ready")))();

    public string? ErrorMessage
    {
        get => _errorMessage;
        protected set
        {
            if (SetField(ref _errorMessage, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>Something is being done, a look or an update, and the buttons wait for it.</summary>
    public bool IsLooking
    {
        get => _isLooking;
        private set
        {
            if (!SetField(ref _isLooking, value))
                return;
            LookCommand.RaiseCanExecuteChanged();
            CommandsChanged();
        }
    }

    public bool HasLooked => _hasLooked;

    protected string T(string key) => Host.Text[$"{_prefix}.{key}"];

    protected string T(string key, params object[] values) => Host.Text.Format($"{_prefix}.{key}", values);

    protected void Say(Func<string> status)
    {
        _status = status;
        OnPropertyChanged(nameof(Status));
    }

    /// <summary>The page has come into view. The first time, it looks by itself.</summary>
    public void Seen()
    {
        if (!_hasLooked)
            Look();
    }

    private void Look()
    {
        _hasLooked = true;
        OnPropertyChanged(nameof(HasLooked));
        Do(T("task"), LookAsync);
    }

    /// <summary>One piece of background work, with the buttons held and a failure on screen rather than lost.</summary>
    protected void Do(string title, Func<IBackgroundContext, Task> work)
    {
        if (IsLooking)
            return;
        IsLooking = true;
        ErrorMessage = null;
        Say(() => T("status.looking"));
        _task = Host.Background.Run(title, async context =>
        {
            string? failed = null;
            try
            {
                await work(context);
            }
            catch (OperationCanceledException)
            {
                await Ui(() => Say(() => T("status.stopped")));
            }
            catch (Exception ex)
            {
                failed = ex.Message;
            }
            await Ui(() =>
            {
                if (failed is not null)
                    ErrorMessage = failed;
                IsLooking = false;
            });
        });
    }

    protected static async Task Ui(Action action) => await Dispatcher.UIThread.InvokeAsync(action);

    protected abstract Task LookAsync(IBackgroundContext context);

    protected virtual void CommandsChanged()
    {
    }

    protected virtual void LanguageChanged()
    {
    }

    public virtual void Dispose()
    {
        _language.Dispose();
        _task?.Cancel();
        GC.SuppressFinalize(this);
    }
}
