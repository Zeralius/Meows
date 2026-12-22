using Avalonia.Headless.XUnit;
using Meows.Disk;
using Meows.Plugins.Scent.Services;
using Meows.Plugins.Scent.ViewModels;

namespace Meows.Tests;

/// <summary>
/// Programs reads other people's commands and folder names and offers to act on them. What is
/// tested is the reading, with what a real machine has in it, and that a guess is never put as
/// more than a guess. Nothing here starts, updates, switches or recycles anything real.
/// </summary>
public sealed class ScentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meows-scent-" + Guid.NewGuid().ToString("N")[..10]);

    public ScentTests()
    {
        Directory.CreateDirectory(_root);
        TestStrings.Install();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    private static InstalledProgram Program(string name, string? location = null, string? uninstall = null, string key = "", string? publisher = null) =>
        new(name, publisher, "1.0", null, location, null, true, key, uninstall);

    [Theory]
    [InlineData("\"C:\\A b\\x.exe\" /quiet now", "C:\\A b\\x.exe", "/quiet now")]
    [InlineData("C:\\Program Files (x86)\\Over wolf\\Launcher.exe -silent", "C:\\Program Files (x86)\\Over wolf\\Launcher.exe", "-silent")]
    [InlineData("C:\\a.exe", "C:\\a.exe", "")]
    [InlineData("\"C:\\never closed.exe", "C:\\never closed.exe", "")]
    [InlineData("rundll32 thing,Entry", "rundll32", "thing,Entry")]
    public void A_command_comes_apart_with_or_without_its_quotes(string command, string program, string arguments) =>
        Assert.Equal((program, arguments), CommandLine.Split(command, _ => false));

    [Fact]
    public void Of_two_ways_to_read_a_command_the_program_that_is_there_wins() =>
        Assert.Equal(("C:\\My.exe files\\run.exe", "-x"), CommandLine.Split("C:\\My.exe files\\run.exe -x", p => p == "C:\\My.exe files\\run.exe"));

    [Fact]
    public void Windows_own_installer_is_asked_to_remove_and_not_to_change()
    {
        const string product = "{0F1B2C3D-0000-1111-2222-333344445555}";
        Assert.Equal((Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/X" + product), CommandLine.Uninstaller("MsiExec.exe /I" + product, _ => false));
        Assert.Null(CommandLine.Uninstaller("MsiExec.exe /I{not a product}", _ => false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("winget uninstall --product-code Helm.Helm")]
    [InlineData("\"C:\\gone\\unins000.exe\"")]
    public void An_uninstaller_that_is_not_there_is_not_guessed_at(string? command) => Assert.Null(CommandLine.Uninstaller(command, _ => false));

    private static readonly string[] Winget =
    [
        "   - ", "Name                      ID                    Version   Verfügbar  Quelle",
        "------------------------------------------------------------------------",
        "7-Zip 24.08 (x64)         7zip.7zip             24.08     25.01      winget",
        "Battle.net                Blizzard.BattleNet    Unknown   2.0.0      winget",
        "A program with a very lo… Some.VeryLongIdenti…  1.0       2.0        winget",
        "From the Store            9NBLGGH4NNS1          1.0       2.0        msstore",
        "4 Aktualisierungen verfügbar.",
    ];

    [Fact]
    public void Updates_are_read_whatever_language_winget_speaks()
    {
        var updates = Updates.Parse(Winget);
        Assert.Equal([new("7zip.7zip", "7-Zip 24.08 (x64)", "24.08", "25.01"), new("Blizzard.BattleNet", "Battle.net", "Unknown", "2.0.0"), updates[2]], updates);
        Assert.True(updates[0].CanInstall);
        Assert.False(updates[2].CanInstall);
    }

    [Fact]
    public void An_update_finds_its_program_and_one_that_does_not_stands_alone()
    {
        var seven = Program("7-Zip 24.07 (x64 edition)");
        var longer = Program("A program with a very long name");
        var (matched, others) = Updates.Match([seven, longer, Program("Zip")], Updates.Parse(Winget));
        Assert.Equal("25.01", matched[seven].Available);
        Assert.Equal("2.0", matched[longer].Available);
        Assert.Equal("Battle.net", Assert.Single(others).Name);
    }

    [Fact]
    public void Last_opened_is_unscrambled_and_a_record_without_a_time_says_nothing()
    {
        var when = new DateTime(2026, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        var data = new byte[72];
        BitConverter.TryWriteBytes(data.AsSpan(60), when.ToFileTimeUtc());
        Assert.Equal(new Opened(@"C:\Tools\App.exe", when.ToLocalTime()), LastOpened.Decode(@"P:\Gbbyf\Ncc.rkr", data));
        Assert.Null(LastOpened.Decode("x", new byte[72]));
        Assert.Null(LastOpened.Decode("x", new byte[16]));
    }

    [Fact]
    public void A_program_is_opened_by_its_folder_or_its_shortcut_and_else_not_known()
    {
        var (old, late) = (new DateTime(2025, 1, 1), new DateTime(2026, 1, 1));
        Opened[] opened = [new(@"C:\Tools\App\app.exe", old), new(@"C:\Start\App.lnk", late), new(@"C:\Tools\Apple\a.exe", late.AddDays(1))];
        Assert.Equal(late, LastOpened.Of(Program("App 2.1 (x64)", @"C:\Tools\App"), opened));
        Assert.Equal(old, LastOpened.Of(Program("Other", @"C:\Tools\App\"), opened));
        Assert.Null(LastOpened.Of(Program("Third"), opened));
    }

    [Fact]
    public void A_shared_folder_is_never_measured_as_one_programs()
    {
        Assert.Null(Installed.OwnFolder(@"C:\"));
        Assert.Null(Installed.OwnFolder(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\"));
        Assert.Null(Installed.OwnFolder(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\System32"));
        Assert.Null(Installed.OwnFolder("not a path"));
        Assert.Equal(@"C:\Tools\App", Installed.OwnFolder(@"C:\Tools\App\"));
    }

    [Theory]
    [InlineData("Notepad++", true)]
    [InlineData("SomePublisher", true)]
    [InlineData("discordptb", true)]
    [InlineData("runner", true)]
    [InlineData("ab", true)]
    [InlineData("LongGone", false)]
    public void A_folder_that_looks_at_all_like_something_here_is_owned(string folder, bool owned)
    {
        var owners = Leftovers.Owners([Program("Notepad++ (64-bit x64)", publisher: "Some Publisher"), Program("Discord")], [@"D:\bin\runner.exe"]);
        Assert.Equal(owned, Leftovers.IsOwned(folder, owners));
    }

    [Theory]
    [InlineData("76561198000000001/ER0000.sl2")]
    [InlineData("steam_autocloud.vdf")]
    [InlineData("Saved/Config/Game.ini")]
    [InlineData("slot1.sav")]
    public void Saved_games_are_called_that_and_never_probably_left_over(string file)
    {
        Assert.Equal(Doubt.Saves, Leftovers.Judge(OldFolderWith(file), DateTime.Now));
    }

    [Theory]
    [InlineData("cache.bin", Doubt.Probably)]
    [InlineData("bin/portable.exe", Doubt.Perhaps)]
    public void Old_is_probably_and_a_program_inside_is_perhaps(string file, Doubt expected) =>
        Assert.Equal(expected, Leftovers.Judge(OldFolderWith(file), DateTime.Now));

    private Contents OldFolderWith(string file)
    {
        var path = Path.Combine(_root, "Thing", file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "12345");
        File.SetLastWriteTime(path, DateTime.Now.AddYears(-1));
        var contents = Leftovers.Look(Path.Combine(_root, "Thing"), default);
        Assert.Equal(5, contents.Bytes);
        return contents;
    }

    [Fact]
    public void Known_folders_kept_ones_and_owned_ones_are_not_offered()
    {
        foreach (var name in new[] { "Microsoft Something", "Packages", "Keeper", "Discord", "LongGone" })
            Directory.CreateDirectory(Path.Combine(_root, name));
        var found = Leftovers.Find([_root, Path.Combine(_root, "not there")], Leftovers.Owners([Program("Discord")], []), [Path.Combine(_root, "keeper")], DateTime.Now, _ => { }, default);
        Assert.Equal(["LongGone"], found.Select(l => l.Name));
    }

    [Fact]
    public void The_startup_mark_is_Task_Managers()
    {
        Assert.True(Startup.IsOn(null));
        Assert.True(Startup.IsOn(new byte[] { 2, 0, 0, 0 }));
        Assert.True(Startup.IsOn(new byte[] { 6, 0, 0, 0 }));
        Assert.False(Startup.IsOn(new byte[] { 3, 0, 0, 0 }));
        Assert.Equal(new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, Startup.Mark(true, DateTime.UtcNow));
        var now = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var off = Startup.Mark(false, now);
        Assert.Equal((12, (byte)3, now), (off.Length, off[0], DateTime.FromFileTimeUtc(BitConverter.ToInt64(off, 4))));
    }

    [Theory]
    [InlineData("LogonTrigger", "\"C:\\a b\\x.exe\" -y")]
    [InlineData("BootTrigger", "\"C:\\a b\\x.exe\" -y")]
    [InlineData("CalendarTrigger", null)]
    public void Only_tasks_started_by_a_logon_or_the_boot_count(string trigger, string? command) =>
        Assert.Equal(command, Startup.TaskCommand($"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><{trigger}><Enabled>true</Enabled></{trigger}></Triggers>
              <Actions><Exec><Command>"C:\a b\x.exe"</Command><Arguments>-y</Arguments></Exec></Actions>
            </Task>
            """));

    [Fact]
    public void What_needs_an_administrator_is_not_switched()
    {
        var service = new StartupEntry(StartupKind.Service, "x", "x", "x.exe", null, true);
        Assert.False(service.CanSwitch);
        Assert.Throws<InvalidOperationException>(() => Startup.Switch(service, false));
    }

    [Fact]
    public void A_program_that_is_not_signed_says_so()
    {
        var file = Path.Combine(_root, "x.exe");
        File.WriteAllText(file, "not a program");
        Assert.Equal(new Maker(Signed.No, null), Signature.Of(file));
        Assert.Equal(Signed.Yes, Signature.Of(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "dotnet.exe") is var host && File.Exists(host) ? host : @"C:\Program Files\dotnet\dotnet.exe").Signed);
    }

    [AvaloniaFact]
    public void Switching_one_off_moves_it_down_and_switches_the_right_one()
    {
        var host = new FakeHost(_root);
        var asked = new List<(string, bool)>();
        using var model = new FlapViewModel(host, (e, on) => asked.Add((e.Key, on)));
        model.Show([(new(StartupKind.User, "one", "One", "a", null, true), new(Signed.Yes, "A")), (new(StartupKind.User, "two", "Two", "b", null, true), new(Signed.No, null)),
            (new(StartupKind.Service, "svc", "Svc", "c", null, true), new(Signed.Yes, "C"))]);
        Assert.Equal("Two", model.Entries[0].Name);

        model.Selected = model.Entries.Single(e => e.Name == "Svc");
        Assert.False(model.SwitchCommand.CanExecute(null));
        model.Selected = model.Entries[0];
        model.SwitchCommand.Execute(null);
        model.SwitchCommand.Execute(null);

        Assert.Equal([("two", false), ("two", true)], asked);
        Assert.Equal("Two", model.Selected?.Name);
        Assert.Equal(2, host.Store.Events.Count);
    }

    [AvaloniaFact]
    public void The_list_leaves_launcher_games_out_and_asks_before_uninstalling()
    {
        using var model = new ScentViewModel(new FakeHost(_root));
        model.Show([Program("Tool"), Program("Game", key: "Steam App 10")], [], [.. Updates.Parse(Winget).Take(1)], null);
        Assert.Equal(["7-Zip 24.08 (x64)", "Tool"], model.Programs.Select(p => p.Name).Order());
        Assert.True(model.HasGames);

        model.Selected = model.Programs.Single(p => p.Name != "Tool");
        Assert.False(model.UninstallCommand.CanExecute(null));
        Assert.True(model.UpdateCommand.CanExecute(null));
        model.Selected = model.Programs.Single(p => p.Name == "Tool");
        model.UninstallCommand.Execute(null);
        Assert.True(model.IsAsking);
        model.CancelUninstallCommand.Execute(null);
        Assert.False(model.IsAsking);

        model.FilterIndex = 1;
        Assert.Single(model.Programs);
    }

    [AvaloniaFact]
    public void A_folder_said_not_to_be_a_leftover_stays_off_and_one_that_would_not_go_stays_on()
    {
        var host = new FakeHost(_root);
        using var model = new BurrowViewModel(host);
        model.Show([new(@"C:\x\One", 5, null, Doubt.Probably), new(@"C:\x\Two", 5, null, Doubt.Perhaps)]);
        model.Selected = model.Leftovers[0];
        model.KeepCommand.Execute(null);
        Assert.Equal([@"C:\x\One"], host.LoadSettings<BurrowSettings>()!.Kept);

        model.Gone(model.Leftovers[0], new DeleteOutcome(0, 1, "in use"));
        Assert.Contains("in use", model.ErrorMessage);
        Assert.Single(model.Leftovers);
        model.Gone(model.Leftovers[0], new DeleteOutcome(1, 0, null));
        Assert.Empty(model.Leftovers);
        Assert.Equal([@"C:\x\Two"], Recycled.PathsOf(Assert.Single(host.Store.Events)));
    }
}
