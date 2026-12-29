using System.Buffers.Binary;
using Avalonia.Headless.XUnit;
using Meows.Plugins.Bristle.Services;
using Meows.Plugins.Bristle.ViewModels;

namespace Meows.Tests;

/// <summary>
/// A disk that is dying, which this PC cannot be asked for. What is tested is that growth is what
/// alarms, that old damage does not, and that a number a disk did not give is never called zero.
/// </summary>
public sealed class BristleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bristle-" + Guid.NewGuid().ToString("N")[..10]);

    public BristleTests() => TestStrings.Install();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    private static byte[] Ata(params (byte Id, ulong Raw)[] rows)
    {
        var page = new byte[512];
        for (var i = 0; i < rows.Length; i++)
        {
            page[2 + i * 12] = rows[i].Id;
            var raw = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(raw, rows[i].Raw);
            raw.AsSpan(0, 6).CopyTo(page.AsSpan(2 + i * 12 + 5));
        }
        page[511] = (byte)-page.Sum(b => b);
        return page;
    }

    [Fact]
    public void A_sata_disk_is_read_by_the_few_numbers_that_mean_the_same_everywhere()
    {
        // 60129542195 is how a real disk packs "51 degrees, coldest 14" into one number.
        var disk = DiskReader.ParseAta(Ata((5, 8), (9, 26479), (194, 60129542195), (197, 2), (198, 1), (199, 91)));
        Assert.True(disk.Tells);
        Assert.Equal((8L, 2L, 1L, 91L, 26479L, 51), (disk.Reallocated!.Value, disk.Pending!.Value, disk.Uncorrectable!.Value, disk.CableErrors!.Value, disk.Hours!.Value, disk.Temperature!.Value));
        Assert.Null(disk.Used);

        Assert.Null(DiskReader.ParseAta(Ata((9, 5))).Reallocated);
        var damaged = Ata((5, 8));
        damaged[100] ^= 1;
        Assert.False(DiskReader.ParseAta(damaged).Tells);
        Assert.False(DiskReader.ParseAta(new byte[512]).Tells);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0b00010, false)] // Only hot, which is judged by the temperature.
    [InlineData(0b00001, true)]
    [InlineData(0b01000, true)]
    public void An_nvme_disk_is_read_by_the_standard_page(byte warning, bool failing)
    {
        var page = new byte[512];
        page[0] = warning;
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(1), 273 + 53);
        page[5] = 23;
        BinaryPrimitives.WriteUInt64LittleEndian(page.AsSpan(48), 1000);
        BinaryPrimitives.WriteUInt64LittleEndian(page.AsSpan(128), 9147);
        var disk = DiskReader.ParseNvme(page)!;
        Assert.Equal((failing, 53, 23, 512_000_000L, 9147L, 0L), (disk.SaysFailing, disk.Temperature!.Value, disk.Used!.Value, disk.BytesWritten!.Value, disk.Hours!.Value, disk.Uncorrectable!.Value));
        Assert.Null(DiskReader.ParseNvme(new byte[512]));
    }

    private static readonly DiskHealth Well = new() { Id = "a", Model = "Disk A", Letters = "F:", Tells = true, IsMechanical = true, Reallocated = 0, Pending = 0, Uncorrectable = 0, CableErrors = 5, Temperature = 40 };

    private static Level LevelOf(DiskHealth now, DiskHealth? before) =>
        Verdicts.On(now, before is null ? null : (DateTime.Now.AddDays(-30), before))[0].Level;

    [Fact]
    public void Growth_alarms_and_old_damage_does_not()
    {
        Assert.Equal(Level.Good, LevelOf(Well, null));
        Assert.Equal(Level.Good, LevelOf(Well, Well));
        Assert.Equal(Level.Note, LevelOf(Well with { Reallocated = 8 }, null));
        Assert.Equal(Level.Note, LevelOf(Well with { Reallocated = 8 }, Well with { Reallocated = 8 }));
        Assert.Equal(Level.Watch, LevelOf(Well with { Reallocated = 9 }, Well with { Reallocated = 8 }));
        Assert.Equal(Level.Watch, LevelOf(Well with { Uncorrectable = 1 }, Well));
        Assert.Equal(Level.Watch, LevelOf(Well with { Pending = 1 }, null));
        Assert.Equal(Level.Note, LevelOf(Well with { CableErrors = 9 }, Well));
        Assert.Equal(Level.Failing, LevelOf(Well with { SaysFailing = true, Pending = 1 }, Well));
        Assert.Equal(Level.Silent, LevelOf(new DiskHealth { Model = "USB" }, null));
    }

    [Fact]
    public void Two_disks_that_call_themselves_the_same_stay_two()
    {
        var twins = History.Distinct(new DayReading(DateTime.Now, [Well with { Letters = "D:" }, Well with { Letters = "E:" }, Well with { Id = "b" }]));

        Assert.Equal(["a", "a#2", "b"], twins.Disks.Select(d => d.Id));
        Assert.Equal(["D:", "E:"], twins.Disks.Take(2).Select(d => d.Letters));
    }

    [Fact]
    public void A_no_without_numbers_is_not_a_clean_bill_of_health()
    {
        Assert.Equal(Level.Silent, LevelOf(DiskReader.Predicted(new DiskHealth { Model = "USB" }, false), null));
        Assert.Equal(Level.Failing, LevelOf(DiskReader.Predicted(new DiskHealth { Model = "USB" }, true), null));
        Assert.Equal(Level.Good, LevelOf(DiskReader.Predicted(Well, false), null));
    }

    [Theory]
    [InlineData(true, 59, Level.Good)]
    [InlineData(true, 60, Level.Watch)]
    [InlineData(false, 61, Level.Good)]
    [InlineData(false, 80, Level.Watch)]
    public void Hot_is_not_the_same_for_a_hard_disk_and_an_ssd(bool mechanical, int degrees, Level level) =>
        Assert.Equal(level, LevelOf(Well with { IsMechanical = mechanical, Temperature = degrees }, null));

    [Fact]
    public void A_disk_is_compared_with_a_month_ago_or_with_the_oldest_there_is()
    {
        var now = new DateTime(2026, 12, 22, 12, 0, 0);
        DayReading On(int daysAgo, long bad) => new(now.AddDays(-daysAgo), [Well with { Reallocated = bad }]);
        IReadOnlyList<DayReading> all = [On(90, 1), On(40, 2), On(31, 3), On(20, 4), On(0, 5)];
        Assert.Equal(3, History.Earlier(all, "a", now, 30)!.Value.Disk.Reallocated);
        Assert.Equal(4, History.Earlier([On(20, 4), On(10, 6), On(0, 5)], "a", now, 30)!.Value.Disk.Reallocated);
        Assert.Null(History.Earlier([On(0, 5)], "a", now, 30));
        Assert.Null(History.Earlier(all, "b", now, 30));
        // The view asks for the first reading there is.
        Assert.Equal(1, History.Earlier(all, "a", now, null)!.Value.Disk.Reallocated);
    }

    [Fact]
    public void One_reading_a_day_is_kept_and_a_broken_file_is_put_aside()
    {
        var day = new DateTime(2026, 12, 22, 8, 0, 0);
        var history = History.With(History.With([], new DayReading(day, [Well])), new DayReading(day.AddHours(6), [Well with { Hours = 7 }]));
        Assert.Equal(7, Assert.Single(history).Disks[0].Hours);
        History.Save(_root, history);
        Assert.Equal(Well with { Hours = 7 }, Assert.Single(History.Load(_root)).Disks[0]);

        File.WriteAllText(Path.Combine(_root, History.FileName), "{ not");
        Assert.Empty(History.Load(_root));
        Assert.Equal("{ not", File.ReadAllText(Path.Combine(_root, History.FileName + ".unreadable")));
    }

    [AvaloniaFact]
    public void A_disk_getting_worse_is_said_once_in_the_history_and_stays_up_until_it_is_not()
    {
        var host = new FakeHost(_root);
        using var model = new BristleViewModel(host, () => []);
        Assert.Null(model.Glance());
        model.Take(new DayReading(DateTime.Now.AddDays(-2), [Well]));
        Assert.Empty(host.Conditions);
        Assert.False(model.Glance()!.IsTrouble);

        model.Take(new DayReading(DateTime.Now.AddDays(-1), [Well with { Reallocated = 3 }]));
        model.Take(new DayReading(DateTime.Now, [Well with { Reallocated = 4 }]));
        Assert.Contains("F:", Assert.Single(host.Conditions).Value);
        Assert.Equal("worse", Assert.Single(host.Store.Events).Kind);
        Assert.True(model.Glance()!.IsTrouble);
        Assert.Equal("4", model.Selected!.Facts.Single(f => f.Before == "0" && f.Now == "4").Now);

        model.Take(new DayReading(DateTime.Now, [Well]));
        Assert.Empty(host.Conditions);
    }

    [Fact]
    public void Reading_this_pc_does_not_throw_and_names_what_it_finds()
    {
        Assert.All(DiskReader.ReadAll(), d => Assert.NotEmpty(d.Model));
    }
}
