using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Clicky.Companion;

/// <summary>
/// App knowledge shared through a git repository (a GitHub repo the user names in Settings →
/// Sharing), checked out at <c>%APPDATA%\Clicky\knowledge\shared</c>. The repo holds
/// <c>apps\&lt;app&gt;\</c> folders with the same layout as the local ones.
///
/// Only knowledge about the software is shared: an app folder's <see cref="AppProfiles.OverviewFile"/>,
/// <see cref="AppProfiles.GuidesFile"/>, <see cref="AppProfiles.ResearchFile"/>, <c>behaviours\</c> and <c>scripts\</c>. The user's own
/// notes (any other file) stay on this PC, and everything shared is passed through
/// <see cref="Scrub"/> first: user names, profile paths, emails, machine names and the names of
/// the user's documents are taken out. Git runs with the user's own sign-in (git credential manager).
/// </summary>
public sealed class SharedKnowledge
{
    public const string FolderName = "shared";
    public const string BehavioursFolder = "behaviours";
    public const string ScriptsFolder = "scripts";

    private readonly Func<string, string, CancellationToken, Task<GitResult>> _git;

    /// <param name="root">The checkout (default <c>knowledge\shared</c>).</param>
    /// <param name="git">Runs git (arguments, working folder); tests pass a fake.</param>
    public SharedKnowledge(string? root = null, Func<string, string, CancellationToken, Task<GitResult>>? git = null)
    {
        Root = root ?? DefaultRoot;
        _git = git ?? RunGitAsync;
    }

    public static string DefaultRoot => Path.Combine(KnowledgeContextProvider.KnowledgeRoot, FolderName);

    public string Root { get; }

    public string AppsRoot => Path.Combine(Root, "apps");

    public bool IsCloned => Directory.Exists(Path.Combine(Root, ".git"));

    /// <summary>The result of one git command.</summary>
    public sealed record GitResult(int ExitCode, string Output)
    {
        public bool Ok => ExitCode == 0;
    }

