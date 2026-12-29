using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meows.Plugins.Bristle.Services;

/// <summary>Every disk on one day.</summary>
public sealed record DayReading(DateTime At, IReadOnlyList<DiskHealth> Disks);

/// <summary>One reading per day in one file. The latest of a day counts.</summary>
public static class History
{
    /// <summary>A little over two years.</summary>
    public const int Keep = 800;

    public const string FileName = "drives.json";

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Oldest first. A file that cannot be read is put aside, not written over.</summary>
    public static IReadOnlyList<DayReading> Load(string folder)
    {
        var file = Path.Combine(folder, FileName);
        if (!File.Exists(file))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<DayReading>>(File.ReadAllText(file), Json) ?? [];
        }
        catch (JsonException)
        {
            File.Move(file, file + ".unreadable", overwrite: true);
            return [];
        }
    }

    /// <summary>
    /// The reading with every disk told apart. Two alike in one case can give the same name and the
    /// same number, or no number at all, and are then counted: "…#2".
    /// </summary>
    public static DayReading Distinct(DayReading reading)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return reading with
        {
            Disks = [.. reading.Disks.Select(d =>
            {
                var n = seen[d.Id] = seen.GetValueOrDefault(d.Id) + 1;
                return n == 1 ? d : d with { Id = $"{d.Id}#{n}" };
            })],
        };
    }

    public static IReadOnlyList<DayReading> With(IReadOnlyList<DayReading> history, DayReading today) =>
        [.. history.Where(r => r.At.Date != today.At.Date).Append(today).OrderBy(r => r.At).TakeLast(Keep)];

    public static void Save(string folder, IReadOnlyList<DayReading> history)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, FileName);
        File.WriteAllText(file + ".new", JsonSerializer.Serialize(history, Json));
        File.Move(file + ".new", file, overwrite: true);
    }

    /// <summary>
    /// What to compare a disk with: its newest reading that is at least that many days old, or else its
    /// oldest one. Without a number of days, the oldest one. Null when there is nothing before today.
    /// </summary>
    public static (DateTime At, DiskHealth Disk)? Earlier(IReadOnlyList<DayReading> history, string id, DateTime now, int? days)
    {
        (DateTime At, DiskHealth Disk)? found = null;
        foreach (var reading in history.Where(r => r.At.Date < now.Date))
        {
            if (reading.Disks.FirstOrDefault(d => d.Id == id && d.Tells) is not { } disk)
                continue;
            if (found is not null && (days is null || reading.At.Date > now.Date.AddDays(-days.Value)))
                break;
            found = (reading.At, disk);
        }
        return found;
    }
}
