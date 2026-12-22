using System.Collections.ObjectModel;
using Meows.Disk;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Scent.Services;

namespace Meows.Plugins.Scent.ViewModels;

public sealed class BurrowSettings
{
    /// <summary>Folders the person has said are not leftovers.</summary>
    public List<string> Kept { get; set; } = [];
}

public sealed class LeftoverViewModel(Leftover leftover) : ObservableObject
{
    public Leftover Leftover { get; } = leftover;

    public string Name => Leftover.Name;

    public string Path => Leftover.Path;

    public string SizeText => FolderSize.Humanise(Leftover.Bytes);

    public string DoubtText => MeowsText.Current[Leftover.Doubt switch
    {
        Doubt.Probably => "burrow.doubt.probably",
        Doubt.Saves => "burrow.doubt.saves",
        _ => "burrow.doubt.perhaps",
    }];

    public string TouchedText => Leftover.LastTouched is { } when
        ? MeowsText.Current.Format("burrow.touched", when.ToString("d"))
        : MeowsText.Current["burrow.touched.empty"];

    internal void Reread() => OnEverythingChanged();
}

/// <summary>
/// The folders nothing here seems to own any more. One at a time, looked at first, and only ever
/// to the Recycle Bin: there is no button for all of them, because the list is a guess.
/// </summary>
public sealed class BurrowViewModel : LookingViewModel
{
    private readonly BurrowSettings _settings;
    private LeftoverViewModel? _selected;

    public BurrowViewModel(IMeowsHost host) : base(host, "burrow")
    {
        _settings = host.LoadSettings<BurrowSettings>() ?? new BurrowSettings();
        OpenCommand = new RelayCommand(Open, () => Selected is not null);
        KeepCommand = new RelayCommand(Keep, () => Selected is not null);
        RecycleCommand = new RelayCommand(Recycle, () => Selected is not null && !IsLooking);
        ForgetKeptCommand = new RelayCommand(ForgetKept, () => HasKept && !IsLooking);
    }

    public ObservableCollection<LeftoverViewModel> Leftovers { get; } = [];

    public RelayCommand OpenCommand { get; }

    public RelayCommand KeepCommand { get; }

    public RelayCommand RecycleCommand { get; }

    public RelayCommand ForgetKeptCommand { get; }

    public LeftoverViewModel? Selected
    {
        get => _selected;
        set
        {
            if (SetField(ref _selected, value))
                CommandsChanged();
        }
    }

    public string Summary => Leftovers.Count == 0 ? "" : T("summary", Leftovers.Count, FolderSize.Humanise(Leftovers.Sum(l => l.Leftover.Bytes)));

    public bool HasKept => _settings.Kept.Count > 0;

    public string KeptText => T("kept", _settings.Kept.Count);

    public bool IsEmpty => Leftovers.Count == 0;

    public string EmptyText => T(HasLooked && !IsLooking ? "empty.none" : "empty");

    protected override async Task LookAsync(IBackgroundContext context)
    {
        var kept = _settings.Kept.ToList();
        var found = await Task.Run(() =>
        {
            var starts = Startup.Read(_ => { }).Select(s => s.Program).OfType<string>();
            var owners = Services.Leftovers.Owners(InstalledPrograms.Read(), [.. Services.Leftovers.RunningAndOnPath(), .. starts]);
            return Services.Leftovers.Find(Services.Leftovers.Places(), owners, kept, DateTime.Now, context.Report, context.Token);
        }, context.Token);
        await Ui(() =>
        {
            Show(found);
            var at = DateTime.Now;
            Say(() => T("status.looked", at.ToString("t")));
        });
    }

    public void Show(IReadOnlyList<Leftover> found)
    {
        Leftovers.Clear();
        foreach (var leftover in found)
            Leftovers.Add(new LeftoverViewModel(leftover));
        Changed();
    }

    private void Changed()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(HasKept));
        OnPropertyChanged(nameof(KeptText));
        CommandsChanged();
    }

    private void Open()
    {
        try
        {
            if (Selected is { } leftover)
                Explorer.Open(leftover.Path);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private void Keep()
    {
        if (Selected is not { } leftover)
            return;
        _settings.Kept.Add(leftover.Path);
        Save();
        Leftovers.Remove(leftover);
        Changed();
    }

    private void ForgetKept()
    {
        _settings.Kept.Clear();
        Save();
        Changed();
        LookCommand.Execute(null);
    }

    private void Recycle()
    {
        if (Selected is not { } leftover)
            return;
        Do(T("recycle.task", leftover.Name), async _ =>
        {
            var outcome = await Task.Run(() => RecycleBin.Send([leftover.Path]));
            await Ui(() => Gone(leftover, outcome));
        });
    }

    /// <summary>What came of sending one to the bin. A folder that is partly in use stays on the list, and says why.</summary>
    public void Gone(LeftoverViewModel leftover, DeleteOutcome outcome)
    {
        if (!outcome.Succeeded)
        {
            Say(() => T("status.ready"));
            ErrorMessage = T("error.recycle", leftover.Path, outcome.FailureReason ?? "");
            return;
        }
        Recycled.Record(Host.Store, [leftover.Path], detail: leftover.SizeText);
        Leftovers.Remove(leftover);
        Changed();
        Say(() => T("status.recycled", leftover.Name));
    }

    protected override void CommandsChanged()
    {
        OpenCommand.RaiseCanExecuteChanged();
        KeepCommand.RaiseCanExecuteChanged();
        RecycleCommand.RaiseCanExecuteChanged();
        ForgetKeptCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(EmptyText));
    }

    protected override void LanguageChanged()
    {
        foreach (var leftover in Leftovers)
            leftover.Reread();
    }

    private void Save()
    {
        try
        {
            Host.SaveSettings(_settings);
        }
        catch (Exception ex)
        {
            Host.Log($"Could not save Burrow settings: {ex.Message}");
        }
    }
}
