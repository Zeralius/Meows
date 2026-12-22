using Meows.Disk;
using System.Text;

namespace Meows.Plugins.Stash.Services;

/// <summary>What one pack gave a project, for its line in the register.</summary>
public sealed record Taken(Pack Pack, string PackName, IReadOnlyList<string> Files, string Where, string UsedFor);

/// <summary>
/// A project's licence register: a markdown file with a table of what came from where under which
/// licence. Every project heads its columns a little differently, so a line is fitted to the
/// table that is there; only where there is no such table is one started.
/// </summary>
public static class Register
{
    private static readonly string[] Places = [Path.Combine("docs", "LICENSES.md"), "LICENSES.md"];

    public static string? In(string project) => Places.Select(p => Path.Combine(project, p)).FirstOrDefault(File.Exists);

    public static string PathFor(string project) => In(project) ?? Path.Combine(project, Places[0]);

    /// <summary>The register's text with the lines added after the last row of the table that fits.</summary>
    public static string Add(string text, IReadOnlyList<Taken> taken, DateTime today)
    {
        if (taken.Count == 0)
            return text;

        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.ReplaceLineEndings("\n").Split('\n').ToList();

        for (var i = 0; i + 1 < lines.Count; i++)
        {
            if (!lines[i].TrimStart().StartsWith('|') || !Table.IsRule(Table.Cells(lines[i + 1])))
                continue;
            var header = Table.Cells(lines[i]);
            // The project's own files can have a table with a licence too; one that also says what
            // the thing is and where it is from is the register.
            if (Table.Column(header, "licen") < 0 || Table.Column(header, "source", "author") < 0)
                continue;
            var end = i + 2;
            while (end < lines.Count && lines[end].TrimStart().StartsWith('|'))
                end++;
            lines.InsertRange(end, taken.Select(t => Row(header, t, today)));
            return string.Join(newline, lines);
        }

        string[] columns = ["Item", "Used for", "Source", "Licence", "Credit", "Added"];
        var body = text.TrimEnd();
        var start = new StringBuilder(body.Length == 0 ? "# Third-party licences" : body.ReplaceLineEndings("\n"));
        start.Append("\n\n| ").AppendJoin(" | ", columns).Append(" |\n|").Insert(start.Length, "---|", columns.Length).Append('\n');
        foreach (var t in taken)
            start.Append(Row(columns, t, today)).Append('\n');
        return start.ToString().Replace("\n", newline);
    }

    /// <summary>One line, each cell chosen by what its column is called. A column not recognised stays empty for a person to fill.</summary>
    private static string Row(string[] header, Taken taken, DateTime today)
    {
        var files = string.Join(", ", taken.Files.Take(12).Select(f => $"`{f}`")) + (taken.Files.Count > 12 ? $" and {taken.Files.Count - 12} more" : "");
        var where = $"`{taken.Where}`";
        var hasWhere = Table.Column(header, "where", "in the project") >= 0;
        var hasCredit = Table.Column(header, "credit", "attribution") >= 0;
        var item = true;

        var cells = header.Select(h =>
        {
            bool Is(params string[] words) => words.Any(w => h.Contains(w, StringComparison.OrdinalIgnoreCase));

            if (Is("licen"))
                return taken.Pack.Licence + (!hasCredit || Is("credit") ? Credit(taken.Pack.Credit) : "");
            if (Is("credit", "attribution"))
                return taken.Pack.Credit;
            if (Is("where", "in the project"))
                return where;
            if (Is("used", "use"))
                return hasWhere ? taken.UsedFor : string.Join(", ", new[] { taken.UsedFor, where }.Where(s => s.Length > 0));
            if (Is("source"))
                return taken.PackName;
            if (Is("added", "date"))
                return today.ToString("yyyy-MM-dd");
            if (Is("status"))
                return taken.Pack.Standing == Standing.Usable ? "OK" : "check";
            if (item && Is("item", "what", "asset", "name"))
            {
                item = false;
                return files;
            }
            return "";
        });
        return "| " + string.Join(" | ", cells.Select(Table.Escape)) + " |";

        static string Credit(string credit) => credit.Length == 0 ? "" : $". Credit: {credit}";
    }

    /// <summary>Written whole beside the file and moved over it, with the encoding mark it had.</summary>
    public static void Write(string project, IReadOnlyList<Taken> taken, DateTime today)
    {
        var path = PathFor(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = File.Exists(path) ? File.ReadAllBytes(path) : [];
        var marked = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.AsSpan(marked ? 3 : 0));
        var temporary = path + ".writing";
        File.WriteAllText(temporary, Add(text, taken, today), new UTF8Encoding(marked));
        File.Move(temporary, path, overwrite: true);
    }
}
