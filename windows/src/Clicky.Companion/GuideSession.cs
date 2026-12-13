using System.Drawing;
using System.Text;
using System.Text.Json;
using Clicky.Api;
using Clicky.Capture;
using Clicky.Pointing;

namespace Clicky.Companion;

/// <summary>One step of a guide's plan.</summary>
public sealed record GuidePlanStep(string Instruction, string? Detail = null);

/// <summary>The planner's answer: the steps from here to the finished task, or why there are none.</summary>
public sealed record GuidePlan(
    string Status,                       // "plan", "done" or "stuck"
    IReadOnlyList<GuidePlanStep> Steps,
    string? Finish,                      // the congratulation once every step is done
    string? Message,                     // for done / stuck: what to tell the user
    PointDirective? Point);              // the first step's target

/// <summary>The fast checker's answer after the user did something.</summary>
public sealed record GuideCheck(
    int DoneThrough,                     // the last plan step (1-based) the screen shows finished
    bool OnTrack,                        // false: the plan no longer fits the screen, ask the planner
    string? Note,                        // what the checker sees when off track
    string? Detail,                      // a hint for the step to do now
    PointDirective? Point);              // that step's target

/// <summary>Something the user did while a guide was running.</summary>
public abstract record GuideInput
{
    /// <summary>
    /// A mouse click at a physical desktop point. <paramref name="Target"/> names what was
    /// under it, read from the app through UI Automation ("'OK' button"), when it could be.
    /// <paramref name="Modifiers"/> names keys held during it ("Ctrl"); <paramref name="From"/>
    /// is where the button went down when it was a drag.
    /// </summary>
    public sealed record Click(Point Position, bool Right, string? Target = null, string? Modifiers = null,
        Point? From = null) : GuideInput;

    /// <summary>A shortcut or navigation key, e.g. "Ctrl+S", "Enter".</summary>
    public sealed record Keys(string Combination) : GuideInput;

    /// <summary>Ordinary typing (the characters are never sent anywhere).</summary>
    public sealed record Typing : GuideInput;

    /// <summary>
    /// How long to wait after this input before looking at the screen again:
    /// clicks and keys let the UI react; typing waits for a pause.
    /// </summary>
    public TimeSpan SettleDelay => this switch
    {
        Typing => TimeSpan.FromMilliseconds(1500),
        _ => TimeSpan.FromMilliseconds(700),
    };
}

/// <summary>
/// How a guide ended: its last words, the steps the user finished (an unfinished
/// one marked), how often a step had to be checked again, and the whole plan as it stood.
/// </summary>
public sealed record GuideOutcome(string Message, bool Success, IReadOnlyList<string> Steps, int Retries,
    IReadOnlyList<string>? Plan = null, IReadOnlyList<string>? Problems = null,
    TurnUsage? PlanningUsage = null, TurnUsage? CheckingUsage = null);

/// <summary>What the user can flag about the current step on the guide card.</summary>
public enum GuideStepProblem { WrongPlace, AlreadyDone, NotNeeded }

/// <summary>What a guide session shows and does on screen.</summary>
public interface IGuideView
{
    void ShowStep(int number, int total, string instruction, string? detail);
    void ShowStatus(string status);

    /// <summary>Before the first step: what the guide is doing first ("Getting to know InDesign first: …").</summary>
    void ShowPreparing(string text);
    void PointAt(System.Windows.Point screenPoint, Rectangle displayBounds, string label);
    void ClearPointer();
    void ShowFinished(string message, bool success);
    void Speak(string text);
}

