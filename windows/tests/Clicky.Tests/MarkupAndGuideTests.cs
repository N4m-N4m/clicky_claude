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
    public void Parse_ReadsStepWithPoint_EvenInsideAFence()
    {
        var step = GuideProtocol.Parse("""
            ```json
            {"status":"step","previousStepDone":true,"instruction":"Click the File menu","detail":"top left","point":{"x":12,"y":8,"screen":1,"label":"File"}}
            ```
            """);
        Assert.NotNull(step);
        Assert.Equal("step", step!.Status);
        Assert.True(step.PreviousStepDone);
        Assert.Equal("Click the File menu", step.Instruction);
        Assert.Equal((12, 8, 1, "File"), (step.Point!.X, step.Point.Y, step.Point.ScreenNumber, step.Point.Label));
    }

    [Theory]
    [InlineData("no json here")]
    [InlineData("""{"status":"step","instruction":""}""")]
    [InlineData("{broken")]
    public void Parse_RejectsUnusableAnswers(string text) => Assert.Null(GuideProtocol.Parse(text));

    [Fact]
    public void DescribeInput_ReportsClickInScreenshotPixels_AndNeverTypedText()
    {
        Assert.Equal("the user clicked at x=640, y=360 on screen 2",
            GuideProtocol.DescribeInput(new GuideInput.Click(new Point(1920 + 1280, 720), false), Screens));
        Assert.Equal("the user pressed Ctrl+S", GuideProtocol.DescribeInput(new GuideInput.Keys("Ctrl+S"), Screens));
        Assert.Equal("the user typed some text", GuideProtocol.DescribeInput(new GuideInput.Typing(), Screens));
    }

    // ---- guide session ----

    private sealed class ScriptedLlm : ILlmClient
    {
        private readonly Queue<string> _answers;
        public List<string> UserTexts { get; } = new();
        public ScriptedLlm(params string[] answers) => _answers = new Queue<string>(answers);

        public async IAsyncEnumerable<string> SendAsync(IReadOnlyList<Message> history, IReadOnlyList<CapturedScreen> screens,
            string systemPrompt, string userText, [EnumeratorCancellation] CancellationToken ct = default)
        {
            UserTexts.Add(userText);
            Assert.Equal(GuideProtocol.SystemPrompt, systemPrompt);
            Assert.Contains("image dimensions", screens[0].Label);
            await Task.Yield();
            yield return _answers.Dequeue();
        }
    }

    private sealed class RecordingView : IGuideView
    {
        public List<string> Log { get; } = new();
        public void ShowStep(int number, string instruction, string? detail) => Log.Add($"step {number}: {instruction}");
        public void ShowStatus(string status) => Log.Add("status: " + status);
        public void PointAt(System.Windows.Point p, Rectangle bounds, string label) => Log.Add($"point {label} {p.X:0},{p.Y:0}");
        public void ClearPointer() => Log.Add("clear pointer");
        public void ShowFinished(string message, bool success) => Log.Add($"finished {success}: {message}");
        public void Speak(string text) => Log.Add("say: " + text);
    }

    private static GuideSession NewSession(ScriptedLlm llm, RecordingView view, List<TimeSpan>? delays = null) =>
        new("export this as PDF", llm, _ => Task.FromResult(Screens), view,
            (d, ct) => { delays?.Add(d); return Task.CompletedTask; });

    private static async Task Settle() { for (var i = 0; i < 20; i++) await Task.Delay(10); }

    [Fact]
    public async Task Guide_AdvancesOnUserInput_AndFinishes()
    {
        var llm = new ScriptedLlm(
            """{"status":"step","previousStepDone":false,"instruction":"Click File","point":{"x":960,"y":540,"screen":2,"label":"File"}}""",
            """{"status":"step","previousStepDone":true,"instruction":"Click Export as PDF","point":null}""",
            """{"status":"done","previousStepDone":true,"instruction":"All done, the PDF is saved."}""");
        var view = new RecordingView();
        var delays = new List<TimeSpan>();
        var ended = false;
        using var guide = NewSession(llm, view, delays);
        guide.Ended += () => ended = true;

        await guide.StartAsync();
        Assert.Contains("step 1: Click File", view.Log);
        // screen 2 is downscaled 2x: screenshot (960,540) is desktop (1920+1920, 1080).
        Assert.Contains("point File 3840,1080", view.Log);
        Assert.Contains("say: Click File", view.Log);

        guide.OnUserInput(new GuideInput.Click(new Point(3840, 1080), false));
        await Settle();
        Assert.Contains("the user clicked at x=960, y=540 on screen 2", llm.UserTexts[1]);
        Assert.Contains("current step: Click File", llm.UserTexts[1]);
        Assert.Contains("step 2: Click Export as PDF", view.Log);
        Assert.Contains("clear pointer", view.Log);
        Assert.Equal(new[] { "Click File" }, guide.CompletedSteps);

        guide.OnUserInput(new GuideInput.Keys("Enter"));
        await Settle();
        Assert.True(ended);
        Assert.True(guide.IsFinished);
        Assert.Contains("finished True: All done, the PDF is saved.", view.Log);
        Assert.All(delays, d => Assert.Equal(TimeSpan.FromMilliseconds(700), d));
    }

    [Fact]
    public async Task Guide_KeepsTheStep_WhenTheModelSaysItIsNotDone()
    {
        var llm = new ScriptedLlm(
            """{"status":"step","previousStepDone":false,"instruction":"Click File"}""",
            """{"status":"step","previousStepDone":false,"instruction":"Click File, at the very top left"}""");
        var view = new RecordingView();
        using var guide = NewSession(llm, view);

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Click(new Point(5, 5), false));
        await Settle();

        Assert.Empty(guide.CompletedSteps);
        Assert.Contains("step 1: Click File, at the very top left", view.Log);
        Assert.Contains("status: Not quite yet. Your turn", view.Log);
    }

    [Fact]
    public async Task Guide_WaitsLongerAfterTyping_AndStopEndsIt()
    {
        var llm = new ScriptedLlm(
            """{"status":"step","previousStepDone":false,"instruction":"Type the file name"}""",
            """{"status":"step","previousStepDone":true,"instruction":"Press Save"}""");
        var view = new RecordingView();
        var delays = new List<TimeSpan>();
        using var guide = NewSession(llm, view, delays);

        await guide.StartAsync();
        guide.OnUserInput(new GuideInput.Typing());
        await Settle();
        Assert.Equal(TimeSpan.FromMilliseconds(1500), delays.Single());
        Assert.Contains("the user typed some text", llm.UserTexts[1]);

        guide.Stop();
        Assert.True(guide.IsFinished);
        Assert.Contains("finished False: Guide stopped.", view.Log);
        guide.OnUserInput(new GuideInput.Click(new Point(1, 1), false)); // ignored after stop
        await Settle();
        Assert.Equal(2, llm.UserTexts.Count);
    }
}
