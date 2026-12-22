using System.Text.RegularExpressions;
using Meows.Disk;

namespace Meows.Plugins.Catwalk.Services;

public enum LicenceConcern
{
    NoRegister,

    /// <summary>A row whose licence is empty or says it is not known.</summary>
    Unclear,

    /// <summary>A row out of a pack the library's catalogue forbids.</summary>
    Forbidden,

    /// <summary>A row out of a pack the library's catalogue wants checked first.</summary>
    CheckFirst,

    /// <summary>A folder with sounds or fonts no line of the register names. Often covered in other words, so a hint.</summary>
    NotNamed,
}

public sealed record LicenceFinding(LicenceConcern Concern, string What, string Detail = "", int Count = 1);

public sealed record LicenceReport(string? Register, IReadOnlyList<LicenceFinding> Findings);

/// <summary>
/// Reads a project's licence register against its files and against the asset library it names.
/// It cannot tell whether a licence is right. It finds what somebody should look at.
/// </summary>
public static partial class Licences
{
    private static readonly string[] Names =
        ["docs/LICENSES.md", "docs/LICENCES.md", "LICENSES.md", "LICENCES.md"];

    private static readonly string[] AssetFolders = ["Assets", "src/main/resources/assets"];

    private static readonly HashSet<string> Sounds = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".ogg", ".mp3", ".flac", ".ttf", ".otf",
    };

    private const int MostFiles = 200_000;

    public static LicenceReport Read(string project, CancellationToken token = default)
    {
        // A short register that only points at the real one beside it is why all of them are read.
        var files = Names.Select(n => Path.GetFullPath(Path.Combine(project, n))).Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0)
            return new LicenceReport(null, [new LicenceFinding(LicenceConcern.NoRegister, Names[0])]);

        var text = string.Join("\n", files.Select(File.ReadAllText));
        var findings = Rows(text, LibraryNamedIn(text)).ToList();
        findings.AddRange(NotNamed(project, text, token));
        var register = files.OrderByDescending(f => new FileInfo(f).Length).First();
        return new LicenceReport(register, findings);
    }

    /// <summary>The catalogue of the asset library a register gives a path into, when there is one.</summary>
    private static Catalogue LibraryNamedIn(string text)
    {
        foreach (var path in Rooted().Matches(text).Select(m => m.Groups[1].Value).Distinct().Take(40))
        {
            try
            {
                for (var folder = new DirectoryInfo(path); folder is not null; folder = folder.Parent)
                {
                    var catalogue = Path.Combine(folder.FullName, "_CATALOG.md");
                    if (File.Exists(catalogue))
                        return Catalogue.Parse(File.ReadAllText(catalogue));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Not a path after all, or not one that can be read.
            }
        }
        return Catalogue.Empty;
    }

    public static IEnumerable<LicenceFinding> Rows(string text, Catalogue library)
    {
        // A one-word folder would match half the prose in a register.
        var watched = library.Packs.Where(p => p.Standing is Standing.Never or Standing.CheckFirst && p.Prefix.TrimEnd('/').Contains('/')).ToList();
        string[]? header = null;
        foreach (var raw in text.Split('\n'))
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
            if (Table.IsRule(cells) || cells.Length == 0)
                continue;

            var name = ReleasePlan.Plain(cells[0]);
            var column = Table.Column(header, "licen");
            if (column > 0)
            {
                var licence = column < cells.Length ? ReleasePlan.Plain(cells[column]) : "";
                if (licence.Length == 0 || licence is "?" or "-" || NotKnown().IsMatch(licence))
                    yield return new LicenceFinding(LicenceConcern.Unclear, name, licence);
            }

            var path = line.Replace('\\', '/');
            if (path.Contains("_DO NOT USE/", StringComparison.OrdinalIgnoreCase))
                yield return new LicenceFinding(LicenceConcern.Forbidden, name, "_DO NOT USE");
            else if (watched.FirstOrDefault(p => path.Contains(p.Prefix, StringComparison.OrdinalIgnoreCase)) is { } pack)
                yield return new LicenceFinding(pack.Standing == Standing.Never ? LicenceConcern.Forbidden : LicenceConcern.CheckFirst, name, pack.Prefix.TrimEnd('/'));
        }
    }

    /// <summary>
    /// Sounds and fonts, by folder. Named means the register has the file's name, a folder on the
    /// way to it, or the start of the path. Models and pictures are left out: most are the
    /// project's own.
    /// </summary>
    private static IEnumerable<LicenceFinding> NotNamed(string project, string text, CancellationToken token)
    {
        var register = text.Replace('\\', '/');
        bool Says(string words) => register.Contains(words, StringComparison.OrdinalIgnoreCase);

        var seen = 0;
        foreach (var assets in AssetFolders.Select(a => Path.Combine(project, a)).Where(Directory.Exists))
        {
            var pending = new Stack<DirectoryInfo>([new DirectoryInfo(assets)]);
            while (pending.Count > 0 && seen < MostFiles)
            {
                token.ThrowIfCancellationRequested();
                var folder = pending.Pop();
                var missing = new List<string>();
                try
                {
                    foreach (var entry in folder.EnumerateFileSystemInfos())
                    {
                        seen++;
                        if (entry is DirectoryInfo child)
                        {
                            // Unity ignores what ends in a tilde, and so does a build.
                            if (!child.Name.EndsWith('~') && !child.Name.StartsWith('.') && !child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                                pending.Push(child);
                        }
                        else if (Sounds.Contains(entry.Extension) && !Says(Path.GetFileNameWithoutExtension(entry.Name)))
                        {
                            missing.Add(entry.Name);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (missing.Count == 0)
                    continue;
                var relative = Path.GetRelativePath(project, folder.FullName).Replace('\\', '/');
                if (!IsNamed(relative, Says))
                    yield return new LicenceFinding(LicenceConcern.NotNamed, relative, string.Join(", ", missing.Order(StringComparer.OrdinalIgnoreCase).Take(3)), missing.Count);
            }
        }
    }

    private static bool IsNamed(string folder, Func<string, bool> says)
    {
        var parts = folder.Split('/');
        for (var depth = 3; depth <= parts.Length; depth++)
        {
            if (says(string.Join('/', parts.Take(depth)) + "/"))
                return true;
        }
        return parts.Skip(3).Any(p => p.Length > 4 && says(p));
    }

    [GeneratedRegex(@"`([A-Za-z]:[\\/][^`|<>""*?]+)`")]
    private static partial Regex Rooted();

    [GeneratedRegex(@"\b(unclear|unknown|unconfirmed|tbd|not checked)\b|^(none|no licen[cs]e)\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex NotKnown();
}
