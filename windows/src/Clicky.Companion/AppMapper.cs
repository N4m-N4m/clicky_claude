using System.IO;
using Clicky.Api;

namespace Clicky.Companion;

/// <summary>
/// Clicky's knowledge about each app, one folder per app under
/// <c>%APPDATA%\Clicky\knowledge\apps\&lt;app&gt;</c>: <c>overview.md</c> (the map
/// <see cref="AppMapper"/> writes), <c>guides.md</c> (what worked and what didn't in
/// earlier guides) and any notes the user adds. Questions asked while the app is in
/// front read the whole folder; a guide's planner gets it before it plans. Older
/// single files (<c>apps\&lt;app&gt;.md</c>) are moved into their folder on first use.
/// </summary>
public sealed class AppProfiles
{
    public const string OverviewFile = "overview.md";
    public const string GuidesFile = "guides.md";

    /// <summary>What a guide's research found out about doing things in the app (newest <see cref="ResearchKept"/>).</summary>
    public const string ResearchFile = "research.md";

    public const int ResearchKept = 12;

    /// <summary>Guides kept per app in <see cref="GuidesFile"/> (the newest).</summary>
    public const int GuidesKept = 20;

    private bool _migrated;

    public AppProfiles(string? root = null) => Root = root ?? DefaultRoot;

    public static string DefaultRoot => Path.Combine(KnowledgeContextProvider.KnowledgeRoot, "apps");

    public string Root { get; }

    /// <summary>"Fusion360" → "fusion360": the folder name for an app's process name.</summary>
    public static string SafeName(string app)
    {
        var safe = string.Concat(app.Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'));
        return safe.Length == 0 ? "app" : safe;
    }

    public string FolderFor(string app)
    {
        Migrate();
        return Path.Combine(Root, SafeName(app));
    }

    /// <summary>The app's overview (the mapper's notes).</summary>
    public string PathFor(string app) => Path.Combine(FolderFor(app), OverviewFile);

    /// <summary>The overview alone; null when the app hasn't been mapped.</summary>
    public string? Read(string app)
    {
        var path = PathFor(app);
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
    }

    /// <summary>
    /// Everything Clicky knows about the app: the overview first, then the folder's other
    /// notes, each under its file name. Null when the folder holds nothing.
    /// </summary>
    public string? ReadAll(string app)
    {
        var folder = FolderFor(app);
        var shared = SharedFolderFor(app);
        if (!Directory.Exists(folder) && shared is null) return null;
        var sb = new System.Text.StringBuilder();
        if (Read(app)?.Trim() is { Length: > 0 } overview) sb.AppendLine(overview);
        // The folder's other notes, behaviours\ included, then what others shared about the app.
        foreach (var (root, label) in new[] { (folder, ""), (shared, "shared/") })
        {
            if (root is null || !Directory.Exists(root)) continue;
            foreach (var file in NotesBelow(root))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (label.Length == 0 && relative.Equals(OverviewFile, StringComparison.OrdinalIgnoreCase)) continue;
                string text;
                try { text = File.ReadAllText(file).Trim(); } catch (IOException) { continue; }
                if (text.Length == 0) continue;
                if (sb.Length > 0) sb.AppendLine();
                sb.Append("--- ").Append(label).Append(relative).AppendLine(" ---").AppendLine(text);
            }
        }
        if (KnowledgeContextProvider.ScriptsFor(app, Path.GetDirectoryName(Root)) is { Length: > 0 } scripts)
            sb.AppendLine().AppendLine(scripts);
        var all = sb.ToString().Trim();
        return all.Length == 0 ? null : all;
    }

    /// <summary>The app's folder in the shared checkout, when others shared notes on it.</summary>
    public string? SharedFolderFor(string app)
    {
        var knowledge = Path.GetDirectoryName(Root);
        if (knowledge is null) return null;
        var folder = Path.Combine(knowledge, SharedKnowledge.FolderName, "apps", SafeName(app));
        return Directory.Exists(folder) ? folder : null;
    }

