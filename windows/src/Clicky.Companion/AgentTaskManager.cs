using System.IO;
using Clicky.Api;

namespace Clicky.Companion;

public enum AgentTaskStatus { Running, Done, Failed, Stopped }

/// <summary>One task the user handed to an agent.</summary>
public sealed class AgentTaskRecord
{
    internal AgentTaskRecord(string prompt, string? agent)
    {
        Prompt = prompt;
        Agent = agent;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string Prompt { get; }
    public string? Agent { get; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public AgentTaskStatus Status { get; internal set; } = AgentTaskStatus.Running;
    public List<string> Steps { get; } = new();
    public string? Result { get; internal set; }
    public TimeSpan Duration { get; internal set; }

    /// <summary>What the task's model calls used, once it has finished.</summary>
    public TurnUsage? Usage { get; internal set; }

    /// <summary>The saved Markdown result, once the task has finished.</summary>
    public string? ResultPath { get; internal set; }
    internal CancellationTokenSource Cancel { get; } = new();

    /// <summary>"@research: what's new in .NET 10" style title.</summary>
    public string Title => (Agent is null ? "" : "@" + Agent + ": ") + Prompt;
}

/// <summary>
/// Starts agent tasks ("Do" mode, voice "task …", --task) and reports their
/// progress to the view model. Several tasks may run at once; the view shows
/// the most recently started one.
/// </summary>
public sealed class AgentTaskManager : IDisposable
{
    private readonly AgentTaskRunner _runner;
    private readonly AgentWorkspace _workspace;
    private readonly CompanionViewModel _viewModel;
    private readonly Action<Action> _onUi;
    private readonly Func<string> _model;
    private readonly List<AgentTaskRecord> _tasks = new();
    private string? _mcpConfigPath;
    private bool _prepared;

    /// <param name="onUi">Runs an action on the UI thread (view model updates).</param>
    /// <param name="model">The model for agent tasks, read when each task starts.</param>
    public AgentTaskManager(AgentTaskRunner runner, AgentWorkspace workspace, CompanionViewModel viewModel,
        Action<Action> onUi, Func<string> model)
    {
        _runner = runner;
        _workspace = workspace;
        _viewModel = viewModel;
        _onUi = onUi;
        _model = model;
    }

    /// <summary>Raised when a task ends (done, failed or stopped).</summary>
    public event Action<AgentTaskRecord>? TaskFinished;

    public IReadOnlyList<AgentTaskRecord> Tasks
    {
        get { lock (_tasks) return _tasks.ToList(); }
    }

    public bool AnyRunning => Tasks.Any(t => t.Status == AgentTaskStatus.Running);

    /// <summary>The task currently shown (the last one started), if any.</summary>
    public AgentTaskRecord? Current => Tasks.LastOrDefault();

    /// <summary>
    /// Starts a task. "@agent-name …" picks one of the saved agents. With
    /// <paramref name="requirePlan"/> (the user started it and is there), the agent must show
    /// its plan in Clicky and have it started before it changes anything.
    /// </summary>
    public AgentTaskRecord Start(string text, bool requirePlan = false)
    {
        if (!_prepared)
        {
            _mcpConfigPath = _workspace.Prepare();
            _prepared = true;
        }

        var (agent, prompt) = _workspace.ParseAgentPrefix(text);
        var task = new AgentTaskRecord(prompt, agent);
        lock (_tasks) _tasks.Add(task);
        var planned = requirePlan && _mcpConfigPath is not null && File.Exists(_workspace.PlanMcpConfigPath);
        DebugLog.Write($"[AGENT] start id={task.Id} agent={agent ?? "-"} chars={prompt.Length} plan={(planned ? "required" : "no")}");

        _onUi(() =>
        {
            _viewModel.LastPromptText = task.Title;
            _viewModel.ResponseText = null;
            _viewModel.AgentProgressText = "Starting…";
            _viewModel.IsAgentRunning = true;
        });

        var launch = new AgentTaskLaunch(
            Prompt: prompt,
            WorkingDirectory: _workspace.Root,
            Model: _model(),
            AgentName: agent,
            McpConfigPath: planned ? _workspace.PlanMcpConfigPath : _mcpConfigPath,
            AllowedTools: AgentTaskRunner.DefaultAllowedTools,
            // The permission prompt is answered by Clicky's own MCP server.
            PermissionPromptTool: _workspace.McpScriptPath is null ? null : AgentTaskRunner.DefaultPermissionPromptTool,
            AppendSystemPrompt: planned
                ? _workspace.SystemPromptAddition(planned: true) + Environment.NewLine + AgentWorkspace.PlanFirstPrompt
                : _workspace.SystemPromptAddition());

        _ = Task.Run(() => RunAsync(task, launch));
        return task;
    }

    private async Task RunAsync(AgentTaskRecord task, AgentTaskLaunch launch)
    {
        try
        {
            var finished = await _runner.RunAsync(launch, evt => OnEvent(task, evt), task.Cancel.Token).ConfigureAwait(false);
            task.Status = finished.IsError ? AgentTaskStatus.Failed : AgentTaskStatus.Done;
            task.Result = finished.Result;
            if (finished.PermissionDenials > 0)
                task.Result += $"\n\n({finished.PermissionDenials} step(s) were not allowed.)";
            task.Duration = finished.Duration;
            task.Usage = finished.Usage;
        }
        catch (OperationCanceledException)
        {
            task.Status = AgentTaskStatus.Stopped;
            task.Result = "Stopped.";
        }
        catch (Exception ex)
        {
            task.Status = AgentTaskStatus.Failed;
            task.Result = ex.Message;
            DebugLog.Write("[AGENT] task failed", ex);
        }

        DebugLog.Write($"[AGENT] end id={task.Id} status={task.Status} steps={task.Steps.Count} duration={task.Duration.TotalSeconds:0.0}s");
        SaveResult(task);
        _onUi(() =>
        {
            if (Current == task)
            {
                _viewModel.ResponseText = task.Result;
                _viewModel.AgentProgressText = null;
            }
            _viewModel.IsAgentRunning = AnyRunning;
        });
        TaskFinished?.Invoke(task);
    }

    /// <summary>Writes results\yyyy-MM-dd-HHmm-agent-id.md. Never throws.</summary>
    private void SaveResult(AgentTaskRecord task)
    {
        try
        {
            Directory.CreateDirectory(_workspace.ResultsDirectory);
            var name = $"{task.StartedAt:yyyy-MM-dd-HHmm}-{task.Agent ?? "task"}-{task.Id}.md";
            var body = new System.Text.StringBuilder()
                .AppendLine($"# {task.Title}")
                .AppendLine()
                .AppendLine($"{task.StartedAt:yyyy-MM-dd HH:mm} · {task.Status} · {task.Duration.TotalSeconds:0}s")
                .AppendLine()
                .AppendLine(task.Result ?? "");
            if (task.Steps.Count > 0)
            {
                body.AppendLine().AppendLine("## Steps");
                foreach (var step in task.Steps) body.AppendLine("- " + step);
            }
            task.ResultPath = Path.Combine(_workspace.ResultsDirectory, name);
            File.WriteAllText(task.ResultPath, body.ToString(), new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            DebugLog.Write("[AGENT] could not save result", ex);
        }
    }

    private void OnEvent(AgentTaskRecord task, AgentTaskEvent evt)
    {
        switch (evt)
        {
            case AgentTaskEvent.Step step:
                task.Steps.Add(step.Description);
                if (Current == task)
                    _onUi(() => _viewModel.AgentProgressText = $"{step.Description}…");
                break;
            case AgentTaskEvent.Note note when Current == task:
                // Show the agent's latest words while it works; the result replaces them.
                _onUi(() => _viewModel.ResponseText = note.Text);
                break;
        }
    }

    /// <summary>Stops every running task.</summary>
    public int StopAll()
    {
        var running = Tasks.Where(t => t.Status == AgentTaskStatus.Running).ToList();
        foreach (var task in running) task.Cancel.Cancel();
        return running.Count;
    }

    public void Dispose() => StopAll();
}
