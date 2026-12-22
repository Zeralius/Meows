using System.Text.RegularExpressions;

namespace Meows.Plugins.Stash.Services;

/// <summary>
/// Whether something may go into a project. The order matters: a pack with two marks is what the
/// stricter one says.
/// </summary>
public enum Standing
{
    /// <summary>Licence checked.</summary>
    Usable = 0,

    /// <summary>The catalogue says to check first.</summary>
    CheckFirst = 1,

    /// <summary>The catalogue does not mention it, which is not a yes.</summary>
    Unlisted = 2,

    /// <summary>Not for a project at all.</summary>
    Never = 3,
}

/// <summary>What the catalogue says about one pack.</summary>
public sealed record Pack(string Name, string Prefix, string Licence, string Credit, Standing Standing)
{
    public static Pack Unlisted { get; } = new("", "", "", "", Standing.Unlisted);
}

/// <summary>
/// <c>_CATALOG.md</c> as rules: markdown tables whose header has a Path and a Status, each row a
/// pack with its folder in backticks and a mark for whether it may be used. The longest folder
/// that a file is under decides. A file under none is <see cref="Standing.Unlisted"/>, never
/// quietly fine.
/// </summary>
public sealed partial class Catalogue
{
    private readonly List<Pack> _packs;
    private readonly List<string> _private;

    private Catalogue(List<Pack> packs, List<string> hidden)
    {
        _packs = [.. packs.OrderByDescending(p => p.Prefix.Length)];
        _private = hidden;
    }

    public static Catalogue Empty { get; } = new([], []);

    public IReadOnlyList<Pack> Packs => _packs;

    /// <summary>Folders whose line in the catalogue's folder map begins with "Private". They are left out of every search.</summary>
    public IReadOnlyList<string> PrivateFolders => _private;

    public static Catalogue Parse(string markdown)
    {
        var packs = new List<Pack>();
        var hidden = new List<string>();
        string[]? header = null;

        foreach (var raw in markdown.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith('|'))
            {
                header = null;
                continue;
            }

            var cells = Table.Cells(line);
            if (header is null)
            {
                header = cells;
                continue;
            }
            if (Table.IsRule(cells))
                continue;

            var path = Table.Column(header, "path");
            var status = Table.Column(header, "status");
            if (path >= 0 && status >= 0 && cells.Length > Math.Max(path, status))
            {
                var licence = Table.Column(header, "licen");
                var credit = Table.Column(header, "credit");
                var name = Table.Column(header, "pack", "item");
                foreach (var prefix in Prefixes(cells[path]))
                    packs.Add(new Pack(
                        Plain(At(cells, name)),
                        prefix,
                        Plain(At(cells, licence)),
                        Plain(At(cells, credit)),
                        StandingOf(cells[status])));
            }
            else if (Table.Column(header, "folder") == 0 && cells.Length > 1 &&
                     cells[1].StartsWith("private", StringComparison.OrdinalIgnoreCase))
            {
                hidden.AddRange(Prefixes(cells[0]));
            }
        }

        return new Catalogue(packs, hidden);
    }

    private static string At(string[] cells, int index) => index >= 0 && index < cells.Length ? cells[index] : "";

    /// <summary>
    /// The folders in one cell. A second one is often written short, "`Photos/Pexels`, `Pixabay`",
    /// and then sits beside the first; one with a placeholder counts up to it; one with an
    /// ellipsis says too little to go by.
    /// </summary>
    private static IEnumerable<string> Prefixes(string cell)
    {
        string? first = null;
        foreach (Match match in Backticked().Matches(cell))
        {
            var folder = match.Groups[1].Value.Replace('\\', '/').Trim();
            if (folder.Contains('…') || folder.Contains("..."))
                continue;
            if (folder.IndexOf('<') is >= 0 and var placeholder)
                folder = folder[..placeholder];
            folder = folder.Trim('/');
            if (folder.Length == 0)
                continue;

            if (first is null)
                first = folder;
            else if (!folder.Contains('/') && first.LastIndexOf('/') is > 0 and var up)
                folder = first[..up] + "/" + folder;
            yield return folder + "/";
        }
    }

    private static Standing StandingOf(string cell) =>
        cell.Contains('⛔') ? Standing.Never
        : cell.Contains('⚠') ? Standing.CheckFirst
        : cell.Contains('✅') ? Standing.Usable
        : Standing.CheckFirst;

    /// <summary>A cell without its markdown: bold, code marks, and a link as its words.</summary>
    private static string Plain(string cell) =>
        Link().Replace(cell, "$1").Replace("**", "").Replace("`", "").Trim();

    /// <summary>What no search shows: what the catalogue calls private, and a list of testers, who are people, wherever it lies.</summary>
    public bool IsPrivate(string path) =>
        path.Contains("/Testers/", StringComparison.OrdinalIgnoreCase) || _private.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What may be done with a file, by its path in the library. Two folders carry their answer in
    /// their name whatever the tables say: one marked DO NOT USE or for personal use is never for
    /// a project, and one marked unconfirmed is at best to be checked.
    /// </summary>
    public Pack For(string path)
    {
        var pack = _packs.FirstOrDefault(p => path.StartsWith(p.Prefix, StringComparison.OrdinalIgnoreCase)) ?? Pack.Unlisted;
        var slash = path.IndexOf('/');
        var top = slash < 0 ? path : path[..slash];
        if (top.Contains("DO NOT USE", StringComparison.OrdinalIgnoreCase) || top.Contains("personal use", StringComparison.OrdinalIgnoreCase))
            return pack with { Standing = Standing.Never };
        if (top.Contains("unconfirmed", StringComparison.OrdinalIgnoreCase) && pack.Standing < Standing.CheckFirst)
            return pack with { Standing = Standing.CheckFirst };
        return pack;
    }

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex Backticked();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Link();
}

/// <summary>Just enough of a markdown table, for reading the catalogue and writing the register.</summary>
public static class Table
{
    /// <summary>The cells of one row, a <c>\|</c> inside one left alone.</summary>
    public static string[] Cells(string row)
    {
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        var text = row.Trim();
        for (var i = text.StartsWith('|') ? 1 : 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '|')
            {
                cell.Append('|');
                i++;
            }
            else if (text[i] == '|')
            {
                cells.Add(cell.ToString().Trim());
                cell.Clear();
            }
            else
            {
                cell.Append(text[i]);
            }
        }
        if (cell.ToString().Trim().Length > 0)
            cells.Add(cell.ToString().Trim());
        return [.. cells];
    }

    public static bool IsRule(string[] cells) => cells.Length > 0 && cells.All(c => c.Length > 0 && c.All(ch => ch is '-' or ':' or ' '));

    /// <summary>The first column whose heading contains one of the words, or -1.</summary>
    public static int Column(string[] header, params string[] words) =>
        Array.FindIndex(header, h => words.Any(w => h.Contains(w, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Text made safe for one cell: no line breaks, and a bar escaped.</summary>
    public static string Escape(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|").Trim();
}