    /// <summary>Notes in a folder and below it (behaviours\…), top level first, by name.</summary>
    private static IEnumerable<string> NotesBelow(string folder) =>
        KnowledgeContextProvider.EnumerateKnowledgeFiles(folder)
            .OrderBy(f => Path.GetRelativePath(folder, f).Count(c => c == Path.DirectorySeparatorChar))
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase);

    public void Save(string app, string markdown)
    {
        var path = PathFor(app);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", markdown.Trim() + Environment.NewLine);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>
    /// Adds how a guide went to the app's <see cref="GuidesFile"/>: the goal, whether it got
    /// done, the steps that worked and what didn't. The next guide in the app reads it, so a
    /// route that failed isn't offered first again. Keeps the newest <see cref="GuidesKept"/>.
    /// </summary>
    public void AddGuide(string app, string goal, bool success, IReadOnlyList<string> steps,
        IReadOnlyList<string>? problems, DateTimeOffset when)
    {
        var entry = new System.Text.StringBuilder();
        entry.Append("## ").Append(Clip(goal, 160)).Append(" (").Append(when.ToString("yyyy-MM-dd"))
            .Append(success ? ", done" : ", not finished").AppendLine(")");
        if (steps.Count > 0)
        {
            entry.AppendLine(success ? "steps that worked:" : "steps the user got through:");
            foreach (var step in steps.Take(25)) entry.Append("- ").AppendLine(Clip(step, 200));
        }
        if (problems is { Count: > 0 })
        {
            entry.AppendLine("what didn't work:");
            foreach (var problem in problems) entry.Append("- ").AppendLine(Clip(problem, 300));
        }

        var path = Path.Combine(FolderFor(app), GuidesFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var header = $"# Guides in {app}{Environment.NewLine}{Environment.NewLine}" +
                     $"How earlier guides went, newest last. Written by Clicky.{Environment.NewLine}";
        var entries = new List<string>();
        if (File.Exists(path))
        {
            var old = File.ReadAllText(path);
            var first = old.IndexOf("\n## ", StringComparison.Ordinal);
            if (first >= 0)
                entries.AddRange(old[(first + 1)..].Split("\n## ").Select(e => (e.StartsWith("## ") ? e : "## " + e).TrimEnd()));
        }
        entries.Add(entry.ToString().TrimEnd());
        var kept = entries.Skip(Math.Max(0, entries.Count - GuidesKept));
        File.WriteAllText(path + ".tmp", header + Environment.NewLine + string.Join(Environment.NewLine + Environment.NewLine, kept) + Environment.NewLine);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static string Clip(string text, int max)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    /// <summary>
    /// Keeps a research answer (a "## goal" section) in the app's <see cref="ResearchFile"/>, newest
    /// last; an answer for the same heading replaces the older one.
    /// </summary>
    public void AddResearch(string app, string markdown, DateTimeOffset when)
    {
        const string nl = "\n";
        var entry = markdown.Trim().ReplaceLineEndings(nl);
        if (!entry.StartsWith("## ", StringComparison.Ordinal)) entry = "## " + entry;
        var heading = entry.Split(nl)[0].Trim();
        var path = Path.Combine(FolderFor(app), ResearchFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var entries = new List<string>();
        if (File.Exists(path))
        {
            var old = File.ReadAllText(path).ReplaceLineEndings(nl);
            var first = old.IndexOf(nl + "## ", StringComparison.Ordinal);
            if (first >= 0)
                entries.AddRange(old[(first + 1)..].Split(nl + "## ").Select(e => (e.StartsWith("## ") ? e : "## " + e).TrimEnd()));
        }
        entries.RemoveAll(e => e.Split(nl)[0].Trim().Equals(heading, StringComparison.OrdinalIgnoreCase));
        entries.Add(entry + nl + nl + $"(looked into on {when:yyyy-MM-dd})");
        var header = $"# How things are done in {app}" + nl + nl +
                     "What Clicky found out when a guide couldn't plan from the screen alone. Newest last." + nl;
        var kept = entries.Skip(Math.Max(0, entries.Count - ResearchKept));
        File.WriteAllText(path + ".tmp", header + nl + string.Join(nl + nl, kept) + nl);
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>Moves notes from the old one-file-per-app layout into their folders (once per instance).</summary>
    private void Migrate()
    {
        if (_migrated) return;
        _migrated = true;
        MigrateLayout();
    }

    /// <summary>Moves <c>apps\&lt;app&gt;.md</c> files into <c>apps\&lt;app&gt;\overview.md</c>. Safe to call any time.</summary>
    public void MigrateLayout()
    {
        if (!Directory.Exists(Root)) return;
        foreach (var file in Directory.EnumerateFiles(Root, "*.md").ToList())
        {
            try
            {
                var folder = Path.Combine(Root, Path.GetFileNameWithoutExtension(file));
                Directory.CreateDirectory(folder);
                var target = Path.Combine(folder, OverviewFile);
                if (File.Exists(target)) continue; // never overwrite a newer map
                File.Move(file, target);
                DebugLog.Write($"[MAP] moved {Path.GetFileName(file)} into its app folder");
            }
            catch (IOException ex) { DebugLog.Write("[MAP] could not move app notes", ex); }
        }
    }
}

/// <summary>
/// The first time a guide runs in an app, an agent studies the app (without
/// changing anything) and writes Clicky's notes on it: how it can be driven
/// (MCP server, command line, scripting, UI Automation), what its menus and
/// panels are called, and where it shows state and history. Later guides and
/// questions read those notes instead of working from pixels alone.
/// </summary>
public sealed class AppMapper
{
    /// <summary>Mapping is a one-time cost, but a guide shouldn't wait on it forever.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromMinutes(4);

    /// <summary>Read-only tools: looking at windows and the web, never clicking or typing.</summary>
    public static readonly IReadOnlyList<string> AllowedTools = new[]
    {
        "mcp__clicky__look", "mcp__clicky__windows", "mcp__clicky__inspect",
        "Read", "Glob", "Grep", "WebSearch", "WebFetch",
        "Bash(where:*)", "Bash(reg query:*)", "Bash(ls:*)",
    };

    /// <summary>Finished actions listed under the current one while mapping.</summary>
    public const int ProgressShown = 3;

    /// <summary>
    /// The guide card's text while an app is mapped (<c>GuideCardWindow.ShowPreparing</c> reads it):
    /// "Getting to know {app} first: {now}", then "why …", "done …" and "time m:ss" lines.
    /// </summary>
    public static string Progress(string app, string now, string? why, IReadOnlyList<string> done, TimeSpan elapsed,
        string? title = null)
    {
        var sb = new System.Text.StringBuilder($"{title ?? $"Getting to know {app} first"}: {now}");
        if (!string.IsNullOrWhiteSpace(why)) sb.Append("\nwhy ").Append(why);
        foreach (var d in done) sb.Append("\ndone ").Append(d);
        sb.Append("\ntime ").Append($"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}");
        return sb.ToString();
    }

    /// <summary>The first sentence of the agent's note, one line, at most 140 characters; "" when none.</summary>
    internal static string FirstSentence(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim().TrimStart('#', '-', '*', ' ');
        if (line.Length == 0) return "";
        var end = line.IndexOfAny(new[] { '.', '!', '?' });
        if (end > 0 && end < line.Length - 1) line = line[..(end + 1)];
        return line.Length <= 140 ? line : line[..139] + "…";
    }

    private readonly AgentTaskRunner _runner;
    private readonly AgentWorkspace _workspace;
    private readonly Func<string> _model;
    private readonly AppProfiles _profiles;
    private readonly HashSet<string> _failedThisRun = new(StringComparer.OrdinalIgnoreCase);

    public AppMapper(AgentTaskRunner runner, AgentWorkspace workspace, Func<string> model, AppProfiles? profiles = null)
    {
        _runner = runner;
        _workspace = workspace;
        _model = model;
        _profiles = profiles ?? new AppProfiles();
    }

    public AppProfiles Profiles => _profiles;

    public static string BuildPrompt(string app, string windowTitle) => $$"""
        map the app "{{app}}" (its window in front is titled "{{windowTitle}}") so clicky can guide the user
        through it and automate it later. look, don't touch: never click, type or change anything in the
        app or on disk. use the windows and inspect tools on its window, look at the screen, check the
        configured mcp servers and the web.

        find out:
        - what it is and its version, and where it is installed.
        - how it can be driven without the mouse, best first: an mcp server for it (configured or one
          that exists), a command line or headless mode, scripting (com automation, extendscript or uxp,
          python, macros), and how much of it ui automation exposes (which menus, panels and dialogs have
          names).
        - its main menus, the panels and tools a beginner needs, and what the app calls them.
        - where it shows state and history: undo history, history panel, status bar, title bar, selection
          indicators, so a guide can tell whether a step worked.
        - pitfalls: modes, things that look clickable but aren't, common dialogs.

        these notes may be shared with other people who use {{app}}: write only about the software. never
        mention the user, their files, documents, folders, accounts or what they are working on.

        reply with only the notes, as markdown under 70 lines, starting with "# {{app}}". plain facts, no
        preamble, nothing about this task.
        """;

    /// <summary>
    /// Clicky's notes on <paramref name="app"/>; maps it first when there are none
    /// (status reports progress). Null when mapping failed or timed out: the guide
    /// then goes ahead without notes, and the next run tries again.
    /// </summary>
    public async Task<string?> NotesForAsync(string app, string windowTitle, Action<string> status, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(app) || app == "?") return null;
        if (_profiles.Read(app)?.Trim() is { Length: > 0 }) return _profiles.ReadAll(app);
        lock (_failedThisRun) if (_failedThisRun.Contains(app)) return null;

        DebugLog.Write($"[MAP] start app={app}");
        try
        {
            var finished = await RunReadOnlyAsync(app, BuildPrompt(app, windowTitle), $"Getting to know {app} first",
                "once per app, before its first guide", TimeLimit, null, status, ct).ConfigureAwait(false);
            var notes = finished.Result?.Trim() ?? "";
            var start = notes.IndexOf('#');
            if (finished.IsError || start < 0)
            {
                DebugLog.Write($"[MAP] failed app={app} error={finished.IsError} chars={notes.Length}");
                lock (_failedThisRun) _failedThisRun.Add(app);
                return null;
            }

            notes = notes[start..].Trim();
            _profiles.Save(app, notes);
            DebugLog.Write($"[MAP] saved app={app} chars={notes.Length} seconds={finished.Duration.TotalSeconds:0}");
            return _profiles.ReadAll(app) ?? notes; // with any notes already in the folder
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            DebugLog.Write($"[MAP] timed out app={app}");
            lock (_failedThisRun) _failedThisRun.Add(app);
            return null;
        }
    }

    /// <summary>A guide's research has longer to look: reading an add-on's code and docs takes a while.</summary>
    public static readonly TimeSpan ResearchTimeLimit = TimeSpan.FromMinutes(4);

    public static string BuildResearchPrompt(string app, string goal, string whatFailed) => $$"""
        the user wants to do this in "{{app}}": {{goal}}

        a step-by-step guide planned from the screen alone couldn't get there:
        {{whatFailed}}

        apps and add-ons don't show everything they can do on screen. find out how this is really done,
        without changing anything (never click, type, run operators or edit files):
        - read the feature's own code and docs when they are on this pc. for blender, add-ons live in
          %APPDATA%\Blender Foundation\Blender\<version>\scriptsddons and extensions\<repo>\<name>: read
          bl_info / blender_manifest.toml, the operators (bl_idname, bl_label, poll(), their properties and
          what each option does), the panels that show them and any readme. other apps: their plugin or
          script folders and help files.
        - the app's mcp server when one is configured, for read-only questions (what is selected, which
          operators exist).
        - the manual, the add-on's page and forum answers on the web.

        answer, as markdown under 45 lines, facts only:
        - can it be done as the user asks? if not exactly, the closest way (another mode, option, tool or
          add-on) and what it costs them.
        - the exact route: where the command is (menu / panel / tab and its label), what must be selected
          or active first and in which order, modifier keys, the options to set and their values.
        - what makes it fail (poll conditions, required counts, modes) and how to tell it worked.
        start with "## {{Clip(goal, 80)}}". never mention the user's files or what they are working on.
        """;

    /// <summary>
    /// When a guide can't plan from the screen (or keeps going round the same route): an agent looks
    /// into how the app really does it, read-only, and the answer goes to the planner. It is also
    /// kept in the app's <see cref="AppProfiles.ResearchFile"/>, so the next guide there starts from it.
    /// Null when the research found nothing or timed out.
    /// </summary>
    public async Task<string?> ResearchAsync(string app, string goal, string whatFailed, IReadOnlyList<string>? readFolders,
        Action<string> status, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(app) || app == "?") return null;
        DebugLog.Write($"[RESEARCH] start app={app}");
        try
        {
            var finished = await RunReadOnlyAsync(app, BuildResearchPrompt(app, goal, whatFailed), $"Looking into how {app} does this",
                "reading what the app and its add-ons can do", ResearchTimeLimit, readFolders, status, ct).ConfigureAwait(false);
            var text = finished.Result?.Trim() ?? "";
            var start = text.IndexOf("##", StringComparison.Ordinal);
            if (finished.IsError || start < 0)
            {
                DebugLog.Write($"[RESEARCH] failed app={app} error={finished.IsError} chars={text.Length}");
                return null;
            }
            text = text[start..].Trim();
            try { _profiles.AddResearch(app, text, DateTimeOffset.Now); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { DebugLog.Write("[RESEARCH] could not save", ex); }
            DebugLog.Write($"[RESEARCH] done app={app} chars={text.Length} seconds={finished.Duration.TotalSeconds:0}");
            return text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            DebugLog.Write($"[RESEARCH] timed out app={app}");
            return null;
        }
    }

    private static string Clip(string text, int max)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    /// <summary>
    /// Runs one read-only agent (look, read, search; never act or control) and reports its progress
    /// on the guide card: what it does now, why in its own words, what it did, and the time taken.
    /// </summary>
    private async Task<AgentTaskEvent.Finished> RunReadOnlyAsync(string app, string prompt, string title, string first,
        TimeSpan timeLimit, IReadOnlyList<string>? readFolders, Action<string> status, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var done = new List<string>();
        string now = first;
        string? why = null;
        void Report()
        {
            List<string> recent;
            lock (done) recent = done.TakeLast(ProgressShown).ToList();
            status(Progress(app, now, why, recent, clock.Elapsed, title));
        }
        Report();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeLimit);
        var mcp = _workspace.Prepare();
        var launch = new AgentTaskLaunch(
            Prompt: prompt,
            WorkingDirectory: _workspace.Root,
            Model: _model(),
            AgentName: null,
            McpConfigPath: mcp,
            AllowedTools: AllowedTools,
            PermissionPromptTool: _workspace.McpScriptPath is null ? null : AgentTaskRunner.DefaultPermissionPromptTool,
            AppendSystemPrompt: _workspace.SystemPromptAddition(),
            AddDirectories: readFolders);

        // A tick each few seconds keeps the elapsed time moving while one tool runs long.
        using var ticker = new System.Threading.Timer(_ => Report(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        return await _runner.RunAsync(launch, evt =>
        {
            switch (evt)
            {
                case AgentTaskEvent.Step step:
                    lock (done) if (now != first) done.Add(now);
                    now = step.Description;
                    Report();
                    break;
                case AgentTaskEvent.Note note when FirstSentence(note.Text) is { Length: > 0 } said:
                    // The agent's own words say why it does what it does next.
                    why = said;
                    Report();
                    break;
            }
        }, limit.Token).ConfigureAwait(false);
    }
}
