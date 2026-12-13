using System.Drawing;
using System.Runtime.CompilerServices;
using Clicky.Api;
using Clicky.Capture;
using Clicky.Companion;
using Clicky.Hotkey;
using Xunit;

namespace Clicky.Tests;

public class MarkupAndGuideTests
{
    // Two screens: a 1920x1080 primary captured at full size, and a 2560x1440
    // monitor to its right captured downscaled to 1280x720.
    private static readonly IReadOnlyList<CapturedScreen> Screens = new[]
    {
        Screen(new Rectangle(0, 0, 1920, 1080), 1920, 1080, cursor: true),
        Screen(new Rectangle(1920, 0, 2560, 1440), 1280, 720, cursor: false),
    };

    private static CapturedScreen Screen(Rectangle bounds, int w, int h, bool cursor) => new()
    {
        ImageBytes = new byte[] { 1, 2, 3 },
        Label = cursor ? "screen 1 (cursor is here)" : "screen 2",
        IsCursorScreen = cursor,
        DisplayBounds = bounds,
        ScreenshotPixelWidth = w,
        ScreenshotPixelHeight = h,
    };

    // ---- hotkeys ----

    [Fact]
    public void AltGrPlusRightWin_RequestsMarkup_AndDropsTheCtrlAltChordAltGrCaused()
    {
        var engine = new PushToTalkShortcutEngine(PushToTalkShortcut.ControlAlt) { RightWinOpensPrompt = true };

        // AltGr arrives as Left Ctrl + Right Alt, which satisfies Ctrl+Alt.
        engine.Process(PushToTalkShortcutEngine.VK_LCONTROL, isKeyDown: true);
        Assert.Equal(ShortcutTransition.Pressed, engine.Process(PushToTalkShortcutEngine.VK_RMENU, isKeyDown: true));

        Assert.Equal(ShortcutTransition.MarkupRequested, engine.Process(PushToTalkShortcutEngine.VK_RWIN, isKeyDown: true));
        Assert.False(engine.IsPressed);

        // Releasing does not finish a voice turn, and the chord re-arms after a full release.
        Assert.Equal(ShortcutTransition.None, engine.Process(PushToTalkShortcutEngine.VK_RWIN, isKeyDown: false));
        Assert.Equal(ShortcutTransition.None, engine.Process(PushToTalkShortcutEngine.VK_RMENU, isKeyDown: false));
        Assert.Equal(ShortcutTransition.None, engine.Process(PushToTalkShortcutEngine.VK_LCONTROL, isKeyDown: false));
        engine.Process(PushToTalkShortcutEngine.VK_LCONTROL, isKeyDown: true);
        Assert.Equal(ShortcutTransition.Pressed, engine.Process(PushToTalkShortcutEngine.VK_LMENU, isKeyDown: true));
    }

    [Fact]
    public void LeftAltPlusRightWin_IsStillJustTheTypedPrompt()
    {
        var engine = new PushToTalkShortcutEngine(PushToTalkShortcut.ControlAlt) { RightWinOpensPrompt = true };
        engine.Process(PushToTalkShortcutEngine.VK_LMENU, isKeyDown: true);
        Assert.Equal(ShortcutTransition.TypePromptRequested, engine.Process(PushToTalkShortcutEngine.VK_RWIN, isKeyDown: true));
    }

    [Theory]
    [InlineData(0x53, true, false, false, false, "Ctrl+S")]
    [InlineData(0x0D, false, false, false, false, "Enter")]
    [InlineData(0x09, false, false, true, false, "Shift+Tab")]
    [InlineData(0x73, false, true, false, false, "Alt+F4")]
    [InlineData(0x74, false, false, false, false, "F5")]
    public void Classify_NamesShortcutsAndNavigationKeys(int vk, bool ctrl, bool alt, bool shift, bool win, string expected)
    {
        var evt = Assert.IsType<UserInputEvent.KeyCombination>(UserInputWatcher.Classify(vk, ctrl, alt, shift, win));
        Assert.Equal(expected, evt.Name);
    }

    [Fact]
    public void Classify_ReportsTypingWithoutTheCharacter_AndIgnoresBareModifiers()
    {
        Assert.IsType<UserInputEvent.TypedCharacter>(UserInputWatcher.Classify(0x41, false, false, true, false));
        Assert.IsType<UserInputEvent.TypedCharacter>(UserInputWatcher.Classify(0x20, false, false, false, false));
        Assert.Null(UserInputWatcher.Classify(0xA2, true, false, false, false));
        Assert.Null(UserInputWatcher.Classify(0x10, false, false, true, false));
    }

