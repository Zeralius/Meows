using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Stash.ViewModels;
using Meows.Plugins.Stash.Views;

namespace Meows.Plugins.Stash;

/// <summary>
/// The asset library: every model, sound, font and texture in a collected folder, searched by its
/// index, inside the archives too, with what the catalogue says about its licence beside it, and
/// a way to put the ones wanted into a project with the licence line written.
/// </summary>
public sealed class StashPlugin : IMeowsPlugin
{
    /// <summary>Stable forever. It is the settings key and the activation record.</summary>
    public string Id => "meows.stash";

    public string DisplayName => "Stash";

    public string PlainName => "stash.name.plain";

    public string Description => "stash.description";

    public string Icon => "🧶";

    public string Category => "group.disk";

    public PluginTopics Topics => PluginTopics.Files | PluginTopics.Developer | PluginTopics.Gaming;

    public IReadOnlyList<RecordedKind> Records =>
    [
        new("copied", "stash.records.copied"),
    ];

    public Control CreateView(IMeowsHost host) => new StashView
    {
        DataContext = new StashViewModel(host),
    };
}
