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

    [GeneratedRegex(@"^\s*(?:so\s+|ok(?:ay)?,?\s+)?(?:how\s+(?:do|can|could|would|should|to)\b|show\s+me\s+how|walk\s+me\s+through|guide\s+me|make\s+(?:this|it)\s+a\s+guide|teach\s+me)", RegexOptions.IgnoreCase)]
    private static partial Regex HowToPrefix();

    [GeneratedRegex(@"^\s*\d{1,2}[.)]\s+\S", RegexOptions.Multiline)]
    private static partial Regex NumberedLine();

    /// <summary>"how can i …", "show me how …", "walk me through …": asking to be shown how to do something.</summary>
    public static bool IsHowToRequest(string? text) => HowToPrefix().IsMatch(text ?? "");

    /// <summary>
    /// A how-to question answered with a click-through list (three or more numbered
    /// lines) should have been a guide: the model broke its routing rule.
    /// </summary>
    public static bool ShouldHaveBeenGuide(string? prompt, string? reply) =>
        IsHowToRequest(prompt) && NumberedLine().Matches(reply ?? "").Count >= 3;

    /// <summary>The reply up to its first numbered step: the idea, without the list the guide replaces.</summary>
    public static string LeadBeforeSteps(string reply)
    {
        var first = NumberedLine().Match(reply ?? "");
        var lead = (first.Success ? reply![..first.Index] : reply ?? "").Trim();
        return lead.Length > 400 ? lead[..399] + "…" : lead;
    }
}
