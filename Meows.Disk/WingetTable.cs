namespace Meows.Disk;

/// <summary>
/// winget prints a table meant for eyes, in the language of the machine: a header line, a
/// rule of dashes, then rows cut at the header's column starts. The columns are found by
/// where the header's words begin, not by what they say, since "Id" is "ID" here and
/// "Available" is "Verfügbar" on a German machine; and the fourth column is only there when
/// something has an update, so the source is the last column, whatever the count.
/// </summary>
public static class WingetTable
{
    /// <summary>The cells of each row that has a name and an id, one per column of the header. The first table only.</summary>
    public static IReadOnlyList<string[]> Rows(IReadOnlyList<string> lines)
    {
        var headerAt = -1;
        for (var i = 0; i < lines.Count - 1; i++)
        {
            if (lines[i].Length > 0 && !char.IsWhiteSpace(lines[i][0]) && lines[i + 1].TrimStart().StartsWith("---", StringComparison.Ordinal))
            {
                headerAt = i;
                break;
            }
        }
        if (headerAt < 0)
            return [];

        var starts = ColumnStarts(lines[headerAt]);
        if (starts.Count < 4)
            return [];

        var rows = new List<string[]>();
        foreach (var raw in lines.Skip(headerAt + 2))
        {
            var line = raw.TrimEnd();
            if (line.Length <= starts[2])
                continue;
            var cells = starts.Select((from, i) => Cut(line, from, i + 1 < starts.Count ? starts[i + 1] : line.Length)).ToArray();
            if (cells[0].Length > 0 && cells[1].Length > 0)
                rows.Add(cells);
        }
        return rows;
    }

    private static string Cut(string line, int from, int to)
    {
        if (from >= line.Length)
            return "";
        var end = Math.Min(to, line.Length);
        return end <= from ? "" : line[from..end].Trim();
    }

    /// <summary>Where each word of the header starts: a column begins where a word follows at least two spaces.</summary>
    private static List<int> ColumnStarts(string header)
    {
        var starts = new List<int>();
        var inWord = false;
        var gap = 2;
        for (var i = 0; i < header.Length; i++)
        {
            if (char.IsWhiteSpace(header[i]))
            {
                gap++;
                inWord = false;
                continue;
            }
            if (!inWord && (gap >= 2 || starts.Count == 0))
                starts.Add(i);
            inWord = true;
            gap = 0;
        }
        return starts;
    }
}
