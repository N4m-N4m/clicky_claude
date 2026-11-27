using Clicky.Api;
using Clicky.Capture;
using Xunit;

namespace Clicky.Tests;

/// <summary>
/// Runs a real turn through the installed `claude` CLI on the user's
/// subscription. Opt-in only: set CLICKY_LIVE_CLAUDE=1.
/// </summary>
public class ClaudeCodeLiveTests
{
    private static bool Enabled => Environment.GetEnvironmentVariable("CLICKY_LIVE_CLAUDE") == "1";

    [Fact]
    public async Task RealCli_AnswersTwoTurns_WithHistoryCarriedAsText()
    {
        if (!Enabled) return;

        using var client = new ClaudeCodeClient(model: "haiku", warmUpSystemPrompt: "you are terse. answer in one word.");
        await Task.Delay(8000); // let the spare finish starting, as it would while the user talks

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var first = "";
        await foreach (var d in client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(),
                           "you are terse. answer in one word.", "my favourite colour is teal. reply ok."))
            first += d;
        var firstTurn = sw.Elapsed;

        var second = "";
        await foreach (var d in client.SendAsync(new[] { new Message("my favourite colour is teal. reply ok.", first) },
                           Array.Empty<CapturedScreen>(), "you are terse. answer in one word.", "what is my favourite colour?"))
            second += d;

        Console.WriteLine($"[LIVE] turn1 {firstTurn.TotalSeconds:0.00}s '{first}', turn2 '{second}'");
        Assert.False(string.IsNullOrWhiteSpace(first));
        Assert.Contains("teal", second, StringComparison.OrdinalIgnoreCase);
        Assert.True(firstTurn < TimeSpan.FromSeconds(10), $"warm turn took {firstTurn}");
    }
}
