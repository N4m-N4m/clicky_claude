using System.IO;
using System.Text;

namespace Clicky.Companion;

/// <summary>
/// The user's knowledge files, added to the prompts. General notes (anything outside
/// <c>apps\</c>) go with every question; an app's folder (<c>apps\&lt;app&gt;\</c>) only
/// with questions asked while that app is in front (<see cref="CurrentApp"/>), and the
/// other apps are only named, so one app's notes never crowd out another's.
/// </summary>
public static class KnowledgeContextProvider
{
    public const int MaxKnowledgeCharacters = 60000;

    /// <summary>
    /// The process name of the app the user works in ("Fusion360"), set by the app. Null
    /// (not set) sends every app's folder, as before folders were scoped.
    /// </summary>
    public static Func<string?>? CurrentApp { get; set; }

    // CLICKY_KNOWLEDGE_DIR moves it (the test suite sets it): prompts built in tests
    // must not pick up the user's own knowledge files.
    public static string KnowledgeRoot { get; } =
        Environment.GetEnvironmentVariable("CLICKY_KNOWLEDGE_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "knowledge");

    public static string BuildPrompt(string basePrompt)
    {
        var knowledge = ReadKnowledgeContext();
        if (string.IsNullOrWhiteSpace(knowledge))
            return basePrompt;

        return basePrompt.TrimEnd()
            + Environment.NewLine
            + Environment.NewLine
            + "local knowledge files:"
            + Environment.NewLine
            + knowledge;
    }

    public static string ReadKnowledgeContext() => ReadKnowledgeContext(CurrentApp is { } current ? Safe(current) : null, scoped: CurrentApp is not null);

    private static string? Safe(Func<string?> current)
    {
        try { return current() is { Length: > 0 } app ? app : null; }
        catch { return null; }
    }

    /// <summary>
    /// The files that go with a question asked while <paramref name="app"/> is in front
    /// (<paramref name="root"/>: another knowledge folder, for tests).
    /// </summary>
    public static string ReadKnowledgeContext(string? app, bool scoped = true, string? root = null)
    {
        root ??= KnowledgeRoot;
        Directory.CreateDirectory(root);

        var builder = new StringBuilder();
        var remaining = MaxKnowledgeCharacters;
        var files = EnumerateKnowledgeFiles(root);
        var appsRoot = Path.Combine(root, "apps") + Path.DirectorySeparatorChar;
        // What others shared (Settings → Sharing) has the same app folders; nothing else from there goes in.
        var sharedRoot = Path.Combine(root, SharedKnowledge.FolderName) + Path.DirectorySeparatorChar;
        var sharedAppsRoot = Path.Combine(sharedRoot, "apps") + Path.DirectorySeparatorChar;
        var current = app is null ? null : AppProfiles.SafeName(app);
        var others = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        files = files.Where(f => !f.StartsWith(sharedRoot, StringComparison.OrdinalIgnoreCase) ||
                                 f.StartsWith(sharedAppsRoot, StringComparison.OrdinalIgnoreCase)).ToList();
        if (scoped)
        {
            files = files.Where(f =>
            {
                var appRoot = f.StartsWith(appsRoot, StringComparison.OrdinalIgnoreCase) ? appsRoot
                    : f.StartsWith(sharedAppsRoot, StringComparison.OrdinalIgnoreCase) ? sharedAppsRoot
                    : null;
                if (appRoot is null) return true;
                var folder = AppFolderOf(f, appRoot);
                if (folder is not null && folder.Equals(current, StringComparison.OrdinalIgnoreCase)) return true;
                if (folder is not null) others.Add(folder);
                return false;
            }).ToList();
        }

        foreach (var file in files)
        {
            if (remaining <= 0) break;

            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(text))
                continue;

            var relative = Path.GetRelativePath(root, file);
            var header = $"--- {relative} ---{Environment.NewLine}";
            if (header.Length >= remaining)
                break;

            builder.AppendLine(header.TrimEnd());
            remaining -= header.Length;

            if (text.Length > remaining)
            {
                builder.Append(text[..remaining]);
                remaining = 0;
            }
            else
            {
                builder.AppendLine(text.TrimEnd());
                builder.AppendLine();
                remaining -= text.Length;
            }
        }

        if (current is not null && remaining > 200)
        {
            var scripts = ScriptsFor(current, root);
            if (scripts.Length > 0 && scripts.Length < remaining)
            {
                builder.AppendLine(scripts);
                remaining -= scripts.Length;
            }
        }

        if (others.Count > 0 && remaining > 200)
            builder.AppendLine($"(clicky also keeps notes on: {string.Join(", ", others)}; they are left out because another app is in front)");

        return builder.ToString().TrimEnd();
    }

    /// <summary>"…ppsusion360\overview.md" → "fusion360"; null for a file directly in apps\.</summary>
    private static string? AppFolderOf(string file, string appsRoot)
    {
        var rest = file[appsRoot.Length..];
        var slash = rest.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
        return slash <= 0 ? null : rest[..slash];
    }

    /// <summary>
    /// The scripts kept for an app (<c>apps\&lt;app&gt;\scripts</c>, local and shared): one line each
    /// with its path and its first comment, so Claude knows they exist and what they do. "" when none.
    /// </summary>
    public static string ScriptsFor(string app, string? root = null)
    {
        root ??= KnowledgeRoot;
        var name = AppProfiles.SafeName(app);
        var lines = new List<string>();
        foreach (var folder in new[]
                 {
                     Path.Combine(root, "apps", name, SharedKnowledge.ScriptsFolder),
                     Path.Combine(root, SharedKnowledge.FolderName, "apps", name, SharedKnowledge.ScriptsFolder),
                 })
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (IsNote(file)) continue; // notes are read in full above
                var what = FirstComment(file);
                lines.Add($"- {file}" + (what.Length > 0 ? $": {what}" : ""));
            }
        }
        return lines.Count == 0
            ? ""
            : $"--- scripts for {app} (run or adapt them instead of rewriting) ---{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
    }

    /// <summary>The first comment line of a script ("# exports the active document"), trimmed; "" when none.</summary>
    private static string FirstComment(string file)
    {
        try
        {
            foreach (var raw in File.ReadLines(file).Take(12))
            {
                var line = raw.Trim();
                if (line.StartsWith("#!")) continue;
                foreach (var marker in new[] { "//", "#", "--", "'", "REM ", "rem ", "::" })
                {
                    if (!line.StartsWith(marker, StringComparison.Ordinal)) continue;
                    var text = line[marker.Length..].Trim().TrimStart('/', '#', '*', ' ');
                    if (text.Length > 0) return text.Length <= 120 ? text : text[..119] + "…";
                }
                if (line.StartsWith("/*")) return line.Trim('/', '*', ' ');
                if (line.StartsWith("\"\"\"")) return line.Trim('"', ' ');
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return "";
    }

    /// <summary>Markdown and text files in one folder (not below it), by name.</summary>
    public static IReadOnlyList<string> NotesIn(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder).Where(IsNote).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList()
            : Array.Empty<string>();

    private static bool IsNote(string path) =>
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> EnumerateKnowledgeFiles(string? root = null)
    {
        root ??= KnowledgeRoot;
        Directory.CreateDirectory(root);

        return Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(IsNote)
            .Where(path => !IsInGitFolder(path, root))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>True for files inside a <c>.git</c> folder (the shared checkout's history).</summary>
    private static bool IsInGitFolder(string path, string root) =>
        Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)
            .Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase));
}
