using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Clicky.Api;

/// <summary>How one agent task is started.</summary>
public sealed record AgentTaskLaunch(
    string Prompt,
    string WorkingDirectory,
    string Model,
    string? AgentName,
    string? McpConfigPath,
    IReadOnlyList<string> AllowedTools,
    string? PermissionPromptTool,
    string? AppendSystemPrompt = null,
    IReadOnlyList<string>? AddDirectories = null);

/// <summary>Something that happened while an agent task ran.</summary>
public abstract record AgentTaskEvent
{
    /// <summary>The agent is using a tool (human-readable, e.g. "Looking at your screen").</summary>
    public sealed record Step(string Description) : AgentTaskEvent;

    /// <summary>Text the agent wrote between steps.</summary>
    public sealed record Note(string Text) : AgentTaskEvent;

    /// <summary>The task ended. <see cref="IsError"/> covers failures and refusals.</summary>
    public sealed record Finished(string Result, bool IsError, int Turns, TimeSpan Duration, int PermissionDenials,
        TurnUsage? Usage = null) : AgentTaskEvent;
}

/// <summary>
/// Runs one multi-step task in its own <c>claude -p</c> process (the user's
/// Claude subscription via Claude Code), with Clicky's MCP tools, the user's
/// Claude Code setup (connectors, skills, agents) and a permission prompt
/// that routes risky tool use to Clicky's Allow/Deny window.
/// </summary>
public sealed class AgentTaskRunner
{
    /// <summary>Tools an agent may use without asking: reading, searching, looking.</summary>
    public static readonly IReadOnlyList<string> DefaultAllowedTools = new[]
    {
        "mcp__clicky__look",
        "mcp__clicky__point",
        // act asks the user itself for every action that needs it, so it must
        // not also go through the permission prompt (that would ask twice).
        "mcp__clicky__act",
        // Reading open apps through UI Automation; control asks for itself like act.
        "mcp__clicky__windows",
        "mcp__clicky__inspect",
        "mcp__clicky__control",
        // Shows the agent's plan in Clicky for the user to start; it is the approval itself,
        // so it must not wait on the permission prompt (which waits on an approved plan).
        "mcp__clicky__plan",
        "Read", "Glob", "Grep", "WebSearch", "WebFetch", "TodoWrite",
    };

    public const string DefaultPermissionPromptTool = "mcp__clicky__approve";

    private readonly Func<AgentTaskLaunch, IClaudeCodeProcess> _start;

    public AgentTaskRunner(Func<AgentTaskLaunch, IClaudeCodeProcess>? start = null)
    {
        _start = start ?? ClaudeCodeCliProcess.StartAgent;
    }

    /// <summary>
    /// Runs the task to completion, reporting events as they happen. Cancelling
    /// <paramref name="ct"/> stops the agent (its process tree is killed).
    /// </summary>
    public async Task<AgentTaskEvent.Finished> RunAsync(
        AgentTaskLaunch launch,
        Action<AgentTaskEvent> onEvent,
        CancellationToken ct)
    {
        var started = Stopwatch.StartNew();
        var process = _start(launch);
        using var registration = ct.Register(() => process.Dispose());
        var worked = false;
        var switches = 0;
        try
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await process.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }

                if (line is null)
                {
                    ct.ThrowIfCancellationRequested();
                    var failed = new AgentTaskEvent.Finished(
                        "Claude Code stopped before finishing. " + process.StandardErrorTail,
                        IsError: true, Turns: 0, started.Elapsed, PermissionDenials: 0);
                    onEvent(failed);
                    return failed;
                }