/// <summary>
/// The model side of guides. Two roles: the planner (the model the user picked)
/// writes the whole plan once and rewrites it when things go off track; the
/// checker (a fast, cheap model) looks at each screenshot, says how far the user
/// got and points at the next target.
/// </summary>
public static class GuideProtocol
{
    public const string PlannerPrompt = """
        you are clicky, planning a step-by-step guide for a task the user will do themselves on their
        own computer. you see their screen as it is now. a fast helper then watches every step, moves
        the guide on and points at targets, but it follows your plan: think it through so the plan is
        right the first time.

        answer with only this json, no other text:
        {"status":"plan"|"done"|"stuck",
         "steps":[{"instruction":"one short imperative sentence, e.g. click the File menu","detail":"optional half sentence of help, or empty"}],
         "finish":"a short congratulation for when every step is done",
         "message":"only for done or stuck: what to tell the user",
         "point":{"x":0,"y":0,"screen":1,"label":"1-3 words"} or null}

        rules:
        - plan every step from what the screen shows now to the finished task, in order. if steps
          already done are listed, plan only what is left.
        - one action per step: one click, one shortcut, or one thing to type. a step that takes several
          inputs (selecting several items, dragging, opening a menu then choosing in it) says so.
        - name menus, panels, buttons, editors and modes exactly as the app labels them. apps that draw
          their own interface (blender, 3d and video tools, games) show state in headers, highlighted
          buttons, selection outlines and the status bar.
        - when you are asked to revise the plan, something went off track: start from what the screen
          shows now, and add a step that gets the user back on course when needed.
        - when the user failed a step several times, split it into smaller moves or say exactly where
          the control is.
        - "what has not worked so far" lists moves already tried that didn't get the result. the user
          did them; the route is wrong. never plan those moves again in the same way: take another
          route (the menu command instead of the shortcut, another tool or panel, a different order),
          or first add a step that finds out what blocks it (a selection, focus, a mode, a dialog the
          app needs answered). when no other route is left, answer status "stuck" and say in message
          what isn't working and what the user could check.
        - point is the target of the first step in your list, in that screenshot's pixel coordinates
          (origin top left; the image labels give the size and screen number). null when there is
          nothing to point at (for example "type your name").
        - status "done": the screen shows the task is already complete. status "stuck": it can't be
          done from here (wrong app, missing feature, an error); message says what the user should do.
        - apps and add-ons do more than the screen shows. when the plan depends on how a feature really
          works (an add-on's options, what a command needs selected, a mode that isn't visible) and you
          aren't sure, don't guess and don't fall back to the usual route the user's request already
          rules out: answer status "stuck" and say in message exactly what you need to know. clicky then
          looks into the app (its add-ons' code and docs, the web) and asks you again with what it found.
        - clicky's notes about the app (when given) say how it is built, what it calls things and where
          it shows state: use them. app state lines are read from the app itself through ui automation
          and are more reliable than the picture for window titles, open dialogs and menus.
        - at most 25 steps. plain words, no markdown. never ask the user to type passwords or payment
          details for you.
        """;

    public const string CheckerPrompt = """
        you are clicky's step checker. the user is doing a task themselves by following a numbered
        plan. after each thing they do you get a fresh screenshot and decide how far they got.
        answer quickly, with only this json, no other text:
        {"doneThrough":0,"onTrack":true,"note":"","detail":"","point":{"x":0,"y":0,"screen":1,"label":"1-3 words"} or null}

        rules:
        - doneThrough: the number of the last plan step the screen shows finished. when the current
          step isn't finished yet (partway through a step that takes several inputs, or the user did
          something else) it is the current step's number minus one. it may jump ahead when the user
          did several steps at once.
        - onTrack false only when the plan no longer fits the screen: an error or dialog the plan
          doesn't expect, the wrong app or document, the user took another route, or the control a
          step needs isn't there. note then says what you see, in one short sentence, and the plan
          gets rewritten. a step that simply isn't done yet is still on track.
        - point: the element for the step the user should do now (the one after doneThrough), in that
          screenshot's pixel coordinates (origin top left; the image labels give the size and screen
          number). null when there is nothing to point at or it isn't visible.
        - detail: when the user tried the step and missed, half a sentence of help; otherwise empty.
        - read state from headers, highlighted buttons, selection outlines, open menus and the status bar.
        - some steps leave nothing to see: copying, a ctrl+click or alt+click that sets a source or
          anchor point, hovering, a key that only arms a tool. when "what just happened" or the recent
          actions show the user did exactly the input that step asks for (the right keys held, the right
          place), count it as done.
        - when a step the user tried still isn't done, detail says what on screen shows it isn't (e.g.
          "the layers list still shows one body"), so the next move can be different.
        - app state lines and the names of clicked controls come from the app itself through ui
          automation: trust them for window titles, open dialogs and menus, the focused control and what
          was clicked; use the screenshot for everything else. recent actions show the path so far.
        """;

    public static string BuildPlanText(string goal, IReadOnlyList<string> completed, string? currentStep,
        string trigger, string? problem, GuideContext? context = null, IReadOnlyList<string>? notWorked = null)
    {
        var sb = new StringBuilder();
        sb.Append("task: ").AppendLine(goal);
        if (context?.AppNotes is { Length: > 0 } notes) sb.AppendLine("clicky's notes about this app:").AppendLine(notes.Trim());
        if (completed.Count > 0)
        {
            sb.AppendLine("steps already done:");
            for (var i = 0; i < completed.Count; i++) sb.Append(i + 1).Append(". ").AppendLine(completed[i]);
        }
        if (problem is not null)
        {
            sb.Append("revise the plan. what went wrong: ").AppendLine(problem);
            if (currentStep is not null) sb.Append("the step the user was on: ").AppendLine(currentStep);
        }
        if (notWorked is { Count: > 0 })
        {
            sb.AppendLine("what has not worked so far (oldest first; don't plan these moves again):");
            foreach (var item in notWorked) sb.Append("- ").AppendLine(item);
        }
        AppendContext(sb, context);
        sb.Append("what just happened: ").AppendLine(trigger);
        return sb.ToString();
    }

