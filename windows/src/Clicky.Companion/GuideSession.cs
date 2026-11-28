using System.Drawing;
using System.Text;
using System.Text.Json;
using Clicky.Api;
using Clicky.Capture;
using Clicky.Pointing;

namespace Clicky.Companion;

/// <summary>One step the model wants the user to do.</summary>
public sealed record GuideStep(
    string Status,          // "step", "done" or "stuck"
    bool PreviousStepDone,  // the step before this answer was completed
    string Instruction,
    string? Detail,
    PointDirective? Point);

/// <summary>Something the user did while a guide was running.</summary>
public abstract record GuideInput
{
    /// <summary>A mouse click at a physical desktop point.</summary>
    public sealed record Click(Point Position, bool Right) : GuideInput;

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

/// <summary>What a guide session shows and does on screen.</summary>
public interface IGuideView
{
    void ShowStep(int number, string instruction, string? detail);
    void ShowStatus(string status);
    void PointAt(System.Windows.Point screenPoint, Rectangle displayBounds, string label);
    void ClearPointer();
    void ShowFinished(string message, bool success);
    void Speak(string text);
}

/// <summary>The model side of guides: system prompt and answer parsing.</summary>
public static class GuideProtocol
{
    public const string SystemPrompt = """
        you are clicky, guiding the user through a task on their own computer one step at a time.
        the user does every step themselves; you never act. you see a fresh screenshot each time
        they do something (click, press keys, type) and decide what they should do next.

        answer with only this json, no other text:
        {"status":"step"|"done"|"stuck",
         "previousStepDone":true|false,
         "instruction":"one short imperative sentence, e.g. click the File menu",
         "detail":"optional half sentence of help, or empty",
         "point":{"x":0,"y":0,"screen":1,"label":"1-3 words"} or null}

        rules:
        - status "step": the next thing to do. if the current step is not finished yet (the
          screen shows it wasn't done, or they did something else), set previousStepDone false
          and repeat or rephrase the current step, adjusted to what is on screen now.
        - status "done": the whole task is complete; instruction is a short congratulation.
        - status "stuck": you can't continue (wrong app, error, missing permission); instruction
          says what the user should do.
        - one action per step: one click, one shortcut, or one thing to type.
        - point at the exact element to use, in that screenshot's pixel coordinates (origin top
          left; the image labels give the size and screen number). use null when there's nothing
          to point at (for example "type your name").
        - plain words, no markdown. never ask the user to type passwords or payment details for you.
        """;

    public static string BuildUserText(string goal, IReadOnlyList<string> completed, string? currentStep, string trigger)
    {
        var sb = new StringBuilder();
        sb.Append("task: ").AppendLine(goal);
        if (completed.Count > 0)
        {
            sb.AppendLine("steps already done:");
            for (var i = 0; i < completed.Count; i++) sb.Append(i + 1).Append(". ").AppendLine(completed[i]);
        }
        if (currentStep is not null) sb.Append("current step: ").AppendLine(currentStep);
        sb.Append("what just happened: ").AppendLine(trigger);
        return sb.ToString();
    }

    /// <summary>Reads the model's json (tolerates text or code fences around it).</summary>
    public static GuideStep? Parse(string response)
    {
        var start = response.IndexOf('{');
        var end = response.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(response[start..(end + 1)]);
            var root = doc.RootElement;
            string? Str(JsonElement e, string name) =>
                e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            var status = Str(root, "status") ?? "step";
            var instruction = Str(root, "instruction");
            if (string.IsNullOrWhiteSpace(instruction)) return null;

            PointDirective? point = null;
            if (root.TryGetProperty("point", out var p) && p.ValueKind == JsonValueKind.Object &&
                p.TryGetProperty("x", out var x) && x.TryGetInt32(out var xi) &&
                p.TryGetProperty("y", out var y) && y.TryGetInt32(out var yi))
            {
                int? screen = p.TryGetProperty("screen", out var s) && s.TryGetInt32(out var si) ? si : null;
                point = new PointDirective { X = xi, Y = yi, ScreenNumber = screen, Label = Str(p, "label") ?? "here" };
            }

            var previousDone = root.TryGetProperty("previousStepDone", out var d) && d.ValueKind == JsonValueKind.True;
            var detail = Str(root, "detail");
            return new GuideStep(status, previousDone, instruction.Trim(),
                string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(), point);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Plain description of an input for the model (no typed characters).</summary>
    public static string DescribeInput(GuideInput input, IReadOnlyList<CapturedScreen> screens) => input switch
    {
        GuideInput.Click c when MarkupContext.ToScreenshotPixels(c.Position, screens) is { } at =>
            $"the user {(c.Right ? "right-" : "")}clicked at x={at.Pixel.X}, y={at.Pixel.Y} on screen {at.ScreenNumber}",
        GuideInput.Click c => $"the user {(c.Right ? "right-" : "")}clicked",
        GuideInput.Keys k => $"the user pressed {k.Combination}",
        GuideInput.Typing => "the user typed some text",
        _ => "the user did something",
    };
}

/// <summary>
/// A step-by-step guide. Each time the user does something (click, keys,
/// typing pause), the screen is looked at again and the model says whether
/// the step is done and what comes next.
/// </summary>
public sealed class GuideSession : IDisposable
{
    public const int MaxSteps = 40;

