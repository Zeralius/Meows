namespace Meows.Plugins.Catwalk.Services;

/// <summary>A project with a release plan.</summary>
public sealed record PlannedProject(string Path, string Folder, ReleasePlan Plan)
{
    public string PlanFile => System.IO.Path.Combine(Path, Projects.PlanName);
}

public static class Projects
{
    public const string PlanName = "docs/RELEASE.md";

    /// <summary>
    /// The projects directly under the chosen folders, and any others named, that keep a plan. A
    /// second working copy of one repository has a <c>.git</c> file instead of a folder and is
    /// left out, or a game being worked on in three places would be listed three times.
    /// </summary>
    public static IReadOnlyList<PlannedProject> Read(IEnumerable<string> roots, IEnumerable<string> others, CancellationToken token = default)
    {
        var folders = roots.SelectMany(Under).Concat(others)
            .Select(Plainly).Distinct(StringComparer.OrdinalIgnoreCase);
        var found = new List<PlannedProject>();
        foreach (var folder in folders)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var plan = System.IO.Path.Combine(folder, PlanName);
                if (File.Exists(System.IO.Path.Combine(folder, ".git")) || !File.Exists(plan))
                    continue;
                found.Add(new PlannedProject(folder, System.IO.Path.GetFileName(folder), ReleasePlan.Parse(File.ReadAllText(plan))));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Being written, or not ours to read. The next look has it.
            }
        }
        return found;
    }

    /// <summary>One way of writing a folder, or one named twice would be two projects.</summary>
    private static string Plainly(string folder)
    {
        try
        {
            return System.IO.Path.GetFullPath(folder).TrimEnd('\\', '/');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return folder;
        }
    }

    private static IEnumerable<string> Under(string root)
    {
        try
        {
            return Directory.GetDirectories(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
