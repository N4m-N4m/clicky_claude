using System.Diagnostics;
using System.IO;
using System.Text;
using Clicky.Companion;

namespace Clicky.App;

/// <summary>
/// Dev-mode auto-update: when Clicky runs from <c>dist\Clicky</c> inside its git checkout,
/// it fetches the upstream branch now and then, fast-forwards the checkout, and when HEAD
/// differs from the commit the running build came from (<c>build-commit.txt</c>, written by
/// <c>publish-dev.ps1</c>) it runs <c>publish-dev.ps1 -Launch</c>. That script builds into a
/// staging folder and only replaces and restarts Clicky once the build succeeded.
/// The restart waits until Clicky is idle (no turn, guide or agent task running).
/// Output of each rebuild goes to <c>%APPDATA%\Clicky\update.log</c>.
/// </summary>
internal sealed class DevUpdateService : IDisposable
{
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan BusyRetry = TimeSpan.FromMinutes(1);

    private readonly string _repo;
    private readonly string _script;
    private readonly Func<bool> _isIdle;
    private readonly Action<string, string, bool> _notify;
    private readonly Timer _timer;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _rebuilding;
    private string? _lastPullProblem;

    private DevUpdateService(string repo, Func<bool> isIdle, Action<string, string, bool> notify)
    {
        _repo = repo;
        _script = Path.Combine(repo, "publish-dev.ps1");
        _isIdle = isIdle;
        _notify = notify;
        _timer = new Timer(_ => _ = CheckAsync(userAsked: false), null, FirstCheck, Interval);
    }

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "update.log");

    /// <summary>The checkout this build can update itself from, or null when it isn't a dev build in one.</summary>
    public static string? DevRepo()
    {
        var repo = ReportCollector.RepoRoot;
        if (repo is null) return null;
        if (!Directory.Exists(Path.Combine(repo, ".git")) && !File.Exists(Path.Combine(repo, ".git"))) return null;
        if (!File.Exists(Path.Combine(repo, "publish-dev.ps1"))) return null;
        // Only the published copy replaces itself: a bin\Debug run from the IDE never does.
        var published = Path.GetFullPath(Path.Combine(repo, "dist", "Clicky")).TrimEnd('\\');
        var running = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
        return string.Equals(published, running, StringComparison.OrdinalIgnoreCase) ? repo : null;
    }

    /// <summary>Starts the periodic check when Clicky runs as a dev build from its checkout.</summary>
    public static DevUpdateService? TryStart(Func<bool> isIdle, Action<string, string, bool> notify)
    {
        var repo = DevRepo();
        if (repo is null)
        {
            DebugLog.Write("[UPDATE] dev auto-update off: not running from dist\\Clicky in a git checkout");
            return null;
        }
        DebugLog.Write($"[UPDATE] dev auto-update on for {repo}");
        return new DevUpdateService(repo, isIdle, notify);
    }

    /// <summary>One check: fetch, fast-forward, rebuild when HEAD moved past the running build.</summary>
    public async Task CheckAsync(bool userAsked)
    {
        if (!await _gate.WaitAsync(0)) return;
        try
        {
            if (_rebuilding) return;
            var (pulled, problem) = await Task.Run(Pull);
            if (problem is not null && (userAsked || problem != _lastPullProblem))
                _notify("Clicky update", problem, true);
            _lastPullProblem = problem;

            var head = (await GitAsync("rev-parse HEAD")).Output.Trim();
            if (head.Length == 0) return;
            var built = ReadCommit(Path.Combine(AppContext.BaseDirectory, "build-commit.txt"));
            var failed = ReadCommit(Path.Combine(_repo, "dist", "update-failed.txt"));

            if (!NeedsRebuild(head, built, failed, pulled))
            {
                if (userAsked && problem is null)
                    _notify("Clicky is up to date", head == failed
                        ? $"The latest commit ({Short(head)}) failed to build; see {LogPath}."
                        : $"Running {Short(head)}.", head == failed);
                return;
            }

            if (!_isIdle())
            {
                DebugLog.Write("[UPDATE] update ready, waiting until Clicky is idle");
                _timer.Change(BusyRetry, Interval);
                return;
            }

            StartRebuild(head, built, pulled);
        }
        catch (Exception ex)
        {
            DebugLog.Write("[UPDATE] check failed", ex);
            if (userAsked) _notify("Clicky update failed", ex.Message, true);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Rebuild when HEAD is not what the running build came from, unless that exact commit
    /// already failed to build. A build from before build-commit.txt existed is only
    /// replaced once something new was pulled.
    /// </summary>
    internal static bool NeedsRebuild(string head, string? built, string? failed, int pulled)
    {
        if (string.Equals(head, failed, StringComparison.OrdinalIgnoreCase)) return false;
        if (built is null) return pulled > 0;
        return !string.Equals(head, built, StringComparison.OrdinalIgnoreCase);
    }

    private bool _warnedNoUpstream;

    private (int Pulled, string? Problem) Pull()
    {
        var fetch = Git("fetch --quiet", TimeSpan.FromSeconds(90));
        if (fetch.ExitCode != 0) return (0, $"git fetch failed: {FirstLine(fetch.Output)}");

        var upstream = Git("rev-parse --abbrev-ref --symbolic-full-name @{u}");
        if (upstream.ExitCode != 0)
        {
            // Detached HEAD or a branch without upstream: nothing to pull, only local commits count.
            // Said once in the log, since it silently keeps a device off the shared main.
            if (!_warnedNoUpstream)
            {
                _warnedNoUpstream = true;
                DebugLog.Write("[UPDATE] the checkout follows no remote branch (detached HEAD?), so it isn't pulled; " +
                               "run: git checkout -B app --track origin/main");
            }
            return (0, null);
        }

        _ = int.TryParse(Git("rev-list --count HEAD..@{u}").Output.Trim(), out var behind);
        if (behind == 0) return (0, null);

        var merge = Git("merge --ff-only --quiet @{u}");
        if (merge.ExitCode != 0)
            return (0, $"{behind} new commit(s) on {upstream.Output.Trim()}, but the checkout can't fast-forward " +
                       $"(local commits or changed files): {FirstLine(merge.Output)}");
        DebugLog.Write($"[UPDATE] pulled {behind} commit(s) from {upstream.Output.Trim()}");
        return (behind, null);
    }

    private void StartRebuild(string head, string? built, int pulled)
    {
        _rebuilding = true;
        var what = pulled > 0 ? $"Pulled {pulled} new commit(s)" : $"New commit {Short(head)}";
        DebugLog.Write($"[UPDATE] rebuilding {Short(built)} -> {Short(head)}");
        _notify("Updating Clicky", $"{what}. Rebuilding; Clicky restarts when the build is ready.", false);

        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
        File.AppendAllText(LogPath, $"{Environment.NewLine}=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} update {Short(built)} -> {Short(head)} ==={Environment.NewLine}");
        var command = $"& '{_script.Replace("'", "''")}' -Launch *>> '{LogPath.Replace("'", "''")}'; exit $LASTEXITCODE";
        var info = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _repo,
        };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command })
            info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException("powershell.exe did not start");
        process.EnableRaisingEvents = true;
        // On success the script stops this Clicky before it exits; reaching here means it failed.
        process.Exited += (_, _) =>
        {
            _rebuilding = false;
            if (process.ExitCode != 0)
            {
                DebugLog.Write($"[UPDATE] rebuild failed with exit code {process.ExitCode}");
                _notify("Clicky update failed", $"The build of {Short(head)} failed; this version keeps running. See {LogPath}.", true);
            }
        };
    }

    private static string? ReadCommit(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() is { Length: > 0 } c ? c : null : null; }
        catch (IOException) { return null; }
    }

    private static string Short(string? commit) => commit is { Length: >= 7 } ? commit[..7] : commit ?? "unknown build";

    private static string FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";

    private Task<(int ExitCode, string Output)> GitAsync(string args) => Task.Run(() => Git(args));

    private (int ExitCode, string Output) Git(string args, TimeSpan? timeout = null)
    {
        var info = new ProcessStartInfo("git", $"-C \"{_repo}\" {args}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment["GIT_TERMINAL_PROMPT"] = "0"; // never wait for credentials nobody can type
        using var process = Process.Start(info) ?? throw new InvalidOperationException("git did not start");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(timeout ?? TimeSpan.FromSeconds(30)))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return (-1, $"git {args} timed out");
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    public void Dispose()
    {
        _timer.Dispose();
        _gate.Dispose();
    }
}
