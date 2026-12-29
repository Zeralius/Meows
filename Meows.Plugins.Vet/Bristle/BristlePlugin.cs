using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Bristle.Services;
using Meows.Plugins.Bristle.ViewModels;
using Meows.Plugins.Bristle.Views;

namespace Meows.Plugins.Bristle;

/// <summary>A page of Vet: what each disk says about its own health, and whether it is getting worse.</summary>
internal sealed class BristlePlugin : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key.</summary>
    public string Id => "meows.bristle";

    public string DisplayName => "Bristle";

    public string PlainName => "bristle.name.plain";

    public string Description => "bristle.description";

    public string Icon => "🦔";

    public string Category => "group.disk";

    public PluginTopics Topics => PluginTopics.Files;

    public IReadOnlyList<RecordedKind> Records => [new("worse", "bristle.records.worse")];

    /// <summary>From the last reading kept. No disk is touched for it.</summary>
    public Glance? GlanceWhileOff(IMeowsDormantHost host) => BristleViewModel.GlanceOf(History.Load(host.DataDirectory), host.Text);

    public Control CreateView(IMeowsHost host) => new BristleView
    {
        DataContext = new BristleViewModel(host),
    };
}
