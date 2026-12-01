using System.IO;
using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

public class IssueReportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clicky-report-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static IssueReport Sample(IssueReportKind kind = IssueReportKind.Problem, string note = "The guide card covers Blender's UV menu.\nMove it lower.") => new(
        kind, note, new DateTimeOffset(2026, 11, 29, 15, 4, 0, TimeSpan.Zero),
        "GuideCardWindow — `windows/src/Clicky.App/GuideCardWindow.xaml`",
        new[]
        {
            new ReportElement("Button", "StopButton", "StopButton", "Close", null),
            new ReportElement("GuideCardWindow", null, null, null, "windows/src/Clicky.App/GuideCardWindow.xaml"),
        },
        new KeyValuePair<string, string>[] { new("Guide card", "Guide ended"), new("Reply shown", "line one\nline two") },
        new[]
        {
            new SessionTurn(DateTimeOffset.UnixEpoch, SessionTurnMode.Guide, "unwrap the pants", "Guide stopped.",
                Details: new TurnDetails("blender — scene.blend", new[] { "Open the UV editor", "Select all (not finished)" }, "not finished, 4 repeated checks", 61),
                Rating: TurnRating.Bad, Feedback: "it kept pointing at the wrong leg"),
        },
        new[] { "[2026-11-29 15:03:59] [GUIDE] finished success=False steps=1" },
        new KeyValuePair<string, string>[] { new("Git", "feature/x @ 0073fa4") });

    [Fact]
    public void Markdown_StatesTheRequestFirst_ThenWhereStateSessionLogAndBuild()
    {
        var md = Sample().ToMarkdown(@"C:\r\shot.png");

        Assert.StartsWith("# Problem: The guide card covers Blender's UV menu.", md);
        Assert.True(md.IndexOf("## What went wrong") < md.IndexOf("## Where"));
        Assert.Contains("Move it lower.", md);
        Assert.Contains("  - Button “Close” (x:Name=StopButton)", md); // AutomationId equal to the name isn't repeated
        Assert.Contains("  - GuideCardWindow — `windows/src/Clicky.App/GuideCardWindow.xaml`", md);
        Assert.Contains(@"- Screenshot: `C:\r\shot.png` (the right-clicked control is outlined in red)", md);
        Assert.Contains("- Reply shown: line one line two", md); // values stay on one line
        Assert.Contains("  - steps: Open the UV editor → Select all (not finished)", md);
        Assert.Contains("  - rated bad: it kept pointing at the wrong leg", md);
        Assert.Contains("[GUIDE] finished success=False", md);
        Assert.Contains("- Git: feature/x @ 0073fa4", md);
        Assert.Contains("## For the AI tool working on this", md);
    }

    [Fact]
    public void ChangeRequests_AreTitledAndWordedAsChanges()
    {
        var report = Sample(IssueReportKind.Change, "Add a pause button to the guide card");
        Assert.Equal("Change: Add a pause button to the guide card", report.Title);
        var md = report.ToMarkdown(null);
        Assert.Contains("## What should change", md);
        Assert.DoesNotContain("Screenshot:", md);
    }

    [Fact]
    public void Store_WritesMarkdownAndScreenshotSideBySide()
    {
        var store = new IssueReportStore(_root);
        var path = store.Save(Sample(), new byte[] { 1, 2, 3 });

        Assert.EndsWith("-problem-the-guide-card-covers-blender-s.md", path);
        var png = Path.ChangeExtension(path, ".png");
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(png));
        Assert.Contains(png, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("Fix: the “Send” button!!", "fix-the-send-button")]
    [InlineData("   ", "report")]
    [InlineData("über ÄÖ", "ber")]
    public void Slug_IsAShortSafeFileName(string note, string expected) =>
        Assert.Equal(expected, IssueReportStore.Slug(note));

    [Fact]
    public void Tail_ReadsTheLastLines_EvenWhileTheLogIsOpenForWriting()
    {
        Directory.CreateDirectory(_root);
        var log = Path.Combine(_root, "debug.log");
        using var writer = new StreamWriter(new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite));
        for (var i = 1; i <= 100; i++) writer.WriteLine($"line {i}");
        writer.Flush();

        Assert.Equal(new[] { "line 98", "line 99", "line 100" }, IssueReportStore.Tail(log, 3));
        Assert.Empty(IssueReportStore.Tail(Path.Combine(_root, "missing.log"), 3));
    }
}
