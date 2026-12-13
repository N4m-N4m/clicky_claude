using System.Windows.Threading;
using Clicky.Api;
using Clicky.Capture;
using Clicky.Companion;
using Clicky.Hotkey;
using Clicky.Overlay;

namespace Clicky.App;

/// <summary>
/// Runs one step-by-step guide on screen: the step card, the blue cursor and
/// a ring on the target, optional speech, and the input watcher whose events
/// move the guide on.
/// </summary>
internal sealed class GuideController : IGuideView, IDisposable
{
    private readonly Dispatcher _ui;
    private readonly OverlayWindowManager? _overlay;
    private readonly ISpeechSynthesizer _voice;
    private readonly ILlmClient _planner;
    private readonly ILlmClient _checker;
    private readonly GuideCardWindow _card;
    private readonly GuideSession _session;
    private UserInputWatcher? _watcher;
    private OverlayAnnotationTarget? _ring;
    private CancellationTokenSource? _speech;

    public event Action? Closed;

    /// <summary>The user asked to see the whole guide (every step, its state) in Clicky's panel.</summary>
    public event Action? ExpandRequested;

    /// <summary>Raised once when the guide ends (done, stuck or stopped), off the UI thread.</summary>
    public event Action<GuideOutcome>? Ended;

    /// <summary>The user rated the finished guide on its card (again with a comment once sent).</summary>
    public event Action<TurnRating, string?>? Reviewed;

    /// <summary>Raised when the plan is written or revised, off the UI thread.</summary>
    public event Action<IReadOnlyList<string>>? PlanChanged;

    /// <param name="planner">The picked model: writes and revises the plan.</param>
    /// <param name="checker">A fast model: checks each step and points.</param>
    /// <param name="plan">An earlier plan to replay.</param>
    /// <param name="learnApp">Clicky's notes about the app in front (mapping it first when needed).</param>
    public GuideController(string goal, ILlmClient planner, ILlmClient checker, ISpeechSynthesizer voice,
        OverlayWindowManager? overlay, Dispatcher ui, IReadOnlyList<string>? plan = null,
        Func<Action<string>, CancellationToken, Task<string?>>? learnApp = null, bool muted = false,
        Func<string, Action<string>, CancellationToken, Task<string?>>? research = null)
    {
        _ui = ui;
        _muted = muted;
        _overlay = overlay;
        _voice = voice;
        _planner = planner;
        _checker = checker;
        _card = new GuideCardWindow(goal);
        _card.SkipRequested += () => _ = _session!.SkipAsync();
        _card.ExpandRequested += () => ExpandRequested?.Invoke();
        _card.StepFlagged += problem => _ = _session!.ReportStepAsync(problem);
        // No voice at all (no speech set up): no button. Otherwise it starts as the chat's Speak reply said.
        _card.ShowVoice(voice is NullSpeechSynthesizer ? null : muted);
        _card.MuteToggled += SetMuted;
        _card.StopRequested += () =>
        {
            if (_session!.IsFinished) Close();
            else _session.Stop();
        };
        _session = new GuideSession(goal, planner, checker, CaptureAsync, this, plan: plan,
            appState: _ => AppStateProbe.SnapshotAsync(ClickyWindows.WorkingWindow()),
            learnApp: learnApp, research: research);
        _session.PlanChanged += steps => PlanChanged?.Invoke(steps);
        _session.Ended += () =>
        {
            _ui.InvokeAsync(() => _watcher?.Dispose());
            if (_session.Outcome is { } outcome) Ended?.Invoke(outcome);
        };
        _card.Reviewed += (rating, feedback) => Reviewed?.Invoke(rating, feedback);
    }

    public bool IsRunning => !_session.IsFinished;

    /// <summary>What the chat said when it handed over; read before the first step.</summary>
    public string? Intro { get; init; }

    private Task _introSpoken = Task.CompletedTask;
    private CancellationTokenSource? _waiting;

