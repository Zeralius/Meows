using System.Net;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Meows.Disk;
using Meows.Plugins.Catwalk.Services;
using Meows.Plugins.Catwalk.ViewModels;

namespace Meows.Tests;

/// <summary>
/// Catwalk reads plans people and agents write by hand and sends answers agents act on, so what
/// is tested is that a plan is read as written, that an answer goes to the question it was typed
/// under, and that nothing typed is lost.
/// </summary>
public sealed class CatwalkTests : IDisposable
{
    private const string Plan = """
        # Tidepool: release plan

        Status marks: `[ ]` open, `[x]` done.

        ## Next three steps

        1. **Z, now:** open the `partner` account,
           which takes weeks.
        2. An agent: build the demo.

        ---

        ## 4. Steam checklist

        ### 4.1 Account

        - [ ] **Z** Pay the [fee](https://example.com)
              and note the ID.
        - [x] 2026-10-01 **A** Write the text.
        - [~] **A** Achievements.
        - [ ] **Z+A** Fill in the survey.
        - [ ] D: identity check
        - [ ] Nobody named.

        ```
        - [ ] not a step
        ```
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "catwalk-" + Guid.NewGuid().ToString("N")[..10]);

    public CatwalkTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (Exception) { }
    }

    private string Put(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private void Png(string path, int width, int height)
    {
        var bytes = new byte[32];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        File.WriteAllBytes(Put(path, ""), bytes);
    }

    [Fact]
    public void A_plan_is_read_as_it_is_written()
    {
        var plan = ReleasePlan.Parse(Plan);

        Assert.Equal("Tidepool", plan.Title);
        Assert.Equal(["Z, now: open the partner account, which takes weeks.", "An agent: build the demo."], plan.Next);
        Assert.Equal(6, plan.Steps.Count);
        Assert.Equal(1, plan.Done);
        Assert.Equal(["Z", "", "A", "Z+A", "D", ""], plan.Steps.Select(s => s.Owner));
        Assert.Equal("Pay the fee and note the ID.", plan.Steps[0].Text);
        Assert.Equal("4.1 Account", plan.Steps[0].Section);
        Assert.Equal(StepState.Partly, plan.Steps[2].State);
        Assert.Equal([true, true, false, true, true, true], plan.Steps.Select(s => s.NeedsAPerson));
        Assert.True(plan.ForSteam);
        Assert.False(plan.ForItch);
    }

    [Fact]
    public void Next_steps_under_a_bold_line_are_found_too()
    {
        var plan = ReleasePlan.Parse("# X\n\n**Next three steps for somebody**\n1. One.\n2. `[x] 2026-10-01` Old.\n   More of it.\n3. Two.\n\nThree is not one.\n");
        Assert.Equal(["One.", "Two."], plan.Next);
    }

    [Fact]
    public void A_second_working_copy_is_not_a_second_game()
    {
        Put("game/docs/RELEASE.md", "# Game: release plan");
        Directory.CreateDirectory(Path.Combine(_root, "game", ".git"));
        Put("game-copy/docs/RELEASE.md", "# Game: release plan");
        Put("game-copy/.git", "gitdir: elsewhere");
        Put("no-plan/readme.md", "");

        var found = Projects.Read([_root], [_root.Replace('\\', '/') + "/GAME/"]);
        Assert.Equal("Game", Assert.Single(found).Plan.Title);
    }

    [Fact]
    public void The_licence_list_is_read_for_what_somebody_should_look_at()
    {
        var library = Catalogue.Parse("""
            | Pack | Path | Licence | Status |
            |---|---|---|---|
            | Drums | `Audio/Drums` | ask | ⚠️ |
            | Good | `Audio/Good` | CC0 | ✅ |
            """);
        var found = Licences.Rows("""
            | Item | Source | Licence |
            |---|---|---|
            | Fine | `Audio/Good/a.wav` | CC0 |
            | Blank | somewhere | |
            | Vague | somewhere | unknown author |
            | Beat | `Audio\Drums\b.wav` | bought |
            | Bought | elsewhere | Pro licence; no licence file in the zip |
            | Rip | `_DO NOT USE/x.wav` | none given |
            """, library).ToList();

        Assert.Equal([(LicenceConcern.Unclear, "Blank"), (LicenceConcern.Unclear, "Vague"), (LicenceConcern.CheckFirst, "Beat"), (LicenceConcern.Forbidden, "Rip")],
            found.Select(f => (f.Concern, f.What)));
    }

    [Fact]
    public void Sounds_the_licence_list_does_not_name_are_pointed_out_by_folder()
    {
        Put("docs/LICENSES.md", "| Item | Licence |\n|---|---|\n| `Assets/Audio/Kenney/*.ogg` | CC0 |\n| purr.wav | CC0 |\n");
        Put("Assets/Audio/Kenney/hit.ogg", "");
        Put("Assets/Audio/Cat/purr.wav", "");
        Put("Assets/Audio/Cat/hiss.wav", "");
        Put("Assets/Audio/Cat/growl.wav", "");
        Put("Assets/Old~/gone.wav", "");

        var report = Licences.Read(_root);
        var finding = Assert.Single(report.Findings);
        Assert.Equal((LicenceConcern.NotNamed, "Assets/Audio/Cat", 2), (finding.Concern, finding.What, finding.Count));
        Assert.EndsWith("LICENSES.md", report.Register);

        Assert.Equal(LicenceConcern.NoRegister, Assert.Single(Licences.Read(Path.Combine(_root, "Assets")).Findings).Concern);
    }

    [Fact]
    public void Store_pictures_are_measured_and_not_taken_by_their_name()
    {
        Png("docs/store/key_920.png", 920, 430);
        Png("docs/store/small_capsule.png", 231, 87);
        Png("store/itch/cover.png", 630, 500);
        Png("store/itch/screenshots/main_menu.png", 1920, 1080);

        var art = StoreArt.Read(_root, steam: true, itch: false).ToDictionary(a => a.Store + a.Key[12..], a => a.State);
        Assert.Equal(ArtState.There, art["Steamheader"]);
        Assert.Equal(ArtState.WrongSize, art["Steamsmall"]);
        Assert.Equal(ArtState.Missing, art["Steammain"]);
        Assert.Equal(ArtState.There, art["itch.iocover"]);
        Assert.Equal(ArtState.Missing, art["itch.ioshots"]);
        Assert.Empty(StoreArt.Read(Path.Combine(_root, "docs"), steam: false, itch: false));
    }

    [Fact]
    public void A_jpegs_size_is_in_its_frame()
    {
        var file = Path.Combine(_root, "a.jpg");
        File.WriteAllBytes(file, [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 2, 0xFF, 0xC4, 0, 3, 9, 0xFF, 0xC2, 0, 11, 8, 0x01, 0xAE, 0x03, 0x98, 3, 0, 0, 0, 0]);
        Assert.Equal((920, 430), StoreArt.SizeOf(file));
        Assert.Null(StoreArt.SizeOf(Put("b.png", "this is a text file, whatever it is called")));
    }

    /// <summary>A hub with two questions and a session's, that remembers what it was told.</summary>
    private sealed class FakeHub(string project) : HttpMessageHandler
    {
        public List<string> Posted { get; } = [];

        public HashSet<long> Settled { get; } = [];

        public HttpStatusCode Says { get; set; } = HttpStatusCode.OK;

        public bool Away { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Away)
                throw new HttpRequestException("nobody there");
            var path = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Post)
            {
                Posted.Add(path);
                if (Says == HttpStatusCode.OK)
                {
                    var id = long.Parse(path.Split('/')[3]);
                    if (path.Contains("/reopen")) Settled.Remove(id); else Settled.Add(id);
                }
                return Task.FromResult(new HttpResponseMessage(Says));
            }

            string Ask(long id, string kind, string title, string more) => Settled.Contains(id) ? "" :
                $$"""{"id":{{id}},"project":"Tidepool","projectPath":{{System.Text.Json.JsonSerializer.Serialize(project)}},"kind":"{{kind}}","title":"{{title}}","blocks":false,"since":"2026-12-0{{Math.Max(id, 1)}}T10:00:00Z"{{more}}},""";
            var asks = (Ask(3, "Decide", "Which name?", "") + Ask(2, "Do", "Pay the fee", "") + Ask(0, "Reply", "Merge it?", ",\"sessionId\":\"s1\",\"link\":\"file:///c:/x.exe\"")).TrimEnd(',');
            var body = $$"""
                [{"name":"Tidepool","path":{{System.Text.Json.JsonSerializer.Serialize(project)}},"verdict":"YourTurn","asks":[{{asks}}]},
                 {"name":"Aside","path":"Z:\\aside","paused":true,"asks":[{"id":9,"project":"Aside","projectPath":"Z:\\aside","kind":"Test","title":"Later","blocks":true,"since":"2026-12-01T10:00:00Z"}]}]
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private async Task<(CatwalkViewModel Model, FakeHub Hub, FakeHost Host)> Ready()
    {
        var project = Path.GetDirectoryName(Path.GetDirectoryName(Put("game/docs/RELEASE.md", Plan)))!;
        var hub = new FakeHub(project);
        var host = new FakeHost(Path.Combine(_root, "hostdata"));
        var model = new CatwalkViewModel(host, new HttpClient(hub));
        await model.LookAsync(CancellationToken.None);
        return (model, hub, host);
    }

