namespace Clicky.Companion;

/// <summary>
/// What to tell the user when a model call fails. Claude Code's own errors
/// (usage limits, sign-in, overload) already say what happened and when it
/// clears, so they are shown as they are instead of a generic "something went wrong".
/// </summary>
public static class ErrorText
{
    private const string ClaudeCodePrefix = "Claude Code error:";

    public static string ForUser(Exception ex, string fallback)
    {
        var message = ex.Message?.Trim() ?? "";
        var at = message.IndexOf(ClaudeCodePrefix, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return fallback;

        var said = message[(at + ClaudeCodePrefix.Length)..].Trim();
        var line = said.Split('\n', 2)[0].Trim();
        if (line.Length == 0) return fallback;
        if (line.Length > 220) line = line[..219] + "…";

        return IsUsageLimit(line)
            ? "Claude's usage limit is reached: " + line
            : "Claude couldn't answer: " + line;
    }

    /// <summary>"You've hit your 5-hour limit · resets 10:30pm", "out of usage credits", …</summary>
    public static bool IsUsageLimit(string text) =>
        text.Contains("limit", StringComparison.OrdinalIgnoreCase) &&
        (text.Contains("hit your", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("usage", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("resets", StringComparison.OrdinalIgnoreCase));
}
