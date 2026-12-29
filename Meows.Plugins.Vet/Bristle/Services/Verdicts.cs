namespace Meows.Plugins.Bristle.Services;

public enum Level
{
    /// <summary>It does not tell anything about its health.</summary>
    Silent,

    Good,

    /// <summary>Worth knowing and nothing to do about: old damage that is not growing.</summary>
    Note,

    /// <summary>Something is getting worse. Check the backup.</summary>
    Watch,

    /// <summary>The disk itself expects to fail.</summary>
    Failing,
}

/// <summary>One sentence about a disk: a key in the catalogue and what goes into it.</summary>
public sealed record Remark(Level Level, string Key, params object[] With);

/// <summary>
/// What the numbers mean. A count that stands still for months says little; the same count growing
/// says a lot, so most of this compares with the last month.
/// </summary>
public static class Verdicts
{
    public const int Days = 30;

    /// <summary>Above these a disk is running too hot, by what makers allow in use.</summary>
    public const int HotMechanical = 60, HotSolid = 80;

    public const int WornOut = 90;

    public static IReadOnlyList<Remark> On(DiskHealth disk, (DateTime At, DiskHealth Disk)? before)
    {
        var earlier = before?.Disk;
        if (!disk.Tells)
            return [new Remark(Level.Silent, "bristle.says.nothing")];

        var remarks = new List<Remark>();
        if (disk.SaysFailing)
            remarks.Add(new Remark(Level.Failing, "bristle.says.failing"));
        if (disk.Pending is > 0 and var pending)
            remarks.Add(new Remark(Level.Watch, "bristle.says.pending", pending));

        void Count(long? now, long? was, string key, Level growing)
        {
            if (now is not > 0)
                return;
            if (now > was)
                remarks.Add(new Remark(growing, key + ".more", now, now - was, before!.Value.At));
            else if (was is null)
                remarks.Add(new Remark(Level.Note, key + ".first", now));
            else
                remarks.Add(new Remark(Level.Note, key, now, before!.Value.At));
        }

        Count(disk.Uncorrectable, earlier?.Uncorrectable, "bristle.says.uncorrectable", Level.Watch);
        Count(disk.Reallocated, earlier?.Reallocated, "bristle.says.reallocated", Level.Watch);
        // Nearly every cable has lost a few over the years, so only new ones are worth a word.
        if (disk.CableErrors > earlier?.CableErrors)
            Count(disk.CableErrors, earlier?.CableErrors, "bristle.says.cable", Level.Note);

        if (disk.Used >= WornOut)
            remarks.Add(new Remark(Level.Watch, "bristle.says.worn", disk.Used));
        if (disk.Temperature is { } degrees && degrees >= (disk.IsMechanical == true ? HotMechanical : HotSolid))
            remarks.Add(new Remark(Level.Watch, "bristle.says.hot", degrees));

        return remarks.Count > 0 ? [.. remarks.OrderByDescending(r => r.Level)] : [new Remark(Level.Good, "bristle.says.good")];
    }
}