    private static void AppendContext(StringBuilder sb, GuideContext? context)
    {
        if (context?.AppState is { Length: > 0 } state) sb.AppendLine("app state (from the app itself):").AppendLine(state.Trim());
        if (context?.RecentActions is { Count: > 0 } actions)
        {
            sb.AppendLine("recent actions (oldest first):");
            foreach (var a in actions) sb.Append("- ").AppendLine(a);
        }
    }

    public static string BuildCheckText(string goal, IReadOnlyList<GuidePlanStep> plan, int currentIndex, string trigger,
        GuideContext? context = null)
    {
        var sb = new StringBuilder();
        sb.Append("task: ").AppendLine(goal);
        sb.AppendLine("plan:");
        for (var i = 0; i < plan.Count; i++)
        {
            sb.Append(i + 1).Append(". ").Append(plan[i].Instruction);
            if (i < currentIndex) sb.Append("  (done)");
            else if (i == currentIndex) sb.Append("  (current step)");
            sb.AppendLine();
        }
        AppendContext(sb, context);
        sb.Append("what just happened: ").AppendLine(trigger);
        return sb.ToString();
    }

    /// <summary>Reads the planner's json (tolerates text or code fences around it).</summary>
    public static GuidePlan? ParsePlan(string response)
    {
        using var doc = ParseObject(response);
        if (doc is null) return null;
        var root = doc.RootElement;
        var status = Str(root, "status") ?? "plan";
        var steps = new List<GuidePlanStep>();
        if (root.TryGetProperty("steps", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var instruction = item.ValueKind == JsonValueKind.String ? item.GetString() : Str(item, "instruction");
                if (string.IsNullOrWhiteSpace(instruction)) continue;
                steps.Add(new GuidePlanStep(instruction.Trim(), Blank(Str(item, "detail"))));
            }
        }
        var message = Blank(Str(root, "message"));
        if (status == "plan" && steps.Count == 0) return null;
        if (status != "plan" && message is null) return null;
        return new GuidePlan(status, steps, Blank(Str(root, "finish")), message, ReadPoint(root));
    }

    /// <summary>Reads the checker's json (tolerates text or code fences around it).</summary>
    public static GuideCheck? ParseCheck(string response)
    {
        using var doc = ParseObject(response);
        if (doc is null) return null;
        var root = doc.RootElement;
        if (!root.TryGetProperty("doneThrough", out var d) || !d.TryGetInt32(out var doneThrough)) return null;
        var onTrack = !root.TryGetProperty("onTrack", out var t) || t.ValueKind != JsonValueKind.False;
        return new GuideCheck(Math.Max(0, doneThrough), onTrack, Blank(Str(root, "note")), Blank(Str(root, "detail")), ReadPoint(root));
    }

    private static JsonDocument? ParseObject(string response)
    {
        var start = response.IndexOf('{');
        var end = response.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            var doc = JsonDocument.Parse(response[start..(end + 1)]);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
            doc.Dispose();
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static PointDirective? ReadPoint(JsonElement root)
    {
        if (root.TryGetProperty("point", out var p) && p.ValueKind == JsonValueKind.Object &&
            p.TryGetProperty("x", out var x) && x.TryGetInt32(out var xi) &&
            p.TryGetProperty("y", out var y) && y.TryGetInt32(out var yi))
        {
            int? screen = p.TryGetProperty("screen", out var s) && s.TryGetInt32(out var si) ? si : null;
            return new PointDirective { X = xi, Y = yi, ScreenNumber = screen, Label = Str(p, "label") ?? "here" };
        }
        return null;
    }

    /// <summary>Plain description of an input for the model (no typed characters).</summary>
    public static string DescribeInput(GuideInput input, IReadOnlyList<CapturedScreen> screens) => input switch
    {
        GuideInput.Click { From: { } from } c => $"the user {Held(c)}{(c.Right ? "right-" : "")}dragged" +
            $"{Where(from, screens, " from")}{Where(c.Position, screens, " to")}{(c.Target is { Length: > 0 } t ? ", ending on " + t : "")}",
        GuideInput.Click c when MarkupContext.ToScreenshotPixels(c.Position, screens) is { } at =>
            $"the user {Held(c)}{(c.Right ? "right-" : "")}clicked{On(c)} at x={at.Pixel.X}, y={at.Pixel.Y} on screen {at.ScreenNumber}",
        GuideInput.Click c => $"the user {Held(c)}{(c.Right ? "right-" : "")}clicked{On(c)}",
        GuideInput.Keys k => $"the user pressed {k.Combination}",
        GuideInput.Typing => "the user typed some text",
        _ => "the user did something",
    };

    private static string On(GuideInput.Click c) => c.Target is { Length: > 0 } t ? " " + t : "";

    /// <summary>"held Ctrl and " for a modified click, so the checker can tell a Ctrl+click from a click.</summary>
    private static string Held(GuideInput.Click c) => c.Modifiers is { Length: > 0 } m ? $"held {m} and " : "";

    private static string Where(Point position, IReadOnlyList<CapturedScreen> screens, string preposition) =>
        MarkupContext.ToScreenshotPixels(position, screens) is { } at
            ? $"{preposition} x={at.Pixel.X}, y={at.Pixel.Y} on screen {at.ScreenNumber}"
            : "";
}

/// <summary>
/// What a guide knows besides the screenshot: Clicky's notes about the app (from
/// mapping it once), its state read through UI Automation, and the path so far.
/// </summary>
public sealed record GuideContext(string? AppNotes = null, string? AppState = null, IReadOnlyList<string>? RecentActions = null);

/// <summary>
/// A step-by-step guide. The planner model writes the whole plan once (a
/// replayed guide reuses an earlier plan instead). Each time the user does
/// something (click, keys, typing pause) the fast checker model looks at the
/// screen, moves the guide on and points at the next target. When the checker
/// says the plan no longer fits, or the user keeps missing a step, the planner
/// revises what is left of it.
/// </summary>
public sealed class GuideSession : IDisposable
{
    public const int MaxSteps = 40;

