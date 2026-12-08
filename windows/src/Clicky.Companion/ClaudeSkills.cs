using System.Diagnostics;
using System.IO;

namespace Clicky.Companion;

/// <summary>One of the user's Claude skills: a folder with a <c>SKILL.md</c>.</summary>
public sealed record ClaudeSkill(string Name, string Description, string Folder);

/// <summary>
/// The skills the user keeps for Claude Code (<c>%USERPROFILE%\.claude\skills\&lt;name&gt;\SKILL.md</c>).
/// Clicky's agent tasks run with their own Claude config folder per account, so they don't
/// see these on their own: <see cref="Link"/> makes the enabled ones project skills of the
/// agent folder, and the task's system prompt lists them so a plan can name the ones it wants.
/// </summary>
public static class ClaudeSkills
{
    /// <summary>The user's skills folder; <c>CLICKY_SKILLS_DIR</c> moves it (tests).</summary>
    public static string DefaultRoot =>
        Environment.GetEnvironmentVariable("CLICKY_SKILLS_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills");

    /// <summary>Every skill under <paramref name="root"/>, by name. Never throws.</summary>
    public static IReadOnlyList<ClaudeSkill> Discover(string? root = null)
    {
        root ??= DefaultRoot;
        var skills = new List<ClaudeSkill>();
        try
        {
            if (!Directory.Exists(root)) return skills;
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                var file = Path.Combine(folder, "SKILL.md");
                if (!File.Exists(file)) continue;
                string text;
                try { text = File.ReadAllText(file); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                var (name, description) = ReadFrontMatter(text);
                skills.Add(new ClaudeSkill(
                    string.IsNullOrWhiteSpace(name) ? Path.GetFileName(folder) : name!,
                    description ?? "",
                    folder));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("[SKILLS] could not read the skills folder", ex);
        }
        return skills.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// <c>name</c> and <c>description</c> from a SKILL.md's YAML front matter (single-line
    /// values, quoted or not, and <c>&gt;</c> / <c>|</c> blocks).
    /// </summary>
    internal static (string? Name, string? Description) ReadFrontMatter(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---") return (null, null);
        string? name = null, description = null;
        for (var i = 1; i < lines.Length && lines[i].Trim() != "---"; i++)
        {
            var line = lines[i];
            if (line.StartsWith(' ') || line.StartsWith('\t')) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value is ">" or "|" or ">-" or "|-")
            {
                var block = new List<string>();
                while (i + 1 < lines.Length && (lines[i + 1].StartsWith(' ') || lines[i + 1].StartsWith('\t') || lines[i + 1].Length == 0)
                       && lines[i + 1].Trim() != "---")
                    block.Add(lines[++i].Trim());
                value = string.Join(" ", block.Where(b => b.Length > 0));
            }
            value = Unquote(value);
            if (key == "name") name = value;
            else if (key == "description") description = value;
        }
        return (name, description);
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')
            ? value[1..^1].Replace("\\\"", "\"")
            : value;

    /// <summary>
    /// Makes <paramref name="enabled"/> project skills of <paramref name="projectRoot"/>
    /// (<c>.claude\skills\&lt;name&gt;</c>, a directory junction to the user's folder so edits show
    /// at once) and removes links to skills no longer enabled. Only links Clicky made are
    /// removed; a real folder there is left alone. Never throws.
    /// </summary>
    public static void Link(string projectRoot, IEnumerable<ClaudeSkill> enabled)
    {
        var target = Path.Combine(projectRoot, ".claude", "skills");
        try
        {
            Directory.CreateDirectory(target);
            var wanted = enabled.ToDictionary(s => Path.GetFileName(s.Folder), s => Path.GetFullPath(s.Folder), StringComparer.OrdinalIgnoreCase);

            foreach (var existing in Directory.EnumerateDirectories(target))
            {
                var info = new DirectoryInfo(existing);
                if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (wanted.TryGetValue(info.Name, out var source) &&
                    string.Equals(info.LinkTarget?.TrimEnd('\\'), source.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    wanted.Remove(info.Name); // already linked
                    continue;
                }
                info.Delete(); // removes the link, never what it points to
            }

            foreach (var (name, source) in wanted)
            {
                var link = Path.Combine(target, name);
                if (Directory.Exists(link)) continue; // a folder of the user's own
                if (!CreateJunction(link, source))
                    DebugLog.Write($"[SKILLS] could not link {name}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("[SKILLS] could not update the agent's skills", ex);
        }
    }

    /// <summary>A directory junction: unlike a symbolic link it needs neither admin rights nor developer mode.</summary>
    private static bool CreateJunction(string link, string source)
    {
        // mklink only understands backslashes; "C:/…" makes a junction that points nowhere.
        link = Path.GetFullPath(link);
        source = Path.GetFullPath(source);
        try
        {
            var start = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add(source);
            using var process = Process.Start(start);
            if (process is null) return false;
            process.WaitForExit(5000);
            return process.HasExited && process.ExitCode == 0 && Directory.Exists(link);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            DebugLog.Write("[SKILLS] mklink failed", ex);
            return false;
        }
    }

    /// <summary>
    /// Told to a task's agent: the skills it may use and, when the user wants to be asked,
    /// that it names the ones it wants in its plan and uses only the ones the user approved.
    /// </summary>
    public static string PromptFor(IReadOnlyList<ClaudeSkill> enabled, bool askFirst)
    {
        if (enabled.Count == 0) return "";
        var list = string.Join(Environment.NewLine, enabled.Select(s => $"- {s.Name}: {Clip(s.Description, 220)}"));
        var rule = askFirst
            ? "When one or more fit the task, name them in your plan's `skills` list. Use a skill only when the " +
              "plan's answer lists it as approved; without an approved plan, don't use any."
            : "Use the ones that fit the task without asking.";
        return $"""
            The user's Claude skills, available to you as project skills:
            {list}
            {rule}
            """;
    }

    private static string Clip(string text, int max)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }
}

/// <summary>A skill offered in a plan, with what it does (null when it isn't installed).</summary>
public sealed record SkillChoice(string Name, string? Description);
