using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Meows.Plugins;
using Meows.Plugins.Abstractions;
using Meows.Services;
using Meows.ViewModels;
using Meows.Views;

namespace Meows;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ListItemNames.Register();
    }

    private TrayPresence? _tray;

    /// <summary>
    /// Starts Meows again: a new process told to wait until this one has gone, so it can claim
    /// being the one Meows, and then this one quits the way the tray's Quit does.
    /// </summary>
    public static void Restart()
    {
        if (Current is not App { _tray: { } tray } || Environment.ProcessPath is not { } exe)
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                ArgumentList = { "--after", Environment.ProcessId.ToString() },
                UseShellExecute = false,
            });
        }
        catch (Exception)
        {
            return;
        }
        tray.Quit();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = new ShellSettings();
            // Where the settings are, for code that cannot be handed a host: Meows.Bot.Core's
            // shared bot folder lives beside them, and a portable Meows must not leave bot.json
            // in the profile. An environment variable crosses the plugin load contexts; a
            // static on a shared library would not, since each plugin carries its own copy.
            Environment.SetEnvironmentVariable(ShellSettings.RootVariable, settings.Root);
            var log = new ShellLog(Path.Combine(settings.Root, "meows.log"));
            settings.Report = message => log.Write("settings", message);

            if (settings.StartupNote is { } note)
                log.Write("settings", note);

            // A settings bundle imported last run is read in now, before anything has a settings
            // file or the history open: read in while Meows ran, the running app wrote over it.
            var imported = SettingsBundle.ApplyPending(settings.Root, MainWindowViewModel.AppVersionText);
            if (imported is not null)
                log.Write("settings", imported.Ok
                    ? $"Read in the staged bundle: {imported.Files} file(s), {imported.Skipped} skipped, " +
                      $"{imported.RulesSwitchedOff} new rule(s) switched off, previous settings in {imported.BackupPath}"
                    : $"The staged bundle could not be read in: {imported.Error}",
                    imported.Ok ? LogLevel.Info : LogLevel.Warning);

            // Both of these before the first control exists. The theme has to be right on the
            // first frame rather than flashing dark and correcting itself, and the strings have
            // to be there before anything asks for one.
            var preferences = settings.LoadPreferences();
            RequestedThemeVariant = Appearance.VariantFor(preferences.Theme);
            Appearance.ApplyScheme(preferences);

            var text = new Translations(message => log.Write("strings", message));
            text.Add(typeof(App).Assembly);
            text.Use(preferences.Language);
            MeowsText.Use(text);

            var notifications = new NotificationCenter();
            if (imported is not null)
                notifications.Post("meows.shell", imported.Ok ? NotificationSeverity.Info : NotificationSeverity.Warning,
                    text[imported.Ok ? "settings.bundle.arrived" : "settings.bundle.failed.title"],
                    imported.Ok
                        ? text.Format(imported.RulesSwitchedOff > 0 ? "settings.bundle.arrived.rules" : "settings.bundle.arrived.text",
                            imported.Files, Path.GetFileName(imported.BackupPath), imported.RulesSwitchedOff)
                        : text.Format("settings.bundle.failed", imported.Error), action: null);
            var background = new BackgroundTaskService(notifications, log);
            var catalog = new PluginCatalog(log);
            var store = new MeowsStore(settings.Root, message => log.Write("store", message));
            var viewModel = new MainWindowViewModel(
                catalog, settings, log, notifications, background, text, preferences, store);

            viewModel.Initialize(pluginsLater: true);

            // The history rule, once now and daily from here on. Reads the preference each time,
            // so a change on the Settings tab takes effect at the next pass without a restart.
            var keeper = new HistoryKeeper(store, () => preferences.HistoryKeepDays, log, background, text);
            keeper.Apply();
            desktop.ShutdownRequested += (_, _) => keeper.Dispose();

            // Meows lives in the tray from here on. The window is a view of it, opened on demand,
            // and closing the window hides it unless the Settings tab says a close is a quit. Started
            // with --tray, as the login entry does when asked, there is no window until it is wanted.
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var tray = _tray = new TrayPresence(
                desktop,
                () => new MainWindow { DataContext = viewModel },
                preferences,
                notifications,
                text,
                viewModel.Shutdown,
                background);

            desktop.ShutdownRequested += (_, _) => tray.Dispose();

            // Saying it outside the window: an event becomes a Windows notification while the
            // window is not in front, and so does a condition when it is new or its words change.
            // A state true all week says so once rather than every pass (ToastRule). The surface
            // is decided once, here.
            var surface = Toasts.Prepare(ShellSettings.IsPortable, message => log.Write("toast", message));
            log.Write("toast", $"Saying it outside the window as: {surface}");
            var buttons = new ToastButtons();
            notifications.Posted += item => SayOutside(item, null);
            notifications.ConditionSet += SayOutside;

            void SayOutside(NotificationItem item, NotificationItem? replaced)
            {
                if (!preferences.SayOutside || tray.IsWindowActive || !ToastRule.ShouldSay(item, replaced, preferences.SayOutsideOnlyTrouble))
                    return;
                var pressable = item.Actions
                    .Select(action => (action.Label, buttons.Remember(() =>
                    {
                        action.Invoke();
                        if (action.DismissesAfter)
                            notifications.Dismiss(item);
                    })))
                    .ToList();
                Toasts.Show($"{item.SourceName} · {item.Title}", item.Message,
                    item.Severity >= Meows.Plugins.Abstractions.NotificationSeverity.Warning,
                    message => log.Write("toast", message), pressable);
            }

            // The weekly recap: checked hourly, posted once a week from the week's history. The
            // first week only starts the clock, since a recap of the week before is a recap of nothing.
            if (preferences.LastRecapUtc is null)
            {
                preferences.LastRecapUtc = DateTime.UtcNow;
                settings.SavePreferences(preferences);
            }
            background.ScheduleForShell(text["recap.task"], TimeSpan.FromHours(1), _ =>
            {
                var now = DateTime.UtcNow;
                if (preferences.WeeklyRecap && WeeklyRecap.IsDue(preferences.LastRecapUtc, now))
                {
                    var recap = WeeklyRecap.Of(store.Between(now - WeeklyRecap.Week, now), now - WeeklyRecap.Week, now);
                    preferences.LastRecapUtc = now;
                    settings.SavePreferences(preferences);
                    notifications.Post("Meows", Meows.Plugins.Abstractions.NotificationSeverity.Info,
                        text["recap.title"], WeeklyRecap.Summary(recap, text), []);
                }
                return Task.CompletedTask;
            }, runImmediately: true);

            // A second Meows started while this one runs: its arguments arrive here, and the
            // window comes up unless that start only wanted the tray.
            Program.Instance?.Listen(args => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                log.Write("shell", "Another start asked for the running Meows" +
                    (args.Length == 0 ? "." : ": " + string.Join(' ', args)));
                // A toast's button: pressed here, without bringing the window up for it.
                if (args.Count(buttons.Press) > 0)
                    return;
                if (!args.Contains(StartWithWindows.TrayArgument, StringComparer.OrdinalIgnoreCase))
                    tray.Show();
            }));
            desktop.ShutdownRequested += (_, _) => Program.Instance?.Dispose();

            var startHidden = desktop.Args?.Contains(StartWithWindows.TrayArgument, StringComparer.OrdinalIgnoreCase) == true;
            if (!startHidden)
                tray.Show();

            // The window first, then the plugins, one at a time behind it. Posted rather than
            // called, so the first frame is drawn before anything is loaded.
            Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = viewModel.StartPluginsAsync(),
                Avalonia.Threading.DispatcherPriority.Background);
        }

        base.OnFrameworkInitializationCompleted();
    }
}
