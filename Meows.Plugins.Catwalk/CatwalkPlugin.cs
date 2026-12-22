using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Catwalk.ViewModels;
using Meows.Plugins.Catwalk.Views;

namespace Meows.Plugins.Catwalk;

public sealed class CatwalkPlugin : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key and the activation record.</summary>
    public string Id => "meows.catwalk";

    public string DisplayName => "Catwalk";

    public string PlainName => "catwalk.name.plain";

    public string Description => "catwalk.description";

    public string Icon => "🎬";

    public string Category => "group.everyday";

    public PluginTopics Topics => PluginTopics.Developer;

    public Control CreateView(IMeowsHost host) => new CatwalkView
    {
        DataContext = new CatwalkViewModel(host),
    };
}
