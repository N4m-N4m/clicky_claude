namespace Clicky.Hotkey;

/// <summary>
/// Pure (testable) state machine that turns a stream of low-level key
/// events into <see cref="ShortcutTransition"/>s for a modifier-only chord.
///
/// Mirrors the modifier-only branch of BuddyPushToTalkShortcut.shortcutTransition
/// in BuddyDictationManager.swift: the chord is considered "pressed" as long as
/// every modifier it requires is currently held (superset semantics — extra
/// modifiers or other keys being down do not matter).
///
/// This class is intentionally free of any Win32 P/Invoke so the transition
/// logic can be unit-tested without installing a real keyboard hook.
/// </summary>
public sealed class PushToTalkShortcutEngine
{
    // Windows virtual-key codes. WH_KEYBOARD_LL reports the left/right
    // distinguished codes (VK_LCONTROL vs VK_RCONTROL), not the generic
    // VK_CONTROL — so we track each side independently.
    public const int VK_LSHIFT = 0xA0;
    public const int VK_RSHIFT = 0xA1;
    public const int VK_LCONTROL = 0xA2;
    public const int VK_RCONTROL = 0xA3;
    public const int VK_LMENU = 0xA4; // Left Alt
    public const int VK_RMENU = 0xA5; // Right Alt
    public const int VK_LWIN = 0x5B;
    public const int VK_RWIN = 0x5C;
    public const int VK_SPACE = 0x20;

    private PushToTalkShortcut _chord;
    private bool _ctrl;
    private bool _alt;
    private bool _shift;
    private bool _win;
    private bool _wasPressed;
    private bool _suppressUntilReleased;
    private bool _rightWinHeld;
    private bool _rightAlt;

    /// <summary>
    /// When true, the right Windows key is Clicky's: a press opens the typed
    /// prompt and the key never reaches Windows (no Start menu or search).
    /// The left Windows key is unaffected.
    /// </summary>
    public bool RightWinOpensPrompt { get; set; }

    /// <summary>True when the hook must swallow this key so Windows never sees it.</summary>
    public bool ShouldSwallow(int virtualKeyCode) => RightWinOpensPrompt && virtualKeyCode == VK_RWIN;

    public PushToTalkShortcutEngine(PushToTalkShortcut chord)
    {
        _chord = chord;
    }

    /// <summary>The held chord that talks; changing it drops a press in progress.</summary>
    public PushToTalkShortcut Chord
    {
        get => _chord;
        set
        {
            if (_chord == value) return;
            _chord = value;
            _wasPressed = false;
            _suppressUntilReleased = true; // the keys held now belong to the old chord
        }
    }

    /// <summary>True if the chord is currently held.</summary>
    public bool IsPressed => _wasPressed;

    /// <summary>
    /// Feed a single key event into the engine and get the resulting transition.
    /// </summary>
    /// <param name="virtualKeyCode">The Win32 VK_* code from KBDLLHOOKSTRUCT.vkCode.</param>
    /// <param name="isKeyDown">True for WM_KEYDOWN / WM_SYSKEYDOWN, false for WM_KEYUP / WM_SYSKEYUP.</param>
    public ShortcutTransition Process(int virtualKeyCode, bool isKeyDown)
    {
        if (RightWinOpensPrompt && virtualKeyCode == VK_RWIN)
        {
            // Fire once per press; holding the key auto-repeats key-down.
            var first = isKeyDown && !_rightWinHeld;
            _rightWinHeld = isKeyDown;
            if (!first) return ShortcutTransition.None;

            // AltGr (reported as Left Ctrl + Right Alt) + Right Win = markup.
            if (_rightAlt)
            {
                _wasPressed = false;           // AltGr satisfied Ctrl+Alt: drop that chord
                _suppressUntilReleased = true; // and don't re-fire it until keys are up
                return ShortcutTransition.MarkupRequested;
            }
            return ShortcutTransition.TypePromptRequested;
        }

        if (virtualKeyCode == VK_SPACE && isKeyDown && _wasPressed)
        {
            _wasPressed = false;
            _suppressUntilReleased = true;
            return ShortcutTransition.TypePromptRequested;
        }

        if (!UpdateModifierState(virtualKeyCode, isKeyDown))
        {
            // Non-modifier keys don't change chord state, but Mac also ignores
            // them for modifier-only chords (flagsChanged only). Return None.
            return ShortcutTransition.None;
        }

        var nowPressed = IsChordSatisfied();

        if (_suppressUntilReleased)
        {
            // After a typed-prompt request, wait until no chord modifier is held
            // so letting go of Ctrl+Alt does not start a voice recording.
            if (!_ctrl && !_alt && !_shift && !_win)
                _suppressUntilReleased = false;
            return ShortcutTransition.None;
        }

        if (nowPressed && !_wasPressed)
        {
            _wasPressed = true;
            return ShortcutTransition.Pressed;
        }

        if (!nowPressed && _wasPressed)
        {
            _wasPressed = false;
            return ShortcutTransition.Released;
        }

        return ShortcutTransition.None;
    }

    /// <summary>
    /// Reset internal state. Call when the hook restarts so a stale "pressed"
    /// flag from before the restart doesn't suppress the next real press.
    /// </summary>
    public void Reset()
    {
        _ctrl = _alt = _shift = _win = false;
        _wasPressed = false;
        _suppressUntilReleased = false;
        _rightWinHeld = false;
        _rightAlt = false;
    }

    private bool UpdateModifierState(int vk, bool down)
    {
        switch (vk)
        {
            case VK_LCONTROL:
            case VK_RCONTROL:
                _ctrl = down;
                return true;
            case VK_LMENU:
                _alt = down;
                return true;
            case VK_RMENU:
                _alt = down;
                _rightAlt = down;
                return true;
            case VK_LSHIFT:
            case VK_RSHIFT:
                _shift = down;
                return true;
            case VK_LWIN:
            case VK_RWIN:
                _win = down;
                return true;
            default:
                return false;
        }
    }

    private bool IsChordSatisfied() => _chord switch
    {
        PushToTalkShortcut.ControlAlt => _ctrl && _alt,
        PushToTalkShortcut.ControlShift => _ctrl && _shift,
        PushToTalkShortcut.AltShift => _alt && _shift,
        PushToTalkShortcut.WinAlt => _win && _alt,
        _ => false,
    };
}