    [AvaloniaFact]
    public async Task What_is_put_aside_is_listed_last_and_not_counted()
    {
        var (model, _, _) = await Ready();
        using (model)
        {
            Assert.Equal(["Tidepool", "Aside"], model.Projects.Skip(1).Select(p => p.Name));
            Assert.Equal(["Merge it?", "Which name?", "Pay the fee"], model.Questions.Select(q => q.Title));
            Assert.Contains("3", model.Glance()!.Text);
            Assert.False(model.Glance()!.IsTrouble);
        }
    }

    [AvaloniaFact]
    public async Task An_answer_goes_to_its_question_and_can_be_taken_back()
    {
        var (model, hub, host) = await Ready();
        using (model)
        {
            model.Question = model.Questions.Single(q => q.Title == "Which name?");
            Assert.False(model.SendCommand.CanExecute(null));
            model.Question.Answer = "Tidepool & co, für alle?\nJa";
            Assert.True(model.SendCommand.CanExecute(null));

            await model.SendAsync();

            Assert.Equal("/api/asks/3/settle?answer=" + Uri.EscapeDataString("Tidepool & co, für alle?\nJa"), Assert.Single(hub.Posted));
            Assert.DoesNotContain(model.Questions, q => q.Title == "Which name?");
            Assert.Equal("Pay the fee", model.Question!.Title);
            Assert.Equal("answered", Assert.Single(host.Store.Events).Kind);

            model.TakeBackCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("/api/asks/3/reopen", hub.Posted[^1]);
            Assert.Equal("Tidepool & co, für alle?\nJa", model.Questions.Single(q => q.Title == "Which name?").Answer);
        }
    }