    /// <summary>Checks of one step that found it not done before the planner is asked to make it easier.</summary>
    public const int RetriesBeforeReplan = 3;

    /// <summary>Plan revisions in a row, with no step finished in between, before the guide gives up.</summary>
    public const int MaxReplansWithoutProgress = 3;

    /// <summary>Plan revisions in all, a backstop for a guide that keeps drifting.</summary>
    public const int MaxReplans = 15;

    /// <summary>How many of the user's last actions the models see.</summary>
    public const int HistoryLength = 8;

    /// <summary>How many things that didn't work the planner sees (the newest).</summary>
    public const int ProblemsLength = 10;

    private const string StartTrigger = "the guide just started; plan it";
    private const string ReplayTrigger = "the guide just started again from an earlier plan: check where the user is and point at the step to do now";
    private const string SkipTrigger = "the user skipped a step and wants the next one; point at the step to do now";
    private const string WrongPlaceTrigger = "the user says you pointed at the wrong place for the current step: look at the screen again and point at its real target";
    private const string AlreadyDoneTrigger = "the user says they already did the previous step (the check missed it); point at the step to do now";
    private const string NotNeededTrigger = "the user says the previous step wasn't needed and skipped it; point at the step to do now";

    private readonly string _goal;
    private readonly ILlmClient _planner;
    private readonly ILlmClient _checker;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CapturedScreen>>> _capture;
    private readonly IGuideView _view;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<CancellationToken, Task<string?>>? _appState;
    private readonly Func<Action<string>, CancellationToken, Task<string?>>? _learnApp;
    private readonly Func<string, Action<string>, CancellationToken, Task<string?>>? _research;
    private bool _researched;
    private readonly List<string> _history = new();
    private readonly List<string> _problems = new();
    private string? _lastSeen;
    private string? _appNotes;
    private bool _learned;
    private int _replansWithoutProgress;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<GuidePlanStep> _plan = new();
    private readonly object _lock = new();
    private CancellationTokenSource? _pending;
    private GuideInput? _pendingInput;
    private bool _evaluating;
    private int _evaluations;
    private int _index;
    private int _stepMisses;
    private string? _finish;
    private string? _shownInstruction;
    private System.Windows.Point? _lastPoint;

    /// <summary>Pixels within which a repeated step's target counts as the same spot.</summary>
    private const double SamePlaceDistance = 48;

    /// <param name="planner">Writes and revises the plan (the model the user picked).</param>
    /// <param name="checker">Checks each step and points (a fast model); may be the planner.</param>
    /// <param name="plan">An earlier plan to replay: no planning call unless it stops fitting.</param>
    /// <param name="appState">Reads the app's state through UI Automation (title, dialogs, focus) at each look.</param>
    /// <param name="learnApp">Runs once before planning: returns Clicky's notes about the app in front,
    /// mapping it first when it has none (reporting progress through the callback).</param>
    /// <param name="research">Once per guide, when the planner is stuck or keeps going round the same
    /// route: looks into how the app really does the goal (its add-ons' code and docs, the web) given
    /// what failed, and returns what it found for the planner; null when it found nothing.</param>
    public GuideSession(
        string goal,
        ILlmClient planner,
        ILlmClient checker,
        Func<CancellationToken, Task<IReadOnlyList<CapturedScreen>>> capture,
        IGuideView view,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IReadOnlyList<string>? plan = null,
        Func<CancellationToken, Task<string?>>? appState = null,
        Func<Action<string>, CancellationToken, Task<string?>>? learnApp = null,
        Func<string, Action<string>, CancellationToken, Task<string?>>? research = null)
    {
        _goal = goal;
        _research = research;
        _appState = appState;
        _learnApp = learnApp;
        _planner = planner;
        _checker = checker;
        _capture = capture;
        _view = view;
        _delay = delay ?? Task.Delay;
        if (plan is not null)
            _plan.AddRange(plan.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => new GuidePlanStep(s.Trim())));
    }

