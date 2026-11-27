using System.Text.Json;
using Clicky.Api;
using Clicky.Capture;
using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

public class ClaudeCodeClientTests
{
    /// <summary>Plays back recorded stream-json lines and records what was written to stdin.</summary>
    private sealed class FakeProcess : IClaudeCodeProcess
    {
        private readonly Queue<string> _lines;
        public List<string> Written { get; } = new();
        public bool Disposed { get; private set; }
        public ClaudeCodeLaunch Launch { get; }

        public FakeProcess(ClaudeCodeLaunch launch, IEnumerable<string> lines)
        {
            Launch = launch;
            _lines = new Queue<string>(lines);
        }

        public Task WriteLineAsync(string line, CancellationToken ct)
        {
            Written.Add(line);
            return Task.CompletedTask;
        }

        public Task<string?> ReadLineAsync(CancellationToken ct) =>
            Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);

        public string StandardErrorTail => "stderr tail";
        public void Dispose() => Disposed = true;
    }

    // Lines recorded from a real `claude -p --output-format stream-json --include-partial-messages` turn.
    private static readonly string[] RecordedTurn =
    {
        """{"type":"system","subtype":"init","session_id":"s1","apiKeySource":"none"}""",
        """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hm"}}}""",
        """{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"that's the "}}}""",
        """{"type":"assistant","message":{"content":[{"type":"text","text":"that's the save button"}]}}""",
        """{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"save button"}}}""",
        """{"type":"result","subtype":"success","is_error":false,"result":"that's the save button","session_id":"s1"}""",
        """{"type":"system","subtype":"session_state_changed"}""",
    };

    private static (ClaudeCodeClient Client, List<FakeProcess> Started) CreateClient(
        Func<int, IEnumerable<string>>? linesForProcess = null)
    {
        var started = new List<FakeProcess>();
        var client = new ClaudeCodeClient(
            model: "haiku",
            workingDirectory: Path.GetTempPath(),
            startProcess: launch =>
            {
                var p = new FakeProcess(launch, linesForProcess?.Invoke(started.Count) ?? RecordedTurn);
                started.Add(p);
                return p;
            });
        return (client, started);
    }

    private static async Task<string> Collect(IAsyncEnumerable<string> stream)
    {
        var text = "";
        await foreach (var delta in stream) text += delta;
        return text;
    }

    [Fact]
    public async Task SendAsync_StreamsOnlyTextDeltas_AndStopsAtResult()
    {
        var (client, _) = CreateClient();

        var text = await Collect(client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "sys", "hi"));

        Assert.Equal("that's the save button", text);
    }

    [Fact]
    public async Task SendAsync_SendsHistoryAsText_ScreensAsImages_ThenUserText()
    {
        var (client, started) = CreateClient();
        var history = new[] { new Message("my name is bob", "hi bob") };
        var screens = new[]
        {
            new CapturedScreen
            {
                ImageBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 },
                Label = "screen 1 (primary focus)",
                IsCursorScreen = true,
                DisplayBounds = new System.Drawing.Rectangle(0, 0, 100, 100),
                ScreenshotPixelWidth = 100,
                ScreenshotPixelHeight = 100,
            },
        };

        await Collect(client.SendAsync(history, screens, "sys", "what's this?"));

        using var doc = JsonDocument.Parse(started[0].Written.Single());
        Assert.Equal("user", doc.RootElement.GetProperty("type").GetString());
        var content = doc.RootElement.GetProperty("message").GetProperty("content");
        Assert.Equal(4, content.GetArrayLength());
        Assert.Contains("user: my name is bob", content[0].GetProperty("text").GetString());
        Assert.Contains("you: hi bob", content[0].GetProperty("text").GetString());
        Assert.Equal("image", content[1].GetProperty("type").GetString());
        Assert.Equal("image/png", content[1].GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal("screen 1 (primary focus)", content[2].GetProperty("text").GetString());
        Assert.Equal("what's this?", content[3].GetProperty("text").GetString());
    }

    [Fact]
    public async Task SendAsync_UsesEachProcessForOneTurn_AndKeepsASpareReady()
    {
        var (client, started) = CreateClient();

        await Collect(client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "sys", "one"));
        await Collect(client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "sys", "two"));

        // Turn 1 started its own process plus a spare; turn 2 used that spare
        // and started another spare.
        Assert.Equal(3, started.Count);
        Assert.Single(started[0].Written);
        Assert.Single(started[1].Written);
        Assert.Empty(started[2].Written);
        Assert.True(started[0].Disposed);
        Assert.True(started[1].Disposed);
        Assert.False(started[2].Disposed);
    }

    [Fact]
    public async Task SendAsync_DiscardsSpare_WhenSystemPromptChanged()
    {
        var (client, started) = CreateClient();

        await Collect(client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "prompt A", "one"));
        await Collect(client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "prompt B", "two"));

        Assert.True(started[1].Disposed);        // spare made for prompt A
        Assert.Empty(started[1].Written);
        Assert.Equal("prompt B", started[2].Launch.SystemPrompt);
        Assert.Single(started[2].Written);
    }

    [Fact]
    public async Task SendAsync_ThrowsWithMessage_WhenResultIsError()
    {
        var (client, _) = CreateClient(_ => new[]
        {
            """{"type":"result","subtype":"error_during_execution","is_error":true,"result":"usage limit reached"}""",
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Collect(client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "sys", "hi")));
        Assert.Contains("usage limit reached", ex.Message);
    }

    [Fact]
    public async Task SendAsync_ThrowsSignInHint_WhenProcessExitsEarly()
    {
        var (client, _) = CreateClient(_ => Array.Empty<string>());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Collect(client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "sys", "hi")));
        Assert.Contains("/login", ex.Message);
        Assert.Contains("stderr tail", ex.Message);
    }

    [Fact]
    public void BuildArguments_RunsWithoutToolsOrBareMode()
    {
        var args = ClaudeCodeCliProcess.BuildArguments(
            new ClaudeCodeLaunch("opus", "sys", "low", "C:\\x"), "C:\\p.txt");

        Assert.DoesNotContain("--bare", args); // --bare ignores the subscription sign-in
        var toolsIndex = args.ToList().IndexOf("--tools");
        Assert.Equal("", args[toolsIndex + 1]);
        Assert.Equal("opus", args[args.ToList().IndexOf("--model") + 1]);
        Assert.Equal("C:\\p.txt", args[args.ToList().IndexOf("--system-prompt-file") + 1]);
        Assert.Contains("stream-json", args);
    }

    [Theory]
    [InlineData("anthropic", "claude-opus-4-6", "claude-code", "sonnet")]
    [InlineData("zai", "glm-4.5v", "claude-code", "sonnet")]
    [InlineData("claude-code", "opus", "claude-code", "opus")]
    [InlineData("codex", "gpt-5.4", "codex", "gpt-5.4")]
    [InlineData("codex", "nope", "codex", "gpt-5.5")]
    public void Catalog_NormalizesProviderAndModel(string provider, string model, string expectedProvider, string expectedModel)
    {
        var p = LlmProviderCatalog.NormalizeProvider(provider);
        Assert.Equal(expectedProvider, p);
        Assert.Equal(expectedModel, LlmProviderCatalog.NormalizeModel(p, model));
    }
}
