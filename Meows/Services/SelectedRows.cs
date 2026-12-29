using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Meows.Services;

/// <summary>
/// Quiet text on a selected row. A row's title takes the colour made for the selection, but a line
/// that names the muted colour keeps it, and in a scheme whose selection is dark on a light window
/// that is dark on dark. So where the muted colour would not read, the row hands everything inside
/// it the selection's own text colour under the muted one's name.
/// </summary>
public static class SelectedRows
{
    private const string Quiet = "MeowsTextMuted";

    private static readonly List<WeakReference<ListBoxItem>> Rows = [];
    private static bool _watching;

    /// <summary>Once per process, before the first window.</summary>
    public static void Watch()
    {
        if (_watching)
            return;
        _watching = true;
        ListBoxItem.IsSelectedProperty.Changed.AddClassHandler<ListBoxItem>((row, _) =>
        {
            Rows.RemoveAll(r => !r.TryGetTarget(out var held) || held == row);
            if (row.IsSelected)
                Rows.Add(new WeakReference<ListBoxItem>(row));
            Colour(row);
        });
    }

    /// <summary>After the colours changed under rows that were already selected.</summary>
    public static void Again()
    {
        foreach (var held in Rows.ToList())
        {
            if (held.TryGetTarget(out var row))
                Colour(row);
        }
    }

    private static void Colour(ListBoxItem row)
    {
        row.Resources.Remove(Quiet);
        if (!row.IsSelected || Of(row, Quiet) is not { } quiet || Of(row, "MeowsSelection") is not { } behind ||
            Of(row, "MeowsSelectionText") is not { } text)
            return;
        if (Appearance.Contrast(quiet.ToString(), behind.ToString()) < 4.5)
            row.Resources[Quiet] = new SolidColorBrush(text);
    }

    private static Color? Of(ListBoxItem row, string key) =>
        Application.Current is { } app && app.TryGetResource(key, row.ActualThemeVariant, out var found) && found is ISolidColorBrush brush
            ? brush.Color
            : null;
}
