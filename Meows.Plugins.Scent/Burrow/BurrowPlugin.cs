using Avalonia.Controls;
using Meows.Disk;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Scent.ViewModels;
using Meows.Plugins.Scent.Views;

namespace Meows.Plugins.Burrow;

/// <summary>A page of Scent: the folders programs that are gone left in AppData and ProgramData.</summary>
internal sealed class BurrowPlugin : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key.</summary>
    public string Id => "meows.burrow";

    public string DisplayName => "Burrow";

    public string PlainName => "burrow.name.plain";

    public string Description => "burrow.description";

    public string Icon => "🕳";

    public string Category => "group.disk";

    public PluginTopics Topics => PluginTopics.Files;

    public IReadOnlyList<RecordedKind> Records => [new(Recycled.Kind, "burrow.records.recycled")];

    public Control CreateView(IMeowsHost host) => new BurrowView
    {
        DataContext = new BurrowViewModel(host),
    };
}
