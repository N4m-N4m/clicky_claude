using System.Text.Json;
using Clicky.Api;
using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

public class AgentTaskTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "clicky-agent-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class ScriptedProcess : IClaudeCodeProcess
    {
        private readonly Queue<string> _lines;
        private readonly TaskCompletionSource? _holdOpen;
        public bool Disposed { get; private set; }

        public ScriptedProcess(IEnumerable<string> lines, TaskCompletionSource? holdOpen = null)
        {
            _lines = new Queue<string>(lines);
            _holdOpen = holdOpen;
        }

        public Task WriteLineAsync(string line, CancellationToken ct) => Task.CompletedTask;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            if (_lines.Count > 0) return _lines.Dequeue();
            if (_holdOpen is not null) await _holdOpen.Task.WaitAsync(ct);
            return null;
        }

        public string StandardErrorTail => "boom";
        public void Dispose() => Disposed = true;
    }

    // Shapes recorded from a real `claude -p --output-format stream-json --verbose` run.
    private static readonly string[] RecordedRun =
    {
        """{"type":"system","subtype":"init","session_id":"s"}""",
        """{"type":"assistant","message":{"content":[{"type":"thinking","thinking":""}]}}""",
        """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"mcp__clicky__look","input":{}}]}}""",
        """{"type":"user","message":{"content":[{"type":"tool_result","content":"ok"}]}}""",
        """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"WebSearch","input":{"query":"lisbon weather"}}]}}""",
        """{"type":"assistant","message":{"content":[{"type":"text","text":"Checking the forecast now."}]}}""",
        """{"type":"result","subtype":"success","is_error":false,"result":"Sunny, 24°C.","num_turns":3,"duration_ms":4200,"permission_denials":[{"tool_name":"Bash"}]}""",
    };

    [Fact]
    public void ParseLine_TurnsToolUseIntoPlainSteps_AndReadsTheResult()
    {
        var events = RecordedRun.SelectMany(AgentTaskRunner.ParseLine).ToList();

        Assert.Equal(new AgentTaskEvent.Step("Looking at your screen"), events[0]);
        Assert.Equal(new AgentTaskEvent.Step("Searching the web for “lisbon weather”"), events[1]);
        Assert.Equal(new AgentTaskEvent.Note("Checking the forecast now."), events[2]);
        var finished = Assert.IsType<AgentTaskEvent.Finished>(events[3]);
        Assert.Equal("Sunny, 24°C.", finished.Result);
        Assert.False(finished.IsError);
        Assert.Equal(3, finished.Turns);
        Assert.Equal(1, finished.PermissionDenials);
    }

    [Fact]
    public void BuildArguments_PutsPromptFirst_AndRoutesPermissionsToClicky()
    {
        var args = AgentTaskRunner.BuildArguments(new AgentTaskLaunch(
            "summarize my day", "C:\\a", "opus", "daily-brief", "C:\\a\\clicky.mcp.json",
            AgentTaskRunner.DefaultAllowedTools, AgentTaskRunner.DefaultPermissionPromptTool)).ToList();

        Assert.Equal(new[] { "-p", "summarize my day" }, args.Take(2));
        Assert.Equal("daily-brief", args[args.IndexOf("--agent") + 1]);
        Assert.Equal("mcp__clicky__approve", args[args.IndexOf("--permission-prompt-tool") + 1]);
        var allowed = args[args.IndexOf("--allowedTools") + 1].Split(',');
        Assert.Contains("mcp__clicky__look", allowed);
        Assert.DoesNotContain("Bash", allowed);
        Assert.DoesNotContain("Write", allowed);
        Assert.DoesNotContain("--bare", args);
    }

    [Fact]
    public async Task Manager_RunsTask_ShowsProgressAndResult_AndRaisesFinished()
    {
        AgentTaskLaunch? launched = null;
        var runner = new AgentTaskRunner(l => { launched = l; return new ScriptedProcess(RecordedRun); });
        var vm = new CompanionViewModel();
        var workspace = new AgentWorkspace(_root, _ => null, searchFrom: _root);
        using var manager = new AgentTaskManager(runner, workspace, vm, a => a(), () => "sonnet");
        var finished = new TaskCompletionSource<AgentTaskRecord>();
        manager.TaskFinished += t => finished.TrySetResult(t);

        manager.Start("@research what's the weather in Lisbon");
        var task = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AgentTaskStatus.Done, task.Status);
        Assert.Equal("research", task.Agent);
        Assert.Equal("what's the weather in Lisbon", launched!.Prompt);
        Assert.Equal("research", launched.AgentName);
        Assert.Equal("sonnet", launched.Model);
        Assert.Null(launched.McpConfigPath); // script not found from a temp folder
        Assert.Null(launched.PermissionPromptTool); // nothing to answer prompts without Clicky's MCP server
        Assert.Equal(2, task.Steps.Count);
        Assert.StartsWith("Sunny, 24°C.", vm.ResponseText);
        Assert.Contains("1 step(s) were not allowed", vm.ResponseText);
        Assert.Equal("@research: what's the weather in Lisbon", vm.LastPromptText);
        Assert.False(vm.IsAgentRunning);
        Assert.Null(vm.AgentProgressText);

        // The result is saved for later reading (scheduled tasks).
        Assert.NotNull(task.ResultPath);
        Assert.StartsWith(Path.Combine(_root, "results"), task.ResultPath);
        Assert.Contains("-research-", Path.GetFileName(task.ResultPath));
        var saved = File.ReadAllText(task.ResultPath!);
        Assert.Contains("# @research: what's the weather in Lisbon", saved);
        Assert.Contains("Sunny, 24°C.", saved);
        Assert.Contains("- Looking at your screen", saved);
    }

    [Fact]
    public async Task Manager_StopAll_KillsRunningTask()
    {
        var hold = new TaskCompletionSource();
        ScriptedProcess? process = null;
        var runner = new AgentTaskRunner(_ => process = new ScriptedProcess(RecordedRun.Take(3), hold));
        var vm = new CompanionViewModel();
        using var manager = new AgentTaskManager(runner, new AgentWorkspace(_root, _ => null, _root), vm, a => a(), () => "opus");
        var finished = new TaskCompletionSource<AgentTaskRecord>();
        manager.TaskFinished += t => finished.TrySetResult(t);

        manager.Start("watch my screen forever");
        await WaitUntil(() => vm.AgentProgressText == "Looking at your screen…");
        Assert.True(vm.IsAgentRunning);

        Assert.Equal(1, manager.StopAll());
        var task = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AgentTaskStatus.Stopped, task.Status);
        Assert.True(process!.Disposed);
        Assert.False(vm.IsAgentRunning);
    }

    [Fact]
    public async Task Manager_ReportsFailure_WhenClaudeExitsEarly()
    {
        var runner = new AgentTaskRunner(_ => new ScriptedProcess(Array.Empty<string>()));
        var vm = new CompanionViewModel();
        using var manager = new AgentTaskManager(runner, new AgentWorkspace(_root, _ => null, _root), vm, a => a(), () => "opus");
        var finished = new TaskCompletionSource<AgentTaskRecord>();
        manager.TaskFinished += t => finished.TrySetResult(t);

        manager.Start("anything");
        var task = await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(AgentTaskStatus.Failed, task.Status);
        Assert.Contains("boom", task.Result);
    }

    [Fact]
    public void Workspace_CreatesStarterFiles_KeepsUserEdits_AndWritesMcpConfig()
    {
        var repo = Path.Combine(_root, "repo");
        var script = Path.Combine(repo, "hermes-clicky-plugin", "clicky_mcp.py");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, "# server");
        var bin = Path.Combine(repo, "windows", "bin");
        Directory.CreateDirectory(bin);

        var agentRoot = Path.Combine(_root, "agent");
        var workspace = new AgentWorkspace(agentRoot, name => name == "CLICKY_PYTHON" ? "C:\\Python\\python.exe" : null, bin);
        var config = workspace.Prepare();

        Assert.Equal(new[] { "daily-brief", "desktop-operator", "inbox-triage", "research" }, workspace.AgentNames());
        var researchMd = File.ReadAllText(Path.Combine(agentRoot, ".claude", "agents", "research.md"));
        Assert.StartsWith("---\nname: research\n", researchMd);
        using var doc = JsonDocument.Parse(File.ReadAllText(config!));
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("clicky");
        Assert.Equal("C:\\Python\\python.exe", server.GetProperty("command").GetString());
        Assert.Equal(script, server.GetProperty("args")[0].GetString());

        // User edits survive the next start.
        File.WriteAllText(Path.Combine(agentRoot, "CLAUDE.md"), "mine");
        workspace.Prepare();
        Assert.Equal("mine", File.ReadAllText(Path.Combine(agentRoot, "CLAUDE.md")));
    }

    [Fact]
    public void Workspace_ParsesAgentPrefix_OnlyForKnownAgents()
    {
        var workspace = new AgentWorkspace(_root, _ => null, _root);
        workspace.Prepare();

        Assert.Equal(("daily-brief", "what's on"), workspace.ParseAgentPrefix("@daily-brief what's on"));
        Assert.Equal(("research", "do your job"), workspace.ParseAgentPrefix("@research"));
        Assert.Equal(((string?)null, "@someone hello"), workspace.ParseAgentPrefix("@someone hello"));
        Assert.Equal(((string?)null, "plain task"), workspace.ParseAgentPrefix("  plain task "));
    }

    [Theory]
    [InlineData("task: summarize my unread email", true, "summarize my unread email")]
    [InlineData("Agent, research flights to Lisbon", true, "research flights to Lisbon")]
    [InlineData("Task. open notepad", true, "open notepad")]
    [InlineData("what task should I do next?", false, "")]
    [InlineData("tasks are hard", false, "")]
    [InlineData("task", false, "")]
    public void VoiceTaskRouter_RoutesOnlyLeadingTaskOrAgent(string transcript, bool routed, string expected)
    {
        Assert.Equal(routed, VoiceTaskRouter.TryExtractTask(transcript, out var task));
        Assert.Equal(expected, task);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }
}
