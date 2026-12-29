using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Tongue.ViewModels;
using Meows.Plugins.Tongue.Views;

namespace Meows.Plugins.Tongue;

public sealed class TonguePlugin : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key and the activation record.</summary>
    public string Id => "meows.tongue";

    public string DisplayName => "Tongue";

    public string PlainName => "tongue.name.plain";

    public string Description => "tongue.description";

    public string Icon => "👅";

    public string Category => "group.everyday";

    public PluginTopics Topics => PluginTopics.Everyday | PluginTopics.Files;

    public Control CreateView(IMeowsHost host) => new TongueView
    {
        DataContext = new TongueViewModel(host),
    };
}
