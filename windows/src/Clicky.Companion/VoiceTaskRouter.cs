using System.Text.RegularExpressions;

namespace Clicky.Companion;

/// <summary>
/// Decides whether a spoken request is a task for an agent instead of a
/// question: it starts with "task" or "agent" ("task: summarize my unread
/// email", "Agent, research flights to Lisbon").
/// </summary>
public static partial class VoiceTaskRouter
{
    [GeneratedRegex(@"^\s*(?:task|agent)\b[\s,:.\-]*(?<rest>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TaskPrefix();

    public static bool TryExtractTask(string transcript, out string task)
    {
        var match = TaskPrefix().Match(transcript ?? "");
        task = match.Success ? match.Groups["rest"].Value.Trim() : "";
        return task.Length > 0;
    }
}
