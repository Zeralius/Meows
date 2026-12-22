using System.Buffers.Binary;

namespace Meows.Plugins.Catwalk.Services;

public enum ArtState
{
    There,
    WrongSize,
    Missing,
}

/// <summary>One picture a store wants, and what the project has for it.</summary>
/// <param name="Key">The string key of its name.</param>
/// <param name="Wanted">Its size, or how many.</param>
/// <param name="Found">The file, or the size that is there instead.</param>
public sealed record Art(string Store, string Key, string Wanted, ArtState State, string Found = "");

/// <summary>
/// Whether the pictures the stores ask for are in the project at the size they ask for. Steam's
/// sizes as of October 2026 (partner.steamgames.com/doc/store/assets); itch.io's cover from its
/// own page editor. What is on a picture is for a person to judge.
/// </summary>
public static class StoreArt
{
    private sealed record Capsule(string Key, int Width, int Height, params string[] Names);

    private static readonly Capsule[] Steam =
    [
        new("catwalk.art.header", 920, 430, "header"),
        new("catwalk.art.small", 462, 174, "small"),
        new("catwalk.art.main", 1232, 706, "main"),
        new("catwalk.art.vertical", 748, 896, "vertical"),
        new("catwalk.art.library", 600, 900, "library_capsule", "library-capsule"),
        new("catwalk.art.hero", 3840, 1240, "hero"),
    ];

    private static readonly string[] Folders = ["store", "docs/store", "docs/steam"];

    private sealed record Picture(string Path, string Name, int Width, int Height, bool Itch, bool Screenshot);

    public static IReadOnlyList<Art> Read(string project, bool steam, bool itch, CancellationToken token = default)
    {
        var pictures = Pictures(project, token);
        var art = new List<Art>();
        if (steam)
        {
            foreach (var wanted in Steam)
                art.Add(Match(wanted, pictures));
            var shots = pictures.Where(p => p is { Screenshot: true, Width: >= 1920, Height: >= 1080 }).ToList();
            art.Add(Shots("Steam", 5, "1920 × 1080", shots.Count));
        }
        if (itch || pictures.Any(p => p.Itch))
        {
            var cover = pictures.FirstOrDefault(p => p.Itch && p.Name.StartsWith("cover", StringComparison.OrdinalIgnoreCase));
            const string size = "630 × 500";
            art.Add(cover is null ? new Art("itch.io", "catwalk.art.cover", size, ArtState.Missing)
                : cover is { Width: >= 315, Height: >= 250 } && Math.Abs(cover.Width / (double)cover.Height - 1.26) < 0.02
                    ? new Art("itch.io", "catwalk.art.cover", size, ArtState.There, cover.Name)
                    : new Art("itch.io", "catwalk.art.cover", size, ArtState.WrongSize, $"{cover.Name}: {cover.Width} × {cover.Height}"));
            art.Add(Shots("itch.io", 3, "", pictures.Count(p => p is { Itch: true, Screenshot: true })));
        }
        return art;
    }

    private static Art Match(Capsule wanted, IReadOnlyList<Picture> pictures)
    {
        var size = $"{wanted.Width} × {wanted.Height}";
        if (pictures.FirstOrDefault(p => p.Width == wanted.Width && p.Height == wanted.Height) is { } right)
            return new Art("Steam", wanted.Key, size, ArtState.There, right.Name);
        // By name only outside the screenshots, where "main_menu" is not a main capsule.
        var close = pictures.FirstOrDefault(p => !p.Itch && !p.Screenshot && wanted.Names.Any(n => p.Name.Contains(n, StringComparison.OrdinalIgnoreCase)));
        return close is null
            ? new Art("Steam", wanted.Key, size, ArtState.Missing)
            : new Art("Steam", wanted.Key, size, ArtState.WrongSize, $"{close.Name}: {close.Width} × {close.Height}");
    }

    private static Art Shots(string store, int least, string size, int have) =>
        new(store, "catwalk.art.shots", size.Length > 0 ? $"{least}+, {size}" : $"{least}+", have >= least ? ArtState.There : ArtState.Missing, have.ToString());

    private static List<Picture> Pictures(string project, CancellationToken token)
    {
        var found = new List<Picture>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
        foreach (var root in Folders.Select(f => Path.Combine(project, f)).Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", options).Take(5000))
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetExtension(file).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg") || SizeOf(file) is not { } size)
                    continue;
                var inside = Path.GetRelativePath(project, file).Replace('\\', '/');
                found.Add(new Picture(file, Path.GetFileName(file), size.Width, size.Height,
                    inside.Contains("/itch/", StringComparison.OrdinalIgnoreCase),
                    inside.Contains("screenshot", StringComparison.OrdinalIgnoreCase)));
            }
        }
        return found;
    }

    /// <summary>A PNG's or JPEG's size from its first bytes, without opening the picture. Null for anything else.</summary>
    public static (int Width, int Height)? SizeOf(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> head = stackalloc byte[24];
            if (stream.ReadAtLeast(head, 24, throwOnEndOfStream: false) < 24)
                return null;
            if (head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
                return (BinaryPrimitives.ReadInt32BigEndian(head[16..]), BinaryPrimitives.ReadInt32BigEndian(head[20..]));
            if (head[0] != 0xFF || head[1] != 0xD8)
                return null;

            stream.Position = 2;
            Span<byte> marker = stackalloc byte[4];
            Span<byte> frame = stackalloc byte[5];
            while (stream.ReadAtLeast(marker, 4, throwOnEndOfStream: false) == 4)
            {
                if (marker[0] != 0xFF)
                    return null;
                // The start-of-frame markers, less the three in that range that are something else.
                if (marker[1] is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                {
                    stream.ReadExactly(frame);
                    return (BinaryPrimitives.ReadUInt16BigEndian(frame[3..]), BinaryPrimitives.ReadUInt16BigEndian(frame[1..]));
                }
                var length = BinaryPrimitives.ReadUInt16BigEndian(marker[2..]);
                if (length < 2)
                    return null;
                stream.Position += length - 2;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
