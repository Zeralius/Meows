using Meows.Disk;

namespace Meows.Plugins.Tongue.Services;

/// <summary>Which files in a folder are worth reading.</summary>
public static class Pictures
{
    private static readonly HashSet<string> Kinds = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".pdf" };

    public const long Largest = 200L * 1024 * 1024;

    /// <summary>Lies in the cloud only: reading it would download it, which nobody asked for.</summary>
    private const FileAttributes InTheCloud = FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;

    public static bool IsOne(string path) => Kinds.Contains(Path.GetExtension(path));

    public static bool IsInTheCloud(FileAttributes attributes) => (attributes & InTheCloud) != 0;

    public static IEnumerable<FileInfo> In(string folder, CancellationToken token)
    {
        var open = new Stack<DirectoryInfo>([new DirectoryInfo(folder)]);
        while (open.TryPop(out var here))
        {
            token.ThrowIfCancellationRequested();
            foreach (var file in FolderWalk.Files(here))
                if (IsOne(file.Name))
                    yield return file;
            foreach (var child in FolderWalk.Into(here))
                open.Push(child);
        }
    }

    public static bool IsUnder(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