    private readonly string _goal;
    private readonly ILlmClient _llm;
    private readonly Func<CancellationToken, Task<IReadOnlyList<CapturedScreen>>> _capture;
    private readonly IGuideView _view;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _completed = new();
    private readonly object _lock = new();
    private CancellationTokenSource? _pending;
    private GuideInput? _pendingInput;
    private bool _evaluating;
    private int _evaluations;

    public GuideSession(
        string goal,
        ILlmClient llm,
        Func<CancellationToken, Task<IReadOnlyList<CapturedScreen>>> capture,
        IGuideView view,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _goal = goal;
        _llm = llm;
        _capture = capture;
        _view = view;
        _delay = delay ?? Task.Delay;
    }

    public string Goal => _goal;
    public string? CurrentStep { get; private set; }
    public int StepNumber => _completed.Count + 1;
    public bool IsFinished { get; private set; }
    public IReadOnlyList<string> CompletedSteps => _completed;

    /// <summary>Raised once when the guide ends (done, stuck, stopped or failed).</summary>
    public event Action? Ended;

    public Task StartAsync() => EvaluateAsync("the guide just started; give the first step");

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
        await EvaluateAsync(input).ConfigureAwait(false);
    }

    /// <summary>The user wants the next step without doing this one.</summary>
    public Task SkipAsync() => EvaluateAsync("the user skipped the current step (treat it as done) and wants the next one");

    public void Stop()
    {
        if (IsFinished) return;
        Finish("Guide stopped.", success: false);
    }

    private Task EvaluateAsync(GuideInput input) => EvaluateCoreAsync(input, null);
    private Task EvaluateAsync(string trigger) => EvaluateCoreAsync(null, trigger);

    private async Task EvaluateCoreAsync(GuideInput? input, string? trigger)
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

            _view.ShowStatus("Looking…");
            var screens = await _capture(_stop.Token).ConfigureAwait(false);
            var what = trigger ?? GuideProtocol.DescribeInput(input!, screens);
            var labeled = screens.Select(s => new CapturedScreen
            {
                ImageBytes = s.ImageBytes,
                Label = $"{s.Label} (image dimensions: {s.ScreenshotPixelWidth}x{s.ScreenshotPixelHeight} pixels)",
                IsCursorScreen = s.IsCursorScreen,
                DisplayBounds = s.DisplayBounds,
                ScreenshotPixelWidth = s.ScreenshotPixelWidth,
                ScreenshotPixelHeight = s.ScreenshotPixelHeight,
            }).ToList();

            var response = new StringBuilder();
            await foreach (var delta in _llm.SendAsync(Array.Empty<Message>(), labeled, GuideProtocol.SystemPrompt,
                               GuideProtocol.BuildUserText(_goal, _completed, CurrentStep, what), _stop.Token).ConfigureAwait(false))
                response.Append(delta);

            var step = GuideProtocol.Parse(response.ToString());
            if (step is null)
            {
                DebugLog.Write($"[GUIDE] unreadable answer chars={response.Length}");
                _view.ShowStatus("Didn't catch that. Do the step, or press Skip.");
                return;
            }
            Apply(step, screens);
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
                await EvaluateAsync(again).ConfigureAwait(false);
        }
    }

    private void Apply(GuideStep step, IReadOnlyList<CapturedScreen> screens)
    {
        if (step.PreviousStepDone && CurrentStep is not null)
            _completed.Add(CurrentStep);

        DebugLog.Write($"[GUIDE] status={step.Status} previousDone={step.PreviousStepDone} step={StepNumber} point={(step.Point is null ? "none" : "yes")}");

        switch (step.Status)
        {
            case "done":
                Finish(step.Instruction, success: true);
                return;
            case "stuck":
                Finish(step.Instruction, success: false);
                return;
        }

        if (_completed.Count >= MaxSteps)
        {
            Finish("That's a lot of steps, so I stopped the guide here.", success: false);
            return;
        }

        var firstStep = CurrentStep is null;
        var changed = step.Instruction != CurrentStep;
        CurrentStep = step.Instruction;
        _view.ShowStep(StepNumber, step.Instruction, step.Detail);
        _view.ShowStatus(firstStep || step.PreviousStepDone ? "Your turn" : "Not quite yet. Your turn");

        if (step.Point is { } p && PointTagParser.ConvertToScreenCoordinatesDetailed(p, screens) is { } converted)
            _view.PointAt(new System.Windows.Point(converted.ScreenPoint.X, converted.ScreenPoint.Y), converted.DisplayBounds, p.Label);
        else
            _view.ClearPointer();

        if (changed) _view.Speak(step.Instruction);
    }

    private void Finish(string message, bool success)
    {
        lock (_lock)
        {
            if (IsFinished) return;
            IsFinished = true;
        }
        _stop.Cancel();
        _view.ClearPointer();
        _view.ShowFinished(message, success);
        if (success) _view.Speak(message);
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
