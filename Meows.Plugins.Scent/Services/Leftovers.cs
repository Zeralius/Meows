using System.Diagnostics;
using Meows.Disk;

namespace Meows.Plugins.Scent.Services;

/// <summary>How sure it is that nothing here owns a folder any more. There is no "certain", and saved games are said to be that.</summary>
public enum Doubt { Probably, Perhaps, Saves }

public sealed record Leftover(string Path, long Bytes, DateTime? LastTouched, Doubt Doubt)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>What is in a folder, from one walk.</summary>
public sealed record Contents(long Bytes, DateTime? LastTouched, bool HasProgram, bool HasSaves);

/// <summary>
/// The folders in AppData and ProgramData that nothing on this machine seems to own. The question
/// is asked the careful way round: anything that looks at all like an installed program, a running
/// one, something on the PATH or something that starts with Windows owns its folder, and only what
/// is left after that is shown.
/// </summary>
public static class Leftovers
{
    /// <summary>
    /// Windows' own, and the folders of tools that never had an uninstall entry. LocalLow is not
    /// looked in at all: it is where Unity games keep their saves.
    /// </summary>
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Windows", "WindowsApps", "Packages", "Package Cache", "Programs", "Temp", "Publishers", "PlaceholderTileLogoFolder", "Comms",
        "ConnectedDevicesPlatform", "CrashDumps", "D3DSCache", "DBG", "Diagnostics", "ElevatedDiagnostics", "IconCache", "PeerDistRepub", "SquirrelTemp",
        "VirtualStore", "Application Data", "Desktop", "Documents", "Start Menu", "Templates", "Favorites", "History", "Temporary Internet Files",
        "regid.1991-06.com.microsoft", "SoftwareDistribution", "ssh", "USOPrivate", "USOShared", "Identities", "NuGet", "npm", "npm-cache", "pip", "pypa",
        "Yarn", "pnpm", "cargo", "gnupg", "GitHub", "Git", "dotnet", "Python", "Meows", "Mews",
    };

    public static IReadOnlyList<string> Places() =>
    [
        .. new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.CommonApplicationData }
            .Select(Environment.GetFolderPath)
            .Where(p => p.Length > 0),
    ];

    /// <summary>A name with only its letters and digits, so "Notepad++" and "notepad" can meet.</summary>
    public static string Slug(string name) => string.Concat(name.ToLowerInvariant().Where(char.IsLetterOrDigit));

    /// <summary>Everything that could own a folder: names, publishers, and every part of every path that leads to a program.</summary>
    public static IReadOnlySet<string> Owners(IEnumerable<InstalledProgram> programs, IEnumerable<string> paths)
    {
        var owners = new HashSet<string>();
        void Add(string? name)
        {
            if (name is not null && Slug(name) is { Length: >= 3 } slug)
                owners.Add(slug);
        }
        void AddPath(string? path)
        {
            foreach (var part in (path ?? "").Split('\\', '/').Skip(1))
                Add(part.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? part[..^4] : part);
        }
        foreach (var program in programs)
        {
            Add(program.BareName);
            Add(program.Publisher);
            Add(program.KeyName);
            AddPath(program.Location);
        }
        foreach (var path in paths)
            AddPath(path);
        return owners;
    }

    /// <summary>The programs running now and the folders on the PATH, as paths.</summary>
    public static IReadOnlyList<string> RunningAndOnPath()
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    paths.Add(process.MainModule?.FileName ?? @"\" + process.ProcessName);
                }
                catch (Exception)
                {
                    // Another user's, or Windows' own. The name can still be had.
                    paths.Add(@"\" + process.ProcessName);
                }
            }
        }
        return paths;
    }

    /// <summary>Whether something owns a folder of this name: the same name, or one inside the other when it is long enough to mean something.</summary>
    public static bool IsOwned(string folder, IReadOnlySet<string> owners)
    {
        var slug = Slug(folder);
        if (slug.Length < 3 || owners.Contains(slug))
            return true;
        return owners.Any(o => o.Length >= 4 && slug.Contains(o, StringComparison.Ordinal) || slug.Length >= 4 && o.Contains(slug, StringComparison.Ordinal));
    }

    /// <summary>
    /// Probably, when it has not been touched for half a year. A program in it could be a portable
    /// one that still runs, which makes it no more than perhaps. A game that is gone leaves its saves
    /// here on purpose, for when it comes back, so those are called what they are.
    /// </summary>
    public static Doubt Judge(Contents contents, DateTime now) =>
        contents.HasSaves ? Doubt.Saves
        : contents is { HasProgram: false, LastTouched: { } touched } && now - touched > TimeSpan.FromDays(182)
            ? Doubt.Probably
            : Doubt.Perhaps;

    private static readonly string[] SaveFiles = [".sl2", ".ess", ".vndata", ".rpgsave", ".rmmzsave", ".rvdata2"];

    /// <summary>
    /// Whether a file or folder of this name means saved games: "save" anywhere in it, a format some
    /// engine keeps them in, the note Steam leaves where its cloud syncs, or a folder that is a
    /// Steam account's number.
    /// </summary>
    public static bool IsSaves(string name) =>
        name.Contains("save", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)
        || SaveFiles.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
        || name.Equals("steam_autocloud.vdf", StringComparison.OrdinalIgnoreCase)
        || name.Length == 17 && name.StartsWith("7656119", StringComparison.Ordinal) && name.All(char.IsAsciiDigit);

    public static Contents Look(string folder, CancellationToken token)
    {
        var (bytes, last, program, saves) = (0L, (DateTime?)null, false, false);
        var stack = new Stack<DirectoryInfo>([new DirectoryInfo(folder)]);
        while (stack.TryPop(out var current))
        {
            token.ThrowIfCancellationRequested();
            saves |= IsSaves(current.Name);
            foreach (var file in FolderWalk.Files(current))
            {
                try
                {
                    bytes += file.Length;
                    if (last is null || file.LastWriteTime > last)
                        last = file.LastWriteTime;
                }
                catch (Exception)
                {
                    // Gone since it was listed.
                }
                program |= file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase);
                saves |= IsSaves(file.Name);
            }
            foreach (var child in FolderWalk.Into(current, skipSystemFolders: false))
                stack.Push(child);
        }
        return new Contents(bytes, last, program, saves);
    }

    public static IReadOnlyList<Leftover> Find(IReadOnlyList<string> places, IReadOnlySet<string> owners, IReadOnlyCollection<string> kept,
        DateTime now, Action<string> report, CancellationToken token)
    {
        var found = new List<Leftover>();
        foreach (var folder in places.Select(p => new DirectoryInfo(p)).Where(d => d.Exists).SelectMany(d => FolderWalk.Into(d)))
        {
            token.ThrowIfCancellationRequested();
            if (Known.Contains(folder.Name) || folder.Name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                kept.Contains(folder.FullName, StringComparer.OrdinalIgnoreCase) || IsOwned(folder.Name, owners) || !FolderWalk.CanRead(folder))
                continue;
            report(folder.Name);
            var contents = Look(folder.FullName, token);
            found.Add(new Leftover(folder.FullName, contents.Bytes, contents.LastTouched, Judge(contents, now)));
        }
        return [.. found.OrderBy(l => l.Doubt).ThenByDescending(l => l.Bytes)];
    }
}
