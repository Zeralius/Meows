using System.Collections.ObjectModel;
using System.Diagnostics;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Scent.Services;

namespace Meows.Plugins.Scent.ViewModels;

public sealed class StartupViewModel(StartupEntry entry, Maker maker) : ObservableObject
{
    public StartupEntry Entry { get; } = entry;

    public Maker Maker { get; } = maker;

    public string Name => Entry.Name;

    public string Command => Entry.Command;

    public bool IsOff => !Entry.IsOn;

    public string StateText => MeowsText.Current[Entry.IsOn ? "flap.on" : "flap.off"];

    /// <summary>Nobody Windows can vouch for made it. A file that is not there at all counts too.</summary>
    public bool IsUnsigned => Maker.Signed != Signed.Yes;

    public string MakerText => Entry.Program is null ? MeowsText.Current["flap.maker.missing"] : Maker switch
    {
        { Signed: Signed.Yes, Name: var name } => name ?? "",
        { Signed: Signed.Broken } => MeowsText.Current["flap.maker.broken"],
        { Name: { } claimed } => MeowsText.Current.Format("flap.maker.claims", claimed),
        _ => MeowsText.Current["flap.maker.unsigned"],
    };

    public string KindText => MeowsText.Current[Entry.Kind switch
    {
        StartupKind.User => "flap.kind.user",
        StartupKind.Machine => "flap.kind.machine",
        StartupKind.UserFolder => "flap.kind.userfolder",
        StartupKind.CommonFolder => "flap.kind.commonfolder",
        StartupKind.Task => "flap.kind.task",
        _ => "flap.kind.service",
    }];

    internal void Reread() => OnEverythingChanged();
}

/// <summary>
/// Everything that starts with Windows in one list, what nobody signed first. What is this
/// user's own can be switched off and on again the way Task Manager does it; for the rest it
/// opens the place in Windows where an administrator can.
/// </summary>
public sealed class FlapViewModel : LookingViewModel, ISearchable
{
    private readonly Action<StartupEntry, bool> _switch;
    private StartupViewModel? _selected;

    public FlapViewModel(IMeowsHost host) : this(host, Startup.Switch)
    {
    }

    /// <summary>With the switching done elsewhere, so a test never touches what starts with this PC.</summary>
    public FlapViewModel(IMeowsHost host, Action<StartupEntry, bool> switcher) : base(host, "flap")
    {
        _switch = switcher;
        SwitchCommand = new RelayCommand(Switch, () => Selected?.Entry.CanSwitch == true && !IsLooking);
        RevealCommand = new RelayCommand(Reveal, () => Selected?.Entry.Program is not null);
        WindowsCommand = new RelayCommand(OpenWindows, () => Selected is not null);
    }

    public ObservableCollection<StartupViewModel> Entries { get; } = [];

    public RelayCommand SwitchCommand { get; }

    public RelayCommand RevealCommand { get; }

    public RelayCommand WindowsCommand { get; }

    public StartupViewModel? Selected
    {
        get => _selected;
        set
        {
            if (!SetField(ref _selected, value))
                return;
            CommandsChanged();
            OnPropertyChanged(nameof(SwitchText));
            OnPropertyChanged(nameof(SelectedNote));
        }
    }

    public string SwitchText => T(Selected?.IsOff == true ? "switch.on" : "switch.off");

    public string SelectedNote => Selected is null ? T("note.none") : Selected.Entry.CanSwitch ? T("note.own") : T("note.admin");

    public string Summary => Entries.Count == 0 ? "" : T("summary", Entries.Count(e => !e.IsOff), Entries.Count(e => e.IsOff), Entries.Count(e => e.IsUnsigned));

    public bool IsEmpty => Entries.Count == 0;

    public string EmptyText => T(HasLooked && !IsLooking ? "empty.none" : "empty");

    protected override async Task LookAsync(IBackgroundContext context)
    {
        var failed = new List<string>();
        var found = await Task.Run(() => Startup.Read(failed.Add)
            .Select(e =>
            {
                context.Token.ThrowIfCancellationRequested();
                context.Report(e.Name);
                return (e, e.Program is null ? new Maker(Signed.No, null) : Signature.Of(e.Program));
            })
            .ToList(), context.Token);
        await Ui(() =>
        {
            Show(found);
            if (failed.Count > 0)
                ErrorMessage = T("error.places", string.Join(" · ", failed));
            var at = DateTime.Now;
            Say(() => T("status.looked", at.ToString("t")));
        });
    }

    public void Show(IReadOnlyList<(StartupEntry Entry, Maker Maker)> found)
    {
        var keep = Selected?.Entry is { } was ? (was.Kind, was.Key) : ((StartupKind, string)?)null;
        Entries.Clear();
        foreach (var row in found.Select(f => new StartupViewModel(f.Entry, f.Maker))
                     .OrderBy(r => r.IsOff).ThenByDescending(r => r.IsUnsigned).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
            Entries.Add(row);
        Selected = keep is null ? null : Entries.FirstOrDefault(e => (e.Entry.Kind, e.Entry.Key) == keep);
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void Switch()
    {
        if (Selected is not { Entry.CanSwitch: true } row)
            return;
        var on = row.IsOff;
        try
        {
            _switch(row.Entry, on);
        }
        catch (Exception ex)
        {
            ErrorMessage = T("error.switch", row.Name, ex.Message);
            return;
        }
        ErrorMessage = null;
        Host.Store.Record("switched", row.Name, T(on ? "switched.on" : "switched.off", row.Name));
        Show([.. Entries.Select(e => (e == row ? e.Entry with { IsOn = on } : e.Entry, e.Maker))]);
        Say(() => T(on ? "switched.on" : "switched.off", row.Name));
    }

    private void Reveal()
    {
        try
        {
            if (Selected?.Entry.Program is { } program)
                Explorer.Reveal(program);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    /// <summary>Where Windows itself switches this kind: its services, its tasks, or its list of startup apps.</summary>
    private void OpenWindows()
    {
        try
        {
            var console = Selected?.Entry.Kind switch
            {
                StartupKind.Service => "services.msc",
                StartupKind.Task => "taskschd.msc",
                _ => null,
            };
            if (console is null)
                Explorer.Open("ms-settings:startupapps");
            else
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mmc.exe"),
                    Path.Combine(Environment.SystemDirectory, console)) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    protected override void CommandsChanged()
    {
        SwitchCommand.RaiseCanExecuteChanged();
        RevealCommand.RaiseCanExecuteChanged();
        WindowsCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(EmptyText));
    }

    protected override void LanguageChanged()
    {
        foreach (var entry in Entries)
            entry.Reread();
    }

    public IReadOnlyList<SearchHit> Search(string query, int limit)
    {
        var words = SearchWords.Split(query);
        return [.. Entries.Where(e => SearchWords.Match(words, e.Name)).Take(limit).Select(e => new SearchHit(e.Name, e.KindText, () => Selected = e))];
    }
}
