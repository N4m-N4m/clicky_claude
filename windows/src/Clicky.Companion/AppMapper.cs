using System.IO;
using Clicky.Api;

namespace Clicky.Companion;

/// <summary>
/// Clicky's notes about each app, one Markdown file per app under
/// <c>%APPDATA%\Clicky\knowledge\apps</c>: part of the knowledge every prompt reads,
/// and what a guide's planner is given before it plans.
/// </summary>
public sealed class AppProfiles
{
    public AppProfiles(string? root = null) => Root = root ?? Path.Combine(KnowledgeContextProvider.KnowledgeRoot, "apps");

    public string Root { get; }

    public string PathFor(string app)
    {
        var safe = string.Concat(app.Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'));
        return Path.Combine(Root, (safe.Length == 0 ? "app" : safe) + ".md");
    }

    public string? Read(string app)
    {
        var path = PathFor(app);
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
    }

    public void Save(string app, string markdown)
    {
        Directory.CreateDirectory(Root);
        var path = PathFor(app);
        File.WriteAllText(path + ".tmp", markdown.Trim() + Environment.NewLine);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>
/// The first time a guide runs in an app, an agent studies the app (without
/// changing anything) and writes Clicky's notes on it: how it can be driven
/// (MCP server, command line, scripting, UI Automation), what its menus and
/// panels are called, and where it shows state and history. Later guides and
/// questions read those notes instead of working from pixels alone.
/// </summary>
public sealed class AppMapper
{
    /// <summary>Mapping is a one-time cost, but a guide shouldn't wait on it forever.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromMinutes(4);

    /// <summary>Read-only tools: looking at windows and the web, never clicking or typing.</summary>
    public static readonly IReadOnlyList<string> AllowedTools = new[]
    {
        "mcp__clicky__look", "mcp__clicky__windows", "mcp__clicky__inspect",
        "Read", "Glob", "Grep", "WebSearch", "WebFetch",
        "Bash(where:*)", "Bash(reg query:*)", "Bash(ls:*)",
    };

    private readonly AgentTaskRunner _runner;
    private readonly AgentWorkspace _workspace;
    private readonly Func<string> _model;
    private readonly AppProfiles _profiles;
    private readonly HashSet<string> _failedThisRun = new(StringComparer.OrdinalIgnoreCase);

    public AppMapper(AgentTaskRunner runner, AgentWorkspace workspace, Func<string> model, AppProfiles? profiles = null)
    {
        _runner = runner;
        _workspace = workspace;
        _model = model;
        _profiles = profiles ?? new AppProfiles();
    }

    public AppProfiles Profiles => _profiles;

    public static string BuildPrompt(string app, string windowTitle) => $$"""
        map the app "{{app}}" (its window in front is titled "{{windowTitle}}") so clicky can guide the user
        through it and automate it later. look, don't touch: never click, type or change anything in the
        app or on disk. use the windows and inspect tools on its window, look at the screen, check the
        configured mcp servers and the web.

        find out:
        - what it is and its version, and where it is installed.
        - how it can be driven without the mouse, best first: an mcp server for it (configured or one
          that exists), a command line or headless mode, scripting (com automation, extendscript or uxp,
          python, macros), and how much of it ui automation exposes (which menus, panels and dialogs have
          names).
        - its main menus, the panels and tools a beginner needs, and what the app calls them.
        - where it shows state and history: undo history, history panel, status bar, title bar, selection
          indicators, so a guide can tell whether a step worked.
        - pitfalls: modes, things that look clickable but aren't, common dialogs.

        reply with only the notes, as markdown under 70 lines, starting with "# {{app}}". plain facts, no
        preamble, nothing about this task.
        """;

    /// <summary>
    /// Clicky's notes on <paramref name="app"/>; maps it first when there are none
    /// (status reports progress). Null when mapping failed or timed out: the guide
    /// then goes ahead without notes, and the next run tries again.
    /// </summary>
    public async Task<string?> NotesForAsync(string app, string windowTitle, Action<string> status, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(app) || app == "?") return null;
        if (_profiles.Read(app)?.Trim() is { Length: > 0 } known) return known;
        lock (_failedThisRun) if (_failedThisRun.Contains(app)) return null;

        status($"Getting to know {app} first: once per app, before its first guide");
        DebugLog.Write($"[MAP] start app={app}");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeLimit);
        var mcp = _workspace.Prepare();
        var launch = new AgentTaskLaunch(
            Prompt: BuildPrompt(app, windowTitle),
            WorkingDirectory: _workspace.Root,
            Model: _model(),
            AgentName: null,
            McpConfigPath: mcp,
            AllowedTools: AllowedTools,
            PermissionPromptTool: _workspace.McpScriptPath is null ? null : AgentTaskRunner.DefaultPermissionPromptTool,
            AppendSystemPrompt: _workspace.SystemPromptAddition());

        try
        {
            var finished = await _runner.RunAsync(launch, evt =>
            {
                if (evt is AgentTaskEvent.Step step) status($"Getting to know {app} first: {step.Description}");
            }, limit.Token).ConfigureAwait(false);

            var notes = finished.Result?.Trim() ?? "";
            var start = notes.IndexOf('#');
            if (finished.IsError || start < 0)
            {
                DebugLog.Write($"[MAP] failed app={app} error={finished.IsError} chars={notes.Length}");
                lock (_failedThisRun) _failedThisRun.Add(app);
                return null;
            }

            notes = notes[start..].Trim();
            _profiles.Save(app, notes);
            DebugLog.Write($"[MAP] saved app={app} chars={notes.Length} seconds={finished.Duration.TotalSeconds:0}");
            return notes;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            DebugLog.Write($"[MAP] timed out app={app}");
            lock (_failedThisRun) _failedThisRun.Add(app);
            return null;
        }
    }
}
