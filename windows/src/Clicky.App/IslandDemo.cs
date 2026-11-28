using System.Windows.Threading;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// Developer aid: with CLICKY_ISLAND_DEMO=1 the island plays one scripted turn
/// (listen, think, speak, reply peek) straight on the view model, with no
/// microphone, screenshot or model call. Used to judge the island's motion.
/// </summary>
internal static class IslandDemo
{
    public static bool Requested =>
        Environment.GetEnvironmentVariable("CLICKY_ISLAND_DEMO") == "1";

    public static async Task RunAsync(CompanionViewModel vm, Dispatcher dispatcher)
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
    }
}
