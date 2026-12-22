using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Meows.Plugins.Stash.Services;

/// <summary>What became of one file on its way into a project.</summary>
public enum Took { Copied, AlreadyThere, NameTaken, NotFound, CannotOpen }

/// <summary>
/// Getting one file out of the library, from the folder or from inside an archive there, into a
/// project. The library is only ever read. Nothing in the project is overwritten.
/// </summary>
public static class Taking
{
    /// <summary>
    /// The file's own name, safe as a file name. What an archive calls a file can hold "..", a
    /// drive or a stream name; only the last part is used, and only its harmless characters.
    /// </summary>
    public static string SafeName(Asset asset)
    {
        var name = string.Concat(asset.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        return name.Length == 0 ? "asset" : name;
    }

    public static bool IsInside(string folder, string root)
    {
        var inner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var outer = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return inner.StartsWith(outer, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<Took> TakeAsync(string root, Asset asset, string into, CancellationToken token)
    {
        if (IsInside(into, root))
            throw new InvalidOperationException("The target is inside the library.");

        var source = Path.GetFullPath(Path.Combine(root, asset.Path));
        if (!IsInside(source, root) || !File.Exists(source))
            return Took.NotFound;

        Directory.CreateDirectory(into);
        var target = Path.Combine(into, SafeName(asset));
        // Beside the target and moved into place when whole, so a stopped copy leaves no half file.
        var partial = target + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        try
        {
            var got = asset.Inside is null
                ? await CopyAsync(source, partial, token)
                : await ExtractAsync(source, asset.Inside, partial, token);
            if (got != Took.Copied)
                return got;

            if (File.Exists(target))
                return await SameAsync(partial, target, token) ? Took.AlreadyThere : Took.NameTaken;
            File.Move(partial, target);
            return Took.Copied;
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private static async Task<Took> CopyAsync(string source, string target, CancellationToken token)
    {
        await using var from = File.OpenRead(source);
        await WriteAsync(from, target, token);
        return Took.Copied;
    }

    private static async Task WriteAsync(Stream from, string target, CancellationToken token)
    {
        await using var to = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        await from.CopyToAsync(to, token);
    }

    private static async Task<Took> ExtractAsync(string archive, string inside, string target, CancellationToken token) =>
        Path.GetExtension(archive).ToLowerInvariant() switch
        {
            ".zip" => await FromZipAsync(archive, inside, target, token),
            ".unitypackage" => await FromUnityPackageAsync(archive, inside, target, token),
            _ => await FromSevenZipAsync(archive, inside, target, token),
        };

    private static async Task<Took> FromZipAsync(string archive, string inside, string target, CancellationToken token)
    {
        try
        {
            using var zip = ZipFile.OpenRead(archive);
            var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, inside, StringComparison.Ordinal));
            if (entry is null)
                return Took.NotFound;
            await using var from = entry.Open();
            await WriteAsync(from, target, token);
            return Took.Copied;
        }
        catch (InvalidDataException)
        {
            // Damaged, encrypted, or packed in a way .NET does not read. 7-Zip may still manage.
            File.Delete(target);
            return await FromSevenZipAsync(archive, inside, target, token);
        }
    }

    /// <summary>
    /// A .unitypackage is a tar, usually gzipped, of a folder per asset named by its GUID, with the
    /// file as <c>asset</c> and where it goes in the project as <c>pathname</c>. The name can come
    /// after the file it names, so it is read twice: once for which GUID, once for the file.
    /// </summary>
    private static async Task<Took> FromUnityPackageAsync(string archive, string inside, string target, CancellationToken token)
    {
        string? guid = null;
        await foreach (var entry in EntriesAsync(archive, token))
        {
            var (folder, part) = Split(entry.Name);
            if (part != "pathname" || entry.DataStream is null)
                continue;
            using var reader = new StreamReader(entry.DataStream, leaveOpen: true);
            if (string.Equals((await reader.ReadLineAsync(token))?.Trim(), inside, StringComparison.Ordinal))
            {
                guid = folder;
                break;
            }
        }
        if (guid is null)
            return Took.NotFound;

        await foreach (var entry in EntriesAsync(archive, token))
        {
            if (Split(entry.Name) != (guid, "asset") || entry.DataStream is null)
                continue;
            await WriteAsync(entry.DataStream, target, token);
            return Took.Copied;
        }
        return Took.NotFound;

        static (string Folder, string Part) Split(string name)
        {
            var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length < 2 ? ("", name) : (parts[^2], parts[^1]);
        }
    }

    private static async IAsyncEnumerable<TarEntry> EntriesAsync(string archive, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var file = File.OpenRead(archive);
        var zipped = file.ReadByte() == 0x1F && file.ReadByte() == 0x8B;
        file.Position = 0;
        await using var plain = zipped ? new GZipStream(file, CompressionMode.Decompress) : (Stream)file;
        await using var tar = new TarReader(plain);
        while (await tar.GetNextEntryAsync(copyData: false, token) is { } entry)
            yield return entry;
    }

    /// <summary>7-Zip for what .NET cannot open, when it is installed. Asked for one file, by its exact name, on its output.</summary>
    private static async Task<Took> FromSevenZipAsync(string archive, string inside, string target, CancellationToken token)
    {
        var exe = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
            .Select(f => Path.Combine(Environment.GetFolderPath(f), "7-Zip", "7z.exe"))
            .FirstOrDefault(File.Exists);
        if (exe is null)
            return Took.CannotOpen;

        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        // -spd: the name is a name, not a pattern. -p with nothing: an encrypted one fails instead of asking.
        foreach (var argument in new[] { "e", "-so", "-spd", "-p", "-bd", "--", archive, inside.Replace('/', '\\') })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        try
        {
            await WriteAsync(process.StandardOutput.BaseStream, target, token);
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception) { }
            throw;
        }
        if (process.ExitCode != 0)
            return Took.CannotOpen;
        // It says nothing and succeeds when no file has that name.
        return new FileInfo(target).Length > 0 ? Took.Copied : Took.NotFound;
    }

    private static async Task<bool> SameAsync(string one, string other, CancellationToken token)
    {
        if (new FileInfo(one).Length != new FileInfo(other).Length)
            return false;
        await using var a = File.OpenRead(one);
        await using var b = File.OpenRead(other);
        var first = await SHA256.HashDataAsync(a, token);
        var second = await SHA256.HashDataAsync(b, token);
        return first.AsSpan().SequenceEqual(second);
    }
}