                foreach (var evt in ParseLine(line))
                {
                    // The account hit its usage limit before doing anything: start over on the next one
                    // (break reads the new process from its first line).
                    if (evt is AgentTaskEvent.Finished { IsError: true } limited && !worked &&
                        switches < ClaudeCodeAccounts.MaxSwitchesPerRequest &&
                        ClaudeCodeAccounts.IsUsageLimit(limited.Result) && ClaudeCodeAccounts.SwitchAfterLimit(limited.Result))
                    {
                        switches++;
                        process.Dispose();
                        process = _start(launch);
                        break;
                    }
                    if (evt is AgentTaskEvent.Step) worked = true;
                    onEvent(evt);
                    if (evt is AgentTaskEvent.Finished finished)
                        return finished;
                }
            }
        }
        finally
        {
            process.Dispose();
        }
    }

    /// <summary>Turns one stream-json line into zero or more events.</summary>
    internal static IEnumerable<AgentTaskEvent> ParseLine(string line)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { yield break; }

        using (doc)
        {
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;

            if (type == "assistant" &&
                root.TryGetProperty("message", out var message) &&
                message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    var blockType = block.TryGetProperty("type", out var bt) ? bt.GetString() : null;
                    if (blockType == "tool_use")
                    {
                        var name = block.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        var input = block.TryGetProperty("input", out var i) ? i : default;
                        yield return new AgentTaskEvent.Step(DescribeTool(name, input));
                    }
                    else if (blockType == "text" &&
                             block.TryGetProperty("text", out var text) &&
                             !string.IsNullOrWhiteSpace(text.GetString()))
                    {
                        yield return new AgentTaskEvent.Note(text.GetString()!.Trim());
                    }
                }
            }
            else if (type == "result")
            {
                var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
                var result = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String
                    ? r.GetString() ?? ""
                    : root.TryGetProperty("subtype", out var st) ? $"stopped: {st.GetString()}" : "";
                var turns = root.TryGetProperty("num_turns", out var nt) && nt.TryGetInt32(out var tn) ? tn : 0;
                var ms = root.TryGetProperty("duration_ms", out var d) && d.TryGetInt64(out var dm) ? dm : 0;
                var denials = root.TryGetProperty("permission_denials", out var pd) && pd.ValueKind == JsonValueKind.Array
                    ? pd.GetArrayLength()
                    : 0;
                var usage = TurnUsage.FromClaudeResult(root);
                yield return new AgentTaskEvent.Finished(result.Trim(), isError, turns, TimeSpan.FromMilliseconds(ms), denials, usage);
            }
        }
    }

    /// <summary>A short, plain description of a tool call for the progress line.</summary>
    private static string Sentence(string text)
    {
        var t = Clip(text.Trim().TrimEnd('.'), 90);
        return t.Length == 0 ? t : char.ToUpperInvariant(t[0]) + t[1..];
    }

    private static string FirstWord(string command)
    {
        var c = command.Trim();
        if (c.Length == 0) return "a command";
        var space = c.IndexOfAny(new[] { ' ', '\n', '|' });
        return "`" + (space < 0 ? c : c[..space]) + "`";
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    internal static string DescribeTool(string name, JsonElement input)
    {
        string Field(string key) =>
            input.ValueKind == JsonValueKind.Object && input.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        return name switch
        {
            "mcp__clicky__look" => "Looking at your screen",
            "mcp__clicky__point" => "Pointing at " + (Field("label") is { Length: > 0 } l ? l : "something"),
            "mcp__clicky__act" => $"Asking to {Field("action_type")} {Field("target")}".TrimEnd(),
            "mcp__clicky__windows" => "Checking which apps are open",
            "mcp__clicky__inspect" => "Reading " + (Field("window") is { Length: > 0 } w ? w : "an app"),
            "mcp__clicky__control" => Field("action") == "read" ? "Reading a control" : $"Asking to {Field("action")} a control",
            "WebSearch" => $"Searching the web for “{Field("query")}”",
            "WebFetch" => $"Reading {Field("url")}",
            "Read" => $"Reading {Path.GetFileName(Field("file_path"))}",
            "Glob" or "Grep" => "Searching files",
            // Claude Code asks for a short description with each command: it says what the command is for.
            "Bash" or "PowerShell" => Field("description") is { Length: > 0 } what
                ? Sentence(what)
                : "Running " + Clip(FirstWord(Field("command")), 40),
            "Write" or "Edit" => $"Editing {Path.GetFileName(Field("file_path"))}",
            "TodoWrite" => "Planning the steps",
            _ when name.StartsWith("mcp__", StringComparison.Ordinal) => $"Using {name.Split("__").Last().Replace('_', ' ')}",
            _ => $"Using {name}",
        };
    }

    /// <summary>The CLI arguments. The prompt goes first: some flags take several values.</summary>
    public static IReadOnlyList<string> BuildArguments(AgentTaskLaunch launch)
    {
        var args = new List<string>
        {
            "-p", launch.Prompt,
            "--output-format", "stream-json",
            "--verbose",
            "--model", launch.Model,
        };
        if (!string.IsNullOrWhiteSpace(launch.AgentName))
            args.AddRange(new[] { "--agent", launch.AgentName! });
        if (!string.IsNullOrWhiteSpace(launch.McpConfigPath))
            args.AddRange(new[] { "--mcp-config", launch.McpConfigPath! });
        if (!string.IsNullOrWhiteSpace(launch.PermissionPromptTool))
            args.AddRange(new[] { "--permission-prompt-tool", launch.PermissionPromptTool! });
        if (!string.IsNullOrWhiteSpace(launch.AppendSystemPrompt))
            args.AddRange(new[] { "--append-system-prompt", launch.AppendSystemPrompt! });
        if (launch.AllowedTools.Count > 0)
            args.AddRange(new[] { "--allowedTools", string.Join(",", launch.AllowedTools) });
        // Folders outside the working folder the agent may read (an app's add-ons, its config).
        foreach (var dir in launch.AddDirectories ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                args.AddRange(new[] { "--add-dir", dir });
        return args;
    }
}