    public string Goal => _goal;
    public string? CurrentStep => _index < _plan.Count ? _plan[_index].Instruction : null;
    public int StepNumber => _index + 1;
    public bool IsFinished { get; private set; }
    public IReadOnlyList<string> CompletedSteps => _plan.Take(_index).Select(s => s.Instruction).ToList();

    /// <summary>Every step of the plan as it stands (finished, current and still to come).</summary>
    public IReadOnlyList<string> Plan => _plan.Select(s => s.Instruction).ToList();

    /// <summary>Times the planner was asked to rewrite the plan after it went off track.</summary>
    public int Replans { get; private set; }

    /// <summary>What the guide said when it ended, and whether the task got done (null while running).</summary>
    public string? FinishMessage { get; private set; }
    public bool? Succeeded { get; private set; }

    /// <summary>Times a step was checked and found not done yet: a high count means the guide was unclear.</summary>
    public int Retries { get; private set; }

    /// <summary>
    /// What didn't work, oldest first: each step the user tried without getting it done (with
    /// what the checker saw) and each reason the plan was rewritten. The planner gets these so
    /// a rewrite takes another route instead of the same moves again.
    /// </summary>
    public IReadOnlyList<string> Problems => _problems.ToList();

    /// <summary>The result once finished; null while the guide runs.</summary>
    public GuideOutcome? Outcome => FinishMessage is null ? null : new GuideOutcome(FinishMessage, Succeeded == true,
        CurrentStep is not null && Succeeded != true
            ? CompletedSteps.Append(CurrentStep + " (not finished)").ToList()
            : CompletedSteps,
        Retries, Plan, _problems.Count > 0 ? Problems : null,
        NullIfEmpty(PlanningUsage), NullIfEmpty(CheckingUsage));

    private static TurnUsage? NullIfEmpty(TurnUsage usage) => usage.IsEmpty ? null : usage;

    private readonly object _usageLock = new();
    private TurnUsage _planningUsage = TurnUsage.None;
    private TurnUsage _checkingUsage = TurnUsage.None;

    /// <summary>What the planner's calls (writing and rewriting the plan) used so far.</summary>
    public TurnUsage PlanningUsage { get { lock (_usageLock) return _planningUsage; } }

    /// <summary>What the fast model's step checks used so far.</summary>
    public TurnUsage CheckingUsage { get { lock (_usageLock) return _checkingUsage; } }

    /// <summary>Raised when the plan is written or revised (off the UI thread).</summary>
    public event Action<IReadOnlyList<string>>? PlanChanged;

    /// <summary>Raised once when the guide ends (done, stuck, stopped or failed).</summary>
    public event Action? Ended;

    public Task StartAsync() => EvaluateCoreAsync(null, _plan.Count > 0 ? ReplayTrigger : StartTrigger, skip: false);

    /// <summary>
    /// The user did something. After the input's settle delay (restarted by
    /// further input) the screen is checked again. Input while a check is
    /// running is remembered and checked right after.
    /// </summary>
    public void OnUserInput(GuideInput input)
    {
        if (IsFinished) return;
        CancellationTokenSource cts;
        lock (_lock)
        {
            _pendingInput = input;
            _pending?.Cancel();
            _pending = cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        }
        _ = WaitThenEvaluateAsync(input, cts.Token);
    }

