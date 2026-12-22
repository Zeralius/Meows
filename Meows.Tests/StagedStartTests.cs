using System.Net;
using Avalonia.Headless.XUnit;
using Meows.Plugins;
using Meows.Plugins.Abstractions;
using Meows.Services;
using Meows.ViewModels;

namespace Meows.Tests;

/// <summary>
/// The window first, the plugins after it. What matters is that a start interrupted anywhere,
/// by a switch flicked, a persona picked or Meows quitting, never leaves off what was on.
/// </summary>
public sealed class StagedStartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meows-staged-" + Guid.NewGuid().ToString("N")[..10]);
    private ShellSettings _settings = null!;
    private BackgroundTaskService? _background;

    public void Dispose()
    {
        ShellRest.WaitFor(_background);
        TestStrings.Install();
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    private sealed class NoInternet : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>A shell over a folder holding PATH, git and dates, with the first two on last time.</summary>
    private MainWindowViewModel Build()
    {
        var plugins = Path.Combine(_root, "installed");
        foreach (var name in new[] { "Trail", "Cattery", "Collar" })
        {
            var folder = Path.Combine(plugins, "Meows.Plugins." + name);
            Directory.CreateDirectory(folder);
            foreach (var dll in new[] { $"Meows.Plugins.{name}.dll", "Meows.Disk.dll" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, dll), Path.Combine(folder, dll));
        }

        var log = new ShellLog(Path.Combine(_root, "meows.log"));
        _settings = new ShellSettings(_root, Path.Combine(_root, "no-mews"));
        _settings.SaveActivatedPlugins(["meows.trail", "meows.cattery"]);
        var text = TestStrings.Load();
        MeowsText.Use(text);
        var notifications = new NotificationCenter();
        var model = new MainWindowViewModel(new PluginCatalog(log, [plugins]), _settings, log, notifications,
            _background = new BackgroundTaskService(notifications, log), text, _settings.LoadPreferences(),
            new MeowsStore(_root, _ => { }), new PluginUpdates("0.0.0-test", new HttpClient(new NoInternet())));
        model.Initialize(pluginsLater: true);
        return model;
    }

    private static string[] On(MainWindowViewModel model) => [.. model.Plugins.Where(p => p.IsActivated).Select(p => p.Id).Order()];

    [AvaloniaFact]
    public async Task The_shell_is_there_before_any_plugin_and_Home_stays_in_front()
    {
        var model = Build();
        Assert.True(model.IsStarting);
        Assert.Empty(model.Plugins);
        Assert.Equal("shell.tab.home", model.SelectedTab!.Key);

        await model.StartPluginsAsync();

        Assert.False(model.IsStarting);
        Assert.Equal(["meows.cattery", "meows.trail"], On(model));
        Assert.Equal("shell.tab.home", model.SelectedTab!.Key);
        model.Shutdown();
    }

    [AvaloniaFact]
    public async Task A_plugin_switched_on_halfway_keeps_the_ones_still_waiting()
    {
        var model = Build();
        var switched = false;
        model.Tabs.CollectionChanged += (_, _) =>
        {
            // As the first of the two opens, the person switches a third on by hand.
            if (switched || !model.Tabs.Any(t => t.IsPlugin))
                return;
            switched = true;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                model.Plugins.Single(p => p.Id == "meows.collar").IsActivated = true;
                Assert.Equal(["meows.cattery", "meows.collar", "meows.trail"], _settings.LoadActivatedPlugins().Order());
            }, Avalonia.Threading.DispatcherPriority.Send);
        };

        await model.StartPluginsAsync();

        Assert.True(switched);
        Assert.Equal(["meows.cattery", "meows.collar", "meows.trail"], On(model));
        model.Shutdown();
    }

    [AvaloniaFact]
    public async Task Quitting_during_a_start_forgets_nothing_and_opens_nothing_more()
    {
        var model = Build();
        var start = model.StartPluginsAsync();
        model.Shutdown();
        await start;

        Assert.Empty(On(model));
        Assert.Equal(["meows.cattery", "meows.trail"], _settings.LoadActivatedPlugins().Order());
    }

    [AvaloniaFact]
    public async Task A_persona_picked_before_the_plugins_are_found_is_applied_once_they_are()
    {
        var model = Build();
        model.SelectedPersonaName = "Developer";
        Assert.Equal(["meows.cattery", "meows.trail"], _settings.LoadActivatedPlugins().Order());

        await model.StartPluginsAsync();

        // Of Developer's plugins only these two are installed here.
        Assert.Equal(["meows.cattery", "meows.trail"], On(model));
        model.Shutdown();
    }
}