    // ---- markup ----

    [Fact]
    public void MarkupContext_MapsBoxesIntoEachScreenshotsPixels()
    {
        var markup = new MarkupSummary(2, new[]
        {
            new Rectangle(100, 200, 300, 50),       // primary, 1:1
            new Rectangle(1920 + 200, 100, 400, 200), // second monitor, half-size screenshot
        });

        var text = MarkupContext.Describe(markup, Screens);

        Assert.Contains("2 red pen marks", text);
        Assert.Contains("box 1 on screen 1 at x=100, y=200, width=300, height=50", text);
        Assert.Contains("box 2 on screen 2 at x=100, y=50, width=200, height=100", text);
        Assert.Contains("they mean what they marked", text);
        Assert.Equal("2 drawings, 2 boxes", markup.Describe());
    }

    [Fact]
    public void MarkupContext_EmptyMarkupAddsNothing() =>
        Assert.Equal("", MarkupContext.Describe(new MarkupSummary(0, Array.Empty<Rectangle>()), Screens));

    [Fact]
    public void ScreenshotPixels_ForAPoint_UsesTheScreenThatContainsIt()
    {
        Assert.Equal((2, new Point(640, 360)), MarkupContext.ToScreenshotPixels(new Point(1920 + 1280, 720), Screens));
        Assert.Null(MarkupContext.ToScreenshotPixels(new Point(-50, -50), Screens));
    }

    // ---- voice routing ----

    [Theory]
    [InlineData("guide me through exporting a PDF", true, "exporting a PDF")]
    [InlineData("Walk me through setting up a VPN", true, "setting up a VPN")]
    [InlineData("tutorial on pivot tables", true, "pivot tables")]
    [InlineData("can you guide me", false, "")]
    [InlineData("what's a guide rail", false, "")]
    public void VoiceRouter_RecognizesGuideRequests(string transcript, bool routed, string goal)
    {
        Assert.Equal(routed, VoiceTaskRouter.TryExtractGuide(transcript, out var g));
        Assert.Equal(goal, g);
    }


    // ---- guide protocol ----

    [Fact]
    public void ParsePlan_ReadsStepsAndTheFirstTarget_EvenInsideAFence()
    {
        var plan = GuideProtocol.ParsePlan("""
            ```json
            {"status":"plan","steps":[{"instruction":"Click the File menu","detail":"top left"},{"instruction":"Choose Export","detail":""}],
             "finish":"Exported.","point":{"x":12,"y":8,"screen":1,"label":"File"}}
            ```
            """);
        Assert.NotNull(plan);
        Assert.Equal("plan", plan!.Status);
        Assert.Equal(new[] { "Click the File menu", "Choose Export" }, plan.Steps.Select(s => s.Instruction));
        Assert.Equal("top left", plan.Steps[0].Detail);
        Assert.Null(plan.Steps[1].Detail);
        Assert.Equal("Exported.", plan.Finish);
        Assert.Equal((12, 8, 1, "File"), (plan.Point!.X, plan.Point.Y, plan.Point.ScreenNumber, plan.Point.Label));
    }

    [Theory]
    [InlineData("no json here")]
    [InlineData("""{"status":"plan","steps":[]}""")]
    [InlineData("""{"status":"stuck"}""")]
    [InlineData("{broken")]
    public void ParsePlan_RejectsUnusableAnswers(string text) => Assert.Null(GuideProtocol.ParsePlan(text));

    [Fact]
    public void ParseCheck_ReadsProgressAndOffTrack()
    {
        var check = GuideProtocol.ParseCheck("""{"doneThrough":2,"onTrack":false,"note":"a save dialog is open","point":null}""");
        Assert.Equal(2, check!.DoneThrough);
        Assert.False(check.OnTrack);
        Assert.Equal("a save dialog is open", check.Note);
        Assert.Null(GuideProtocol.ParseCheck("""{"onTrack":true}"""));
    }

    [Fact]
    public void CheckText_MarksDoneAndCurrentSteps()
    {
        var text = GuideProtocol.BuildCheckText("export", new[] { new GuidePlanStep("A"), new GuidePlanStep("B"), new GuidePlanStep("C") }, 1, "the user pressed Enter");
        Assert.Contains("1. A  (done)", text);
        Assert.Contains("2. B  (current step)", text);
        Assert.Contains("3. C", text);
        Assert.DoesNotContain("3. C  (", text);
        Assert.Contains("what just happened: the user pressed Enter", text);
    }

