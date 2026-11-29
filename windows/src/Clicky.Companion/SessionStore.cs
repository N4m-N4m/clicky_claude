using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clicky.Companion;

/// <summary>How a turn was asked: a question, a step-by-step guide, or a task for an agent.</summary>
public enum SessionTurnMode { Ask, Guide, Do }

/// <summary>One exchange in a session: what the user asked and what came back.</summary>
public sealed record SessionTurn(
    DateTimeOffset At,
    SessionTurnMode Mode,
    string Prompt,
    string? Reply,
    string? Error = null);

/// <summary>A conversation with Clicky, kept on disk so it can be reopened and continued.</summary>
public sealed class ChatSession
{
    public string Id { get; init; } = "";
    public DateTimeOffset Started { get; init; }
    public DateTimeOffset Updated { get; set; }
    public string Title { get; set; } = "";
    public List<SessionTurn> Turns { get; init; } = new();
}

/// <summary>What the sidebar lists for a session.</summary>
public sealed record SessionSummary(string Id, string Title, DateTimeOffset Updated, int TurnCount)
{
    /// <summary>"Today", "Yesterday", "Previous 7 days" or "Older", relative to <paramref name="now"/>.</summary>
    public string DayGroup(DateTimeOffset now) => SessionStore.DayGroup(Updated, now);
}

/// <summary>
/// Saves Clicky's conversations as one JSON file per session under
/// <c>%APPDATA%\Clicky\sessions</c>. There is always at most one current
/// session; the first turn recorded without one starts it, so an empty
/// "New chat" never leaves an empty file behind.
/// </summary>
public sealed class SessionStore
{
    /// <summary>Titles are the first question, cut at a word near this many characters.</summary>
    public const int TitleLength = 60;

    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _root;
    private readonly Func<DateTimeOffset> _now;

    public SessionStore(string? root = null, Func<DateTimeOffset>? now = null)
    {
        _root = root ?? DefaultRoot;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "sessions");

    /// <summary>The session new turns go into; null right after "New chat" until something is asked.</summary>
    public ChatSession? Current { get; private set; }

    /// <summary>Raised after the list or the current session changed (on the caller's thread).</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when a different session becomes current (new chat or reopened one).</summary>
    public event EventHandler? CurrentSwitched;

    /// <summary>Every saved session, most recently used first.</summary>
    public IReadOnlyList<SessionSummary> List()
    {
        if (!Directory.Exists(_root)) return Array.Empty<SessionSummary>();

        var list = new List<SessionSummary>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            var session = TryRead(file);
            if (session is not null)
                list.Add(new SessionSummary(session.Id, session.Title, session.Updated, session.Turns.Count));
        }
        return list.OrderByDescending(s => s.Updated).ToList();
    }

    public ChatSession? Load(string id)
    {
        var path = PathFor(id);
        return File.Exists(path) ? TryRead(path) : null;
    }

    /// <summary>Starts a fresh conversation; nothing is written until its first turn.</summary>
    public void StartNew()
    {
        Current = null;
        CurrentSwitched?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Makes a saved session current, so the next question continues it.</summary>
    public bool Open(string id)
    {
        var session = Load(id);
        if (session is null) return false;
        Current = session;
        CurrentSwitched?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Adds a turn to the current session (starting one if needed) and saves it.</summary>
    public ChatSession Record(SessionTurn turn)
    {
        if (string.IsNullOrWhiteSpace(turn.Prompt))
            throw new ArgumentException("A turn needs the prompt it answered.", nameof(turn));

        var now = _now();
        if (Current is null)
        {
            Current = new ChatSession
            {
                Id = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..6],
                Started = now,
                Title = MakeTitle(turn.Prompt),
            };
        }

        Current.Turns.Add(turn);
        Current.Updated = now;
        Save(Current);
        Changed?.Invoke(this, EventArgs.Empty);
        return Current;
    }

    public void Delete(string id)
    {
        var path = PathFor(id);
        if (File.Exists(path)) File.Delete(path);
        if (Current?.Id == id)
        {
            Current = null;
            CurrentSwitched?.Invoke(this, EventArgs.Empty);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>One line, at most <see cref="TitleLength"/> characters, cut at a word.</summary>
    public static string MakeTitle(string prompt)
    {
        var line = string.Join(' ', prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= TitleLength) return line;
        var cut = line.LastIndexOf(' ', TitleLength);
        return (cut > TitleLength / 2 ? line[..cut] : line[..TitleLength]).TrimEnd(',', '.', ';', ':') + "…";
    }

    public static string DayGroup(DateTimeOffset when, DateTimeOffset now)
    {
        var days = (now.Date - when.ToOffset(now.Offset).Date).TotalDays;
        return days switch
        {
            <= 0 => "Today",
            <= 1 => "Yesterday",
            <= 7 => "Previous 7 days",
            _ => "Older",
        };
    }

    private string PathFor(string id)
    {
        // Ids come from this store, but never let one escape the folder.
        var safe = string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c == '-'));
        return Path.Combine(_root, safe + ".json");
    }

    private void Save(ChatSession session)
    {
        Directory.CreateDirectory(_root);
        var path = PathFor(session.Id);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(session, s_json));
        File.Move(temp, path, overwrite: true);
    }

    private static ChatSession? TryRead(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(path), s_json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null; // a damaged file shouldn't hide the others
        }
    }
}

/// <summary>
/// Writes finished turns from the view model into the <see cref="SessionStore"/>:
/// a question when Clicky returns to idle after thinking, a task when the agent stops.
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    private readonly CompanionViewModel _viewModel;
    private readonly SessionStore _store;
    private bool _askRunning;
    private bool _taskRunning;

    public SessionRecorder(CompanionViewModel viewModel, SessionStore store)
    {
        _viewModel = viewModel;
        _store = store;
        _viewModel.PropertyChanged += OnChanged;
    }

    private void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CompanionViewModel.VoiceState):
                if (_viewModel.VoiceState == VoiceState.Processing)
                {
                    _askRunning = true;
                }
                else if (_viewModel.VoiceState == VoiceState.Idle && _askRunning)
                {
                    _askRunning = false;
                    Record(SessionTurnMode.Ask);
                }
                break;

            case nameof(CompanionViewModel.IsAgentRunning):
                if (_viewModel.IsAgentRunning)
                {
                    _taskRunning = true;
                }
                else if (_taskRunning)
                {
                    _taskRunning = false;
                    Record(SessionTurnMode.Do);
                }
                break;
        }
    }

    private void Record(SessionTurnMode mode)
    {
        var prompt = _viewModel.LastPromptText;
        if (string.IsNullOrWhiteSpace(prompt)) return; // nothing was heard
        try
        {
            _store.Record(new SessionTurn(DateTimeOffset.Now, mode, prompt.Trim(),
                _viewModel.ResponseText?.Trim(), _viewModel.LastError));
        }
        catch (IOException)
        {
            // Saving history must never break a turn.
        }
    }

    public void Dispose() => _viewModel.PropertyChanged -= OnChanged;
}
