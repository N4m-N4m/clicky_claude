using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Clicky.Api;

namespace Clicky.Companion;

/// <summary>One Claude sign-in Clicky can use.</summary>
/// <param name="ConfigDirectory">Its Claude Code config folder; null for Claude Code's own default sign-in.</param>
public sealed record ClaudeAccount(string Id, string? Email, string? ConfigDirectory, string? Plan = null)
{
    public const string DefaultId = "default";
    public bool IsDefault => ConfigDirectory is null;
}

/// <summary>
/// The Claude accounts Clicky may use, in the user's order of preference, saved
/// in <c>%APPDATA%\Clicky\claude-accounts.json</c>. The account in use is the first
/// one that isn't resting after a usage limit, so Clicky falls back to the next
/// account when one runs out and returns to the first as soon as its limit resets.
/// Each added account is its own Claude Code config folder, signed in through
/// <c>claude auth login</c>; Clicky never reads the tokens inside.
/// </summary>
public sealed class ClaudeAccountStore
{
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _lock = new();
    private State _state;

    public ClaudeAccountStore(string? root = null, Func<DateTimeOffset>? now = null)
    {
        Root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky");
        _path = Path.Combine(Root, "claude-accounts.json");
        _now = now ?? (() => DateTimeOffset.Now);
        _state = Load();
    }

    public string Root { get; }

    /// <summary>Where added accounts keep their Claude Code config folders.</summary>
    public string AccountsDirectory => Path.Combine(Root, "claude-accounts");

    /// <summary>Raised after an account was added, removed, reordered or marked as resting.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when a usage limit moved Clicky to another account: (the one that ran out, the one now in use).</summary>
    public event Action<ClaudeAccount, ClaudeAccount>? Switched;

    /// <summary>Every account, in order of preference; the default sign-in is always there.</summary>
    public IReadOnlyList<ClaudeAccount> Accounts
    {
        get { lock (_lock) return _state.Accounts.ToList(); }
    }

    /// <summary>When an account can be used again; null when it isn't resting.</summary>
    public DateTimeOffset? RestingUntil(ClaudeAccount account)
    {
        lock (_lock)
            return _state.RestingUntil.TryGetValue(account.Id, out var until) && until > _now() ? until : null;
    }

    /// <summary>The account to use now: the first one not resting (or, when all are, the one back soonest).</summary>
    public ClaudeAccount Current
    {
        get
        {
            lock (_lock)
            {
                var now = _now();
                return _state.Accounts.FirstOrDefault(a => !IsResting(a, now))
                    ?? _state.Accounts.OrderBy(a => _state.RestingUntil.GetValueOrDefault(a.Id)).First();
            }
        }
    }

    /// <summary>For <see cref="ClaudeCodeAccounts.ConfigDirectory"/>.</summary>
    public string? CurrentConfigDirectory() => Current.ConfigDirectory;

    /// <summary>
    /// The account in use ran out (<paramref name="message"/> is Claude's, e.g. "You've hit your
    /// 5-hour limit · resets 10:30pm"). It rests until then; returns true when another account
    /// is now in use, so the request can be sent again.
    /// </summary>
    public bool MarkLimited(string message)
    {
        ClaudeAccount from, to;
        bool available;
        lock (_lock)
        {
            from = Current;
            _state.RestingUntil[from.Id] = ResetTime(message, _now());
            Save();
            to = Current;
            // When every account rests, Current is the one back soonest: that is no switch.
            available = to.Id != from.Id && !IsResting(to, _now());
        }
        DebugLog.Write($"[ACCOUNTS] limit account={from.Id} restingUntil={RestingUntil(from):HH:mm} next={(available ? to.Id : "none")}");
        Changed?.Invoke(this, EventArgs.Empty);
        if (!available) return false;
        Switched?.Invoke(from, to);
        return true;
    }