    [AvaloniaFact]
    public async Task A_half_written_answer_survives_a_look_a_failure_and_a_restart()
    {
        var (model, hub, host) = await Ready();
        using (model)
        {
            var question = model.Question = model.Questions.Single(q => q.Title == "Which name?");
            question.Answer = "Not sure yet";
            await model.LookAsync(CancellationToken.None);
            Assert.Same(question, model.Question);

            hub.Says = HttpStatusCode.InternalServerError;
            await model.SendAsync();
            Assert.True(model.HasError);
            Assert.Equal("Not sure yet", model.Question!.Answer);

            hub.Away = true;
            await model.LookAsync(CancellationToken.None);
            Assert.Empty(model.Questions);
            hub.Away = false;
        }

        using var again = new CatwalkViewModel(host, new HttpClient(hub));
        await again.LookAsync(CancellationToken.None);
        Assert.Equal("Not sure yet", again.Questions.Single(q => q.Title == "Which name?").Answer);
    }

    [AvaloniaFact]
    public async Task A_sessions_question_is_not_answered_here_and_only_a_session_link_is_followed()
    {
        var (model, hub, _) = await Ready();
        using (model)
        {
            model.Question = model.Questions.Single(q => q.IsReply);
            model.Question.Answer = "yes";
            Assert.False(model.SendCommand.CanExecute(null));
            await model.SendAsync();
            Assert.Empty(hub.Posted);

            model.OpenSessionCommand.Execute(null);
            Assert.True(model.HasError);
        }
    }

    [AvaloniaFact]
    public async Task The_release_side_shows_the_steps_that_need_a_person()
    {
        var (model, _, _) = await Ready();
        using (model)
        {
            Assert.False(model.HasPlan);
            model.Selected = model.Projects.Single(p => p.Name == "Tidepool");
            Assert.True(model.HasPlan);
            Assert.Equal(2, model.NextSteps.Count);
            Assert.Equal(4, model.OpenSteps.Sum(g => g.Steps.Count));
            model.ShowEveryStep = true;
            Assert.Equal(5, model.OpenSteps.Sum(g => g.Steps.Count));
            Assert.Single(model.Search("tidepool", 1));
        }
    }
}
