using System.Text.Json;
using Clicky.Api;
using Clicky.Capture;
using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

/// <summary>These tests swap the global <see cref="ClaudeCodeAccounts"/> hooks, so they never run beside others.</summary>
[CollectionDefinition(nameof(ClaudeAccountHooks), DisableParallelization = true)]
public sealed class ClaudeAccountHooks;

[Collection(nameof(ClaudeAccountHooks))]
public class ClaudeAccountsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clicky-account-tests", Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 11, 29, 19, 38, 0, TimeSpan.FromHours(1));

    private ClaudeAccountStore NewStore() => new(_root, () => _now);

    public void Dispose()
    {
        ClaudeCodeAccounts.ConfigDirectory = () => null;
        ClaudeCodeAccounts.SwitchAfterLimit = _ => false;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private const string Limit = "You've hit your 5-hour limit · resets 10:30pm (Europe/Budapest) · out of usage credits";

    // ---- the account list ----

    [Fact]
    public void Store_AlwaysHasTheDefaultSignIn_AndUsesItFirst()
    {
        var store = NewStore();
        var only = Assert.Single(store.Accounts);
        Assert.True(only.IsDefault);
        Assert.Null(store.CurrentConfigDirectory());
    }

    [Fact]
    public void Limit_MovesToTheNextAccount_UntilTheFirstResets()
    {
        var store = NewStore();
        var work = store.Add("work@example.com", Path.Combine(store.AccountsDirectory, "w1"), "pro");
        (ClaudeAccount From, ClaudeAccount To)? switched = null;
        store.Switched += (from, to) => switched = (from, to);

        Assert.True(store.MarkLimited(Limit));

        Assert.Equal(work.ConfigDirectory, store.CurrentConfigDirectory());
        Assert.True(switched!.Value.From.IsDefault);
        Assert.Equal("work@example.com", switched.Value.To.Email);
        Assert.Equal(new DateTimeOffset(2026, 11, 29, 22, 30, 0, _now.Offset), store.RestingUntil(store.Accounts[0]));

        _now = new DateTimeOffset(2026, 11, 29, 22, 31, 0, _now.Offset); // the limit has reset
        Assert.Null(store.CurrentConfigDirectory());
        Assert.Null(store.RestingUntil(store.Accounts[0]));
    }

    [Fact]
    public void Limit_OnTheLastAccount_SaysThereIsNoOtherOne()
    {
        var store = NewStore();
        store.Add("work@example.com", Path.Combine(store.AccountsDirectory, "w1"), null);
        Assert.True(store.MarkLimited(Limit));
        Assert.False(store.MarkLimited(Limit)); // both resting now
    }

    [Fact]
    public void Store_KeepsOrderAndRestingAcrossRestarts()
    {
        var store = NewStore();
        var work = store.Add("work@example.com", Path.Combine(store.AccountsDirectory, "w1"), null);
        store.MoveToFront(work.Id);
        store.MarkLimited(Limit);

        var again = NewStore();
        Assert.Equal(new[] { "work@example.com", null }, again.Accounts.Select(a => a.Email));
        Assert.True(again.Current.IsDefault); // work rests until 22:30
    }

    [Fact]
    public void Remove_DeletesTheSignInFolder_ButNeverTheDefault()
    {
        var store = NewStore();
        var folder = Path.Combine(store.AccountsDirectory, "w1");
        Directory.CreateDirectory(folder);
        var work = store.Add("work@example.com", folder, null);

        store.Remove(ClaudeAccount.DefaultId);
        store.Remove(work.Id);

        Assert.Single(store.Accounts);
        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData("You've hit your 5-hour limit · resets 10:30pm (Europe/Budapest)", "2026-11-29T22:30:00+01:00")]
    [InlineData("You've hit your limit · resets 9am", "2026-11-30T09:00:00+01:00")]
    [InlineData("Usage limit reached · resets in 3h", "2026-11-29T22:38:00+01:00")]
    [InlineData("You've hit your weekly limit · resets Dec 3", "2026-12-03T00:00:00+01:00")]
    [InlineData("You've hit your limit", "2026-11-30T00:38:00+01:00")]
    public void ResetTime_ReadsWhenTheLimitLifts(string message, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), ClaudeAccountStore.ResetTime(message, _now));

    // ---- switching mid-request ----

    private sealed class FakeProcess(ClaudeCodeLaunch launch, IEnumerable<string> lines) : IClaudeCodeProcess
    {
        private readonly Queue<string> _lines = new(lines);
        public ClaudeCodeLaunch Launch { get; } = launch;
        public Task WriteLineAsync(string line, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> ReadLineAsync(CancellationToken ct) => Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);
        public string StandardErrorTail => "";
        public void Dispose() { }
    }

    private static string ResultLine(string text, bool error) =>
        JsonSerializer.Serialize(new { type = "result", subtype = error ? "error" : "success", is_error = error, result = text });

    private static string Delta(string text) =>
        JsonSerializer.Serialize(new { type = "stream_event", @event = new { type = "content_block_delta", delta = new { type = "text_delta", text } } });

    [Fact]
    public async Task ChatTurn_HitsALimit_AndIsAnsweredOnTheNextAccount()
    {
        var store = NewStore();
        var work = store.Add("work@example.com", Path.Combine(store.AccountsDirectory, "w1"), null);
        ClaudeCodeAccounts.ConfigDirectory = store.CurrentConfigDirectory;
        ClaudeCodeAccounts.SwitchAfterLimit = store.MarkLimited;

        var launches = new List<ClaudeCodeLaunch>();
        using var client = new ClaudeCodeClient(model: "sonnet", workingDirectory: Path.GetTempPath(), startProcess: launch =>
        {
            launches.Add(launch);
            return new FakeProcess(launch, launch.ConfigDirectory is null
                ? new[] { ResultLine(Limit, error: true) }
                : new[] { Delta("hello from work"), ResultLine("hello from work", error: false) });
        });

        var text = "";
        await foreach (var d in client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "sys", "hi")) text += d;

        Assert.Equal("hello from work", text);
        Assert.Null(launches[0].ConfigDirectory);
        Assert.Contains(launches, l => l.ConfigDirectory == work.ConfigDirectory);
    }

    [Fact]
    public async Task ChatTurn_WithNoOtherAccount_ShowsTheLimit()
    {
        var store = NewStore();
        ClaudeCodeAccounts.ConfigDirectory = store.CurrentConfigDirectory;
        ClaudeCodeAccounts.SwitchAfterLimit = store.MarkLimited;
        using var client = new ClaudeCodeClient(model: "sonnet", workingDirectory: Path.GetTempPath(),
            startProcess: launch => new FakeProcess(launch, new[] { ResultLine(Limit, error: true) }));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.SendAsync(Array.Empty<Message>(), Array.Empty<CapturedScreen>(), "sys", "hi")) { }
        });
        Assert.Contains("5-hour limit", ex.Message);
    }

    private sealed class AgentProcess(IEnumerable<string> lines) : IClaudeCodeProcess
    {
        private readonly Queue<string> _lines = new(lines);
        public Task WriteLineAsync(string line, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> ReadLineAsync(CancellationToken ct) => Task.FromResult(_lines.Count > 0 ? _lines.Dequeue() : null);
        public string StandardErrorTail => "";
        public void Dispose() { }
    }

    [Fact]
    public async Task AgentTask_HitsALimit_AndStartsOverOnTheNextAccount()
    {
        var store = NewStore();
        store.Add("work@example.com", Path.Combine(store.AccountsDirectory, "w1"), null);
        ClaudeCodeAccounts.ConfigDirectory = store.CurrentConfigDirectory;
        ClaudeCodeAccounts.SwitchAfterLimit = store.MarkLimited;

        var accountsUsed = new List<string?>();
        var runner = new AgentTaskRunner(_ =>
        {
            var dir = ClaudeCodeAccounts.ConfigDirectory();
            accountsUsed.Add(dir);
            return new AgentProcess(dir is null
                ? new[] { ResultLine(Limit, error: true) }
                : new[] { ResultLine("Done on the work account.", error: false) });
        });
        var events = new List<AgentTaskEvent>();
        var launch = new AgentTaskLaunch("do it", _root, "sonnet", null, null, AgentTaskRunner.DefaultAllowedTools, null);

        var finished = await runner.RunAsync(launch, events.Add, CancellationToken.None);

        Assert.False(finished.IsError);
        Assert.Equal("Done on the work account.", finished.Result);
        Assert.Equal(2, accountsUsed.Count);
        Assert.DoesNotContain(events, e => e is AgentTaskEvent.Finished { IsError: true }); // the limit never reached the user
    }

    // ---- adding an account ----

    [Fact]
    public async Task SignIn_AddsTheAccount_WithItsOwnFolderAndTheUsersMcpServers()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".claude.json"),
            """{"oauthAccount":{"emailAddress":"secret"},"mcpServers":{"blender":{"command":"uvx","args":["blender-mcp"]}}}""");
        var store = NewStore();
        string? loginFolder = null;
        var signIn = new ClaudeAccountSignIn(store,
            status: (dir, _) => Task.FromResult(dir is null
                ? new ClaudeCodeAccounts.AuthStatus(true, "me@example.com", "max")
                : new ClaudeCodeAccounts.AuthStatus(true, "work@example.com", "pro")),
            login: (dir, _) => { loginFolder = dir; return Task.CompletedTask; },
            readEnvironment: name => name == "USERPROFILE" ? home : null);

        var result = await signIn.AddAsync();

        Assert.Equal("work@example.com", result.Account!.Email);
        Assert.Equal(loginFolder, result.Account.ConfigDirectory);
        Assert.StartsWith(store.AccountsDirectory, loginFolder);
        var seeded = File.ReadAllText(Path.Combine(loginFolder!, ".claude.json"));
        Assert.Contains("blender-mcp", seeded);
        Assert.DoesNotContain("secret", seeded); // only the server list is copied, never the sign-in

        await signIn.RefreshAsync();
        Assert.Equal("me@example.com", store.Accounts[0].Email);
    }

    [Theory]
    [InlineData(false, null, "didn't finish")]
    [InlineData(true, "me@example.com", "already in the list")]
    public async Task SignIn_KeepsNothing_WhenItFailsOrIsTheSameAccount(bool loggedIn, string? email, string message)
    {
        var store = NewStore();
        store.Describe(ClaudeAccount.DefaultId, "me@example.com", null);
        string? folder = null;
        var signIn = new ClaudeAccountSignIn(store,
            status: (_, _) => Task.FromResult(new ClaudeCodeAccounts.AuthStatus(loggedIn, email, null)),
            login: (dir, _) => { folder = dir; return Task.CompletedTask; },
            readEnvironment: _ => null);

        var result = await signIn.AddAsync();

        Assert.Null(result.Account);
        Assert.Contains(message, result.Message);
        Assert.Single(store.Accounts);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void AuthStatus_ReadsTheCliJson()
    {
        var status = ClaudeCodeAccounts.ParseStatus("""{"loggedIn":true,"authMethod":"claude.ai","email":"me@example.com","subscriptionType":"max"}""");
        Assert.Equal(new ClaudeCodeAccounts.AuthStatus(true, "me@example.com", "max"), status);
        Assert.False(ClaudeCodeAccounts.ParseStatus("not json").LoggedIn);
    }
}
