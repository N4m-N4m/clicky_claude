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
    private readonly ILlmClient _llm;
    private readonly GuideCardWindow _card;
    private readonly GuideSession _session;
    private UserInputWatcher? _watcher;
    private OverlayAnnotationTarget? _ring;
    private CancellationTokenSource? _speech;

    public event Action? Closed;

    public GuideController(string goal, ILlmClient llm, ISpeechSynthesizer voice, OverlayWindowManager? overlay, Dispatcher ui)
    {
        _ui = ui;
        _overlay = overlay;
        _voice = voice;
        _llm = llm;
        _card = new GuideCardWindow(goal);
        _card.SkipRequested += () => _ = _session!.SkipAsync();
        _card.StopRequested += () =>
        {
            if (_session!.IsFinished) Close();
            else _session.Stop();
        };
        _session = new GuideSession(goal, llm, CaptureAsync, this);
        _session.Ended += () => _ui.InvokeAsync(() => _watcher?.Dispose());
    }

    public bool IsRunning => !_session.IsFinished;

    public void Start()
    {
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
            // Clicks on Clicky's own windows (the card's Skip/Stop) are not steps.
            UserInputEvent.MouseClick c when !ClickyWindows.IsOwnWindowAt(new System.Drawing.Point(c.X, c.Y)) =>
                new GuideInput.Click(new System.Drawing.Point(c.X, c.Y), c.Right),
            UserInputEvent.KeyCombination k => new GuideInput.Keys(k.Name),
            UserInputEvent.TypedCharacter => new GuideInput.Typing(),
            _ => null,
        };
        if (input is not null) _session.OnUserInput(input);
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

    public void ShowStep(int number, string instruction, string? detail) =>
        _ui.InvokeAsync(() =>
        {
            _overlay?.SetThinking(false);
            _overlay?.SetGuideStep(number);
            _card.ShowStep(number, instruction, detail);
        });

    // "Looking…" means Claude is checking the screen: show the thinking spinner meanwhile.
    public void ShowStatus(string status) => _ui.InvokeAsync(() =>
    {
        _overlay?.SetThinking(status.StartsWith("Looking", StringComparison.Ordinal));
        _card.ShowStatus(status);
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
        DebugLog.Write($"[GUIDE] finished success={success} steps={_session.CompletedSteps.Count}");
    });

    public void Speak(string text)
    {
        _speech?.Cancel();
        var cts = _speech = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try { await _voice.SpeakAsync(text, cts.Token).ConfigureAwait(false); }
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
        (_llm as IDisposable)?.Dispose();
        _voice.Dispose();
    }
}
