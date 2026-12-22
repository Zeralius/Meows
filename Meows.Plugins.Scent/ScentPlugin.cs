using Avalonia.Controls;
using Meows.Disk;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Burrow;
using Meows.Plugins.Flap;
using Meows.Plugins.Scent.ViewModels;
using Meows.Plugins.Scent.Views;

namespace Meows.Plugins.Scent;

/// <summary>
/// Programs, in three pages: what is installed, with what it costs and what has an update; what
/// programs that are gone left behind (Burrow); and what starts with Windows (Flap).
/// </summary>
public sealed class ScentPlugin() : PagedPlugin(new InstalledPage(), new BurrowPlugin(), new FlapPlugin())
{
    public override string PlainName => "scent.name.plain";

    public override string Description => "scent.description";
}

/// <summary>The first page: the installed programs.</summary>
internal sealed class InstalledPage : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key and the activation record.</summary>
    public string Id => "meows.scent";

    public string DisplayName => "Scent";

    public string PlainName => "scent.page.plain";

    public string Description => "scent.page.description";

    public string Icon => "👃";

    public string Category => "group.disk";

    public PluginTopics Topics => PluginTopics.Files | PluginTopics.Everyday;

    public IReadOnlyList<RecordedKind> Records =>
    [
        new("updated", "scent.records.updated"),
        new("uninstalling", "scent.records.uninstalling"),
    ];

    public Control CreateView(IMeowsHost host) => new ScentView
    {
        DataContext = new ScentViewModel(host),
    };
}
