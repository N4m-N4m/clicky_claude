using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Clicky.Capture;

namespace Clicky.Api;

/// <summary>What a Claude Code process is started with.</summary>
public sealed record ClaudeCodeLaunch(
    string Model,
    string SystemPrompt,
    string Effort,
    string WorkingDirectory,
    string? ConfigDirectory = null); // the Claude account (CLAUDE_CONFIG_DIR); null = the default sign-in

/// <summary>
/// One running <c>claude -p</c> process speaking stream-json over stdin/stdout.
/// Kept behind an interface so tests can feed recorded output.
/// </summary>
public interface IClaudeCodeProcess : IDisposable
{
    Task WriteLineAsync(string line, CancellationToken ct);
    Task<string?> ReadLineAsync(CancellationToken ct);
    string StandardErrorTail { get; }
}

/// <summary>
/// Streams answers through the locally installed Claude Code CLI, so turns run
/// on the user's Claude subscription (Pro/Max sign-in owned by Claude Code)
/// instead of an API key.
///
/// Each turn runs in a fresh <c>claude -p</c> process that was started ahead of
/// time (a "spare"), so a turn costs well under a second of overhead. The turn
/// gets the conversation history as text plus only the current screenshots, so
/// old screenshots never pile up in the model's context. After the turn the
/// process is closed and a new spare is started for the next turn.
/// </summary>
public sealed class ClaudeCodeClient : ILlmClient, IUsageSource, IAsyncDisposable, IDisposable
{
    public const string DefaultModel = "sonnet";

    private readonly string _model;
    private readonly string _effort;
    private readonly string _workingDirectory;
    private readonly Func<ClaudeCodeLaunch, IClaudeCodeProcess> _startProcess;
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly object _spareLock = new();
    private readonly UsageCounter _usage = new();

    /// <summary>Tokens and cost of every answer this client got, as Claude Code reported them.</summary>
    public TurnUsage Used => _usage.Total;
    private (ClaudeCodeLaunch Launch, IClaudeCodeProcess Process)? _spare;
    private bool _disposed;

    public ClaudeCodeClient(
        string model = DefaultModel,
        string effort = "low",
        string? workingDirectory = null,
        Func<ClaudeCodeLaunch, IClaudeCodeProcess>? startProcess = null,
        string? warmUpSystemPrompt = null)
    {
        _model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model;
        _effort = string.IsNullOrWhiteSpace(effort) ? "low" : effort;
        _workingDirectory = workingDirectory ?? DefaultWorkingDirectory();
        _startProcess = startProcess ?? ClaudeCodeCliProcess.Start;

        if (warmUpSystemPrompt is not null)
            StartSpare(LaunchFor(warmUpSystemPrompt));
    }

