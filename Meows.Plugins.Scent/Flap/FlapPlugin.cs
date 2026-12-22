using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Scent.ViewModels;
using Meows.Plugins.Scent.Views;

namespace Meows.Plugins.Flap;

/// <summary>A page of Scent: everything that starts by itself when Windows does.</summary>
internal sealed class FlapPlugin : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key.</summary>
    public string Id => "meows.flap";

    public string DisplayName => "Flap";

    public string PlainName => "flap.name.plain";

    public string Description => "flap.description";

    public string Icon => "🚪";

    public string Category => "group.disk";

    public PluginTopics Topics => PluginTopics.Everyday;

    public IReadOnlyList<RecordedKind> Records => [new("switched", "flap.records.switched")];

    public Control CreateView(IMeowsHost host) => new FlapView
    {
        DataContext = new FlapViewModel(host),
    };
}
