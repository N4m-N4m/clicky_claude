using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clicky.Companion;

/// <summary>One command sent to the running Clicky.</summary>
public sealed record ClickyCommand(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("text")] string? Text = null,
    [property: JsonPropertyName("speak")] bool Speak = false,
    [property: JsonPropertyName("detail")] string? Detail = null,
    [property: JsonPropertyName("skills")] IReadOnlyList<string>? Skills = null);

/// <summary>
/// The answer to a command: <see cref="Error"/> null means it worked. <see cref="Skills"/> is set
/// for an approved plan that named skills: the ones the user left ticked.
/// </summary>
public sealed record ClickyReply(string? Error, IReadOnlyList<string>? Skills = null)
{
    public static readonly ClickyReply Ok = new((string?)null);
}

/// <summary>
/// A local named pipe the running Clicky listens on, so a second launch
/// (<c>Clicky.App.exe --ask</c>, <c>--prompt "text"</c>), a launcher, a
/// Stream Deck button or a scheduled job can drive it. Only processes of the
/// same Windows user can connect (<see cref="PipeOptions.CurrentUserOnly"/>).
///
/// Wire format: one JSON <see cref="ClickyCommand"/> line per connection, one
/// JSON reply line <c>{"ok":true}</c> or <c>{"ok":false,"error":"..."}</c>.
/// </summary>
public sealed class ClickyCommandChannel : IDisposable
{
    public const string Ask = "ask";
    public const string Prompt = "prompt";
    public const string Task = "task";

    /// <summary>
    /// Ask the user to allow an action (Text = what, Detail = who/why). The
    /// reply is ok only when the user pressed Allow. Used by the Clicky MCP
    /// server before any desktop action, and by agent tool approvals.
    /// </summary>
    public const string Confirm = "confirm";

    /// <summary>
    /// Ask the user to approve an agent's plan before it changes anything (Text = the task in
    /// one line, Detail = the numbered steps, one per line, and its size). Ok only on Start.
    /// </summary>
    public const string Plan = "plan";

    /// <summary>Start drawing on / selecting parts of the screen.</summary>
    public const string Mark = "mark";

    /// <summary>Start a step-by-step guide (Text = what the user wants to learn to do).</summary>
    public const string Guide = "guide";

    private readonly string _pipeName;
    private readonly Func<ClickyCommand, Task<ClickyReply>> _handle;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    /// <param name="handle">Runs a command; returns null on success or an error message.</param>
    public ClickyCommandChannel(Func<ClickyCommand, Task<string?>> handle, string? pipeName = null)
        : this(async command => new ClickyReply(await handle(command).ConfigureAwait(false)), pipeName, replies: true)
    {
    }

    private ClickyCommandChannel(Func<ClickyCommand, Task<ClickyReply>> handle, string? pipeName, bool replies)
    {
        _handle = handle;
        _pipeName = pipeName ?? DefaultPipeName;
    }

    /// <summary>A channel whose replies can carry more than an error (a plan's approved skills).</summary>
    public static ClickyCommandChannel WithReplies(Func<ClickyCommand, Task<ClickyReply>> handle, string? pipeName = null) =>
        new(handle, pipeName, replies: true);

    public static string DefaultPipeName => $"ClickyCommands-{Environment.UserName}";

    public void Start() => _loop = System.Threading.Tasks.Task.Run(() => ListenAsync(_cts.Token));

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // Serve each connection on its own task: a confirmation can wait
                // minutes for the user and must not block other commands.
                var connected = server;
                server = null;
                _ = System.Threading.Tasks.Task.Run(() => ServeAsync(connected, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                DebugLog.Write("[CMD] command pipe error", ex);
                await System.Threading.Tasks.Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        using (server)
        {
            try
            {
                using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                ClickyReply reply;
                try
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    var command = line is null ? null : JsonSerializer.Deserialize<ClickyCommand>(line);
                    reply = command is null || string.IsNullOrWhiteSpace(command.Command)
                        ? new ClickyReply("empty command")
                        : await _handle(command).ConfigureAwait(false);
                }
                catch (JsonException ex)
                {
                    reply = new ClickyReply("invalid command: " + ex.Message);
                }

                var json = reply.Skills is null
                    ? JsonSerializer.Serialize(new { ok = reply.Error is null, error = reply.Error })
                    : JsonSerializer.Serialize(new { ok = reply.Error is null, error = reply.Error, skills = reply.Skills });
                await writer.WriteLineAsync(json).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // Client went away or Clicky is shutting down.
            }
        }
    }

    /// <summary>Sends a command to the running Clicky. Returns null on success, otherwise the error.</summary>
    public static async Task<string?> SendAsync(ClickyCommand command, string? pipeName = null, int timeoutMs = 3000)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName ?? DefaultPipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(timeoutMs).ConfigureAwait(false);
            using var reader = new StreamReader(client, new UTF8Encoding(false), leaveOpen: true);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(command)).ConfigureAwait(false);
            var reply = await reader.ReadLineAsync().ConfigureAwait(false);
            if (reply is null) return "no reply from Clicky";
            using var doc = JsonDocument.Parse(reply);
            return doc.RootElement.GetProperty("ok").GetBoolean()
                ? null
                : doc.RootElement.GetProperty("error").GetString();
        }
        catch (TimeoutException)
        {
            return "Clicky is not running";
        }
    }

    /// <summary>
    /// Reads command-line arguments: <c>--ask</c>, <c>--prompt "text" [--speak]</c>,
    /// <c>--task "text"</c>. Returns null when the arguments hold no command.
    /// </summary>
    public static ClickyCommand? ParseArgs(IReadOnlyList<string> args)
    {
        var speak = args.Contains("--speak");
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--ask":
                    return new ClickyCommand(Ask);
                case "--mark":
                    return new ClickyCommand(Mark);
                case "--prompt" when i + 1 < args.Count:
                    return new ClickyCommand(Prompt, args[i + 1], speak);
                case "--task" when i + 1 < args.Count:
                    return new ClickyCommand(Task, args[i + 1]);
                case "--guide" when i + 1 < args.Count:
                    return new ClickyCommand(Guide, args[i + 1], speak);
            }
        }
        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(1)); } catch { }
        _cts.Dispose();
    }
}
