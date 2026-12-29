using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Meows.Plugins.Tongue.Services;
using Meows.Plugins.Tongue.ViewModels;

namespace Meows.Tests;

/// <summary>
/// The words in pictures: found although they were read a little wrong, read once, forgotten when
/// asked, and never at the price of touching the pictures.
/// </summary>
public sealed class TongueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tongue-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly string _shots;

    public TongueTests()
    {
        TestStrings.Install();
        _shots = Path.Combine(_root, "shots");
        Directory.CreateDirectory(Path.Combine(_shots, "2026"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    private static TextIndex Index(string root, params (string Name, string Text)[] entries)
    {
        var index = new TextIndex(Path.Combine(root, "texts.jsonl"));
        for (var i = 0; i < entries.Length; i++)
            index.Put(new Entry(Path.Combine(root, entries[i].Name), 1, new DateTime(2026, 1, 1 + i), entries[i].Text));
        return index;
    }

    [Theory]
    [InlineData("example.com", "https://shop.examplecom", false)]
    [InlineData("example.com", "https://shop.exarnple.com", true)]
    [InlineData("bot.example", "bot.exampIe", true)]
    [InlineData("80070005", "Error 0x8OO7OOO5", true)]
    [InlineData("inter", "the intern", true)]
    [InlineData("rechnung fur", "Rechnung für Mai", true)]
    [InlineData("MAI rechnung", "Rechnung für Mai", true)]
    [InlineData("rechnung juni", "Rechnung für Mai", false)]
    [InlineData("   ", "anything", false)]
    public void A_word_read_a_little_wrong_is_still_found(string query, string text, bool found) =>
        Assert.Equal(found ? 1 : 0, Index(_root, ("a.png", text)).Search(query, 10).Total);

    [Fact]
    public void What_was_read_right_comes_before_what_only_looks_alike_and_the_name_counts()
    {
        var index = Index(_root, ("old.png", "modern"), ("new.png", "modem"), ("newer.png", "modern"), ("modern.png", ""));
        Assert.Equal(["modern.png", "newer.png", "old.png", "new.png"], index.Search("modern", 10).Entries.Select(e => Path.GetFileName(e.Path)));
        var few = index.Search("modern", 2);
        Assert.Equal((2, 4), (few.Entries.Count, few.Total));
    }

    [Fact]
    public void The_words_around_a_hit_are_shown_also_when_it_only_looks_alike()
    {
        var text = string.Join(' ', Enumerable.Repeat("filler", 60)) + "\nthe exarnple stands here\n" + string.Join(' ', Enumerable.Repeat("tail", 60));
        Assert.Contains("exarnple stands here", Words.Around(text, ["example"]));
        Assert.Contains("stands here", Words.Around(text, ["stands"]));
        Assert.Equal("short", Words.Around("short", ["nothing"]));
        Assert.Equal("", Words.Around("", ["nothing"]));
    }

    [Fact]
    public void The_index_survives_a_restart_and_a_broken_line()
    {
        var index = Index(_root, ("a.png", "eins\nzwei \"drei\""), ("b.png", "vier"));
        index.Save();
        File.AppendAllText(Path.Combine(_root, "texts.jsonl"), "{ half a li");
        var again = new TextIndex(Path.Combine(_root, "texts.jsonl"));
        again.Load();
        Assert.Equal(2, again.Count);
        Assert.Equal("eins\nzwei \"drei\"", Assert.Single(again.Search("drei", 5).Entries).Text);
    }

    private sealed class FakeReader : ITextReader
    {
        public List<string> Read { get; } = [];

        public bool IsAvailable { get; set; } = true;

        public Task<string> ReadAsync(string path, CancellationToken token)
        {
            Read.Add(Path.GetFileName(path));
            return Path.GetFileName(path) switch
            {
                "broken.png" => throw new InvalidOperationException("no picture"),
                "busy.png" => throw new IOException("in use"),
                _ => Task.FromResult(File.ReadAllText(path)),
            };
        }
    }

    private void Shot(string name, string text) => File.WriteAllText(Path.Combine(_shots, name), text);

    [AvaloniaFact]
    public async Task A_picture_is_read_once_and_again_only_when_it_changed()
    {
        Shot("a.png", "alpha");
        Shot(Path.Combine("2026", "b.pdf"), "beta");
        Shot("notes.txt", "gamma");
        Shot("broken.png", "x");
        Shot("busy.png", "x");
        var reader = new FakeReader();
        using var model = new TongueViewModel(new FakeHost(_root), () => reader);
        model.AddFolder(_shots);
        await model.LookAsync(default);
        Assert.Equal(["a.png", "b.pdf", "broken.png", "busy.png"], reader.Read.Order());

        // The unreadable one is not tried again, the one that was in use is.
        reader.Read.Clear();
        await model.LookAsync(default);
        Assert.Equal(["busy.png"], reader.Read);

        Shot("a.png", "alpha again");
        File.Delete(Path.Combine(_shots, "2026", "b.pdf"));
        reader.Read.Clear();
        await model.LookAsync(default);
        Assert.Equal(["a.png", "busy.png"], reader.Read.Order());
        Assert.Empty(model.Search("beta", 5));

        model.Query = "again";
        await model.SearchAsync();
        Assert.Equal("a.png", Assert.Single(model.Results).Name);
        Assert.Equal("a.png", Assert.Single(model.Search("again", 5)).Title);
    }

    [AvaloniaFact]
    public async Task Taking_a_folder_off_deletes_its_words_and_never_the_pictures()
    {
        Shot("a.png", "secret");
        var host = new FakeHost(_root);
        using var model = new TongueViewModel(host, () => new FakeReader());
        model.AddFolder(_shots);
        await model.LookAsync(default);
        var file = Path.Combine(host.DataDirectory, "texts.jsonl");
        Assert.Contains("secret", File.ReadAllText(file));

        model.RemoveFolderCommand.Execute(_shots);
        for (var i = 0; i < 200 && File.ReadAllText(file).Contains("secret"); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Assert.DoesNotContain("secret", File.ReadAllText(file));
        Assert.True(File.Exists(Path.Combine(_shots, "a.png")));
        Assert.True(model.HasNoFolders);
    }

    [AvaloniaFact]
    public async Task A_folder_that_is_not_there_right_now_keeps_its_words()
    {
        Shot("a.png", "holiday");
        using var model = new TongueViewModel(new FakeHost(_root), () => new FakeReader());
        model.AddFolder(_shots);
        await model.LookAsync(default);
        Directory.Move(_shots, _shots + "-unplugged");
        await model.LookAsync(default);
        Assert.Single(model.Search("holiday", 5));
    }

    [AvaloniaFact]
    public void A_folder_inside_another_is_not_searched_twice()
    {
        using var model = new TongueViewModel(new FakeHost(_root), () => new FakeReader());
        model.AddFolder(Path.Combine(_shots, "2026"));
        model.AddFolder(_shots + Path.DirectorySeparatorChar);
        Assert.Equal([_shots], model.Folders);
        model.AddFolder(Path.Combine(_shots, "2026"));
        Assert.True(model.HasError);
        Assert.Single(model.Folders);
    }

    [Fact]
    public void A_file_only_in_the_cloud_is_told_apart()
    {
        Assert.True(Pictures.IsInTheCloud(FileAttributes.Archive | (FileAttributes)0x00400000));
        Assert.False(Pictures.IsInTheCloud(FileAttributes.Archive | FileAttributes.ReadOnly));
    }

    /// <summary>One page with one line on it, as small as a PDF gets.</summary>
    private static byte[] Pdf(string line)
    {
        var content = $"BT /F1 24 Tf 60 700 Td ({line}) Tj ET";
        string[] objects =
        [
            "<</Type/Catalog/Pages 2 0 R>>", "<</Type/Pages/Kids[3 0 R]/Count 1>>",
            "<</Type/Page/Parent 2 0 R/MediaBox[0 0 595 842]/Contents 4 0 R/Resources<</Font<</F1 5 0 R>>>>>>",
            $"<</Length {content.Length}>>stream\n{content}\nendstream", "<</Type/Font/Subtype/Type1/BaseFont/Helvetica>>",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var places = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            places.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj{objects[i]}endobj\n");
        }
        var table = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var place in places)
            pdf.Append($"{place:D10} 00000 n \n");
        pdf.Append($"trailer<</Size {objects.Length + 1}/Root 1 0 R>>\nstartxref\n{table}\n%%EOF");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    [Fact]
    public async Task Windows_reads_a_real_picture_and_a_real_pdf()
    {
        var reader = NoReader.Best();
        if (!reader.IsAvailable)
            Assert.Skip("Windows has no text recognition here.");

        var index = new TextIndex(Path.Combine(_root, "texts.jsonl"));
        var picture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "words.png");
        var pdf = Path.Combine(_root, "letter.pdf");
        await File.WriteAllBytesAsync(pdf, Pdf("Invoice from the cattery"));
        foreach (var file in new[] { picture, pdf })
            index.Put(new Entry(file, 1, DateTime.UtcNow, await reader.ReadAsync(file, default)));

        Assert.Equal(picture, Assert.Single(index.Search("0x80070005 denied", 5).Entries).Path);
        Assert.Equal(picture, Assert.Single(index.Search("Meerschweinchen", 5).Entries).Path);
        Assert.Equal(pdf, Assert.Single(index.Search("cattery invoice", 5).Entries).Path);
        // Both can be moved right away: nothing holds on to them.
        File.Delete(pdf);
    }
}