    public ClaudeAccount Add(string? email, string configDirectory, string? plan)
    {
        var account = new ClaudeAccount(Path.GetFileName(configDirectory.TrimEnd('\\', '/')), email, configDirectory, plan);
        lock (_lock)
        {
            _state.Accounts.Add(account);
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return account;
    }

    /// <summary>Updates what Clicky shows for an account (its email and plan, read from <c>claude auth status</c>).</summary>
    public void Describe(string id, string? email, string? plan)
    {
        lock (_lock)
        {
            var i = _state.Accounts.FindIndex(a => a.Id == id);
            if (i < 0 || (_state.Accounts[i].Email == email && _state.Accounts[i].Plan == plan)) return;
            _state.Accounts[i] = _state.Accounts[i] with { Email = email ?? _state.Accounts[i].Email, Plan = plan ?? _state.Accounts[i].Plan };
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Removes an added account and deletes its sign-in folder. The default sign-in stays.</summary>
    public void Remove(string id)
    {
        ClaudeAccount? removed;
        lock (_lock)
        {
            removed = _state.Accounts.FirstOrDefault(a => a.Id == id && !a.IsDefault);
            if (removed is null) return;
            _state.Accounts.Remove(removed);
            _state.RestingUntil.Remove(id);
            Save();
        }
        try { if (removed.ConfigDirectory is { } dir && Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (IOException ex) { DebugLog.Write("[ACCOUNTS] could not delete the sign-in folder", ex); }
        catch (UnauthorizedAccessException ex) { DebugLog.Write("[ACCOUNTS] could not delete the sign-in folder", ex); }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Puts an account first: it is used whenever it isn't resting.</summary>
    public void MoveToFront(string id)
    {
        lock (_lock)
        {
            var i = _state.Accounts.FindIndex(a => a.Id == id);
            if (i <= 0) return;
            var account = _state.Accounts[i];
            _state.Accounts.RemoveAt(i);
            _state.Accounts.Insert(0, account);
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// When the limit lifts: "resets 10:30pm" is the next 22:30 (local time), "resets in 3h" is
    /// three hours from now, "resets Dec 3" is that day; anything else, five hours (the session window).
    /// </summary>
    public static DateTimeOffset ResetTime(string message, DateTimeOffset now)
    {
        var text = message ?? "";
        var clock = Regex.Match(text, @"resets\s+(?:at\s+)?(\d{1,2})(?::(\d{2}))?\s*(am|pm)\b", RegexOptions.IgnoreCase);
        if (clock.Success)
        {
            var hour = int.Parse(clock.Groups[1].Value, CultureInfo.InvariantCulture) % 12;
            if (clock.Groups[3].Value.Equals("pm", StringComparison.OrdinalIgnoreCase)) hour += 12;
            var minute = clock.Groups[2].Success ? int.Parse(clock.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var at = new DateTimeOffset(now.Year, now.Month, now.Day, hour, minute, 0, now.Offset);
            return at > now ? at : at.AddDays(1);
        }

        var hours = Regex.Match(text, @"resets\s+in\s+(\d+)\s*h", RegexOptions.IgnoreCase);
        if (hours.Success) return now.AddHours(int.Parse(hours.Groups[1].Value, CultureInfo.InvariantCulture));

        var day = Regex.Match(text, @"resets\s+(?:on\s+)?([A-Z][a-z]{2,8})\s+(\d{1,2})\b");
        if (day.Success && DateTime.TryParseExact($"{day.Groups[1].Value} {day.Groups[2].Value} {now.Year}",
                new[] { "MMM d yyyy", "MMMM d yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            var at = new DateTimeOffset(date, now.Offset);
            return at > now ? at : at.AddYears(1);
        }

        return now.AddHours(5);
    }

    private bool IsResting(ClaudeAccount a, DateTimeOffset now) =>
        _state.RestingUntil.TryGetValue(a.Id, out var until) && until > now;

    private sealed class State
    {
        public List<ClaudeAccount> Accounts { get; set; } = new();
        public Dictionary<string, DateTimeOffset> RestingUntil { get; set; } = new();
    }

    private State Load()
    {
        State? state = null;
        try
        {
            if (File.Exists(_path)) state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path), s_json);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            DebugLog.Write("[ACCOUNTS] could not read the account list", ex);
        }
        state ??= new State();
        state.Accounts.RemoveAll(a => a is null || string.IsNullOrEmpty(a.Id));
        if (!state.Accounts.Any(a => a.IsDefault))
            state.Accounts.Insert(0, new ClaudeAccount(ClaudeAccount.DefaultId, null, null));
        return state;
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_state, s_json));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("[ACCOUNTS] could not save the account list", ex);
        }
    }
}

/// <summary>
/// Adding a Claude account: a fresh config folder (seeded with the user's MCP
/// servers, so agents keep their tools on any account), <c>claude auth login</c>
/// in a console window, then <c>claude auth status</c> to see who signed in.
/// </summary>
public sealed class ClaudeAccountSignIn
{
    private readonly ClaudeAccountStore _store;
    private readonly Func<string?, CancellationToken, Task<ClaudeCodeAccounts.AuthStatus>> _status;
    private readonly Func<string, CancellationToken, Task> _login;
    private readonly Func<string?, string?> _readEnvironment;

    public ClaudeAccountSignIn(ClaudeAccountStore store,
        Func<string?, CancellationToken, Task<ClaudeCodeAccounts.AuthStatus>>? status = null,
        Func<string, CancellationToken, Task>? login = null,
        Func<string?, string?>? readEnvironment = null)
    {
        _store = store;
        _status = status ?? ClaudeCodeAccounts.StatusAsync;
        _login = login ?? ClaudeCodeAccounts.LoginAsync;
        _readEnvironment = readEnvironment ?? (name => name is null ? null : Environment.GetEnvironmentVariable(name));
    }

    public sealed record Result(ClaudeAccount? Account, string Message);

    /// <summary>Signs in one more account. The result's message says what happened, for the Settings page.</summary>
    public async Task<Result> AddAsync(CancellationToken ct = default)
    {
        var folder = Path.Combine(_store.AccountsDirectory, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        SeedMcpServers(folder);

        try
        {
            DebugLog.Write($"[ACCOUNTS] sign-in started folder={Path.GetFileName(folder)}");
            await _login(folder, ct).ConfigureAwait(false);
            var status = await _status(folder, ct).ConfigureAwait(false);
            if (!status.LoggedIn)
            {
                Delete(folder);
                return new Result(null, "No account was added: the sign-in didn't finish.");
            }

            var same = _store.Accounts.FirstOrDefault(a =>
                a.Email is not null && string.Equals(a.Email, status.Email, StringComparison.OrdinalIgnoreCase));
            if (same is not null)
            {
                Delete(folder);
                return new Result(null, $"{status.Email} is already in the list. Sign in with a different account in the browser.");
            }

            var account = _store.Add(status.Email, folder, status.Plan);
            DebugLog.Write($"[ACCOUNTS] added account={account.Id}");
            return new Result(account, $"Added {status.Email ?? "the account"}.");
        }
        catch (OperationCanceledException)
        {
            Delete(folder);
            throw;
        }
        catch (Exception ex)
        {
            DebugLog.Write("[ACCOUNTS] sign-in failed", ex);
            Delete(folder);
            return new Result(null, "Couldn't add the account: " + ex.Message);
        }
    }

    /// <summary>Reads who each account is signed in as (shown in Settings). Accounts that fail keep what was known.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        foreach (var account in _store.Accounts)
        {
            try
            {
                var status = await _status(account.ConfigDirectory, ct).ConfigureAwait(false);
                if (status.LoggedIn) _store.Describe(account.Id, status.Email, status.Plan);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DebugLog.Write($"[ACCOUNTS] status failed account={account.Id}", ex);
            }
        }
    }

    /// <summary>
    /// With its own config folder, Claude Code no longer sees the MCP servers in the user's
    /// <c>.claude.json</c>; copy just that list so agent tasks keep their tools on this account.
    /// </summary>
    private void SeedMcpServers(string folder)
    {
        var home = _readEnvironment("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured ? configured : _readEnvironment("USERPROFILE");
        if (string.IsNullOrEmpty(home)) return;
        var servers = AgentWorkspace.ReadMcpServers(Path.Combine(home, ".claude.json"));
        if (servers.Count == 0) return;
        var json = JsonSerializer.Serialize(new { mcpServers = servers.ToDictionary(s => s.Name, s => s.Definition) },
            new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(folder, ".claude.json"), json);
    }

    private static void Delete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
    }
}
