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
    string? Error = null,
    TurnDetails? Details = null,
    TurnRating? Rating = null,
    string? Feedback = null);

/// <summary>How the user rated a turn.</summary>
public enum TurnRating { Good, Bad }

/// <summary>
/// What happened during a turn, kept so a bad rating can be traced to its cause:
/// the app in front when it started, the steps taken (a guide's instructions, a
/// task's tool use), how it ended and how long it took. A guide also keeps its
/// whole plan and goal, so it can be shown in full and replayed, and what
/// didn't work along the way (<see cref="Problems"/>). <see cref="Usage"/> is what the
/// turn's model calls used; a guide splits it into its planner's thinking
/// (<see cref="PlanningUsage"/>) and the fast model's step checks (<see cref="CheckingUsage"/>).
/// </summary>
public sealed record TurnDetails(
    string? App = null,
    IReadOnlyList<string>? Steps = null,
    string? Outcome = null,
    double? Seconds = null,
    IReadOnlyList<string>? Plan = null,
    string? Goal = null,
    IReadOnlyList<string>? Problems = null,
    Clicky.Api.TurnUsage? Usage = null,
    Clicky.Api.TurnUsage? PlanningUsage = null,
    Clicky.Api.TurnUsage? CheckingUsage = null);

/// <summary>Where a recorded turn lives, so it can be updated (a guide ending) or reviewed later.</summary>
public sealed record TurnRef(string SessionId, int Index);

/// <summary>A session found by <see cref="SessionStore.Find"/>; <see cref="Snippet"/> shows where, when not in the title.</summary>
public sealed record SessionMatch(SessionSummary Session, string? Snippet);

/// <summary>A conversation with Clicky, kept on disk so it can be reopened and continued.</summary>
public sealed class ChatSession
{
    public string Id { get; init; } = "";
    public DateTimeOffset Started { get; init; }
    public DateTimeOffset Updated { get; set; }
    public string Title { get; set; } = "";
    public List<SessionTurn> Turns { get; init; } = new();
}

/// <summary>What a session holds besides questions: the sidebar's icons and filters.</summary>
[Flags]
public enum SessionKinds
{
    None = 0,
    Guide = 1,
    Task = 2,
    /// <summary>A task handed to a named agent ("@research …").</summary>
    Agent = 4,
}

