using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

public class ClickyCommandChannelTests
{
    [Fact]
    public void ParseArgs_ReadsAskPromptAndTask()
    {
        Assert.Null(ClickyCommandChannel.ParseArgs(Array.Empty<string>()));
        Assert.Equal(new ClickyCommand("ask"), ClickyCommandChannel.ParseArgs(new[] { "--ask" }));
        Assert.Equal(new ClickyCommand("prompt", "what's this?", false),
            ClickyCommandChannel.ParseArgs(new[] { "--prompt", "what's this?" }));
        Assert.Equal(new ClickyCommand("prompt", "hi", true),
            ClickyCommandChannel.ParseArgs(new[] { "--prompt", "hi", "--speak" }));
        Assert.Equal(new ClickyCommand("task", "triage my inbox"),
            ClickyCommandChannel.ParseArgs(new[] { "--task", "triage my inbox" }));
        Assert.Null(ClickyCommandChannel.ParseArgs(new[] { "--prompt" }));
    }

    [Fact]
    public async Task SendAsync_DeliversCommand_AndReturnsHandlerResult()
    {
        var pipe = "ClickyTest-" + Guid.NewGuid().ToString("N");
        var received = new List<ClickyCommand>();
        using var channel = new ClickyCommandChannel(c =>
        {
            received.Add(c);
            return Task.FromResult(c.Command == "bad" ? "nope" : (string?)null);
        }, pipe);
        channel.Start();

        Assert.Null(await ClickyCommandChannel.SendAsync(new ClickyCommand("prompt", "hello", true), pipe));
        Assert.Equal("nope", await ClickyCommandChannel.SendAsync(new ClickyCommand("bad"), pipe));

        Assert.Equal(new ClickyCommand("prompt", "hello", true), received[0]);
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public async Task SendAsync_ReportsNotRunning_WhenNobodyListens()
    {
        var error = await ClickyCommandChannel.SendAsync(new ClickyCommand("ask"), "ClickyTest-none-" + Guid.NewGuid(), timeoutMs: 200);
        Assert.Equal("Clicky is not running", error);
    }

    [Fact]
    public async Task PendingConfirm_DoesNotBlockOtherCommands()
    {
        var pipe = "ClickyTest-" + Guid.NewGuid().ToString("N");
        var release = new TaskCompletionSource();
        using var channel = new ClickyCommandChannel(async c =>
        {
            if (c.Command == "confirm") await release.Task;
            return null;
        }, pipe);
        channel.Start();

        var confirm = ClickyCommandChannel.SendAsync(new ClickyCommand("confirm", "type hello"), pipe);
        await Task.Delay(100);
        var ask = await ClickyCommandChannel.SendAsync(new ClickyCommand("ask"), pipe).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Null(ask);
        Assert.False(confirm.IsCompleted);
        release.SetResult();
        Assert.Null(await confirm.WaitAsync(TimeSpan.FromSeconds(3)));
    }
}
