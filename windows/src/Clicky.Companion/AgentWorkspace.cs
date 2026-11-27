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
    public string AgentsDirectory => Path.Combine(Root, ".claude", "agents");
    public string McpConfigPath => Path.Combine(Root, "clicky.mcp.json");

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

        McpScriptPath = FindMcpScript();
        if (McpScriptPath is null)
        {
            DebugLog.Write("[AGENT] clicky_mcp.py not found; agents run without Clicky's screen tools (set CLICKY_MCP_SCRIPT)");
            return null;
        }

        var python = _readEnvironment("CLICKY_PYTHON") is { Length: > 0 } p ? p : "python";
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["clicky"] = new { command = python, args = new[] { McpScriptPath } },
            },
        };
        File.WriteAllText(McpConfigPath, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return McpConfigPath;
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
        - To see or use their screen, use the clicky tools: `look` first, `point` to show
          something, `act` to click/type/open. `act` asks the user to allow each action and
          refuses passwords, payments, purchases and deleting; when it is blocked or denied,
          tell the user what to do themselves instead of trying another way.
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
            You operate the user's Windows desktop through the clicky tools.

            1. `look` to see the current screen before every decision.
            2. Do one small step at a time with `act` (always give a short reason), then `look` again to check it worked.
            3. Use `point` when the user only needs to be shown where something is.
            4. Stop and report if something unexpected appears (a dialog, a login, an error).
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