    [Fact]
    public void DescribeInput_ReportsClickInScreenshotPixels_AndNeverTypedText()
    {
        Assert.Equal("the user clicked at x=640, y=360 on screen 2",
            GuideProtocol.DescribeInput(new GuideInput.Click(new Point(1920 + 1280, 720), false), Screens));
        Assert.Equal("the user pressed Ctrl+S", GuideProtocol.DescribeInput(new GuideInput.Keys("Ctrl+S"), Screens));
        Assert.Equal("the user typed some text", GuideProtocol.DescribeInput(new GuideInput.Typing(), Screens));
    }

    // ---- guide session ----

    /// <summary>Answers in order and checks it was asked in its role (planner or checker).</summary>
    private sealed class ScriptedLlm : ILlmClient
    {
        private readonly string _role;
        private readonly Queue<string> _answers;
        public List<string> UserTexts { get; } = new();
        public ScriptedLlm(string role, params string[] answers) { _role = role; _answers = new Queue<string>(answers); }

        public async IAsyncEnumerable<string> SendAsync(IReadOnlyList<Message> history, IReadOnlyList<CapturedScreen> screens,
            string systemPrompt, string userText, [EnumeratorCancellation] CancellationToken ct = default)
        {
            UserTexts.Add(userText);
            Assert.Equal(_role == "planner" ? GuideProtocol.PlannerPrompt : GuideProtocol.CheckerPrompt, systemPrompt);
            Assert.Contains("image dimensions", screens[0].Label);
            await Task.Yield();
            yield return _answers.Dequeue();
        }
    }

    private sealed class RecordingView : IGuideView
    {
        public List<string> Log { get; } = new();
        public void ShowStep(int number, int total, string instruction, string? detail) => Log.Add($"step {number}/{total}: {instruction}");
        public void ShowStatus(string status) => Log.Add("status: " + status);
        public void ShowPreparing(string text) => Log.Add("preparing: " + text);
        public void PointAt(System.Windows.Point p, Rectangle bounds, string label) => Log.Add($"point {label} {p.X:0},{p.Y:0}");
        public void ClearPointer() => Log.Add("clear pointer");
        public void ShowFinished(string message, bool success) => Log.Add($"finished {success}: {message}");
        public void Speak(string text) => Log.Add("say: " + text);
    }

    private static GuideSession NewSession(ScriptedLlm planner, ScriptedLlm checker, RecordingView view,
        List<TimeSpan>? delays = null, IReadOnlyList<string>? plan = null) =>
        new("export this as PDF", planner, checker, _ => Task.FromResult(Screens), view,
            (d, ct) => { delays?.Add(d); return Task.CompletedTask; }, plan);

    private static async Task Settle() { for (var i = 0; i < 20; i++) await Task.Delay(10); }

    private const string ThreeStepPlan = """
        {"status":"plan","steps":[{"instruction":"Click File"},{"instruction":"Click Export as PDF"},{"instruction":"Press Save"}],
         "finish":"All done, the PDF is saved.","point":{"x":960,"y":540,"screen":2,"label":"File"}}
        """;

    [Fact]
    public async Task Guide_PlansOnce_ThenTheCheckerMovesItOn_AndFinishes()
    {
        var planner = new ScriptedLlm("planner", ThreeStepPlan);
        var checker = new ScriptedLlm("checker",
            """{"doneThrough":1,"onTrack":true,"point":null}""",
            """{"doneThrough":3,"onTrack":true,"point":null}""");
        var view = new RecordingView();
        var delays = new List<TimeSpan>();
        var ended = false;
        IReadOnlyList<string>? planned = null;
        using var guide = NewSession(planner, checker, view, delays);
        guide.Ended += () => ended = true;
        guide.PlanChanged += p => planned = p;

        await guide.StartAsync();
        Assert.Contains("status: Planning…", view.Log);
        Assert.Contains("step 1/3: Click File", view.Log);
        // screen 2 is downscaled 2x: screenshot (960,540) is desktop (1920+1920, 1080).
        Assert.Contains("point File 3840,1080", view.Log);
        Assert.Contains("say: Click File", view.Log);
        Assert.Equal(new[] { "Click File", "Click Export as PDF", "Press Save" }, planned);

        guide.OnUserInput(new GuideInput.Click(new Point(3840, 1080), false));
        await Settle();
        Assert.Contains("the user clicked at x=960, y=540 on screen 2", checker.UserTexts[0]);
        Assert.Contains("1. Click File  (current step)", checker.UserTexts[0]);
        Assert.Contains("step 2/3: Click Export as PDF", view.Log);
        Assert.Contains("clear pointer", view.Log);
        Assert.Equal(new[] { "Click File" }, guide.CompletedSteps);

        // Two steps at once: the checker may jump ahead, which ends the guide.
        guide.OnUserInput(new GuideInput.Keys("Enter"));
        await Settle();
        Assert.True(ended);
        Assert.True(guide.IsFinished);
        Assert.Contains("finished True: All done, the PDF is saved.", view.Log);
        Assert.Single(planner.UserTexts); // the expensive model was asked once
        Assert.All(delays, d => Assert.Equal(TimeSpan.FromMilliseconds(700), d));
    }