    private async Task WaitThenEvaluateAsync(GuideInput input, CancellationToken ct)
    {
        try
        {
            await _delay(input.SettleDelay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // newer input restarted the wait
        }
        await EvaluateCoreAsync(input, null, skip: false).ConfigureAwait(false);
    }

    /// <summary>The user wants the next step without doing this one.</summary>
    public Task SkipAsync() => EvaluateCoreAsync(null, SkipTrigger, skip: true);

    /// <summary>
    /// The user flagged the current step on the card. Each kind is acted on at once and kept in
    /// <see cref="Problems"/> (so the planner avoids it and the app's guides.md learns it):
    /// a wrong pointer is looked at again, a missed input or an unneeded step moves the guide on.
    /// </summary>
    public Task ReportStepAsync(GuideStepProblem problem)
    {
        if (IsFinished || CurrentStep is not { } step) return Task.CompletedTask;
        DebugLog.Write($"[GUIDE] user flagged step={StepNumber} problem={problem}");
        switch (problem)
        {
            case GuideStepProblem.WrongPlace:
                NoteProblem($"step \"{step}\": the user says the pointer was on the wrong place" +
                            (_lastSeen is { } seen ? $" (the checker saw: {seen})" : ""));
                return EvaluateCoreAsync(null, WrongPlaceTrigger, skip: false);
            case GuideStepProblem.AlreadyDone:
                NoteProblem($"step \"{step}\": the user did it, but the check didn't see it");
                return EvaluateCoreAsync(null, AlreadyDoneTrigger, skip: true);
            default:
                NoteProblem($"step \"{step}\": the user says this step isn't needed");
                return EvaluateCoreAsync(null, NotNeededTrigger, skip: true);
        }
    }

    private bool _stoppedByUser;

    public void Stop()
    {
        if (IsFinished) return;
        _stoppedByUser = true;
        Finish("Guide stopped.", success: false);
    }

    private async Task EvaluateCoreAsync(GuideInput? input, string? trigger, bool skip)
    {
        lock (_lock)
        {
            if (IsFinished) return;
            if (_evaluating)
            {
                // Check again once the current check is done.
                if (input is not null) _pendingInput = input;
                return;
            }
            _evaluating = true;
            if (input is not null && ReferenceEquals(_pendingInput, input)) _pendingInput = null;
        }

        try
        {
            if (++_evaluations > MaxSteps * 3)
            {
                Finish("This guide is taking too many steps, so I stopped it.", success: false);
                return;
            }

            if (skip && _plan.Count > 0)
            {
                _index++;
                _stepMisses = 0;
                if (_index >= _plan.Count)
                {
                    Finish(_finish ?? "That was the last step.", success: true);
                    return;
                }
                ShowStep(missed: false); // at once; the check below points at it
            }

            if (!_learned)
            {
                _learned = true;
                if (_learnApp is not null)
                {
                    try { _appNotes = await _learnApp(_view.ShowPreparing, _stop.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { DebugLog.Write("[GUIDE] learning the app failed", ex); }
                }
            }

            _view.ShowStatus(_plan.Count == 0 ? "Planning…" : "Looking…");
            var stateTask = ReadAppStateAsync();
            var screens = Label(await _capture(_stop.Token).ConfigureAwait(false));
            var state = await stateTask.ConfigureAwait(false);
            var what = trigger ?? GuideProtocol.DescribeInput(input!, screens);
            var context = new GuideContext(_appNotes, state, _history.ToList());
            if (input is not null) Remember($"during step {StepNumber}: {what}");

            if (_plan.Count == 0) await PlanAsync(screens, what, problem: null, context).ConfigureAwait(false);
            else await CheckAsync(screens, what, userActed: input is not null, context).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex)
        {
            DebugLog.Write("[GUIDE] step failed", ex);
            Finish("The guide stopped: " + ex.Message, success: false);
        }
        finally
        {
            GuideInput? again;
            lock (_lock)
            {
                _evaluating = false;
                again = _pendingInput;
                _pendingInput = null;
            }
            if (again is not null && !IsFinished)
                await EvaluateCoreAsync(again, null, skip: false).ConfigureAwait(false);
        }
    }

    /// <summary>Keeps the newest <see cref="ProblemsLength"/> things that didn't work, without repeats in a row.</summary>
    private void NoteProblem(string problem)
    {
        lock (_problems)
        {
            if (_problems.Count > 0 && _problems[^1] == problem) return;
            _problems.Add(problem);
            if (_problems.Count > ProblemsLength) _problems.RemoveAt(0);
        }
    }

    /// <summary>When the guide gives up: which step, and what was seen going wrong, so the user knows where it broke.</summary>
    internal string GiveUpMessage()
    {
        var step = CurrentStep is { } s ? $"step {StepNumber}, “{s.TrimEnd('.')}”" : "this guide";
        var seen = _lastSeen is { } last ? " What I see: " + last.TrimEnd('.') + "." : "";
        return $"I'm stuck on {step}: several ways didn't get it done.{seen} Ask me about that part, or tell me what's different on your screen.";
    }

    private void Remember(string action)
    {
        _history.Add(action);
        if (_history.Count > HistoryLength) _history.RemoveAt(0);
    }

    /// <summary>The app's own state, or null; never lets a slow or broken app hold up the guide.</summary>
    private async Task<string?> ReadAppStateAsync()
    {
        if (_appState is null) return null;
        try { return await _appState(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { DebugLog.Write("[GUIDE] app state failed", ex); return null; }
    }

    private static List<CapturedScreen> Label(IReadOnlyList<CapturedScreen> screens) => screens.Select(s => new CapturedScreen
    {
        ImageBytes = s.ImageBytes,
        Label = $"{s.Label} (image dimensions: {s.ScreenshotPixelWidth}x{s.ScreenshotPixelHeight} pixels)",
        IsCursorScreen = s.IsCursorScreen,
        DisplayBounds = s.DisplayBounds,
        ScreenshotPixelWidth = s.ScreenshotPixelWidth,
        ScreenshotPixelHeight = s.ScreenshotPixelHeight,
    }).ToList();

    private async Task<string> AskAsync(ILlmClient llm, IReadOnlyList<CapturedScreen> screens, string systemPrompt, string text)
    {
        var response = new StringBuilder();
        var before = TurnUsage.Of(llm);
        try
        {
            await foreach (var delta in llm.SendAsync(Array.Empty<Message>(), screens, systemPrompt, text, _stop.Token).ConfigureAwait(false))
                response.Append(delta);
        }
        finally
        {
            var used = TurnUsage.Of(llm).Since(before);
            lock (_usageLock)
            {
                if (ReferenceEquals(llm, _checker) && !ReferenceEquals(_checker, _planner)) _checkingUsage += used;
                else _planningUsage += used;
            }
        }
        return response.ToString();
    }

    /// <summary>
    /// Runs the research once per guide (see the constructor). Its answer joins the app notes both
    /// models get, and the screen and app state are read again, since minutes may have passed.
    /// Null when there is no research, it already ran, or it found nothing.
    /// </summary>
    private async Task<(IReadOnlyList<CapturedScreen> Screens, GuideContext Context)?> ResearchAsync(string? stuckMessage)
    {
        if (_research is null || _researched) return null;
        _researched = true;
        var failed = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stuckMessage)) failed.AppendLine("- the planner: " + stuckMessage.Trim());
        foreach (var problem in Problems) failed.AppendLine("- " + problem);
        if (failed.Length == 0) failed.AppendLine("- the route to it isn't visible on screen");

        string? found;
        try { found = await _research(failed.ToString().TrimEnd(), _view.ShowPreparing, _stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { DebugLog.Write("[GUIDE] research failed", ex); return null; }
        if (string.IsNullOrWhiteSpace(found)) return null;

        NoteProblem("from the screen alone this didn't work; the research below says how the app really does it");
        _appNotes = (_appNotes is { Length: > 0 } notes ? notes + Environment.NewLine + Environment.NewLine : "") +
                    "--- what clicky looked into for this goal (trust it over guesses from the screen) ---" +
                    Environment.NewLine + found.Trim();
        _view.ShowStatus("Planning…");
        var stateTask = ReadAppStateAsync();
        var screens = Label(await _capture(_stop.Token).ConfigureAwait(false));
        var state = await stateTask.ConfigureAwait(false);
        return (screens, new GuideContext(_appNotes, state, _history.ToList()));
    }

    /// <summary>Writes the plan (first time) or rewrites what is left of it (<paramref name="problem"/> says why).</summary>
    private async Task PlanAsync(IReadOnlyList<CapturedScreen> screens, string what, string? problem, GuideContext? context = null)
    {
        // Rewrites are fine while the user keeps getting through steps; give up only
        // when several in a row changed nothing (or after very many in all).
        if (problem is not null)
        {
            Replans++;
            _replansWithoutProgress++;
            NoteProblem(CurrentStep is { } step ? $"step \"{step}\": {problem}" : problem);
        }
        if (_replansWithoutProgress > MaxReplansWithoutProgress || Replans > MaxReplans)
        {
            // Going round the same route: before giving up, find out how the app really does it.
            if (Replans <= MaxReplans && await ResearchAsync(null).ConfigureAwait(false) is { } fresh)
            {
                _replansWithoutProgress = 0;
                (screens, context) = fresh;
            }
            else
            {
                Finish(GiveUpMessage(), success: false);
                return;
            }
        }

        var completed = CompletedSteps;
        var text = GuideProtocol.BuildPlanText(_goal, completed, CurrentStep, what, problem, context, _problems);
        var answer = await AskAsync(_planner, screens, GuideProtocol.PlannerPrompt, text).ConfigureAwait(false);
        var plan = GuideProtocol.ParsePlan(answer);
        if (plan is null)
        {
            DebugLog.Write($"[GUIDE] unreadable plan chars={answer.Length}");
            if (_plan.Count == 0) Finish("I couldn't work out the steps for this. Try saying it another way.", success: false);
            else _view.ShowStatus("Didn't catch that. Do the step, or press Skip.");
            return;
        }

        DebugLog.Write($"[GUIDE] plan status={plan.Status} steps={plan.Steps.Count} revision={Replans} done={completed.Count}");
        switch (plan.Status)
        {
            case "done":
                Finish(plan.Message ?? plan.Finish ?? "Looks like that's already done.", success: true);
                return;
            case "stuck":
                // What's on screen isn't enough: apps and add-ons do more than they show. Look into it
                // once, then plan again with what was found; give up only when that didn't help.
                if (await ResearchAsync(plan.Message).ConfigureAwait(false) is { } fresh)
                {
                    await PlanAsync(fresh.Screens, what, problem: null, fresh.Context).ConfigureAwait(false);
                    return;
                }
                Finish(plan.Message ?? "I can't guide this from here.", success: false);
                return;
        }

        _plan.RemoveRange(_index, _plan.Count - _index);
        _plan.AddRange(plan.Steps.Take(Math.Max(1, MaxSteps - _index)));
        _finish = plan.Finish ?? _finish;
        _stepMisses = 0;
        PlanChanged?.Invoke(Plan);
        ShowStep(missed: false);
        Point(plan.Point, screens);
    }

    private async Task CheckAsync(IReadOnlyList<CapturedScreen> screens, string what, bool userActed, GuideContext context)
    {
        var text = GuideProtocol.BuildCheckText(_goal, _plan, _index, what, context);
        var answer = await AskAsync(_checker, screens, GuideProtocol.CheckerPrompt, text).ConfigureAwait(false);
        var check = GuideProtocol.ParseCheck(answer);
        if (check is null)
        {
            DebugLog.Write($"[GUIDE] unreadable check chars={answer.Length}");
            _view.ShowStatus("Didn't catch that. Do the step, or press Skip.");
            return;
        }

        var before = _index;
        if (check.DoneThrough > _index)
        {
            _index = Math.Min(check.DoneThrough, _plan.Count);
            _replansWithoutProgress = 0;
        }
        DebugLog.Write($"[GUIDE] check step={before + 1} doneThrough={check.DoneThrough} onTrack={check.OnTrack} point={(check.Point is null ? "none" : "yes")}");

        if (_index >= _plan.Count)
        {
            Finish(_finish ?? "All done.", success: true);
            return;
        }

        if (!check.OnTrack)
        {
            if (check.Note is { } note) _lastSeen = note;
            _view.ShowStatus("Rethinking…");
            await PlanAsync(screens, what, check.Note ?? "the screen no longer matches the plan", context).ConfigureAwait(false);
            return;
        }

        var missed = userActed && _index == before;
        if (missed)
        {
            Retries++;
            NoteProblem($"step \"{_plan[_index].Instruction}\": {what}, and it wasn't done" +
                (check.Detail is { } seen ? $"; on screen: {seen}" : ""));
            if (check.Detail is { } hint) _lastSeen = hint;
            if (++_stepMisses >= RetriesBeforeReplan)
            {
                _view.ShowStatus("Rethinking…");
                await PlanAsync(screens, what,
                    $"the user tried the current step {_stepMisses} times without finishing it, so it is too hard or unclear", context).ConfigureAwait(false);
                return;
            }
        }
        else if (_index != before)
        {
            _stepMisses = 0;
        }

        ShowStep(missed, check.Detail);
        Point(check.Point, screens);
    }

    /// <summary>Shows the current step; speaks it only when it changed.</summary>
    private void ShowStep(bool missed, string? hint = null)
    {
        var step = _plan[_index];
        var changed = step.Instruction != _shownInstruction;
        if (changed) _lastPoint = null;
        _shownInstruction = step.Instruction;
        _view.ShowStep(_index + 1, _plan.Count, step.Instruction, hint ?? step.Detail);
        _view.ShowStatus(missed ? "Not quite yet. Your turn" : "Your turn");
        if (changed) _view.Speak(step.Instruction);
        // A missed step's hint ("hold Ctrl while clicking the row") is what the user needs to hear;
        // the same hint isn't repeated.
        else if (missed && hint is { Length: > 0 } && hint != _spokenHint) _view.Speak(hint);
        _spokenHint = changed ? null : hint ?? _spokenHint;
    }

    private string? _spokenHint;

    /// <summary>Rings the current step's target; a repeated step aimed at about the same place keeps the ring still.</summary>
    private void Point(PointDirective? point, IReadOnlyList<CapturedScreen> screens)
    {
        if (point is { } p && PointTagParser.ConvertToScreenCoordinatesDetailed(p, screens) is { } converted)
        {
            var target = new System.Windows.Point(converted.ScreenPoint.X, converted.ScreenPoint.Y);
            if (_lastPoint is { } last && (last - target).Length < SamePlaceDistance) return;
            _lastPoint = target;
            _view.PointAt(target, converted.DisplayBounds, p.Label);
        }
        else
        {
            _lastPoint = null;
            _view.ClearPointer();
        }
    }

    private void Finish(string message, bool success)
    {
        lock (_lock)
        {
            if (IsFinished) return;
            IsFinished = true;
        }
        FinishMessage = message;
        Succeeded = success;
        _stop.Cancel();
        DebugLog.Write($"[GUIDE] finished success={success} steps={_index}/{_plan.Count} retries={Retries} replans={Replans}");
        _view.ClearPointer();
        _view.ShowFinished(message, success);
        // How it ended is said aloud too (done, or why it couldn't go on), unless the user stopped it.
        if (!_stoppedByUser) _view.Speak(message);
        Ended?.Invoke();
    }

    public void Dispose()
    {
        if (!IsFinished)
        {
            IsFinished = true;
            _stop.Cancel();
        }
    }
}
