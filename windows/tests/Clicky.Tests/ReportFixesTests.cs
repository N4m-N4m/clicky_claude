using System.IO;
using System.Text.Json;
using Clicky.Api;
using Clicky.App;
using Clicky.Companion;
using Clicky.Hotkey;
using Xunit;

namespace Clicky.Tests;

/// <summary>Usage per turn, finding chats, skills, shared app knowledge and app mapping progress.</summary>
public class ReportFixesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clicky-report-fixes", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // ===== Usage =====

    [Fact]
    public void ClaudeResult_UsageAndCostAreRead()
    {
        using var doc = JsonDocument.Parse("""
            {"type":"result","is_error":false,"result":"hi","total_cost_usd":0.0421,
             "usage":{"input_tokens":12,"output_tokens":340,"cache_read_input_tokens":20000,"cache_creation_input_tokens":1500}}
            """);
        var usage = TurnUsage.FromClaudeResult(doc.RootElement)!;

        Assert.Equal(12, usage.InputTokens);
        Assert.Equal(340, usage.OutputTokens);
        Assert.Equal(21_512, usage.TotalInput);
        Assert.Equal(0.0421m, usage.CostUsd);
        Assert.Equal(1, usage.Calls);
        Assert.Equal("21.5k in · 340 out · $0.04", usage.Display());
    }

    [Fact]
    public void ClaudeCodeStream_ResultLineCarriesUsage()
    {
        var evt = ClaudeCodeClient.ParseEvent("""{"type":"result","is_error":false,"result":"ok","total_cost_usd":0.002,"usage":{"input_tokens":5,"output_tokens":7}}""");
        Assert.True(evt.IsResult);
        Assert.Equal(7, evt.Usage!.OutputTokens);
    }

    [Fact]
    public void Usage_Since_IsTheTurnsShareOfARunningTotal()
    {
        var before = new TurnUsage(100, 10, 0, 0, 0.01m, 1);
        var after = before + new TurnUsage(50, 5, 1000, 0, 0.002m, 1);
        Assert.Equal(new TurnUsage(50, 5, 1000, 0, 0.002m, 1), after.Since(before));
        Assert.True(before.Since(after).IsEmpty); // a client swapped mid-turn never goes negative
    }

    [Fact]
    public void SessionPage_SplitsAGuidesPlanningFromItsChecks()
    {
        var guide = new TurnDetails(PlanningUsage: new TurnUsage(2000, 500, 0, 0, 0.05m, 2),
            CheckingUsage: new TurnUsage(30_000, 900, 0, 0, 0.01m, 9));
        var line = SessionView.TurnItem.UsageLine(guide)!;
        Assert.StartsWith("Planning (2 calls): 2k in · 500 out · $0.05", line);
        Assert.Contains("Checking (9 checks): 30k in · 900 out · $0.01", line);

        Assert.Equal("1.2k in · 80 out", SessionView.TurnItem.UsageLine(new TurnDetails(Usage: new TurnUsage(1200, 80, Calls: 1))));
        Assert.Null(SessionView.TurnItem.UsageLine(new TurnDetails()));
    }

    [Theory]
    [InlineData(SessionTurnMode.Ask, "Claude's usage limit is reached", null, true)]
    [InlineData(SessionTurnMode.Ask, null, null, false)]
    [InlineData(SessionTurnMode.Do, null, "Failed", true)]
    [InlineData(SessionTurnMode.Do, null, "Done", false)]
    [InlineData(SessionTurnMode.Guide, "boom", null, false)] // guides have Replay
    public void FailedTurns_CanBeSentAgain(SessionTurnMode mode, string? error, string? outcome, bool retry)
    {
        var turn = new SessionTurn(DateTimeOffset.Now, mode, "q", null, error, outcome is null ? null : new TurnDetails(Outcome: outcome));
        Assert.Equal(retry, new SessionView.TurnItem(turn, new TurnRef("s", 0)).CanRetry);
    }

    [Theory]
    [InlineData("Clicky.App", true)]
    [InlineData("Clicky.Bridge", true)]
    [InlineData("WpfSnapshot", false)]
    [InlineData("testhost", false)]
    [InlineData(null, false)]
    public void OnlyClickysOwnProgramsWriteTheUsersLog(string? process, bool real) =>
        Assert.Equal(real, DebugLog.IsClickyProcess(process));

    // ===== Finding a chat =====

    [Fact]
    public void Sessions_AreFilteredByKindAndSearchedInsideTheirTurns()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        var store = new SessionStore(Path.Combine(_root, "sessions"), () => now = now.AddMinutes(1));
        store.Record(new SessionTurn(now, SessionTurnMode.Ask, "how do layers work", "Layers stack from the bottom up."));
        store.StartNew();
        store.Record(new SessionTurn(now, SessionTurnMode.Guide, "show me how to mask", "Done.",
            Details: new TurnDetails(Plan: new[] { "Open the Layers panel", "Add a vector mask" })));
        store.StartNew();
        store.Record(new SessionTurn(now, SessionTurnMode.Do, "@research best export settings", "Use PNG-24."));

        Assert.Equal(3, store.Find(null).Count);
        Assert.Equal(SessionKinds.Guide, Assert.Single(store.Find(null, SessionKinds.Guide)).Session.MainKind);
        Assert.Equal(SessionKinds.Agent, Assert.Single(store.Find(null, SessionKinds.Agent)).Session.Kinds);
        Assert.Empty(store.Find(null, SessionKinds.Task));

        var byTitle = Assert.Single(store.Find("MASK"));
        Assert.Null(byTitle.Snippet);
        var inside = store.Find("vector mask");
        Assert.Equal("Add a vector mask", Assert.Single(inside).Snippet);
        Assert.Equal(2, store.Find("layers").Count); // a reply and a guide step
        Assert.Empty(store.Find("zebra"));
    }

    [Fact]
    public void Snippet_KeepsTheFoundWordVisible()
    {
        var text = "In Solution Explorer: expand the project, then Dependencies, then Projects. The one you added is there.";
        var snippet = SessionStore.Snippet(text, "dependencies")!;
        Assert.StartsWith("…", snippet);
        Assert.Contains("Dependencies", snippet[..30]);
    }

    // ===== Shortcuts =====

    [Fact]
    public void Chord_CanChangeWhileRunning_AndIsSaved()
    {
        var engine = new PushToTalkShortcutEngine(PushToTalkShortcut.ControlAlt) { Chord = PushToTalkShortcut.AltShift };
        Assert.Equal(ShortcutTransition.None, engine.Process(PushToTalkShortcutEngine.VK_LCONTROL, true));
        Assert.Equal(ShortcutTransition.None, engine.Process(PushToTalkShortcutEngine.VK_LCONTROL, false));
        engine.Process(PushToTalkShortcutEngine.VK_LMENU, true);
        Assert.Equal(ShortcutTransition.Pressed, engine.Process(PushToTalkShortcutEngine.VK_LSHIFT, true));

        var store = new SettingsStore(Path.Combine(_root, "settings.json")) { PushToTalkChord = PushToTalkShortcut.WinAlt };
        Assert.Equal(PushToTalkShortcut.WinAlt, new SettingsStore(Path.Combine(_root, "settings.json")).PushToTalkChord);
        Assert.Equal(PushToTalkShortcut.ControlAlt, PushToTalkShortcutExtensions.Parse("nonsense"));
    }

    // ===== Skills =====

    [Fact]
    public void Skills_AreFoundWithTheirFrontMatter()
    {
        Write("skills/image-gen/SKILL.md", "---\nname: image-gen\ndescription: \"Make images with GPT Image\"\n---\n# body");
        Write("skills/folded/SKILL.md", "---\nname: folded\ndescription: >\n  Builds add-ons\n  for Blender.\n---\n");
        Write("skills/no-front/SKILL.md", "just text");
        Directory.CreateDirectory(Path.Combine(_root, "skills", "empty"));

        var skills = ClaudeSkills.Discover(Path.Combine(_root, "skills"));

        Assert.Equal(new[] { "folded", "image-gen", "no-front" }, skills.Select(s => s.Name));
        Assert.Equal("Builds add-ons for Blender.", skills[0].Description);
        Assert.Equal("Make images with GPT Image", skills[1].Description);
        Assert.Equal("", skills[2].Description);
    }

    [Fact]
    public void SkillsPrompt_AsksForThemInThePlanOnlyWhenTheUserWantsToBeAsked()
    {
        var skills = new[] { new ClaudeSkill("image-gen", "Make images", "x") };
        Assert.Contains("plan's `skills` list", ClaudeSkills.PromptFor(skills, askFirst: true));
        Assert.Contains("without asking", ClaudeSkills.PromptFor(skills, askFirst: false));
        Assert.Equal("", ClaudeSkills.PromptFor(Array.Empty<ClaudeSkill>(), askFirst: true));
    }

    [Fact]
    public void PlanReply_CarriesTheApprovedSkills()
    {
        var pipe = "ClickyTest-" + Guid.NewGuid().ToString("N");
        ClickyCommand? got = null;
        using var channel = ClickyCommandChannel.WithReplies(c =>
        {
            got = c;
            return Task.FromResult(new ClickyReply(null, new[] { "image-gen" }));
        }, pipe);
        channel.Start();

        var error = ClickyCommandChannel.SendAsync(new ClickyCommand("plan", "Poster", Detail: "1. Draw", Skills: new[] { "image-gen", "x" }), pipe)
            .GetAwaiter().GetResult();

        Assert.Null(error);
        Assert.Equal(new[] { "image-gen", "x" }, got!.Skills);
    }

    // ===== Shared app knowledge =====

    [Theory]
    [InlineData("overview.md", true)]
    [InlineData("guides.md", true)]
    [InlineData("behaviours/selection.md", true)]
    [InlineData("scripts/export.jsx", true)]
    [InlineData("my-notes.md", false)]
    [InlineData("private/notes.md", false)]
    public void OnlySoftwareNotesAreShareable(string relative, bool shareable) =>
        Assert.Equal(shareable, SharedKnowledge.IsShareable(relative));

    [Fact]
    public void Scrub_TakesOutTheUserButKeepsTheSoftware()
    {
        var text = "## Edit HULL_Poster_A2.indd in Photoshop (2026-12-06, done)\n" +
                   "- open C:\\Users\\dobes\\Documents\\poster\\HULL_Poster_A2.indd from DESKTOP-42\n" +
                   "- mail anna.k@example.com, then use Edit > Edit Original; see overview.md\n" +
                   "- dobes saved Report final (v2).docx";
        var scrubbed = SharedKnowledge.Scrub(text, userName: "dobes", machineName: "DESKTOP-42");

        Assert.DoesNotContain("HULL", scrubbed);
        Assert.DoesNotContain("dobes", scrubbed, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.com", scrubbed);
        Assert.DoesNotContain("DESKTOP-42", scrubbed);
        Assert.DoesNotContain("Report final", scrubbed);
        Assert.Contains("a .indd file", scrubbed);
        Assert.Contains("%USERPROFILE%", scrubbed);
        Assert.Contains("Edit > Edit Original", scrubbed);
        Assert.Contains("overview.md", scrubbed); // notes' own names aren't documents
    }

    [Fact]
    public async Task Share_CopiesOnlyShareableFiles_CommitsAndPushes()
    {
        var app = Path.Combine(_root, "knowledge", "apps", "indesign");
        Write("knowledge/apps/indesign/overview.md", "# InDesign\nUser dobes keeps C:\\Users\\dobes\\x.indd");
        Write("knowledge/apps/indesign/my-notes.md", "private");
        Write("knowledge/apps/indesign/scripts/export.jsx", "// export\napp.exportFile();");
        var shared = Path.Combine(_root, "knowledge", "shared");
        var commands = new List<string>();
        var knowledge = new SharedKnowledge(shared, (args, dir, _) =>
        {
            commands.Add(args);
            if (args.StartsWith("clone")) Directory.CreateDirectory(Path.Combine(shared, ".git"));
            return Task.FromResult(new SharedKnowledge.GitResult(0, args.StartsWith("status") ? " M apps/indesign/overview.md" : ""));
        });

        var message = await knowledge.ShareAsync("https://github.com/someone/notes", app);

        Assert.Equal("Shared 2 files for indesign.", message);
        Assert.True(File.Exists(Path.Combine(shared, "apps", "indesign", "scripts", "export.jsx")));
        Assert.False(File.Exists(Path.Combine(shared, "apps", "indesign", "my-notes.md")));
        Assert.DoesNotContain("x.indd", File.ReadAllText(Path.Combine(shared, "apps", "indesign", "overview.md")));
        Assert.Collection(commands,
            c => Assert.StartsWith("clone --depth 1", c),
            c => Assert.StartsWith("add -A", c),
            c => Assert.StartsWith("status", c),
            c => Assert.StartsWith("commit", c),
            c => Assert.Equal("push", c));
    }

    [Fact]
    public void Prompts_GetTheAppsSharedNotesAndScripts_NeverOtherSharedFiles()
    {
        var root = Path.Combine(_root, "knowledge");
        Write("knowledge/apps/indesign/overview.md", "# InDesign local map");
        Write("knowledge/apps/indesign/behaviours/panels.md", "prefer panels");
        Write("knowledge/apps/indesign/scripts/export.jsx", "// Exports the document as PDF\nx();");
        Write("knowledge/shared/apps/indesign/guides.md", "shared guide notes");
        Write("knowledge/shared/apps/blender/overview.md", "blender shared");
        Write("knowledge/shared/README.md", "repo readme");
        Write("knowledge/shared/.git/notes.txt", "git internals");

        var context = KnowledgeContextProvider.ReadKnowledgeContext("InDesign", root: root);

        Assert.Contains("local map", context);
        Assert.Contains("prefer panels", context);
        Assert.Contains("shared guide notes", context);
        Assert.Contains("export.jsx: Exports the document as PDF", context);
        Assert.DoesNotContain("x();", context);
        Assert.DoesNotContain("repo readme", context);
        Assert.DoesNotContain("git internals", context);
        Assert.DoesNotContain("blender shared", context);
        Assert.Contains("blender", context); // only named
    }

    // ===== Mapping an app: what Claude is doing =====

    [Fact]
    public void MappingProgress_RoundTripsToTheCard()
    {
        var text = AppMapper.Progress("InDesign", "Reading the controls", "Checking for a scripting API.",
            new[] { "Looking at your screen", "Checking which apps are open" }, TimeSpan.FromSeconds(75));
        var view = GuideCardWindow.PreparingView.Parse(text);

        Assert.Equal("Getting to know InDesign first", view.Title);
        Assert.Equal("Reading the controls" + Environment.NewLine + "Checking for a scripting API.", view.Detail);
        Assert.Equal(new[] { "Looking at your screen", "Checking which apps are open" }, view.Done);
        Assert.Equal("1:15", view.Elapsed);

        Assert.Equal("Plain", GuideCardWindow.PreparingView.Parse("Plain").Title);
    }

    [Theory]
    [InlineData("I'll check whether InDesign has a UXP API. Then the menus.", "I'll check whether InDesign has a UXP API.")]
    [InlineData("## Looking at the panels", "Looking at the panels")]
    [InlineData("   ", "")]
    public void MappingNotes_ShowTheirFirstSentence(string note, string expected) =>
        Assert.Equal(expected, AppMapper.FirstSentence(note));

    [Theory]
    [InlineData("PowerShell", """{"command":"Get-ChildItem 'C:\\Program Files\\Adobe'","description":"list installed Adobe apps"}""", "List installed Adobe apps")]
    [InlineData("Bash", """{"command":"reg query HKLM\\Software"}""", "Running `reg`")]
    public void ShellSteps_SayWhatTheCommandIsFor(string tool, string input, string expected)
    {
        using var doc = JsonDocument.Parse(input);
        Assert.Equal(expected, AgentTaskRunner.DescribeTool(tool, doc.RootElement));
    }
}
