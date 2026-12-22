using Avalonia.Controls;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Basket;
using Meows.Plugins.Collar.ViewModels;
using Meows.Plugins.Collar.Views;
using Meows.Plugins.Naptime;

namespace Meows.Plugins.Collar;

/// <summary>
/// The planner, in three pages: the dates that matter, as Collar has always kept them; the task
/// board (Basket until 6.3.0); and the habits (Naptime until 6.3.0). Three tabs that all asked
/// "what is there to do?" are one now. Collar keeps its id, so its settings and history carry
/// straight on; the other two read theirs from folders of their own under Collar's.
/// </summary>
public sealed class CollarPlugin() : PagedPlugin(new DatesPage(), new BasketPlugin(), new NaptimePlugin())
{
    /// <summary>A handoff Collar sends itself: show this entry. The note carries the entry's id.</summary>
    public const string ShowVerb = "collar.show";

    /// <summary>A rule's "put it on the list", for today.</summary>
    public const string RemindToday = "remind";

    /// <summary>The same, a week out: for things that want looking at, not today.</summary>
    public const string RemindWeek = "remind-week";

    public override string PlainName => "collar.name.plain";

    public override string Description => "collar.description";
}

/// <summary>The first page: the dates and the paper behind them.</summary>
internal sealed class DatesPage : IMeowsPlugin
{
    public string Id => "meows.collar";

    public string DisplayName => "Collar";

    public string PlainName => "collar.page.plain";

    public string Description => "collar.page.description";

    public string Icon => "🏷";

    public string Category => "group.everyday";

    public PluginTopics Topics => PluginTopics.Everyday;

    public IReadOnlyList<PluginAction> Actions =>
    [
        new(CollarPlugin.RemindToday, "collar.action.today", "collar.action.today.hint"),
        new(CollarPlugin.RemindWeek, "collar.action.week", "collar.action.week.hint"),
    ];

    public IReadOnlyList<RecordedKind> Records =>
    [
        new("handled", "collar.records.handled"),
        new("snoozed", "collar.records.snoozed"),
    ];

    public Control CreateView(IMeowsHost host) => new CollarView
    {
        DataContext = new CollarViewModel(host),
    };

    /// <summary>
    /// The dates are in the settings file, so Ctrl+K can reach them while Collar is off: the
    /// same matching as when it is on, and a hit switches Collar on and selects the entry by
    /// handing it to itself.
    /// </summary>
    public ISearchable? WhileOff(IMeowsDormantHost host)
    {
        var settings = host.LoadSettings<CollarSettings>();
        return settings is null || settings.Entries.Count == 0 ? null : new SleepingCollar(host, settings.Entries);
    }

    /// <summary>The dates are in the settings file, so the Home line needs nothing else.</summary>
    public Glance? GlanceWhileOff(IMeowsDormantHost host) =>
        host.LoadSettings<CollarSettings>() is { } settings
            ? CollarViewModel.GlanceOf(settings.Entries, settings.LeadDays, DateTime.Today, host.Text)
            : null;

    private sealed class SleepingCollar(IMeowsDormantHost host, IReadOnlyList<Services.CollarEntry> entries) : ISearchable
    {
        public IReadOnlyList<SearchHit> Search(string query, int limit)
        {
            var words = SearchWords.Split(query);
            var hits = new List<SearchHit>();
            foreach (var entry in entries)
            {
                if (hits.Count >= limit)
                    break;
                var kind = host.Text[Services.Dates.Describe(entry.Kind)];
                var file = entry.File is { } path ? System.IO.Path.GetFileName(path) : null;
                if (!SearchWords.Match(words, entry.Title, kind, file))
                    continue;

                var id = entry.Id;
                var shown = entry.Title.Trim().Length > 0 ? entry.Title.Trim() : kind;
                hits.Add(new SearchHit(shown, $"{kind} · {entry.Due:d}",
                    () => host.Handoff.Send(host.PluginId, new Handoff(CollarPlugin.ShowVerb, [], id))));
            }
            return hits;
        }
    }
}
