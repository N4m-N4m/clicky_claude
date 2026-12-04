using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Clicky.Hotkey;

/// <summary>What the user did, as reported by <see cref="UserInputWatcher"/>.</summary>
public abstract record UserInputEvent
{
    /// <summary>
    /// A mouse button was released at a physical desktop point. <paramref name="Modifiers"/>
    /// names the keys held ("Ctrl", "Ctrl+Shift"), null for none. When the button went down
    /// somewhere else (<see cref="DragThreshold"/> or more away) it was a drag from
    /// <paramref name="FromX"/>, <paramref name="FromY"/>.
    /// </summary>
    public sealed record MouseClick(int X, int Y, bool Right, string? Modifiers = null, int? FromX = null, int? FromY = null)
        : UserInputEvent
    {
        /// <summary>Pixels the pointer must move between press and release to count as a drag.</summary>
        public const int DragThreshold = 8;

        public bool IsDrag => FromX is not null && FromY is not null;
    }

    /// <summary>A shortcut or navigation key, e.g. "Ctrl+S", "Enter", "Alt+F4".</summary>
    public sealed record KeyCombination(string Name) : UserInputEvent;

    /// <summary>An ordinary character key. Which character is never reported.</summary>
    public sealed record TypedCharacter : UserInputEvent;
}

/// <summary>
/// Listen-only mouse and keyboard hooks used while a guide runs, so the user's
/// own actions can move the guide to its next step. Never swallows input and
/// never records which characters were typed. Install and dispose on the UI
/// thread (low-level hooks call back on the installing thread).
/// </summary>
public sealed class UserInputWatcher : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;

    private readonly Action<UserInputEvent> _onInput;
    private HookProc? _keyboardProc;
    private HookProc? _mouseProc;
    private IntPtr _keyboardHook;
    private IntPtr _mouseHook;
    private POINT? _pressedAt;

    public UserInputWatcher(Action<UserInputEvent> onInput) => _onInput = onInput;

    public void Start()
    {
        if (_keyboardHook != IntPtr.Zero) return;
        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule!;
        var hMod = GetModuleHandle(module.ModuleName);
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
    }

    private IntPtr KeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                var vk = Marshal.ReadInt32(lParam);
                var evt = Classify(vk, IsDown(0x11), IsDown(0x12), IsDown(0x10), IsDown(0x5B) || IsDown(0x5C));
                if (evt is not null) Report(evt);
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr MouseCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN)
            {
                _pressedAt = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam).pt;
            }
            else if (msg is WM_LBUTTONUP or WM_RBUTTONUP)
            {
                var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                Report(Click(data.pt.X, data.pt.Y, msg == WM_RBUTTONUP, _pressedAt is { } p ? (p.X, p.Y) : null,
                    IsDown(0x11), IsDown(0x12), IsDown(0x10)));
                _pressedAt = null;
            }
        }
        return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private void Report(UserInputEvent evt)
    {
        try { _onInput(evt); }
        catch { /* never let a handler break system input */ }
    }

    /// <summary>
    /// A button release at (x, y), pressed at <paramref name="pressedAt"/>: a drag when
    /// the two are <see cref="UserInputEvent.MouseClick.DragThreshold"/> or more apart. Pure, for tests.
    /// </summary>
    public static UserInputEvent.MouseClick Click(int x, int y, bool right, (int X, int Y)? pressedAt,
        bool ctrl, bool alt, bool shift)
    {
        var held = new List<string>();
        if (ctrl) held.Add("Ctrl");
        if (alt) held.Add("Alt");
        if (shift) held.Add("Shift");
        var modifiers = held.Count > 0 ? string.Join("+", held) : null;
        var drag = pressedAt is { } from &&
                   Math.Max(Math.Abs(from.X - x), Math.Abs(from.Y - y)) >= UserInputEvent.MouseClick.DragThreshold;
        return drag
            ? new UserInputEvent.MouseClick(x, y, right, modifiers, pressedAt!.Value.X, pressedAt.Value.Y)
            : new UserInputEvent.MouseClick(x, y, right, modifiers);
    }

    /// <summary>
    /// Sorts one key-down into a shortcut/navigation key, a typed character,
    /// or nothing (bare modifiers). Pure, for tests.
    /// </summary>
    public static UserInputEvent? Classify(int vk, bool ctrl, bool alt, bool shift, bool win)
    {
        // Modifier keys on their own say nothing.
        if (vk is 0x10 or 0x11 or 0x12 or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5 or 0x5B or 0x5C or 0x14)
            return null;

        var name = KeyName(vk);
        var hasCommandModifier = ctrl || alt || win;
        if (hasCommandModifier)
        {
            var parts = new List<string>();
            if (ctrl) parts.Add("Ctrl");
            if (alt) parts.Add("Alt");
            if (shift) parts.Add("Shift");
            if (win) parts.Add("Win");
            parts.Add(name);
            return new UserInputEvent.KeyCombination(string.Join("+", parts));
        }

        return name switch
        {
            "Enter" or "Tab" or "Esc" or "Up" or "Down" or "Left" or "Right" or "Delete"
                or "Home" or "End" or "PageUp" or "PageDown" => new UserInputEvent.KeyCombination(shift ? "Shift+" + name : name),
            _ when vk is >= 0x70 and <= 0x87 => new UserInputEvent.KeyCombination(name), // F1..F24
            _ => new UserInputEvent.TypedCharacter(),
        };
    }

    private static string KeyName(int vk) => vk switch
    {
        0x0D => "Enter",
        0x09 => "Tab",
        0x1B => "Esc",
        0x20 => "Space",
        0x08 => "Backspace",
        0x2E => "Delete",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PageUp",
        0x22 => "PageDown",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x70 and <= 0x87 => "F" + (vk - 0x6F),
        _ => $"key {vk:X2}",
    };

    private static bool IsDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        _keyboardHook = _mouseHook = IntPtr.Zero;
        _keyboardProc = _mouseProc = null;
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
