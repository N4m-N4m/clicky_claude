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

    [GeneratedRegex(@"^\s*(?:guide me(?:\s+(?:through|on|to))?|walk me through|tutorial(?:\s+(?:on|for))?|step by step)\b[\s,:.\-]*(?<rest>.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex GuidePrefix();

    /// <summary>"guide me through exporting a PDF", "walk me through …", "tutorial on …".</summary>
    public static bool TryExtractGuide(string transcript, out string goal)
    {
        var match = GuidePrefix().Match(transcript ?? "");
        goal = match.Success ? match.Groups["rest"].Value.Trim() : "";
        return goal.Length > 0;
    }

    public static bool TryExtractTask(string transcript, out string task)
    {
        var match = TaskPrefix().Match(transcript ?? "");
        task = match.Success ? match.Groups["rest"].Value.Trim() : "";
        return task.Length > 0;
    }
}
