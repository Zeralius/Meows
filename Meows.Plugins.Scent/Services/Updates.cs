using Meows.Disk;

namespace Meows.Plugins.Scent.Services;

/// <summary>One program winget has a newer version of.</summary>
public sealed record Update(string Id, string Name, string Version, string Available)
{
    /// <summary>winget cuts a long id short with an ellipsis, and half an id must not be acted on.</summary>
    public bool CanInstall => !Id.Contains('…');
}

/// <summary>What <c>winget upgrade</c> says, and asking it to do one of them.</summary>
public static class Updates
{
    public static IReadOnlyList<Update> Parse(IReadOnlyList<string> lines) =>
    [
        .. WingetTable.Rows(lines)
            .Where(r => r.Length >= 5 && r[3].Length > 0 && string.Equals(r[^1], "winget", StringComparison.OrdinalIgnoreCase))
            .Select(r => new Update(r[1], r[0], r[2], r[3])),
    ];

    /// <summary>The list, or why there is none.</summary>
    public static async Task<(IReadOnlyList<Update> Updates, string? Reason)> ReadAsync(CancellationToken token)
    {
        if (!Run.OnPath("winget"))
            return ([], "winget");
        var run = await Run.CaptureAsync("winget",
            ["upgrade", "--include-unknown", "--accept-source-agreements", "--disable-interactivity"], token, TimeSpan.FromMinutes(3));
        var found = Parse(run.Output);
        return found.Count == 0 && !run.Succeeded ? (found, run.FailureReason ?? LastWords(run)) : (found, null);
    }

    /// <summary>
    /// Updates one program. A licence that has to be agreed to is not agreed to here: winget
    /// then stops and says so, and the person can do that one themselves.
    /// </summary>
    public static Task<RunResult> InstallAsync(string id, CancellationToken token) =>
        Run.CaptureAsync("winget",
            ["upgrade", "--id", id, "--exact", "--source", "winget", "--include-unknown", "--accept-source-agreements", "--disable-interactivity"],
            token, TimeSpan.FromMinutes(30));

    /// <summary>The last line that says something, past the progress bars.</summary>
    public static string LastWords(RunResult run) =>
        run.Output.Select(l => l.Trim()).LastOrDefault(l => l.Any(char.IsLetter)) ?? $"{run.ExitCode}";

    /// <summary>
    /// Each program with its update: by the same name, by the name without version and build, or
    /// by the start of a name winget cut short. An update that fits none stands on its own.
    /// </summary>
    public static (IReadOnlyDictionary<InstalledProgram, Update> Matched, IReadOnlyList<Update> Others) Match(
        IReadOnlyList<InstalledProgram> programs, IReadOnlyList<Update> updates)
    {
        var matched = new Dictionary<InstalledProgram, Update>();
        var others = new List<Update>();
        foreach (var update in updates)
        {
            var free = programs.Where(p => !matched.ContainsKey(p)).ToList();
            var program = free.FirstOrDefault(p => string.Equals(p.Name, update.Name, StringComparison.OrdinalIgnoreCase))
                          ?? (update.Name.EndsWith('…') && update.Name.Length > 4
                              ? free.FirstOrDefault(p => p.Name.StartsWith(update.Name[..^1], StringComparison.OrdinalIgnoreCase))
                              : free.FirstOrDefault(p => p.BareName.Length > 0 && string.Equals(p.BareName, InstalledProgram.Normalise(update.Name), StringComparison.OrdinalIgnoreCase)));
            if (program is null)
                others.Add(update);
            else
                matched[program] = update;
        }
        return (matched, others);
    }
}
