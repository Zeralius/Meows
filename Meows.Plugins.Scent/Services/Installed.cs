namespace Meows.Plugins.Scent.Services;

/// <summary>Which folder is a program's own.</summary>
public static class Installed
{
    private static readonly HashSet<string> Shared = new(
        new[]
            {
                Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonProgramFiles,
                Environment.SpecialFolder.CommonProgramFilesX86, Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ApplicationData,
                Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory,
                Environment.SpecialFolder.MyDocuments,
            }
            .Select(Environment.GetFolderPath)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"))
            .Where(p => p.Length > 0)
            .Select(Path.TrimEndingDirectorySeparator),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The location when it can be the program's alone. Installers write all sorts there: a whole
    /// drive, Program Files itself, a folder in Windows. Measuring one of those would charge the
    /// program with everybody's files.
    /// </summary>
    public static string? OwnFolder(string? location)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location))
                return null;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return Path.GetPathRoot(full) is { } root && full.Length <= root.Length
                   || Shared.Contains(full)
                   || string.Equals(full, windows, StringComparison.OrdinalIgnoreCase)
                   || full.StartsWith(windows + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? null
                : full;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
