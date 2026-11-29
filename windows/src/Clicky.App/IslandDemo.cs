using System.Windows.Threading;
using Clicky.Companion;
using Clicky.Overlay;

namespace Clicky.App;

/// <summary>
/// Developer aid: with CLICKY_ISLAND_DEMO=1 the island plays one scripted turn
/// (listen, think, speak, reply peek) straight on the view model, with no
/// microphone, screenshot or model call. Used to judge the island's motion,
/// and the companion cursor's: it follows the same turn, then shows guide
/// step badges and points once so landing and spring-back can be judged too.
/// </summary>
internal static class IslandDemo
{
    public static bool Requested =>
        Environment.GetEnvironmentVariable("CLICKY_ISLAND_DEMO") == "1";

    public static async Task RunAsync(CompanionViewModel vm, Dispatcher dispatcher, OverlayWindowManager? overlay = null)
    {
        await Task.Delay(1500);
        await dispatcher.InvokeAsync(() => vm.VoiceState = VoiceState.Listening);

        var start = DateTime.UtcNow;
        while (DateTime.UtcNow - start < TimeSpan.FromSeconds(3))
        {
            var t = (DateTime.UtcNow - start).TotalSeconds;
            var level = Math.Max(0, Math.Sin(t * 3.1) * 0.5 + Math.Sin(t * 7.3) * 0.3 + 0.35);
            await dispatcher.InvokeAsync(() => vm.InputLevel = Math.Min(1, level));
            await Task.Delay(50);
        }

        await dispatcher.InvokeAsync(() =>
        {
            vm.InputLevel = 0;
            vm.LastPromptText = "why does my build say the type or namespace could not be found?";
            vm.ResponseText = null;
            vm.VoiceState = VoiceState.Processing;
        });
        await Task.Delay(3000);

        await dispatcher.InvokeAsync(() =>
        {
            vm.ResponseText = "that error means the compiler can't see the project that defines the type. add a project reference, then rebuild.";
            vm.VoiceState = VoiceState.Responding;
        });
        await Task.Delay(3000);

        await dispatcher.InvokeAsync(() => vm.VoiceState = VoiceState.Idle);
        if (overlay is null) return;

        // Guide steps on the cursor, then one point and the spring back home.
        for (var step = 1; step <= 3; step++)
        {
            var n = step;
            await dispatcher.InvokeAsync(() => overlay.SetGuideStep(n));
            await Task.Delay(1500);
        }

        await dispatcher.InvokeAsync(() =>
        {
            var screen = overlay.Overlays.FirstOrDefault()?.MonitorBounds;
            if (screen is { } b)
                overlay.FlyTo(new System.Windows.Point(b.Left + b.Width * 0.5, b.Top + b.Height * 0.4), b, "this one!");
        });
        await Task.Delay(5500);
        await dispatcher.InvokeAsync(() => overlay.FinishGuideSteps(success: true));
    }
}