    public void Start()
    {
        if (!string.IsNullOrWhiteSpace(Intro) && !_muted)
        {
            _lastSpoken = Intro;
            var cts = _speech = new CancellationTokenSource();
            _introSpoken = Task.Run(async () =>
            {
                try { await _voice.SpeakAsync(Intro!, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { DebugLog.Write("[GUIDE] speech failed", ex); }
            });
        }
        _card.Show();
        _card.PlaceOnCursorMonitor();
        _watcher = new UserInputWatcher(OnUserInput);
        _watcher.Start();
        DebugLog.Write("[GUIDE] start");
        _ = _session.StartAsync();
    }

    public void Stop() => _session.Stop();

    private void OnUserInput(UserInputEvent evt)
    {
        GuideInput? input = evt switch
        {
            // Clicks on Clicky's own windows (the card's Skip/Stop, a report, a menu) are not steps,
            // and neither are keys typed into them (a report's text, Esc closing Clicky's menu).
            UserInputEvent.MouseClick c when !ClickyWindows.IsOwnWindowAt(new System.Drawing.Point(c.X, c.Y)) =>
                new GuideInput.Click(new System.Drawing.Point(c.X, c.Y), c.Right, Modifiers: c.Modifiers,
                    From: c.IsDrag ? new System.Drawing.Point(c.FromX!.Value, c.FromY!.Value) : null),
            UserInputEvent.KeyCombination k when !ClickyWindows.IsOwnWindowInFront() => new GuideInput.Keys(k.Name),
            UserInputEvent.TypedCharacter when !ClickyWindows.IsOwnWindowInFront() => new GuideInput.Typing(),
            _ => null,
        };
        if (input is GuideInput.Click click)
        {
            // Name what was clicked from the app itself, off the input hook (which must
            // return at once); the check waits for the UI to settle anyway.
            _ = Task.Run(async () =>
            {
                var target = await AppStateProbe.DescribeAtAsync(click.Position).ConfigureAwait(false);
                _session.OnUserInput(click with { Target = target });
            });
        }
        else if (input is not null)
        {
            _session.OnUserInput(input);
        }
    }

    /// <summary>Screenshot without Clicky's cursor and ring in it (they would confuse the model).</summary>
    private async Task<IReadOnlyList<CapturedScreen>> CaptureAsync(CancellationToken ct)
    {
        await _ui.InvokeAsync(() =>
        {
            _overlay?.SuspendCursorFollowing();
            _overlay?.DrawAnnotations(Array.Empty<OverlayAnnotationTarget>());
        });
        try
        {
            await Task.Delay(60, ct).ConfigureAwait(false); // let the overlay repaint
            return await ScreenCapture.CaptureAllScreensAsJpegAsync(null, ct).ConfigureAwait(false);
        }
        finally
        {
            await _ui.InvokeAsync(() =>
            {
                _overlay?.ResumeCursorFollowing();
                if (_ring is not null) _overlay?.DrawAnnotations(new[] { _ring }, persistent: true);
            });
        }
    }

    // ---- IGuideView (called from background threads) ----

    public void ShowStep(int number, int total, string instruction, string? detail) =>
        _ui.InvokeAsync(() =>
        {
            _overlay?.SetThinking(false);
            _overlay?.SetGuideStep(number);
            _card.ShowStep(number, total, instruction, detail);
        });

    // "Planning…", "Looking…", "Rethinking…": a model is at work, so the cursor shows the thinking spinner.
    public void ShowStatus(string status) => _ui.InvokeAsync(() =>
    {
        _overlay?.SetThinking(status.EndsWith('…'));
        _card.ShowStatus(status);
    });

    public void ShowPreparing(string text) => _ui.InvokeAsync(() =>
    {
        _overlay?.SetThinking(true);
        _card.ShowPreparing(text);
    });

    public void PointAt(System.Windows.Point screenPoint, System.Drawing.Rectangle displayBounds, string label) =>
        _ui.InvokeAsync(() =>
        {
            _ring = new OverlayAnnotationTarget
            {
                Kind = OverlayAnnotationKind.Circle,
                DisplayBounds = displayBounds,
                Label = label,
                Point = screenPoint,
                Radius = 34,
            };
            _card.AvoidPoint(screenPoint); // never cover what the step points at
            _overlay?.FlyTo(screenPoint, displayBounds, label);
            _overlay?.DrawAnnotations(new[] { _ring }, persistent: true);
        });

    public void ClearPointer() => _ui.InvokeAsync(() =>
    {
        _ring = null;
        _overlay?.DrawAnnotations(Array.Empty<OverlayAnnotationTarget>());
    });

    public void ShowFinished(string message, bool success) => _ui.InvokeAsync(() =>
    {
        _overlay?.SetThinking(false);
        _overlay?.FinishGuideSteps(success);
        _card.ShowFinished(message, success);
    });

    private bool _muted;
    private string? _lastSpoken;

    /// <summary>
    /// The card's mute button: muting stops what is being said; unmuting says the current
    /// step, so the user doesn't wait for the next one to hear anything.
    /// </summary>
    private void SetMuted(bool muted)
    {
        _muted = muted;
        DebugLog.Write($"[GUIDE] voice {(muted ? "muted" : "on")}");
        if (muted)
        {
            _speech?.Cancel();
            _voice.StopPlayback();
        }
        else if (_lastSpoken is { } current)
        {
            Speak(current);
        }
    }

    public void Speak(string text)
    {
        _lastSpoken = text;
        if (_muted) return;
        // The intro is let finish (the first step comes while it may still be playing);
        // anything else said is replaced by what is newer.
        var intro = _introSpoken;
        if (intro.IsCompleted) _speech?.Cancel();
        else _waiting?.Cancel(); // a newer line replaces one still waiting for the intro
        var cts = _speech = new CancellationTokenSource();
        if (!intro.IsCompleted) _waiting = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await intro.ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;
                await _voice.SpeakAsync(text, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { DebugLog.Write("[GUIDE] speech failed", ex); }
        });
    }

    private void Close()
    {
        Dispose();
        Closed?.Invoke();
    }

    public void Dispose()
    {
        _session.Dispose();
        _speech?.Cancel();
        _watcher?.Dispose();
        _watcher = null;
        _ring = null;
        _overlay?.DrawAnnotations(Array.Empty<OverlayAnnotationTarget>());
        _overlay?.SetGuideStep(null);
        _card.Close();
        (_planner as IDisposable)?.Dispose();
        if (!ReferenceEquals(_checker, _planner)) (_checker as IDisposable)?.Dispose();
        _voice.Dispose();
    }
}
