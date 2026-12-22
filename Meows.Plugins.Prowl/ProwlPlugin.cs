using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Prowl.ViewModels;
using Meows.Plugins.Prowl.Views;

namespace Meows.Plugins.Prowl;

public sealed class ProwlPlugin : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key and the activation record.</summary>
    public string Id => "meows.prowl";

    public string DisplayName => "Prowl";

    public string PlainName => "prowl.name.plain";

    public string Description => "prowl.description";

    public string Icon => "📡";

    public string Category => "group.everyday";

    public PluginTopics Topics => PluginTopics.Developer;

    public Control CreateView(IMeowsHost host) => new ProwlView
    {
        DataContext = new ProwlViewModel(host),
    };
}
