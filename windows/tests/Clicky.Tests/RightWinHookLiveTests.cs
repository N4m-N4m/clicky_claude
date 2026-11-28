using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Clicky.Hotkey;
using Xunit;
using Xunit.Abstractions;

namespace Clicky.Tests;

/// <summary>
/// Real keyboard hook + one injected right-Windows press. Opt-in only
/// (CLICKY_LIVE_KEYS=1): it sends a real key event to the desktop. When the
/// hook works the press is swallowed, so neither Windows (Start/search) nor
/// any other hook sees it.
/// </summary>
public class RightWinHookLiveTests
{
    private readonly ITestOutputHelper _output;
    public RightWinHookLiveTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task RealHook_SwallowsRightWin_AndRequestsPrompt()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LIVE_KEYS") != "1") return;

        GlobalPushToTalkHook? hook = null;
        Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            hook = new GlobalPushToTalkHook(PushToTalkShortcut.ControlAlt) { RightWinOpensPrompt = true };
            hook.Start();
            ready.Set();
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        ready.Wait();

        try
        {
            var foregroundBefore = WindowClass(GetForegroundWindow());
            SendKey(0x5C, up: false);
            SendKey(0x5C, up: true);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var transition = await hook!.Transitions.ReadAsync(timeout.Token);
            Assert.Equal(ShortcutTransition.TypePromptRequested, transition);

            await Task.Delay(800); // the Start menu would be open by now
            var foregroundAfter = WindowClass(GetForegroundWindow());
            _output.WriteLine($"foreground before={foregroundBefore} after={foregroundAfter}");
            Assert.NotEqual("Windows.UI.Core.CoreWindow", foregroundAfter); // Start / search host
        }
        finally
        {
            dispatcher!.Invoke(() => hook!.Dispose());
            dispatcher.InvokeShutdown();
        }
    }

    private static string WindowClass(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static void SendKey(ushort vk, bool up)
    {
        var input = new INPUT
        {
            type = 1,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = (up ? 0x0002u : 0u) | 0x0001u } },
        };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
}