    /// <summary>
    /// A dedicated folder so the chat process does not pick up a project's
    /// CLAUDE.md or settings from wherever Clicky happens to run.
    /// </summary>
    public static string DefaultWorkingDirectory()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Clicky",
            "claude-chat");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public async IAsyncEnumerable<string> SendAsync(
        IReadOnlyList<Message> history,
        IReadOnlyList<CapturedScreen> screens,
        string systemPrompt,
        string userText,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _turnLock.WaitAsync(ct).ConfigureAwait(false);

        IClaudeCodeProcess? process = null;
        try
        {
            // One attempt per account: when the account in use hits its usage limit before
            // answering, the next account takes over and the same request is sent again.
            for (var attempt = 0; ; attempt++)
            {
                var launch = LaunchFor(systemPrompt);
                process = TakeSpare(launch) ?? _startProcess(launch);
                await process.WriteLineAsync(BuildUserMessageLine(history, screens, userText), ct)
                    .ConfigureAwait(false);

                // Start the next turn's process while this one streams.
                StartSpare(launch);

                var answered = false;
                var retry = false;
                while (true)
                {
                    var line = await process.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                    {
                        throw new InvalidOperationException(
                            "Claude Code exited before finishing the answer. " +
                            "Check that `claude` is installed and signed in (run `claude` then /login). " +
                            process.StandardErrorTail);
                    }

                    var evt = ParseEvent(line);
                    if (evt.TextDelta is not null)
                    {
                        answered = true;
                        yield return evt.TextDelta;
                    }
                    if (evt.IsResult)
                    {
                        _usage.Add(evt.Usage);
                        if (evt.ErrorMessage is not null)
                        {
                            retry = !answered && attempt < ClaudeCodeAccounts.MaxSwitchesPerRequest &&
                                    ClaudeCodeAccounts.IsUsageLimit(evt.ErrorMessage) &&
                                    ClaudeCodeAccounts.SwitchAfterLimit(evt.ErrorMessage);
                            if (!retry) throw new InvalidOperationException($"Claude Code error: {evt.ErrorMessage}");
                        }
                        break;
                    }
                }

                process.Dispose();
                process = null;
                if (!retry) break;
            }
        }
        finally
        {
            process?.Dispose();
            _turnLock.Release();
        }
    }

    private ClaudeCodeLaunch LaunchFor(string systemPrompt) =>
        new(_model, systemPrompt, _effort, _workingDirectory, ClaudeCodeAccounts.ConfigDirectory());

    private IClaudeCodeProcess? TakeSpare(ClaudeCodeLaunch launch)
    {
        lock (_spareLock)
        {
            if (_spare is not { } spare) return null;
            _spare = null;
            if (spare.Launch == launch) return spare.Process;
            spare.Process.Dispose(); // started with another prompt or model
            return null;
        }
    }

    private void StartSpare(ClaudeCodeLaunch launch)
    {
        if (_disposed) return;
        try
        {
            var process = _startProcess(launch);
            lock (_spareLock)
            {
                _spare?.Process.Dispose();
                _spare = (launch, process);
            }
        }
        catch
        {
            // A missing CLI surfaces on the next real turn with a clear error.
        }
    }

    /// <summary>Builds one stream-json user message: history text, screens, then the request.</summary>
    internal static string BuildUserMessageLine(
        IReadOnlyList<Message> history,
        IReadOnlyList<CapturedScreen> screens,
        string userText)
    {
        var content = new List<object>();

        if (history.Count > 0)
        {
            var sb = new StringBuilder("earlier in this conversation (most recent last):\n");
            foreach (var turn in history)
            {
                sb.Append("user: ").AppendLine(turn.UserText);
                sb.Append("you: ").AppendLine(turn.AssistantText);
            }
            content.Add(new { type = "text", text = sb.ToString() });
        }

        foreach (var screen in screens)
        {
            content.Add(new
            {
                type = "image",
                source = new
                {
                    type = "base64",
                    media_type = AnthropicDirectClient.DetectImageMediaType(screen.ImageBytes),
                    data = Convert.ToBase64String(screen.ImageBytes)
                }
            });
            content.Add(new { type = "text", text = screen.Label });
        }

        content.Add(new { type = "text", text = userText });

        return JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content }
        });
    }

    internal readonly record struct StreamEvent(string? TextDelta, bool IsResult, string? ErrorMessage, TurnUsage? Usage = null);

    /// <summary>Reads one stream-json output line. Only text deltas and the final result matter.</summary>
    internal static StreamEvent ParseEvent(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return default;

            switch (typeProp.GetString())
            {
                case "stream_event":
                    if (root.TryGetProperty("event", out var evt) &&
                        evt.TryGetProperty("type", out var evtType) &&
                        evtType.GetString() == "content_block_delta" &&
                        evt.TryGetProperty("delta", out var delta) &&
                        delta.TryGetProperty("type", out var deltaType) &&
                        deltaType.GetString() == "text_delta" &&
                        delta.TryGetProperty("text", out var text))
                    {
                        return new StreamEvent(text.GetString(), false, null);
                    }
                    return default;

                case "result":
                    var isError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
                    string? message = null;
                    if (isError)
                    {
                        message = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String
                            ? r.GetString()
                            : root.TryGetProperty("subtype", out var st) ? st.GetString() : "unknown error";
                    }
                    return new StreamEvent(null, true, message ?? (isError ? "unknown error" : null), TurnUsage.FromClaudeResult(root));
            }
        }
        catch (JsonException)
        {
            // Non-JSON noise on stdout is ignored.
        }
        return default;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_spareLock)
        {
            _spare?.Process.Dispose();
            _spare = null;
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Starts the real <c>claude</c> executable.</summary>
public sealed class ClaudeCodeCliProcess : IClaudeCodeProcess
{
    private readonly Process _process;
    private readonly string? _tempFile;
    private readonly StringBuilder _stderr = new();

    private ClaudeCodeCliProcess(Process process, string? tempFile)
    {
        _process = process;
        _tempFile = tempFile;
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderr)
            {
                _stderr.AppendLine(e.Data);
                if (_stderr.Length > 4000) _stderr.Remove(0, _stderr.Length - 4000);
            }
        };
        _process.BeginErrorReadLine();
    }

    internal static readonly string[] InheritedSessionVariables =
    {
        "CLAUDECODE", "CLAUDE_PID", "CLAUDE_EFFORT", "CLAUDE_AGENT_SDK_VERSION",
        "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_SESSION_ID", "CLAUDE_CODE_ENTRYPOINT",
        "CLAUDE_CODE_SESSION_ATTENDED", "CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_MESSAGING_TOKEN",
        "CLAUDE_CODE_EMIT_SESSION_STATE_EVENTS", "CLAUDE_CODE_CHILD_NOTES_DIR", "CLAUDE_CODE_ARTIFACT",
    };

    /// <summary>
    /// The executable: <c>CLICKY_CLAUDE_PATH</c> if set, otherwise <c>claude</c> on PATH, otherwise
    /// where Claude Code's installers put it. Clicky starts from a shortcut or the startup entry, so
    /// its PATH lacks folders only a shell profile adds (the native installer's
    /// <c>%USERPROFILE%\.local\bin</c> often isn't on the Windows PATH at all).
    /// </summary>
    public static string ExecutablePath =>
        Environment.GetEnvironmentVariable("CLICKY_CLAUDE_PATH") is { Length: > 0 } path
            ? path
            : FindExecutable() ?? "claude";

    internal static string? FindExecutable()
    {
        var folders = new List<string>();
        // The PATH saved now, not just the one inherited at start: an install made while
        // Clicky runs is found without restarting it.
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            var value = Environment.GetEnvironmentVariable("PATH", target);
            if (string.IsNullOrEmpty(value)) continue;
            folders.AddRange(value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        folders.Add(Path.Combine(home, ".local", "bin"));                    // native installer
        folders.Add(Path.Combine(roaming, "npm"));                           // npm install -g
        folders.Add(Path.Combine(local, "Microsoft", "WinGet", "Links"));    // winget
        folders.Add(Path.Combine(home, "scoop", "shims"));                   // scoop

        foreach (var folder in folders)
        {
            foreach (var name in new[] { "claude.exe", "claude.cmd" })
            {
                try
                {
                    var candidate = Path.Combine(Environment.ExpandEnvironmentVariables(folder.Trim('"')), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { } // a malformed PATH entry
            }
        }
        return null;
    }

    /// <summary>The arguments for a one-turn chat process with no tools.</summary>
    public static IReadOnlyList<string> BuildArguments(ClaudeCodeLaunch launch, string systemPromptFile) => new[]
    {
        "-p",
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
        "--include-partial-messages",
        "--model", launch.Model,
        "--effort", launch.Effort,
        "--tools", "",
        "--system-prompt-file", systemPromptFile,
        "--no-session-persistence",
        // Skip user-level hooks and plugins: they slow every turn and the chat
        // process needs none of them. Sign-in is read regardless. Never use
        // --bare: it ignores the subscription sign-in.
        "--setting-sources", "project",
    };

    public static IClaudeCodeProcess Start(ClaudeCodeLaunch launch)
    {
        var promptFile = Path.Combine(Path.GetTempPath(), $"clicky-claude-prompt-{Guid.NewGuid():N}.txt");
        File.WriteAllText(promptFile, launch.SystemPrompt, new UTF8Encoding(false));
        return StartProcess(BuildArguments(launch, promptFile), launch.WorkingDirectory, promptFile, launch.ConfigDirectory);
    }

    /// <summary>Starts an agent task process (see <see cref="AgentTaskRunner"/>).</summary>
    public static IClaudeCodeProcess StartAgent(AgentTaskLaunch launch)
    {
        Directory.CreateDirectory(launch.WorkingDirectory);
        var process = (ClaudeCodeCliProcess)StartProcess(AgentTaskRunner.BuildArguments(launch), launch.WorkingDirectory,
            tempFile: null, ClaudeCodeAccounts.ConfigDirectory());
        // -p with a prompt argument still waits for stdin to close.
        process._process.StandardInput.Close();
        return process;
    }

    private static IClaudeCodeProcess StartProcess(IReadOnlyList<string> arguments, string workingDirectory, string? tempFile,
        string? configDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
        ApplyEnvironment(psi, configDirectory);

        try
        {
            var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Could not start Claude Code.");
            return new ClaudeCodeCliProcess(process, tempFile);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            TryDelete(tempFile);
            throw new InvalidOperationException(
                "Claude Code (`claude`) was not found. Install it from https://claude.com/claude-code " +
                "and sign in, or set CLICKY_CLAUDE_PATH.", ex);
        }
    }

    /// <summary>
    /// The environment every <c>claude</c> process gets: no API key (it would bill that key
    /// instead of the subscription), none of a parent Claude Code session's markers, and the
    /// chosen account's config folder when one is set.
    /// </summary>
    internal static void ApplyEnvironment(ProcessStartInfo psi, string? configDirectory)
    {
        psi.Environment.Remove("ANTHROPIC_API_KEY");
        psi.Environment.Remove("ANTHROPIC_AUTH_TOKEN");

        // When Clicky itself was started from inside a Claude Code session,
        // don't let its processes attach to that session (messaging socket,
        // child-session markers). CLAUDE_CONFIG_DIR stays unless an account
        // is chosen: it locates the sign-in.
        foreach (var name in InheritedSessionVariables)
            psi.Environment.Remove(name);

        if (!string.IsNullOrEmpty(configDirectory))
            psi.Environment["CLAUDE_CONFIG_DIR"] = configDirectory;
    }

    public string StandardErrorTail
    {
        get { lock (_stderr) return _stderr.ToString().Trim(); }
    }

    public async Task WriteLineAsync(string line, CancellationToken ct)
    {
        await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct) =>
        await _process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Already gone.
        }
        _process.Dispose();
        TryDelete(_tempFile);
    }

    private static void TryDelete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); } catch { }
    }
}
