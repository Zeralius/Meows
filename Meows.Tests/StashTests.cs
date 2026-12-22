using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Avalonia.Headless.XUnit;
using Meows.Disk;
using Meows.Plugins.Abstractions;
using Meows.Plugins.Stash.Services;
using Meows.Plugins.Stash.ViewModels;

namespace Meows.Tests;

/// <summary>
/// Stash copies things into other people's work and says they are licensed, so what is tested is
/// that it never says yes where the catalogue did not, never overwrites, and never leaves the
/// folder it was pointed at.
/// </summary>
public sealed class StashTests : IDisposable
{
    private const string CatalogueText = """
        # Library

        | Folder | What |
        |---|---|
        | `Secret/` | Private: people's addresses |
        | `Branding/` | the logo, and the testers list (private) |

        ## Audio

        | Pack | Path | What | Licence | Credit | Status |
        |---|---|---|---|---|---|
        | **Kenney** | `Audio/Kenney` | sounds | [CC0](https://x.y) | none | ✅ |
        | Kenney extras | `Audio/Kenney/Extra` | sounds | ask | none | ⚠️ |
        | Photos | `Photos/Pexels`, `Pixabay`, `Other/…` | photos | Pexels | none | ✅ |
        | Ripped | `Ripped` | games | none | | ⛔ |
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "meows-stash-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly string _library;
    private readonly string _project;

    public StashTests()
    {
        _library = Path.Combine(_root, "library");
        _project = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(_library, "_index"));
        Directory.CreateDirectory(Path.Combine(_project, ".git"));
        File.WriteAllText(Path.Combine(_library, "_CATALOG.md"), CatalogueText);
        Put("Audio/Kenney/coin.wav", "coin");
        Put("Audio/Kenney/Extra/coin2.wav", "coin two");
        Put("Ripped/coin3.wav", "ripped");
        File.WriteAllLines(Path.Combine(_library, "_index", "all.txt"),
        [
            "# Top/Pack", "Audio/Kenney/coin.wav", "Audio/Kenney/Extra/coin2.wav", "Ripped/coin3.wav",
            "Audio/Kenney/coins/readme.txt", "Branding/Testers/coin-people.txt", "Secret/coin-people.txt", "Unknown/coin4.wav",
        ]);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    private void Put(string path, string text)
    {
        var full = Path.Combine(_library, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    [Theory]
    [InlineData("Audio/Kenney/coin.wav", Standing.Usable)]
    [InlineData("Audio/Kenney/Extra/coin2.wav", Standing.CheckFirst)]
    [InlineData("Audio/KenneyFake/coin.wav", Standing.Unlisted)]
    [InlineData("Photos/Pixabay/a.jpg", Standing.Usable)]
    [InlineData("Ripped/coin3.wav", Standing.Never)]
    [InlineData("Unknown/coin4.wav", Standing.Unlisted)]
    [InlineData("_DO NOT USE/x.wav", Standing.Never)]
    [InlineData("Tabletop (personal use)/x.png", Standing.Never)]
    public void The_nearest_folder_decides_and_silence_is_not_a_yes(string path, Standing expected) =>
        Assert.Equal(expected, Catalogue.Parse(CatalogueText).For(path).Standing);

    [Fact]
    public void A_pack_keeps_its_licence_in_plain_words()
    {
        var pack = Catalogue.Parse(CatalogueText).For("Audio/Kenney/coin.wav");
        Assert.Equal(("Kenney", "CC0"), (pack.Name, pack.Licence));
    }

    [Fact]
    public void A_search_needs_every_word_puts_names_first_and_leaves_private_folders_out()
    {
        var catalogue = Catalogue.Parse(CatalogueText);
        Found Search(string query, AssetKind kind, Standing worst) => LibraryIndex.Search(_library, catalogue, query, kind, worst, 10, default);

        Assert.Equal(["Audio/Kenney/coin.wav", "Audio/Kenney/coins/readme.txt"], Search("COIN", AssetKind.All, Standing.Usable).Assets.Select(a => a.Line));
        Assert.Equal(4, Search("coin wav", AssetKind.Sounds, Standing.Never).Total);
        Assert.DoesNotContain(Search("coin", AssetKind.All, Standing.Never).Assets, a => a.Path.Contains("people"));
        Assert.Single(LibraryIndex.Search(_library, catalogue, "coin", AssetKind.All, Standing.Never, 1, default).Assets);
    }

    [Fact]
    public void Lines_longer_than_the_buffer_and_a_last_one_without_an_end_are_read()
    {
        var name = new string('x', 300_000) + "needle.png";
        File.WriteAllText(Path.Combine(_library, "_index", "long.txt"), $"# a\r\n{name}\r\nAudio/last-needle.png");
        var found = LibraryIndex.Search(_library, Catalogue.Empty, "needle", AssetKind.Pictures, Standing.Never, 10, default);
        Assert.Equal(["Audio/last-needle.png", name], found.Assets.Select(a => a.Line));
    }

    [Fact]
    public async Task A_copy_never_overwrites_and_leaves_no_half_file()
    {
        var into = Path.Combine(_project, "Assets");
        var coin = Asset.Of("Audio/Kenney/coin.wav");
        Assert.Equal(Took.Copied, await Taking.TakeAsync(_library, coin, into, default));
        Assert.Equal(Took.AlreadyThere, await Taking.TakeAsync(_library, coin, into, default));
        File.WriteAllText(Path.Combine(into, "coin.wav"), "mine");
        Assert.Equal(Took.NameTaken, await Taking.TakeAsync(_library, coin, into, default));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(into, "coin.wav")));
        Assert.Single(Directory.GetFiles(into));
    }

    [Fact]
    public async Task Nothing_is_read_from_outside_the_library_or_written_into_it()
    {
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "secret");
        Assert.Equal(Took.NotFound, await Taking.TakeAsync(_library, Asset.Of("../secret.txt"), _project, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Taking.TakeAsync(_library, Asset.Of("Audio/Kenney/coin.wav"), Path.Combine(_library, "Audio"), default));
    }

    [Fact]
    public async Task One_file_comes_out_of_a_zip_under_its_own_name_only()
    {
        using (var zip = ZipFile.Open(Path.Combine(_library, "pack.zip"), ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "a/door.wav", "../../evil.wav" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(name);
            }
        }
        var into = Path.Combine(_project, "Assets");
        Assert.Equal(Took.Copied, await Taking.TakeAsync(_library, Asset.Of("pack.zip :: a/door.wav"), into, default));
        Assert.Equal(Took.Copied, await Taking.TakeAsync(_library, Asset.Of("pack.zip :: ../../evil.wav"), into, default));
        Assert.Equal(Took.NotFound, await Taking.TakeAsync(_library, Asset.Of("pack.zip :: a/window.wav"), into, default));
        Assert.Equal(["door.wav", "evil.wav"], Directory.GetFiles(into).Select(Path.GetFileName).Order());
        Assert.False(File.Exists(Path.Combine(_root, "evil.wav")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_file_comes_out_of_a_unitypackage_by_the_path_it_has_in_Unity(bool zipped)
    {
        var file = File.Create(Path.Combine(_library, "pack.unitypackage"));
        await using (var stream = zipped ? new GZipStream(file, CompressionLevel.Fastest) : (Stream)file)
        await using (var tar = new TarWriter(stream))
        {
            foreach (var (guid, path) in new[] { ("aaa", "Assets/one.fbx"), ("bbb", "Assets/two.fbx") })
            {
                // Unity writes the file before its name.
                await tar.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, $"{guid}/asset") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(path + " data")) });
                await tar.WriteEntryAsync(new UstarTarEntry(TarEntryType.RegularFile, $"{guid}/pathname") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(path + "\n00")) });
            }
        }
        Assert.Equal(Took.Copied, await Taking.TakeAsync(_library, Asset.Of("pack.unitypackage :: Assets/two.fbx"), _project, default));
        Assert.Equal("Assets/two.fbx data", File.ReadAllText(Path.Combine(_project, "two.fbx")));
    }

    private static readonly Taken Coin = new(new Pack("Kenney", "Audio/Kenney/", "CC0 | free", "Kenney", Standing.Usable), "Kenney", ["coin.wav"], "Assets/Audio", "the coin");

    [Fact]
    public void The_line_fits_the_table_the_project_already_has()
    {
        const string text = "# Licences\r\n\r\n| Tool | Version |\r\n|---|---|\r\n| x | 1 |\r\n\r\n| Item | Used for | Source | Licence | Added in |\r\n|---|---|---|---|---|\r\n| Font | text | web | OFL | M0 |\r\n\r\nAfter.\r\n";
        var written = Register.Add(text, [Coin], new DateTime(2026, 12, 22));
        Assert.Contains("| Font | text | web | OFL | M0 |\r\n| `coin.wav` | the coin, `Assets/Audio` | Kenney | CC0 \\| free. Credit: Kenney | 2026-12-22 |\r\n\r\nAfter.\r\n", written);
        Assert.Equal(text.Length, written.Replace("| `coin.wav` | the coin, `Assets/Audio` | Kenney | CC0 \\| free. Credit: Kenney | 2026-12-22 |\r\n", "").Length);
    }

    [Fact]
    public void A_project_without_a_table_gets_one_and_keeps_its_text()
    {
        var written = Register.Add("# Ours\n\nWords.\n", [Coin], new DateTime(2026, 12, 22));
        Assert.StartsWith("# Ours\n\nWords.\n\n| Item | Used for | Source | Licence | Credit | Added |\n|---|---|---|---|---|---|\n| `coin.wav` | ", written);
        Assert.Contains("| `coin.wav` |", Register.Add(written, [Coin], DateTime.Today));
        Assert.Single(written.Split('\n'), l => l.StartsWith("| Item"));
    }

    private async Task<StashViewModel> Ready(string query, int show)
    {
        var host = new FakeHost(Path.Combine(_root, "data"));
        host.Work.Runs = true;
        var model = new StashViewModel(host) { ShowIndex = show };
        await model.UseLibraryAsync(_library);
        model.UseTarget(Path.Combine(_project, "Assets"));
        model.Query = query;
        await model.SearchAsync();
        return model;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 250 && !done(); i++)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            await Task.Delay(20);
        }
        Assert.True(done());
    }

    [AvaloniaFact]
    public async Task Copying_writes_the_licence_line_into_the_project()
    {
        using var model = await Ready("kenney coin.wav", 0);
        model.Chosen.Add(Assert.Single(model.Assets));
        model.UsedFor = "the coin";
        Assert.True(model.CanCopy);
        model.CopyCommand.Execute(null);

        await Until(() => File.Exists(Path.Combine(_project, "docs", "LICENSES.md")));
        await Until(() => model.CanCopy);
        Assert.Null(model.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(_project, "Assets", "coin.wav")));
        Assert.Contains("| `coin.wav` | the coin, `Assets` | Kenney | CC0 |", File.ReadAllText(Path.Combine(_project, "docs", "LICENSES.md")));
    }

    [AvaloniaFact]
    public async Task Ctrl_K_finds_what_was_found_last_and_picks_it()
    {
        using var model = await Ready("coin", 2);
        Assert.Empty(model.Search("window", 5));
        Assert.Single(model.Search("coin3", 5)).Open();
        Assert.Equal("coin3.wav", Assert.IsType<AssetViewModel>(Assert.Single(model.Chosen)).Name);
    }

    [AvaloniaFact]
    public async Task Home_hears_of_a_library_that_is_gone_and_of_nothing_else()
    {
        using var model = await Ready("coin", 0);
        Assert.Null(model.Glance());
        Directory.Move(Path.Combine(_library, "_index"), Path.Combine(_library, "_elsewhere"));
        Assert.True(model.Glance()?.IsTrouble);
    }

    [AvaloniaFact]
    public async Task What_the_catalogue_forbids_is_not_copied_and_what_it_doubts_asks()
    {
        using var model = await Ready("coin3", 2);
        model.Chosen.Add(Assert.Single(model.Assets));
        model.CopyCommand.Execute(null);
        Assert.True(model.HasError);
        Assert.False(model.IsAsking);

        model.Query = "coin2";
        await model.SearchAsync();
        model.Chosen.Add(Assert.Single(model.Assets));
        model.CopyCommand.Execute(null);
        Assert.True(model.IsAsking);
        model.CancelCopyCommand.Execute(null);
        Assert.False(model.IsAsking);
        Assert.False(Directory.Exists(Path.Combine(_project, "Assets")));
    }
}