    /// <summary>True for the files of an app folder that may be shared (path relative to the app folder).</summary>
    public static bool IsShareable(string relativePath)
    {
        var parts = relativePath.Replace('/', Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        if (parts.Length == 1)
            return parts[0].Equals(AppProfiles.OverviewFile, StringComparison.OrdinalIgnoreCase) ||
                   parts[0].Equals(AppProfiles.GuidesFile, StringComparison.OrdinalIgnoreCase) ||
                   parts[0].Equals(AppProfiles.ResearchFile, StringComparison.OrdinalIgnoreCase);
        return parts[0].Equals(BehavioursFolder, StringComparison.OrdinalIgnoreCase) ||
               parts[0].Equals(ScriptsFolder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets what others shared: clones <paramref name="repoUrl"/> the first time, pulls after.
    /// Returns a line for the user ("Up to date", or what went wrong).
    /// </summary>
    public async Task<string> SyncAsync(string repoUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoUrl)) return "No repository set in Settings → Sharing.";
        if (!IsCloned)
        {
            if (Directory.Exists(Root) && Directory.EnumerateFileSystemEntries(Root).Any())
                return $"{Root} already has files that aren't a git checkout; move them away first.";
            Directory.CreateDirectory(Path.GetDirectoryName(Root)!);
            var clone = await _git($"clone --depth 1 \"{repoUrl.Trim()}\" \"{Root}\"", Path.GetDirectoryName(Root)!, ct).ConfigureAwait(false);
            DebugLog.Write($"[SHARE] clone exit={clone.ExitCode}");
            return clone.Ok ? "Got the shared notes." : "Couldn't get the shared notes: " + LastLine(clone.Output);
        }
        var pull = await _git("pull --rebase --autostash", Root, ct).ConfigureAwait(false);
        DebugLog.Write($"[SHARE] pull exit={pull.ExitCode}");
        return pull.Ok ? "Shared notes are up to date." : "Couldn't update the shared notes: " + LastLine(pull.Output);
    }

    /// <summary>
    /// Shares one app folder: copies its shareable files (scrubbed) into the checkout, commits and
    /// pushes. <paramref name="appFolder"/> is the local <c>apps\&lt;app&gt;</c> folder.
    /// Returns a line for the user.
    /// </summary>
    public async Task<string> ShareAsync(string repoUrl, string appFolder, CancellationToken ct = default)
    {
        var app = Path.GetFileName(appFolder.TrimEnd(Path.DirectorySeparatorChar));
        var synced = await SyncAsync(repoUrl, ct).ConfigureAwait(false);
        if (!IsCloned) return synced;

        var copied = CopyShareable(appFolder, Path.Combine(AppsRoot, app));
        if (copied == 0) return $"Nothing to share for {app} yet: only its overview, guides, behaviours and scripts are shared.";

        var add = await _git($"add -A \"apps/{app}\"", Root, ct).ConfigureAwait(false);
        if (!add.Ok) return "Couldn't share: " + LastLine(add.Output);
        var status = await _git($"status --porcelain \"apps/{app}\"", Root, ct).ConfigureAwait(false);
        if (status.Ok && string.IsNullOrWhiteSpace(status.Output)) return $"{app} is already shared as it is.";
        var commit = await _git($"commit -m \"Clicky: {app} notes\" -- \"apps/{app}\"", Root, ct).ConfigureAwait(false);
        if (!commit.Ok) return "Couldn't share: " + LastLine(commit.Output);
        var push = await _git("push", Root, ct).ConfigureAwait(false);
        DebugLog.Write($"[SHARE] push app={app} files={copied} exit={push.ExitCode}");
        return push.Ok
            ? $"Shared {copied} {(copied == 1 ? "file" : "files")} for {app}."
            : "Saved for sharing, but the push failed (check your GitHub access): " + LastLine(push.Output);
    }

    /// <summary>Copies the shareable files, scrubbed. Returns how many were written.</summary>
    internal static int CopyShareable(string from, string to)
    {
        if (!Directory.Exists(from)) return 0;
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(from, file);
            if (!IsShareable(relative)) continue;
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; }
            if (text.Contains('\0')) continue; // binary: not a note or a script
            var target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, Scrub(text), new UTF8Encoding(false));
            count++;
        }
        return count;
    }

    private static readonly string[] DocumentExtensions =
    {
        "indd", "idml", "psd", "psb", "ai", "eps", "svg", "pdf", "png", "jpg", "jpeg", "tif", "tiff", "gif", "webp", "raw", "cr2", "nef", "dng",
        "blend", "fbx", "obj", "stl", "step", "stp", "f3d", "f3z", "3mf", "max", "ma", "mb", "c4d", "skp", "dwg", "dxf", "sldprt", "sldasm",
        "doc", "docx", "xls", "xlsx", "xlsm", "csv", "ppt", "pptx", "odt", "ods", "odp", "rtf", "pages", "numbers", "key",
        "mp4", "mov", "avi", "mkv", "wav", "mp3", "aif", "aiff", "flac", "prproj", "aep", "drp", "veg", "kdenlive",
        "zip", "rar", "7z", "sln", "csproj", "uproject", "unity", "fig", "sketch", "xd", "afdesign", "afphoto", "kra", "clip",
    };

    private static readonly Regex Email = new(@"[\w.+-]+@[\w-]+(\.[\w-]+)+", RegexOptions.Compiled);
    private static readonly Regex ProfilePath = new(@"(?i)\b[a-z]:\\users\\[^\\\s""'`<>|]+", RegexOptions.Compiled);
    private static readonly Regex UnixHome = new(@"(?i)(/home|/users)/[^/\s""'`<>|]+", RegexOptions.Compiled);
    private static readonly Regex Document = new(
        // A document's name, also as the last part of a path (after \ or /); a name may hold spaces.
        @"(?i)(?<![\w.%])[\w][\w\-. ()\[\]]{0,80}\.(" + string.Join('|', DocumentExtensions) + @")\b",
        RegexOptions.Compiled);

    /// <summary>
    /// Takes the user out of a shared note: emails, profile paths (<c>C:\Users\name</c> →
    /// <c>%USERPROFILE%</c>), the Windows user and machine names, and the names of their
    /// documents ("HULL_Poster_A2.indd" → "a .indd file"). Software facts stay as they are.
    /// </summary>
    public static string Scrub(string text, string? userName = null, string? machineName = null)
    {
        userName ??= Environment.UserName;
        machineName ??= Environment.MachineName;
        var result = Email.Replace(text, "[email]");
        result = ProfilePath.Replace(result, "%USERPROFILE%");
        result = UnixHome.Replace(result, "~");
        result = Document.Replace(result, m => "a ." + m.Groups[1].Value.ToLowerInvariant() + " file");
        foreach (var name in new[] { userName, machineName })
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length < 3) continue;
            result = Regex.Replace(result, @"(?i)(?<![\w])" + Regex.Escape(name) + @"(?![\w])", "the user");
        }
        return result;
    }

    private static string LastLine(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        return line.Length == 0 ? "git gave no reason." : line;
    }

    /// <summary>Runs git without a window; a missing git is reported, not thrown.</summary>
    private static async Task<GitResult> RunGitAsync(string arguments, string workingDirectory, CancellationToken ct)
    {
        try
        {
            var start = new ProcessStartInfo("git", arguments)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            start.Environment["GIT_TERMINAL_PROMPT"] = "0"; // never wait on a console prompt nobody sees
            using var process = Process.Start(start);
            if (process is null) return new GitResult(-1, "git did not start");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(2));
            try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new GitResult(-1, "git took too long");
            }
            return new GitResult(process.ExitCode, (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false)));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new GitResult(-1, "git isn't installed (https://git-scm.com).");
        }
    }
}
