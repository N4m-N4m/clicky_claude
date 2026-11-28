namespace Clicky.Hotkey;

/// <summary>
/// Push-to-talk chord transition. Mirrors BuddyPushToTalkShortcut.ShortcutTransition
/// in BuddyDictationManager.swift.
/// </summary>
public enum ShortcutTransition
{
    None,
    Pressed,
    Released,

    /// <summary>
    /// Space was pressed while the chord was held (for example Ctrl+Alt+Space):
    /// the user wants to type a prompt instead of talking. The chord counts as
    /// released, and no new <see cref="Pressed"/> fires until every chord
    /// modifier has been let go.
    /// </summary>
    TypePromptRequested,

    /// <summary>
    /// AltGr + Right Windows: the user wants to draw on / select parts of the
    /// screen before asking. Like <see cref="TypePromptRequested"/>, any chord
    /// in progress counts as released (AltGr reports as Ctrl+Alt).
    /// </summary>
    MarkupRequested,
}
