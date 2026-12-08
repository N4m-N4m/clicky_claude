using System.IO;
using System.Text;
using System.Text.Json;

namespace Clicky.Companion;

/// <summary>
/// The folder agent tasks run in: <c>%APPDATA%\Clicky\agent</c>. It holds the
/// agents' instructions (CLAUDE.md), the starter agents
/// (.claude/agents/*.md, editable, never overwritten) and the generated MCP
/// config that gives agents Clicky's look/point/act tools.
/// </summary>
public sealed class AgentWorkspace
{
    public AgentWorkspace(string? root = null, Func<string, string?>? readEnvironment = null, string? searchFrom = null)
    {
        Root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "agent");
        _readEnvironment = readEnvironment ?? Environment.GetEnvironmentVariable;
        _searchFrom = searchFrom ?? AppContext.BaseDirectory;
    }

    private readonly Func<string, string?> _readEnvironment;
    private readonly string _searchFrom;

    public string Root { get; }

    /// <summary>The user's skills tasks may use (set by the app from Settings); null = none.</summary>
    public Func<IReadOnlyList<ClaudeSkill>>? EnabledSkills { get; set; }

    /// <summary>Whether a task names the skills it wants in its plan and waits for approval (Settings).</summary>
    public Func<bool>? AskBeforeUsingSkills { get; set; }

    private IReadOnlyList<ClaudeSkill> Skills()
    {
        try { return EnabledSkills?.Invoke() ?? Array.Empty<ClaudeSkill>(); }
        catch (Exception ex) { DebugLog.Write("[SKILLS] could not list skills", ex); return Array.Empty<ClaudeSkill>(); }
    }
    public string AgentsDirectory => Path.Combine(Root, ".claude", "agents");
    public string McpConfigPath => Path.Combine(Root, "clicky.mcp.json");

    /// <summary>
    /// The same servers, with Clicky's set to require an approved plan
    /// (<c>CLICKY_REQUIRE_PLAN=1</c>): for tasks the user started and is there to approve.
    /// </summary>
    public string PlanMcpConfigPath => Path.Combine(Root, "clicky.plan.mcp.json");

    /// <summary>Told to agents whose Clicky server requires a plan before acting.</summary>
    public const string PlanFirstPrompt = """
        Before you change anything (act, control, Bash, writing files, an app's MCP tool that changes
        something), call clicky `plan` once: a one-line summary of the task, the numbered steps you will
        take in plain words, and its size ("small: a few clicks", "medium: about 10 steps", "large: many
        files"), plus `skills`: the user's skills (listed below, when there are any) the task would use.
        Look around first with look, windows and inspect so the plan is concrete. Wait for its
        answer: when the user doesn't start it, stop and say what you would have done. If the work turns
        out to need much more than the approved plan, call plan again with the new steps.
        """;

    /// <summary>One Markdown file per finished task, so scheduled results can be read later.</summary>
    public string ResultsDirectory => Path.Combine(Root, "results");

    /// <summary>The Clicky MCP server script, or null when it can't be found.</summary>
    public string? McpScriptPath { get; private set; }

    /// <summary>Creates missing files and refreshes the MCP config. Returns the MCP config path, or null without Clicky tools.</summary>
    public string? Prepare()
    {
        Directory.CreateDirectory(AgentsDirectory);
        WriteIfMissing(Path.Combine(Root, "CLAUDE.md"), ClaudeMd);
        foreach (var (name, body) in StarterAgents)
            WriteIfMissing(Path.Combine(AgentsDirectory, name + ".md"), body);
        if (EnabledSkills is not null)
            ClaudeSkills.Link(Root, Skills());

        var servers = new Dictionary<string, object>();
        McpScriptPath = FindMcpScript();
        if (McpScriptPath is null)
        {
            DebugLog.Write("[AGENT] clicky_mcp.py not found; agents run without Clicky's screen tools (set CLICKY_MCP_SCRIPT)");
        }
        else
        {
            var python = _readEnvironment("CLICKY_PYTHON") is { Length: > 0 } p ? p : "python";
            servers["clicky"] = new { command = python, args = new[] { McpScriptPath } };
        }

        // Claude Code already loads the user's own MCP servers (claude mcp add).
        // Servers set up only in the Claude desktop app are added here, so an
        // agent can use every MCP the user has, not just the Claude Code ones.
        var claudeCodeServers = ClaudeCodeServerNames();
        var desktop = DesktopAppServers()
            .Where(s => !servers.ContainsKey(s.Name) && !claudeCodeServers.Contains(s.Name))
            .ToList();
        foreach (var (name, definition) in desktop)
            servers[name] = definition;
        McpServerNames = claudeCodeServers.Concat(desktop.Select(s => s.Name))
            .Where(n => n != "clicky").Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();
        if (desktop.Count > 0)
            DebugLog.Write($"[AGENT] added Claude desktop MCP servers: {string.Join(", ", desktop.Select(s => s.Name))}");

        if (servers.Count == 0) return null;
        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(McpConfigPath, JsonSerializer.Serialize(new { mcpServers = servers }, options), new UTF8Encoding(false));
        if (servers.TryGetValue("clicky", out var clicky) && clicky is not JsonElement)
        {
            var python = _readEnvironment("CLICKY_PYTHON") is { Length: > 0 } py ? py : "python";
            var planned = new Dictionary<string, object>(servers)
            {
                ["clicky"] = new { command = python, args = new[] { McpScriptPath! }, env = new Dictionary<string, string> { ["CLICKY_REQUIRE_PLAN"] = "1" } },
            };
            File.WriteAllText(PlanMcpConfigPath, JsonSerializer.Serialize(new { mcpServers = planned }, options), new UTF8Encoding(false));
        }
        return McpConfigPath;
    }

    /// <summary>The user's MCP servers an agent can use besides Clicky's own (set by <see cref="Prepare"/>).</summary>
    public IReadOnlyList<string> McpServerNames { get; private set; } = Array.Empty<string>();

    /// <summary>
    /// Added to every agent's system prompt (Clicky owns this; CLAUDE.md stays the
    /// user's). Tells the agent which route to take into an app, best first, and which of the
    /// user's skills it has. <paramref name="planned"/>: the task shows a plan first, so skills
    /// are named there and used only when approved (when Settings say to ask).
    /// </summary>
    public string SystemPromptAddition(bool planned = false)
    {
        var skills = ClaudeSkills.PromptFor(Skills(), askFirst: planned && AskBeforeUsingSkills?.Invoke() != false);
        return RoutesPrompt() + (skills.Length > 0 ? Environment.NewLine + skills : "");
    }

    private string RoutesPrompt()
    {
        var servers = McpServerNames.Count > 0
            ? "The user's MCP servers available to you: " + string.Join(", ", McpServerNames) + "."
            : "No MCP servers besides Clicky's are set up.";
        return $"""
            Working with the user's apps — pick the first route that can do the job:
            1. The app's MCP server, when one is available (e.g. a Blender, Figma, Chrome or ComfyUI server).
               It is the most reliable route. {servers}
            2. The app headless, through its command line or files (e.g. `blender --background --python`,
               `soffice --headless --convert-to`, an app's CLI or API). Bash asks the user first; prefer
               working on copies and say what you ran.
            3. The open app through UI Automation, in the background: clicky `windows` to find it,
               `inspect` to read its controls, values and state, `control` to press, fill, toggle or select
               them. This never moves the mouse or takes the keyboard, so the user can keep working.
               Use `inspect` with a query to stay short, and inspect again after each change.
            4. The screen as a last resort: `look`, then `act` to click and type. This takes over the
               mouse and keyboard, so use it only when the app draws its own UI and exposes nothing to
               `inspect` (games, Blender's viewport, canvases).
            Use the open apps to inspect things too: reading a value, a list or a dialog with `inspect` or
            `control read` is cheaper and more exact than a screenshot.
            Clicky keeps a folder per app in {AppProfiles.DefaultRoot} (overview.md: how to drive it, what
            things are called, where it shows state; guides.md: what worked and what didn't before; and the
            user's own notes): when a folder there is named after the app, Read its files first.
            """;
    }

    /// <summary>Names in Claude Code's user-level config (only the mcpServers keys are read).</summary>
    private HashSet<string> ClaudeCodeServerNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directory = _readEnvironment("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : _readEnvironment("USERPROFILE");
        if (string.IsNullOrEmpty(directory)) return names;
        foreach (var server in ReadMcpServers(Path.Combine(directory, ".claude.json")))
            names.Add(server.Name);
        return names;
    }

    private IEnumerable<(string Name, JsonElement Definition)> DesktopAppServers() =>
        _readEnvironment("APPDATA") is { Length: > 0 } appData
            ? ReadMcpServers(Path.Combine(appData, "Claude", "claude_desktop_config.json"))
            : Enumerable.Empty<(string, JsonElement)>();

    /// <summary>The mcpServers object of a config file; empty when missing or unreadable. Never throws.</summary>
    internal static IReadOnlyList<(string Name, JsonElement Definition)> ReadMcpServers(string path)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<(string, JsonElement)>();
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Object)
                return Array.Empty<(string, JsonElement)>();
            return servers.EnumerateObject()
                .Where(s => s.Value.ValueKind == JsonValueKind.Object &&
                            (s.Value.TryGetProperty("command", out _) || s.Value.TryGetProperty("url", out _)) &&
                            !(s.Value.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True))
                .Select(s => (s.Name, s.Value.Clone()))
                .ToList();
        }
        catch (Exception ex)
        {
            DebugLog.Write($"[AGENT] could not read MCP servers from {Path.GetFileName(path)}", ex);
            return Array.Empty<(string, JsonElement)>();
        }
    }

    /// <summary>Names of the agents in .claude/agents (for @name in the prompt box).</summary>
    public IReadOnlyList<string> AgentNames() =>
        Directory.Exists(AgentsDirectory)
            ? Directory.GetFiles(AgentsDirectory, "*.md").Select(f => Path.GetFileNameWithoutExtension(f)!).OrderBy(n => n).ToList()
            : Array.Empty<string>();

    /// <summary>
    /// Splits "@daily-brief what's on today" into ("daily-brief", "what's on today").
    /// Text without a known @agent prefix is returned unchanged with no agent.
    /// </summary>
    public (string? Agent, string Prompt) ParseAgentPrefix(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('@')) return (null, trimmed);
        var space = trimmed.IndexOfAny(new[] { ' ', '\n' });
        var name = space < 0 ? trimmed[1..] : trimmed[1..space];
        var rest = space < 0 ? "" : trimmed[(space + 1)..].Trim();
        if (!AgentNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return (null, trimmed);
        return (name, rest.Length > 0 ? rest : "do your job");
    }

    private string? FindMcpScript()
    {
        if (_readEnvironment("CLICKY_MCP_SCRIPT") is { Length: > 0 } configured)
            return File.Exists(configured) ? configured : null;

        // Running from the repo (bin/Release/...): walk up to hermes-clicky-plugin.
        for (var dir = new DirectoryInfo(_searchFrom); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "hermes-clicky-plugin", "clicky_mcp.py");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static void WriteIfMissing(string path, string content)
    {
        if (File.Exists(path)) return;
        File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
    }

    internal const string ClaudeMd = """
        # Clicky agent tasks

        You are running a task the user handed to Clicky, their desktop companion on Windows.
        They are busy with something else and will read your final message later, so:

        - Finish the task on your own when you can. Ask nothing back unless you truly cannot continue.
        - Your final message is what the user sees: start with the outcome in one or two sentences,
          then only the details they need. No preamble, no recap of the steps you took.
        - To work in their apps, prefer the app's MCP server, then its command line, then the
          clicky `windows` / `inspect` / `control` tools (UI Automation in the background), and
          only then `look` + `act` on the screen. `point` shows the user where something is.
          `act` and `control` ask the user to allow each action and refuse passwords, payments,
          purchases and deleting; when one is blocked or denied, tell the user what to do
          themselves instead of trying another way.
        - Never send, post, buy, delete or change anything outside this folder unless the task
          says so explicitly. Prefer drafts.
        - Notes the user keeps for Clicky are in ../knowledge (read them when they could help).

        Edit this file to change how every Clicky agent behaves.
        """;

    internal static readonly (string Name, string Body)[] StarterAgents =
    {
        ("desktop-operator", """
            ---
            name: desktop-operator
            description: Does a task in the user's desktop apps by looking at the screen and clicking/typing through Clicky.
            ---
            You operate the user's Windows desktop apps.

            1. If the app has an MCP server or a command line that can do the job, use that.
            2. Otherwise `windows` to find the app and `inspect` (with a query) to read its controls.
               Change them one small step at a time with `control` (always give a short reason), then
               `inspect` again to check it worked. This runs in the background.
            3. Only when `inspect` shows nothing useful, `look` at the screen and use `act`, then `look` again.
            4. Use `point` when the user only needs to be shown where something is.
            5. Stop and report if something unexpected appears (a dialog, a login, an error).
            End with what you did and anything the user still has to do.
            """),
        ("research", """
            ---
            name: research
            description: Researches a question on the web and returns a short, sourced answer.
            ---
            Research the user's question with WebSearch and WebFetch. Prefer primary sources and recent
            information; check dates. Answer in at most ten lines: the answer first, then the key facts,
            then 2-5 source links. Say clearly when sources disagree or the answer is uncertain.
            """),
        ("daily-brief", """
            ---
            name: daily-brief
            description: Builds a short brief of the user's day from their calendar and email connectors.
            ---
            Build the user's brief for today. If calendar and email tools (claude.ai connectors such as
            Google Calendar and Gmail) are available, use them read-only:
            - today's meetings with times, and anything that needs preparation;
            - unread email from real people that needs a reply or decision (skip newsletters);
            - deadlines in the next two days.
            If a source isn't connected, say which one in one line. Keep the whole brief under 15 lines.
            Never send, accept, decline or archive anything.
            """),
        ("inbox-triage", """
            ---
            name: inbox-triage
            description: Sorts unread email into reply / read / ignore and drafts replies (never sends).
            ---
            Using the email connector (read-only, plus creating drafts if available), go through unread mail:
            - Reply needed: one line each, and create a draft reply in the user's voice (short, plain).
            - Worth reading: one line each.
            - Ignore: just the count.
            Never send, archive or delete. If no email connector is available, say so and stop.
            """),
    };
}
