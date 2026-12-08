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
    public void Workspace_AddsClaudeDesktopMcpServers_SkippingOnesClaudeCodeAlreadyLoads()
    {
        var appData = Path.Combine(_root, "appdata");
        var profile = Path.Combine(_root, "profile");
        Directory.CreateDirectory(Path.Combine(appData, "Claude"));
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(appData, "Claude", "claude_desktop_config.json"), """
            {"mcpServers": {
              "figma": {"command": "npx", "args": ["figma-mcp"], "env": {"X": "1"}},
              "blender": {"command": "uvx", "args": ["blender-mcp"]},
              "off": {"command": "x", "disabled": true},
              "broken": "nope"
            }}
            """);
        File.WriteAllText(Path.Combine(profile, ".claude.json"), """{"mcpServers": {"blender": {"command": "uvx"}}, "oauthAccount": {}}""");
        var env = new Dictionary<string, string> { ["APPDATA"] = appData, ["USERPROFILE"] = profile };
        var workspace = new AgentWorkspace(Path.Combine(_root, "agent"), n => env.GetValueOrDefault(n), _root);

        var config = workspace.Prepare();

        using var doc = JsonDocument.Parse(File.ReadAllText(config!));
        var servers = doc.RootElement.GetProperty("mcpServers");
        Assert.Equal(new[] { "figma" }, servers.EnumerateObject().Select(p => p.Name));
        Assert.Equal("figma-mcp", servers.GetProperty("figma").GetProperty("args")[0].GetString());
        Assert.Equal(new[] { "blender", "figma" }, workspace.McpServerNames);
        Assert.Contains("blender, figma", workspace.SystemPromptAddition());
        Assert.Null(workspace.McpScriptPath); // so no Clicky permission prompt tool either
    }

    [Fact]
    public void BuildArguments_AppendsClickyGuidance_AndAllowsBackgroundAppTools()
    {
        var args = AgentTaskRunner.BuildArguments(new AgentTaskLaunch(
            "rename the layer", "C:\\a", "opus", null, null,
            AgentTaskRunner.DefaultAllowedTools, null, "use inspect first")).ToList();

        Assert.Equal("use inspect first", args[args.IndexOf("--append-system-prompt") + 1]);
        var allowed = args[args.IndexOf("--allowedTools") + 1].Split(',');
        Assert.Contains("mcp__clicky__inspect", allowed);
        Assert.Contains("mcp__clicky__control", allowed);
    }

    [Theory]
    [InlineData("mcp__clicky__windows", "{}", "Checking which apps are open")]
    [InlineData("mcp__clicky__inspect", """{"window":"notepad"}""", "Reading notepad")]
    [InlineData("mcp__clicky__control", """{"action":"invoke"}""", "Asking to invoke a control")]
    [InlineData("mcp__clicky__control", """{"action":"read"}""", "Reading a control")]
    public void DescribeTool_NamesAppSteps(string name, string input, string expected)
    {
        using var doc = JsonDocument.Parse(input);
        Assert.Equal(expected, AgentTaskRunner.DescribeTool(name, doc.RootElement));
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

    // ---- mapping an app once ----

    private static string Result(string text, bool error = false) =>
        System.Text.Json.JsonSerializer.Serialize(new { type = "result", subtype = error ? "error" : "success", is_error = error, result = text, num_turns = 2, duration_ms = 9000 });

    [Fact]
    public async Task AppMapper_MapsAnAppOnce_ReadOnly_AndSavesItsNotes()
    {
        AgentTaskLaunch? launched = null;
        var runs = 0;
        var runner = new AgentTaskRunner(l =>
        {
            launched = l;
            runs++;
            return new ScriptedProcess(new[]
            {
                """{"type":"assistant","message":{"content":[{"type":"tool_use","name":"mcp__clicky__inspect","input":{}}]}}""",
                Result("Here are the notes.\n# InDesign\n- scripting: ExtendScript through COM (InDesign.Application)"),
            });
        });
        var profiles = new AppProfiles(Path.Combine(_root, "knowledge", "apps"));
        var mapper = new AppMapper(runner, new AgentWorkspace(_root, _ => null, searchFrom: _root), () => "sonnet", profiles);
        var statuses = new List<string>();

        var notes = await mapper.NotesForAsync("InDesign", "Poster1.indd @ 50%", statuses.Add, CancellationToken.None);

        Assert.StartsWith("# InDesign", notes); // the preamble before the notes is dropped
        Assert.Equal(notes!.Trim(), profiles.Read("InDesign")!.Trim());
        // The card's first line, then (AppMapper.Progress) the time taken and what was done before.
        Assert.Contains(statuses, s => s.StartsWith("Getting to know InDesign first: once per app, before its first guide\ntime 0:0"));
        Assert.Contains(statuses, s => s.StartsWith("Getting to know InDesign first: Reading an app\n"));
        Assert.DoesNotContain("mcp__clicky__act", launched!.AllowedTools);
        Assert.DoesNotContain("mcp__clicky__control", launched.AllowedTools);
        Assert.Contains("never click, type or change anything", launched.Prompt);

        // Known now: no second agent run.
        Assert.Equal(notes, await mapper.NotesForAsync("InDesign", "other", _ => { }, CancellationToken.None));
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task AppMapper_FailureLeavesNoNotes_AndIsNotRetriedInTheSameRun()
    {
        var runs = 0;
        var runner = new AgentTaskRunner(_ => { runs++; return new ScriptedProcess(new[] { Result("You've hit your 5-hour limit", error: true) }); });
        var profiles = new AppProfiles(Path.Combine(_root, "knowledge", "apps"));
        var mapper = new AppMapper(runner, new AgentWorkspace(_root, _ => null, searchFrom: _root), () => "sonnet", profiles);

        Assert.Null(await mapper.NotesForAsync("InDesign", "x", _ => { }, CancellationToken.None));
        Assert.Null(await mapper.NotesForAsync("InDesign", "x", _ => { }, CancellationToken.None));
        Assert.Equal(1, runs);
        Assert.Null(profiles.Read("InDesign"));
    }

    [Fact]
    public void AppProfiles_MovesOldNotesIntoAFolderPerApp_AndReadsTheWholeFolder()
    {
        var apps = Path.Combine(_root, "knowledge", "apps");
        Directory.CreateDirectory(apps);
        File.WriteAllText(Path.Combine(apps, "fusion360.md"), "# Fusion360\n- browser on the left");
        var profiles = new AppProfiles(apps);

        Assert.Equal("# Fusion360\n- browser on the left", profiles.Read("Fusion360"));
        Assert.True(File.Exists(Path.Combine(apps, "fusion360", AppProfiles.OverviewFile)));
        Assert.False(File.Exists(Path.Combine(apps, "fusion360.md")));

        File.WriteAllText(Path.Combine(apps, "fusion360", "my-shortcuts.md"), "- S opens the toolbox");
        var all = profiles.ReadAll("Fusion360")!;
        Assert.StartsWith("# Fusion360", all); // the overview leads
        Assert.Contains("--- my-shortcuts.md ---", all);
        Assert.Contains("S opens the toolbox", all);
    }

    [Fact]
    public void AppProfiles_RemembersHowGuidesWent_KeepingTheNewest()
    {
        var profiles = new AppProfiles(Path.Combine(_root, "apps"));
        var when = new DateTimeOffset(2026, 12, 3, 23, 34, 0, TimeSpan.Zero);
        profiles.AddGuide("Fusion360", "copy bodies to Salt_v5", false, new[] { "press Ctrl+C" },
            new[] { "step \"press Ctrl+V\": the user pressed Ctrl+V, and it wasn't done" }, when);

        var text = profiles.ReadAll("Fusion360")!;
        Assert.Contains("## copy bodies to Salt_v5 (2026-12-03, not finished)", text);
        Assert.Contains("what didn't work:", text);
        Assert.Contains("- press Ctrl+C", text);

        for (var i = 0; i < AppProfiles.GuidesKept + 5; i++)
            profiles.AddGuide("Fusion360", $"goal {i}", true, new[] { "step" }, null, when);
        var guides = File.ReadAllText(Path.Combine(profiles.FolderFor("Fusion360"), AppProfiles.GuidesFile));
        Assert.Equal(AppProfiles.GuidesKept, guides.Split("## ").Length - 1);
        Assert.DoesNotContain("copy bodies", guides); // the oldest went
        Assert.Contains($"goal {AppProfiles.GuidesKept + 4}", guides);
    }

    [Fact]
    public void Knowledge_SendsGeneralNotesAlways_AndOnlyTheAppInFrontsFolder()
    {
        var root = Path.Combine(_root, "knowledge");
        Directory.CreateDirectory(Path.Combine(root, "apps", "fusion360"));
        Directory.CreateDirectory(Path.Combine(root, "apps", "photoshop"));
        File.WriteAllText(Path.Combine(root, "course.md"), "general course notes");
        File.WriteAllText(Path.Combine(root, "apps", "fusion360", "overview.md"), "fusion notes");
        File.WriteAllText(Path.Combine(root, "apps", "photoshop", "overview.md"), "photoshop notes");

        var inFusion = KnowledgeContextProvider.ReadKnowledgeContext("Fusion360", root: root);
        Assert.Contains("general course notes", inFusion);
        Assert.Contains("fusion notes", inFusion);
        Assert.DoesNotContain("photoshop notes", inFusion);
        Assert.Contains("clicky also keeps notes on: photoshop", inFusion);

        var elsewhere = KnowledgeContextProvider.ReadKnowledgeContext("notepad", root: root);
        Assert.Contains("general course notes", elsewhere);
        Assert.DoesNotContain("fusion notes", elsewhere);

        var unscoped = KnowledgeContextProvider.ReadKnowledgeContext(null, scoped: false, root: root);
        Assert.Contains("photoshop notes", unscoped);
    }

    [Fact]
    public async Task Manager_TasksTheUserStarted_MustShowTheirPlanFirst_ScheduledOnesDoNot()
    {
        var script = Path.Combine(_root, "clicky_mcp.py");
        Directory.CreateDirectory(_root);
        File.WriteAllText(script, "");
        var launches = new List<AgentTaskLaunch>();
        var runner = new AgentTaskRunner(l => { lock (launches) launches.Add(l); return new ScriptedProcess(RecordedRun); });
        var workspace = new AgentWorkspace(Path.Combine(_root, "agent"), name => name == "CLICKY_MCP_SCRIPT" ? script : null, searchFrom: _root);
        using var manager = new AgentTaskManager(runner, workspace, new CompanionViewModel(), a => a(), () => "sonnet");
        var finished = new List<AgentTaskRecord>();
        var both = new TaskCompletionSource();
        manager.TaskFinished += t => { lock (finished) { finished.Add(t); if (finished.Count == 2) both.TrySetResult(); } };

        manager.Start("turn the logo into a vector", requirePlan: true);
        manager.Start("daily brief");
        await both.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var planned = launches.Single(l => l.Prompt == "turn the logo into a vector");
        var scheduled = launches.Single(l => l.Prompt == "daily brief");
        Assert.Equal(workspace.PlanMcpConfigPath, planned.McpConfigPath);
        Assert.Contains("call clicky `plan` once", planned.AppendSystemPrompt);
        Assert.Equal(workspace.McpConfigPath, scheduled.McpConfigPath);
        Assert.DoesNotContain("call clicky `plan`", scheduled.AppendSystemPrompt);

        using var config = JsonDocument.Parse(File.ReadAllText(workspace.PlanMcpConfigPath));
        Assert.Equal("1", config.RootElement.GetProperty("mcpServers").GetProperty("clicky").GetProperty("env").GetProperty("CLICKY_REQUIRE_PLAN").GetString());
        Assert.Contains("mcp__clicky__plan", AgentTaskRunner.DefaultAllowedTools); // never behind the gated permission prompt
    }

    [Fact]
    public void AgentsAreToldWhereAppNotesLive()
    {
        var workspace = new AgentWorkspace(_root, _ => null, searchFrom: _root);
        Assert.Contains(new AppProfiles().Root, workspace.SystemPromptAddition());
    }
}
