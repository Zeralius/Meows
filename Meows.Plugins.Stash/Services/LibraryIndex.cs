using Meows.Disk;
using System.Buffers;

namespace Meows.Plugins.Stash.Services;

public enum AssetKind { All, Models, Pictures, Sounds, Fonts, Packages }

/// <summary>
/// One line of the index: a file in the library, or one inside an archive there, written
/// <c>archive :: path inside</c>.
/// </summary>
public sealed record Asset(string Path, string? Inside)
{
    public const string Separator = " :: ";

    public static Asset Of(string line)
    {
        var at = line.IndexOf(Separator, StringComparison.Ordinal);
        return at < 0 ? new Asset(line, null) : new Asset(line[..at], line[(at + Separator.Length)..]);
    }

    /// <summary>The file itself, whichever side of the archive it is on.</summary>
    public string Name
    {
        get
        {
            var path = Inside ?? Path;
            return path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        }
    }

    public string Line => Inside is null ? Path : Path + Separator + Inside;
}

public sealed record Found(IReadOnlyList<Asset> Assets, int Total);

/// <summary>
/// The library's index: one text file per pack in <c>_index</c>, a line per file. Read through on
/// every search rather than kept: a hundred megabytes of it go by in about a second, and nothing
/// is held in memory for a tab that is mostly closed.
/// </summary>
public static class LibraryIndex
{
    public const string Folder = "_index";
    public const string CatalogueFile = "_CATALOG.md";

    private static readonly string[] Models = [".fbx", ".obj", ".gltf", ".glb", ".blend", ".dae", ".stl", ".prefab", ".max", ".c4d"];
    private static readonly string[] Pictures = [".png", ".jpg", ".jpeg", ".svg", ".tga", ".tif", ".tiff", ".psd", ".exr", ".hdr", ".webp", ".bmp", ".gif", ".dds"];
    private static readonly string[] Sounds = [".wav", ".mp3", ".ogg", ".flac", ".aif", ".aiff", ".m4a"];
    private static readonly string[] Fonts = [".ttf", ".otf", ".woff", ".woff2"];
    private static readonly string[] Packages = [".unitypackage", ".zip", ".7z", ".rar"];

    public static bool IsLibrary(string? root) => root is { Length: > 0 } && Directory.Exists(System.IO.Path.Combine(root, Folder));

    private static string[] ExtensionsOf(AssetKind kind) => kind switch
    {
        AssetKind.Models => Models,
        AssetKind.Pictures => Pictures,
        AssetKind.Sounds => Sounds,
        AssetKind.Fonts => Fonts,
        AssetKind.Packages => Packages,
        _ => [],
    };

    /// <summary>
    /// Files whose path has every word in it. Those with all the words in the file's own name come
    /// first, then the usable ones, then the shorter paths. Anything standing worse than asked for is left out. Private folders are never read.
    /// </summary>
    public static Found Search(string root, Catalogue catalogue, string query, AssetKind kind, Standing worst, int limit, CancellationToken token)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
            return new Found([], 0);

        var extensions = ExtensionsOf(kind);
        var gate = new object();
        var best = new PriorityQueue<string, Rank>(Comparer<Rank>.Create((a, b) => b.CompareTo(a)));
        var total = 0;

        Parallel.ForEach(Directory.EnumerateFiles(System.IO.Path.Combine(root, Folder), "*.txt"),
            new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 6) },
            file =>
            {
                Read(file, token, line =>
                {
                    if (line.Length == 0 || line[0] == '#')
                        return;
                    foreach (var word in words)
                        if (!line.Contains(word, StringComparison.OrdinalIgnoreCase))
                            return;
                    if (extensions.Length > 0 && !EndsWithAny(line, extensions))
                        return;

                    var text = line.ToString();
                    var asset = Asset.Of(text);
                    if (catalogue.IsPrivate(asset.Path))
                        return;
                    var inName = words.All(w => asset.Name.Contains(w, StringComparison.OrdinalIgnoreCase));
                    var standing = catalogue.For(asset.Path).Standing;
                    if (standing > worst)
                        return;
                    var rank = new Rank(inName ? 0 : 1, (int)standing, text.Length, text);
                    lock (gate)
                    {
                        total++;
                        best.Enqueue(text, rank);
                        if (best.Count > limit)
                            best.Dequeue();
                    }
                });
            });

        // The queue gives the worst first.
        var found = new List<Asset>(best.Count);
        while (best.TryDequeue(out var line, out _))
            found.Add(Asset.Of(line));
        found.Reverse();
        return new Found(found, total);
    }

    private readonly record struct Rank(int Name, int Standing, int Length, string Text) : IComparable<Rank>
    {
        public int CompareTo(Rank other)
        {
            var by = Name.CompareTo(other.Name);
            if (by == 0)
                by = Standing.CompareTo(other.Standing);
            if (by == 0)
                by = Length.CompareTo(other.Length);
            return by != 0 ? by : string.CompareOrdinal(Text, other.Text);
        }
    }

    private static bool EndsWithAny(ReadOnlySpan<char> line, string[] endings)
    {
        foreach (var ending in endings)
            if (line.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private delegate void OnLine(ReadOnlySpan<char> line);

    /// <summary>The lines of a file without a string for each, since all but a few are thrown away.</summary>
    private static void Read(string file, CancellationToken token, OnLine onLine)
    {
        using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16));
        var buffer = ArrayPool<char>.Shared.Rent(1 << 17);
        try
        {
            var held = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (held == buffer.Length)
                {
                    var larger = ArrayPool<char>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, held).CopyTo(larger);
                    ArrayPool<char>.Shared.Return(buffer);
                    buffer = larger;
                }
                var got = reader.Read(buffer, held, buffer.Length - held);
                var length = held + got;
                var start = 0;
                while (buffer.AsSpan(start, length - start).IndexOf('\n') is >= 0 and var end)
                {
                    onLine(buffer.AsSpan(start, end).TrimEnd('\r'));
                    start += end + 1;
                }
                held = length - start;
                if (got == 0)
                {
                    if (held > 0)
                        onLine(buffer.AsSpan(start, held).TrimEnd('\r'));
                    return;
                }
                buffer.AsSpan(start, held).CopyTo(buffer);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
