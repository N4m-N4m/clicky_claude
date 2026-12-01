using System.Globalization;
using System.IO;
using System.Text;

namespace Clicky.Companion;

/// <summary>What the user is reporting from a right-click on a Clicky panel.</summary>
public enum IssueReportKind { Problem, Change }

/// <summary>One step from the right-clicked control up to its window, e.g. Button “Send” (RateSend).</summary>
public sealed record ReportElement(string Type, string? Name, string? AutomationId, string? Text, string? SourceFile)
{
    public override string ToString()
    {
        var sb = new StringBuilder(Type);
        if (!string.IsNullOrWhiteSpace(Text)) sb.Append(" “").Append(Text).Append('”');
        var ids = new[] { Name is { Length: > 0 } ? "x:Name=" + Name : null, AutomationId is { Length: > 0 } && AutomationId != Name ? "AutomationId=" + AutomationId : null }
            .Where(s => s is not null).ToList();
        if (ids.Count > 0) sb.Append(" (").Append(string.Join(", ", ids)).Append(')');
        if (SourceFile is not null) sb.Append(" — `").Append(SourceFile).Append('`');
        return sb.ToString();
    }
}

/// <summary>
/// A report the user files by right-clicking any Clicky panel: what they want
/// changed or what went wrong, plus everything an AI coding tool needs to act
/// on it without asking: where they clicked (control chain and source files),
/// a screenshot with that control outlined, the panel's state, the current
/// session and the recent log.
/// </summary>
public sealed record IssueReport(
    IssueReportKind Kind,
    string Note,
    DateTimeOffset Created,
    string Window,
    IReadOnlyList<ReportElement> Clicked,
    IReadOnlyList<KeyValuePair<string, string>> State,
    IReadOnlyList<SessionTurn> RecentTurns,
    IReadOnlyList<string> LogTail,
    IReadOnlyList<KeyValuePair<string, string>> Environment)
{
    /// <summary>"Problem: the rate row hides the reply" — the first line of the note, kept short.</summary>
    public string Title
    {
        get
        {
            var line = Note.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
            if (line.Length > 80) line = line[..79].TrimEnd() + "…";
            return (Kind == IssueReportKind.Problem ? "Problem: " : "Change: ") + (line.Length > 0 ? line : "(no description)");
        }
    }

    /// <summary>The report as Markdown, written for an AI coding tool to act on.</summary>
    public string ToMarkdown(string? screenshotFile)
    {
        var md = new StringBuilder();
        md.Append("# ").AppendLine(Title).AppendLine();
        md.Append("Clicky report · ").Append(Created.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
          .Append(" · ").AppendLine(Kind == IssueReportKind.Problem ? "a problem the user hit" : "a change the user wants").AppendLine();

        md.AppendLine(Kind == IssueReportKind.Problem ? "## What went wrong" : "## What should change").AppendLine();
        md.AppendLine(Note.Trim()).AppendLine();

        md.AppendLine("## Where").AppendLine();
        md.Append("- Window: ").AppendLine(Window);
        if (Clicked.Count > 0)
        {
            md.AppendLine("- Right-clicked (innermost first):");
            foreach (var element in Clicked) md.Append("  - ").AppendLine(element.ToString());
        }
        if (screenshotFile is not null)
            md.Append("- Screenshot: `").Append(screenshotFile).AppendLine("` (the right-clicked control is outlined in red)");
        md.AppendLine();

        if (State.Count > 0)
        {
            md.AppendLine("## State when reported").AppendLine();
            foreach (var (key, value) in State) md.Append("- ").Append(key).Append(": ").AppendLine(OneLine(value));
            md.AppendLine();
        }

        if (RecentTurns.Count > 0)
        {
            md.AppendLine("## Current session (most recent last)").AppendLine();
            foreach (var turn in RecentTurns)
            {
                md.Append("- **").Append(turn.Mode).Append("** “").Append(OneLine(turn.Prompt)).AppendLine("”");
                if (turn.Reply is { Length: > 0 }) md.Append("  - reply: ").AppendLine(OneLine(Clip(turn.Reply, 600)));
                if (turn.Error is { Length: > 0 }) md.Append("  - error: ").AppendLine(OneLine(turn.Error));
                if (turn.Details is { } d)
                {
                    if (d.App is not null) md.Append("  - app in front: ").AppendLine(d.App);
                    if (d.Steps is { Count: > 0 }) md.Append("  - steps: ").AppendLine(string.Join(" → ", d.Steps.Select(OneLine)));
                    if (d.Outcome is not null || d.Seconds is not null)
                        md.Append("  - outcome: ").Append(d.Outcome ?? "?").Append(d.Seconds is { } s ? $", {s:0.#} s" : "").AppendLine();
                }
                if (turn.Rating is { } r)
                    md.Append("  - rated ").Append(r == TurnRating.Good ? "good" : "bad").Append(turn.Feedback is { Length: > 0 } f ? ": " + OneLine(f) : "").AppendLine();
            }
            md.AppendLine();
        }

        if (LogTail.Count > 0)
        {
            md.AppendLine("## Recent log (`%APPDATA%\\Clicky\\debug.log`)").AppendLine();
            md.AppendLine("```");
            foreach (var line in LogTail) md.AppendLine(line);
            md.AppendLine("```").AppendLine();
        }

        if (Environment.Count > 0)
        {
            md.AppendLine("## Environment").AppendLine();
            foreach (var (key, value) in Environment) md.Append("- ").Append(key).Append(": ").AppendLine(value);
            md.AppendLine();
        }

        md.AppendLine("## For the AI tool working on this").AppendLine();
        md.AppendLine(Kind == IssueReportKind.Problem
            ? "Find the cause starting from the files under Where, fix it, and check the fix the way the repo's AGENTS.md describes (render the view with its design data, run the tests)."
            : "Make the change starting from the files under Where, following the repo's AGENTS.md and the UI rules it points to; render the changed view and check it.");
        md.AppendLine("The screenshot shows exactly what the user saw. Treat the user's words above as the requirement; everything else is context.");
        return md.ToString();
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}

/// <summary>
/// Saves reports as <c>%APPDATA%\Clicky\reports\yyyyMMdd-HHmmss-problem-slug.md</c>
/// with the screenshot beside it, so an AI coding tool can be pointed at the folder.
/// </summary>
public sealed class IssueReportStore
{
    public IssueReportStore(string? root = null)
    {
        Root = root ?? DefaultRoot;
    }

    public static string DefaultRoot => Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData), "Clicky", "reports");

    public string Root { get; }

    /// <summary>Writes the report (and the PNG, when given). Returns the Markdown path.</summary>
    public string Save(IssueReport report, byte[]? screenshotPng)
    {
        Directory.CreateDirectory(Root);
        var stem = $"{report.Created.ToLocalTime():yyyyMMdd-HHmmss}-{report.Kind.ToString().ToLowerInvariant()}-{Slug(report.Note)}";
        string? png = null;
        if (screenshotPng is { Length: > 0 })
        {
            png = stem + ".png";
            File.WriteAllBytes(Path.Combine(Root, png), screenshotPng);
        }
        var path = Path.Combine(Root, stem + ".md");
        File.WriteAllText(path, report.ToMarkdown(png is null ? null : Path.Combine(Root, png)), new UTF8Encoding(false));
        return path;
    }

    /// <summary>"the-rate-row-hides" — a few words of the note, safe for a file name.</summary>
    public static string Slug(string note)
    {
        var cleaned = new string(note.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) && c < 128 ? c : ' ').ToArray());
        var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(6);
        var slug = string.Join('-', words);
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        return slug.Length > 0 ? slug : "report";
    }

    /// <summary>The last <paramref name="count"/> lines of a log another process may be writing. Never throws.</summary>
    public static IReadOnlyList<string> Tail(string path, int count)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<string>();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // Read only the end: the log grows without bound.
            var start = Math.Max(0, stream.Length - 64 * 1024);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            if (start > 0 && lines.Count > 0) lines.RemoveAt(0); // probably cut mid-line
            return lines.Skip(Math.Max(0, lines.Count - count)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }
}