/// <summary>What the sidebar lists for a session.</summary>
public sealed record SessionSummary(string Id, string Title, DateTimeOffset Updated, int TurnCount,
    SessionKinds Kinds = SessionKinds.None)
{
    /// <summary>
    /// The one kind the sidebar's icon shows: agent over task over guide (the rarer, the more
    /// telling); None for a plain chat.
    /// </summary>
    public SessionKinds MainKind =>
        Kinds.HasFlag(SessionKinds.Agent) ? SessionKinds.Agent
        : Kinds.HasFlag(SessionKinds.Task) ? SessionKinds.Task
        : Kinds.HasFlag(SessionKinds.Guide) ? SessionKinds.Guide
        : SessionKinds.None;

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

    public SessionStore(string? root = null, Func<DateTimeOffset>? now = null, string? reviewsPath = null)
    {
        _root = root ?? DefaultRoot;
        _now = now ?? (() => DateTimeOffset.Now);
        ReviewsPath = reviewsPath ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_root))!, "reviews.jsonl");
    }

    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "sessions");

    /// <summary>
    /// Every rating, one JSON line each (<c>%APPDATA%\Clicky\reviews.jsonl</c>), with the
    /// turn's prompt, reply, error and details: the file to read when hunting for what
    /// goes wrong. Re-rating a turn appends a new line; the last line for a turn wins.
    /// </summary>
    public string ReviewsPath { get; }

    /// <summary>The turn recorded last (in any session), for the card's review row.</summary>
    public TurnRef? LastRecorded { get; private set; }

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
                list.Add(Summarize(session));
        }
        return list.OrderByDescending(s => s.Updated).ToList();
    }

    private static SessionSummary Summarize(ChatSession session) =>
        new(session.Id, session.Title, session.Updated, session.Turns.Count, KindsOf(session));

    /// <summary>Which kinds of turns a session holds.</summary>
    public static SessionKinds KindsOf(ChatSession session)
    {
        var kinds = SessionKinds.None;
        foreach (var turn in session.Turns)
        {
            kinds |= turn.Mode switch
            {
                SessionTurnMode.Guide => SessionKinds.Guide,
                SessionTurnMode.Do when turn.Prompt.TrimStart().StartsWith('@') => SessionKinds.Agent,
                SessionTurnMode.Do => SessionKinds.Task,
                _ => SessionKinds.None,
            };
        }
        return kinds;
    }

    /// <summary>
    /// Sessions that hold <paramref name="kinds"/> (None = all) and, with a <paramref name="query"/>,
    /// whose title or any question, reply or guide step contains it (any case). Each match
    /// carries a snippet of the text it was found in, unless the title matched. Most recent first.
    /// </summary>
    public IReadOnlyList<SessionMatch> Find(string? query, SessionKinds kinds = SessionKinds.None)
    {
        if (!Directory.Exists(_root)) return Array.Empty<SessionMatch>();
        var words = (query ?? "").Trim();
        var matches = new List<SessionMatch>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            var session = TryRead(file);
            if (session is null) continue;
            var summary = Summarize(session);
            if (kinds != SessionKinds.None && (summary.Kinds & kinds) == 0) continue;
            if (words.Length == 0)
            {
                matches.Add(new SessionMatch(summary, null));
                continue;
            }
            if (summary.Title.Contains(words, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(new SessionMatch(summary, null));
                continue;
            }
            var snippet = session.Turns
                .SelectMany(t => new[] { t.Prompt, t.Reply, t.Error }
                    .Concat(t.Details?.Plan ?? Array.Empty<string>())
                    .Concat(t.Details?.Steps ?? Array.Empty<string>()))
                .Where(text => text is not null)
                .Select(text => Snippet(text!, words))
                .FirstOrDefault(s => s is not null);
            if (snippet is not null) matches.Add(new SessionMatch(summary, snippet));
        }
        return matches.OrderByDescending(m => m.Session.Updated).ToList();
    }

    /// <summary>About <paramref name="width"/> characters around the first match, on one line; null when absent.</summary>
    internal static string? Snippet(string text, string query, int width = 70)
    {
        var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var line = text.ReplaceLineEndings(" ");
        // Little before the match: the sidebar row is narrow and the found word must show.
        var start = Math.Max(0, at - 10);
        if (start > 0 && line.LastIndexOf(' ', at) is var space and > 0 && at - space < 18) start = space + 1;
        var end = Math.Min(line.Length, start + Math.Max(width, query.Length));
        var cut = line[start..end].Trim();
        return (start > 0 ? "…" : "") + cut + (end < line.Length ? "…" : "");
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
        LastRecorded = new TurnRef(Current.Id, Current.Turns.Count - 1);
        Changed?.Invoke(this, EventArgs.Empty);
        return Current;
    }

    /// <summary>The turn at <paramref name="at"/>, or null when it (or its session) is gone.</summary>
    public SessionTurn? Get(TurnRef at)
    {
        var session = Current?.Id == at.SessionId ? Current : Load(at.SessionId);
        return session is not null && at.Index >= 0 && at.Index < session.Turns.Count ? session.Turns[at.Index] : null;
    }

    /// <summary>Replaces a recorded turn and saves its session. False when the turn is gone.</summary>
    public bool Update(TurnRef at, Func<SessionTurn, SessionTurn> change) => Update(at, change, notify: true);

    private bool Update(TurnRef at, Func<SessionTurn, SessionTurn> change, bool notify)
    {
        var session = Current?.Id == at.SessionId ? Current : Load(at.SessionId);
        if (session is null || at.Index < 0 || at.Index >= session.Turns.Count) return false;
        session.Turns[at.Index] = change(session.Turns[at.Index]);
        Save(session);
        if (notify) Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Rates a turn: saved on the turn and appended to <see cref="ReviewsPath"/>.
    /// Returns the updated turn, or null when it is gone.
    /// </summary>
    public SessionTurn? Review(TurnRef at, TurnRating rating, string? feedback)
    {
        var text = string.IsNullOrWhiteSpace(feedback) ? null : feedback.Trim();
        SessionTurn? reviewed = null;
        // No Changed: a rating doesn't touch the list, and a refresh would wipe a
        // comment the user is still typing under it.
        if (!Update(at, t => reviewed = t with { Rating = rating, Feedback = text ?? t.Feedback }, notify: false)) return null;

        var entry = new
        {
            reviewedAt = _now(),
            sessionId = at.SessionId,
            turnIndex = at.Index,
            turnAt = reviewed!.At,
            mode = reviewed.Mode,
            rating,
            feedback = text,
            prompt = reviewed.Prompt,
            reply = Clip(reviewed.Reply, 4000),
            error = reviewed.Error,
            details = reviewed.Details,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(ReviewsPath)!);
        File.AppendAllText(ReviewsPath, JsonSerializer.Serialize(entry, s_jsonLine) + "\n");
        return reviewed;
    }

    private static readonly JsonSerializerOptions s_jsonLine = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static string? Clip(string? text, int max) =>
        text is null || text.Length <= max ? text : text[..max] + "…";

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
/// Turns a session's turns back into Claude's conversation memory. Guides and
/// tasks are included as short notes on what happened, so a follow-up like
/// "continue this guide" or "now do the rest" can be understood.
/// </summary>
public static class SessionMemory
{
    public static Clicky.Api.Message? ToMessage(SessionTurn turn)
    {
        switch (turn.Mode)
        {
            case SessionTurnMode.Guide:
                var d = turn.Details;
                var sb = new System.Text.StringBuilder("(clicky ran a step-by-step guide");
                if (d?.Goal is { Length: > 0 } goal) sb.Append(" for: ").Append(goal);
                sb.Append(')');
                if (d?.Plan is { Count: > 0 } plan)
                {
                    sb.Append(" plan: ");
                    for (var i = 0; i < plan.Count; i++) sb.Append(i + 1).Append(". ").Append(plan[i]).Append(' ');
                }
                if (d?.Steps is { } steps) sb.Append(" steps the user finished: ").Append(steps.Count(s => !s.EndsWith("(not finished)", StringComparison.Ordinal))).Append('.');
                if (d?.Outcome is { Length: > 0 } outcome) sb.Append(" outcome: ").Append(outcome).Append('.');
                if (turn.Reply is { Length: > 0 } said) sb.Append(" last words: ").Append(said);
                return new Clicky.Api.Message(turn.Prompt, sb.ToString().Trim());

            case SessionTurnMode.Do:
                var result = turn.Reply ?? turn.Error;
                return string.IsNullOrWhiteSpace(result) ? null
                    : new Clicky.Api.Message(turn.Prompt, "(an agent did this task) " + result);

            default:
                return string.IsNullOrWhiteSpace(turn.Reply) ? null : new Clicky.Api.Message(turn.Prompt, turn.Reply);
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
    private readonly Func<string?> _foregroundApp;
    private readonly Func<TurnDetails?> _taskDetails;
    private readonly Func<Clicky.Api.TurnUsage> _chatUsage;
    private Clicky.Api.TurnUsage _usageAtStart = Clicky.Api.TurnUsage.None;
    private bool _askRunning;
    private bool _taskRunning;
    private string? _app;
    private DateTimeOffset _started;

    /// <param name="foregroundApp">"blender — scene.blend": the app in front when a turn starts.</param>
    /// <param name="taskDetails">The steps and outcome of the agent task that just ended.</param>
    /// <param name="chatUsage">The chat model's running usage, read when a question starts and ends.</param>
    public SessionRecorder(CompanionViewModel viewModel, SessionStore store,
        Func<string?>? foregroundApp = null, Func<TurnDetails?>? taskDetails = null,
        Func<Clicky.Api.TurnUsage>? chatUsage = null)
    {
        _chatUsage = chatUsage ?? (() => Clicky.Api.TurnUsage.None);
        _viewModel = viewModel;
        _store = store;
        _foregroundApp = foregroundApp ?? (() => null);
        _taskDetails = taskDetails ?? (() => null);
        _viewModel.PropertyChanged += OnChanged;
    }

    private void Begin()
    {
        _started = DateTimeOffset.Now;
        try { _app = _foregroundApp(); } catch { _app = null; }
        try { _usageAtStart = _chatUsage(); } catch { _usageAtStart = Clicky.Api.TurnUsage.None; }
    }

    private void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CompanionViewModel.VoiceState):
                if (_viewModel.VoiceState == VoiceState.Processing)
                {
                    if (!_askRunning) Begin();
                    _askRunning = true;
                }
                else if (_viewModel.VoiceState == VoiceState.Idle && _askRunning)
                {
                    _askRunning = false;
                    if (!_viewModel.TurnHandedOff) Record(SessionTurnMode.Ask);
                }
                break;

            case nameof(CompanionViewModel.IsAgentRunning):
                if (_viewModel.IsAgentRunning)
                {
                    if (!_taskRunning) Begin();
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
            var seconds = Math.Round((DateTimeOffset.Now - _started).TotalSeconds, 1);
            TurnDetails? task = null;
            if (mode == SessionTurnMode.Do)
            {
                try { task = _taskDetails(); } catch { task = null; }
            }
            Clicky.Api.TurnUsage? used = null;
            if (mode == SessionTurnMode.Ask)
            {
                try { used = _chatUsage().Since(_usageAtStart); } catch { used = null; }
                if (used?.IsEmpty == true) used = null;
            }
            var details = (task ?? new TurnDetails()) with
            {
                App = _app,
                Seconds = task?.Seconds ?? seconds,
                Usage = task?.Usage ?? used,
            };
            _store.Record(new SessionTurn(DateTimeOffset.Now, mode, prompt.Trim(),
                _viewModel.ResponseText?.Trim(), _viewModel.LastError, details));
        }
        catch (IOException)
        {
            // Saving history must never break a turn.
        }
    }

    public void Dispose() => _viewModel.PropertyChanged -= OnChanged;
}
