using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Portion.ViewModels;
using Meows.Plugins.Portion.Views;

namespace Meows.Plugins.Portion;

/// <summary>A page of Telegram Poster since 6.3.0, under its own id for its settings; not a plugin of its own.</summary>
internal sealed class PortionPlugin : IMeowsPlugin
{
    public string Id => "meows.portion";

    public string DisplayName => "Portion";

    public string PlainName => "portion.name.plain";

    public string Description => "portion.description";

    public string? Icon => "⚖️";

    public string Category => "group.bot";

    public PluginTopics Topics => PluginTopics.Social;

    /// <summary>A rule's "weigh the queues now".</summary>
    public const string CheckAction = "check";

    public IReadOnlyList<PluginAction> Actions =>
    [
        new(CheckAction, "portion.action.check", "portion.action.check.hint"),
    ];

    public IReadOnlyList<RecordedKind> Records =>
    [
        new("shrunk", "portion.records.shrunk"),
        new("held", "portion.records.held"),
        new("renamed", "portion.records.renamed"),
    ];

    public Control CreateView(IMeowsHost host) => new PortionView
    {
        DataContext = new PortionViewModel(host),
    };
}