    [Fact]
    public async Task Guide_KeepsTheStep_WhenTheCheckerSaysItIsNotDone()
    {
        var planner = new ScriptedLlm("planner", ThreeStepPlan);
        var checker = new ScriptedLlm("checker", """{"doneThrough":0,"onTrack":true,"detail":"it's at the very top left"}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
        await Settle();

        Assert.Empty(guide.CompletedSteps);
        Assert.Equal(2, view.Log.Count(l => l == "step 1/3: Click File"));
        Assert.Contains("status: Not quite yet. Your turn", view.Log);
        Assert.Single(view.Log, l => l == "say: Click File"); // said once, not every check
        Assert.Equal(1, guide.Retries);
    }

    [Fact]
    public async Task Guide_AsksThePlannerAgain_WhenTheCheckerSaysTheScreenNoLongerFits()
    {
        var planner = new ScriptedLlm("planner", ThreeStepPlan,
            """{"status":"plan","steps":[{"instruction":"Close the error dialog"},{"instruction":"Click Export as PDF"}],"point":null}""");
        var checker = new ScriptedLlm("checker",
            """{"doneThrough":1,"onTrack":false,"note":"an error dialog says the printer is missing"}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
        await Settle();

        Assert.Contains("status: Rethinking…", view.Log);
        Assert.Contains("what went wrong: an error dialog says the printer is missing", planner.UserTexts[1]);
        Assert.Contains("1. Click File", planner.UserTexts[1]); // done steps are kept
        Assert.Equal(new[] { "Click File", "Close the error dialog", "Click Export as PDF" }, guide.Plan);
        Assert.Contains("step 2/3: Close the error dialog", view.Log);
        Assert.Equal(1, guide.Replans);
    }

    [Fact]
    public async Task Guide_MakesAStepEasier_AfterRepeatedMisses()
    {
        var notDone = """{"doneThrough":0,"onTrack":true}""";
        var planner = new ScriptedLlm("planner", ThreeStepPlan,
            """{"status":"plan","steps":[{"instruction":"Move the pointer to the top left corner"},{"instruction":"Click File"}]}""");
        var checker = new ScriptedLlm("checker", notDone, notDone, notDone);
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        for (var i = 0; i < GuideSession.RetriesBeforeReplan; i++)
        {
            guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
            await Settle();
        }

        Assert.Contains("too hard or unclear", planner.UserTexts[1]);
        Assert.Equal("Move the pointer to the top left corner", guide.CurrentStep);
    }

    [Fact]
    public async Task Guide_KeepsTheRingStill_WhenARepeatedStepPointsAtTheSameSpot()
    {
        var planner = new ScriptedLlm("planner",
            """{"status":"plan","steps":[{"instruction":"Select the left leg"},{"instruction":"Press G"}],"point":{"x":100,"y":100,"screen":1,"label":"leg"}}""");
        var checker = new ScriptedLlm("checker",
            """{"doneThrough":0,"onTrack":true,"point":{"x":110,"y":104,"screen":1,"label":"leg"}}""",
            """{"doneThrough":0,"onTrack":true,"point":{"x":400,"y":300,"screen":1,"label":"leg"}}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
        await Settle();
        Assert.Single(view.Log, l => l.StartsWith("point leg")); // 10 px away: not moved
        guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
        await Settle();
        Assert.Equal(2, view.Log.Count(l => l.StartsWith("point leg"))); // far away: moved
        Assert.Equal(2, guide.Retries);
    }

    [Fact]
    public async Task Guide_Replay_SkipsPlanning_AndChecksWhereTheUserIs()
    {
        var planner = new ScriptedLlm("planner");
        var checker = new ScriptedLlm("checker", """{"doneThrough":1,"onTrack":true,"point":null}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view, plan: new[] { "Click File", "Click Export as PDF", "Press Save" });

        await guide.StartAsync();

        Assert.Empty(planner.UserTexts);
        Assert.Contains("started again from an earlier plan", checker.UserTexts[0]);
        Assert.Contains("step 2/3: Click Export as PDF", view.Log);
        Assert.Equal(0, guide.Retries); // the first look isn't a miss
    }

    [Fact]
    public async Task Guide_Outcome_ListsTheStepsMarksTheUnfinishedOne_AndKeepsThePlan()
    {
        var planner = new ScriptedLlm("planner",
            """{"status":"plan","steps":[{"instruction":"Open the UV menu"},{"instruction":"Choose Unwrap"},{"instruction":"Check the seams"}]}""");
        var checker = new ScriptedLlm("checker", """{"doneThrough":1,"onTrack":true}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);
        Assert.Null(guide.Outcome);

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
        await Settle();
        guide.Stop();

        var outcome = guide.Outcome!;
        Assert.False(outcome.Success);
        Assert.Equal("Guide stopped.", outcome.Message);
        Assert.Equal(new[] { "Open the UV menu", "Choose Unwrap (not finished)" }, outcome.Steps);
        Assert.Equal(new[] { "Open the UV menu", "Choose Unwrap", "Check the seams" }, outcome.Plan);
    }

    [Fact]
    public async Task Guide_Skip_MovesOnWithoutWaitingForTheModel()
    {
        var planner = new ScriptedLlm("planner", ThreeStepPlan);
        var checker = new ScriptedLlm("checker", """{"doneThrough":1,"onTrack":true,"point":null}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        await guide.SkipAsync();

        Assert.Contains("step 2/3: Click Export as PDF", view.Log);
        Assert.Contains("the user skipped a step", checker.UserTexts[0]);
        Assert.Equal(new[] { "Click File" }, guide.CompletedSteps);
    }

    [Fact]
    public async Task Guide_WaitsLongerAfterTyping_AndStopEndsIt()
    {
        var planner = new ScriptedLlm("planner",
            """{"status":"plan","steps":[{"instruction":"Type the file name"},{"instruction":"Press Save"}]}""");
        var checker = new ScriptedLlm("checker", """{"doneThrough":1,"onTrack":true}""");
        var view = new RecordingView();
        var delays = new List<TimeSpan>();
        using var guide = NewSession(planner, checker, view, delays);

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Typing());
        await Settle();
        Assert.Equal(TimeSpan.FromMilliseconds(1500), delays.Single());
        Assert.Contains("the user typed some text", checker.UserTexts[0]);

        guide.Stop();
        Assert.True(guide.IsFinished);
        Assert.Contains("finished False: Guide stopped.", view.Log);
        guide.OnUserInput(new GuideInput.Click(new Point(1, 1), false)); // ignored after stop
        await Settle();
        Assert.Single(checker.UserTexts);
    }

    [Fact]
    public async Task Guide_EndsAtOnce_WhenThePlannerSaysItIsStuck()
    {
        var planner = new ScriptedLlm("planner", """{"status":"stuck","message":"Open Photoshop first."}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, new ScriptedLlm("checker"), view);

        await guide.StartAsync();

        Assert.Contains("finished False: Open Photoshop first.", view.Log);
    }

    [Fact]
    public async Task Guide_KeepsGoingThroughManyRewrites_WhileTheUserMakesProgress()
    {
        // Each rewrite is followed by a finished step, so the guide never runs out of patience:
        // the 19:19 InDesign guide stopped at step 27 of 35 because rewrites were counted in all.
        var answers = new List<string> { ThreeStepPlan };
        var checks = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            checks.Add("""{"doneThrough":0,"onTrack":false,"note":"a dialog opened"}""");
            answers.Add("""{"status":"plan","steps":[{"instruction":"Close the dialog"},{"instruction":"Click File"}]}""");
            checks.Add($$"""{"doneThrough":{{i + 1}},"onTrack":true}""");
        }
        var planner = new ScriptedLlm("planner", answers.ToArray());
        var checker = new ScriptedLlm("checker", checks.ToArray());
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        for (var i = 0; i < checks.Count; i++)
        {
            guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
            await Settle();
        }

        Assert.False(guide.IsFinished);
        Assert.Equal(6, guide.Replans);
        Assert.Equal(6, guide.CompletedSteps.Count);
    }

    [Fact]
    public async Task Guide_GivesUp_AfterRewritesInARowThatChangeNothing()
    {
        var offTrack = """{"doneThrough":0,"onTrack":false,"note":"wrong app"}""";
        var rewrite = """{"status":"plan","steps":[{"instruction":"Switch to InDesign"}]}""";
        var planner = new ScriptedLlm("planner", ThreeStepPlan, rewrite, rewrite, rewrite);
        var checker = new ScriptedLlm("checker", offTrack, offTrack, offTrack, offTrack);
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        for (var i = 0; i < GuideSession.MaxReplansWithoutProgress + 1; i++)
        {
            guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
            await Settle();
        }

        Assert.True(guide.IsFinished);
        // It says where it broke and what it saw, not just that it gave up.
        Assert.Contains(view.Log, l => l.StartsWith("finished False: I'm stuck on step 1, “Switch to InDesign”") && l.Contains("What I see: wrong app."));
        Assert.NotNull(guide.Outcome!.Problems);
    }

    [Fact]
    public async Task Guide_TellsThePlannerWhatAlreadyFailed_SoARewriteTakesAnotherRoute()
    {
        var notDone = """{"doneThrough":0,"onTrack":true,"detail":"the browser still lists only Body9, so the paste hasn't landed"}""";
        var planner = new ScriptedLlm("planner", ThreeStepPlan,
            """{"status":"plan","steps":[{"instruction":"Open the Edit menu and choose Paste"}]}""");
        var checker = new ScriptedLlm("checker", notDone, notDone, notDone);
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);

        await guide.StartAsync();
        Assert.DoesNotContain("what has not worked", planner.UserTexts[0]); // nothing failed yet
        for (var i = 0; i < GuideSession.RetriesBeforeReplan; i++)
        {
            guide.OnUserInput(new GuideInput.Keys("Ctrl+V"));
            await Settle();
        }

        var rewrite = planner.UserTexts[1];
        Assert.Contains("what has not worked so far", rewrite);
        Assert.Contains("step \"Click File\": the user pressed Ctrl+V, and it wasn't done; on screen: the browser still lists only Body9", rewrite);
        // Three identical misses are one line, plus the reason for the rewrite.
        Assert.Equal(2, guide.Problems.Count);
        Assert.Contains("too hard or unclear", guide.Problems[1]);
        Assert.Contains("never plan those moves again", GuideProtocol.PlannerPrompt);
    }

    [Fact]
    public void Guide_DescribesCtrlClicksAndDrags_SoTheCheckerCanSeeStepsThatLeaveNoTrace()
    {
        var ctrlClick = new GuideInput.Click(new Point(100, 200), false, "'Viewport'", Modifiers: "Ctrl");
        Assert.Equal("the user held Ctrl and clicked 'Viewport' at x=100, y=200 on screen 1", GuideProtocol.DescribeInput(ctrlClick, Screens));

        var drag = new GuideInput.Click(new Point(120, 600), false, From: new Point(120, 200));
        Assert.Equal("the user dragged from x=120, y=200 on screen 1 to x=120, y=600 on screen 1", GuideProtocol.DescribeInput(drag, Screens));
        Assert.Contains("ctrl+click or alt+click that sets a source", GuideProtocol.CheckerPrompt);
    }

    [Theory]
    [InlineData(100, 100, 103, 104, false)] // a click with a little jitter
    [InlineData(100, 100, 100, 140, true)]  // a drag
    public void InputWatcher_TellsDragsFromClicks(int fromX, int fromY, int x, int y, bool drag)
    {
        var click = UserInputWatcher.Click(x, y, right: false, (fromX, fromY), ctrl: true, alt: false, shift: true);
        Assert.Equal(drag, click.IsDrag);
        Assert.Equal("Ctrl+Shift", click.Modifiers);
        Assert.Null(UserInputWatcher.Click(1, 1, false, null, false, false, false).Modifiers);
    }


    [Fact]
    public async Task Guide_GivesTheModelsTheAppsOwnState_WhatWasClicked_AndTheRecentPath()
    {
        var planner = new ScriptedLlm("planner", ThreeStepPlan);
        var checker = new ScriptedLlm("checker", """{"doneThrough":1,"onTrack":true}""", """{"doneThrough":1,"onTrack":true}""");
        var view = new RecordingView();
        var learned = 0;
        using var guide = new GuideSession("export this as PDF", planner, checker, _ => Task.FromResult(Screens), view,
            (_, _) => Task.CompletedTask,
            appState: _ => Task.FromResult<string?>("window: 'Poster1.indd' (InDesign)\nalso open: 'Export' (window)"),
            learnApp: (status, _) =>
            {
                learned++;
                status("Getting to know InDesign first: once per app");
                return Task.FromResult<string?>("# InDesign\n- File > Export makes PDFs");
            });

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Click(new Point(3840, 1080), false, "'File' (menu item) in 'Application Bar'"));
        await Settle();
        guide.OnUserInput(new GuideInput.Keys("Enter"));
        await Settle();

        Assert.Equal(1, learned);
        Assert.Contains("preparing: Getting to know InDesign first: once per app", view.Log);
        Assert.Contains("clicky's notes about this app:", planner.UserTexts[0]);
        Assert.Contains("File > Export makes PDFs", planner.UserTexts[0]);
        Assert.Contains("also open: 'Export' (window)", planner.UserTexts[0]);
        Assert.Contains("the user clicked 'File' (menu item) in 'Application Bar' at x=960, y=540 on screen 2", checker.UserTexts[0]);
        Assert.Contains("app state (from the app itself):", checker.UserTexts[0]);
        // The second check sees the first click in the path so far.
        Assert.Contains("recent actions (oldest first):", checker.UserTexts[1]);
        Assert.Contains("during step 1: the user clicked 'File' (menu item)", checker.UserTexts[1]);
    }

    // ---- research when the screen isn't enough ----

    [Fact]
    public async Task StuckPlanner_LooksIntoTheApp_ThenPlansWithWhatItFound()
    {
        var planner = new ScriptedLlm("planner",
            """{"status":"stuck","message":"I can't see how Create New Panel builds from one loop plus a middle curve."}""",
            ThreeStepPlan);
        var checker = new ScriptedLlm("checker");
        var view = new RecordingView();
        var asked = new List<string>();
        using var guide = new GuideSession("make a lens surface from one loop", planner, checker, _ => Task.FromResult(Screens), view,
            (_, _) => Task.CompletedTask,
            research: (failed, status, _) =>
            {
                asked.Add(failed);
                status("Looking into how blender does this: reading operators");
                return Task.FromResult<string?>("## lens\n- Surface Mesh: Create New Panel > Ngon mode takes one closed loop");
            });

        await guide.StartAsync();
        await Settle();

        var failed = Assert.Single(asked);
        Assert.Contains("one loop plus a middle curve", failed);
        Assert.Contains("preparing: Looking into how blender does this: reading operators", view.Log);
        Assert.Equal(2, planner.UserTexts.Count);
        Assert.Contains("Ngon mode takes one closed loop", planner.UserTexts[1]);
        Assert.Contains("step 1/3: Click File", view.Log);
        Assert.False(guide.IsFinished);
    }

    [Fact]
    public async Task StuckPlanner_GivesUpWhenResearchFindsNothing_AndResearchesOnlyOnce()
    {
        var stuck = """{"status":"stuck","message":"No such feature."}""";
        var planner = new ScriptedLlm("planner", stuck);
        var view = new RecordingView();
        var runs = 0;
        using var guide = new GuideSession("x", planner, new ScriptedLlm("checker"), _ => Task.FromResult(Screens), view,
            (_, _) => Task.CompletedTask, research: (_, _, _) => { runs++; return Task.FromResult<string?>(null); });

        await guide.StartAsync();
        await Settle();

        Assert.Equal(1, runs);
        Assert.Contains("finished False: No such feature.", view.Log);
    }

    [Fact]
    public async Task Guide_SaysWhyItEnded_ButNotWhenTheUserStoppedIt()
    {
        var view = new RecordingView();
        using (var guide = new GuideSession("x", new ScriptedLlm("planner", """{"status":"stuck","message":"That add-on isn't installed."}"""),
                   new ScriptedLlm("checker"), _ => Task.FromResult(Screens), view, (_, _) => Task.CompletedTask))
        {
            await guide.StartAsync();
            await Settle();
        }
        Assert.Contains("say: That add-on isn't installed.", view.Log);

        var stopped = new RecordingView();
        using var other = NewSession(new ScriptedLlm("planner", ThreeStepPlan), new ScriptedLlm("checker"), stopped);
        await other.StartAsync();
        await Settle();
        other.Stop();
        Assert.DoesNotContain("say: Guide stopped.", stopped.Log);
    }

    [Theory]
    [InlineData(GuideStepProblem.AlreadyDone, "the check didn't see it", 2)]
    [InlineData(GuideStepProblem.NotNeeded, "isn't needed", 2)]
    [InlineData(GuideStepProblem.WrongPlace, "pointer was on the wrong place", 1)]
    public async Task FlaggedStep_IsActedOn_AndRemembered(GuideStepProblem problem, string remembered, int stepAfter)
    {
        var planner = new ScriptedLlm("planner", ThreeStepPlan);
        var checker = new ScriptedLlm("checker", """{"doneThrough":0,"onTrack":true,"point":{"x":10,"y":10,"screen":1,"label":"File"}}""",
            """{"doneThrough":1,"onTrack":true}""");
        var view = new RecordingView();
        using var guide = NewSession(planner, checker, view);
        await guide.StartAsync();
        await Settle();

        await guide.ReportStepAsync(problem);
        await Settle();

        Assert.Contains(guide.Problems, p => p.Contains(remembered));
        Assert.Equal(stepAfter, guide.StepNumber);
        // A wrong pointer asks the checker to look again with the user's words; the others move on.
        if (problem == GuideStepProblem.WrongPlace)
            Assert.Contains("pointed at the wrong place", Assert.Single(checker.UserTexts));
        else
            Assert.Contains(checker.UserTexts, t => t.Contains("previous step"));
    }

    [Fact]
    public void PlannerIsTold_ToAskForResearchInsteadOfGuessing() =>
        Assert.Contains("apps and add-ons do more than the screen shows", GuideProtocol.PlannerPrompt);

    [Fact]
    public void Research_IsKeptPerApp_SameGoalReplaced()
    {
        var root = Path.Combine(Path.GetTempPath(), "clicky-research-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profiles = new AppProfiles(root);
            profiles.AddResearch("blender", "## lens surface\n- old answer", new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
            profiles.AddResearch("blender", "## bevel\n- other", new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
            profiles.AddResearch("blender", "## lens surface\n- new answer", new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero));

            var text = File.ReadAllText(Path.Combine(root, "blender", AppProfiles.ResearchFile));
            Assert.DoesNotContain("old answer", text);
            Assert.True(text.IndexOf("## bevel", StringComparison.Ordinal) < text.IndexOf("new answer", StringComparison.Ordinal));
            Assert.Contains("(looked into on 2026-12-03)", text);
            Assert.True(SharedKnowledge.IsShareable(AppProfiles.ResearchFile));
            Assert.Contains("new answer", profiles.ReadAll("blender"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---- routing backstop ----

    [Theory]
    [InlineData("how can i change the color of this mome logo within indesign to be one of the colors from the swatch.", "Intro.\n1. Select it.\n2. Open Swatches.\n3. Click the swatch.", true)]
    [InlineData("so how do I export this?", "1. File\n2. Export\n3. Save", true)]
    [InlineData("how can i change the color", "1. One\n2. Two", false)]              // two steps: an answer is fine
    [InlineData("why is my logo not taking the swatch?", "1. a\n2. b\n3. c", false)] // a why question
    public void Router_SpotsAHowToAnsweredWithAClickThroughList(string prompt, string reply, bool guide) =>
        Assert.Equal(guide, VoiceTaskRouter.ShouldHaveBeenGuide(prompt, reply));

    [Fact]
    public void Router_KeepsTheIdeaBeforeTheList() =>
        Assert.Equal("A png can't take a swatch.", VoiceTaskRouter.LeadBeforeSteps("A png can't take a swatch.\n\n1. Trace it\n2. Fill it"));

    [Fact]
    public void ErrorText_ShowsClaudesUsageLimitInsteadOfSomethingWentWrong()
    {
        var limit = new InvalidOperationException("Claude Code error: You've hit your 5-hour limit · resets 10:30pm (Europe/Budapest) · out of usage credits");
        Assert.Equal("Claude's usage limit is reached: You've hit your 5-hour limit · resets 10:30pm (Europe/Budapest) · out of usage credits",
            ErrorText.ForUser(limit, "generic"));
        Assert.Equal("generic", ErrorText.ForUser(new InvalidOperationException("null reference"), "generic"));
        Assert.Equal("Claude couldn't answer: Overloaded", ErrorText.ForUser(new Exception("Claude Code error: Overloaded"), "generic"));
    }
}
