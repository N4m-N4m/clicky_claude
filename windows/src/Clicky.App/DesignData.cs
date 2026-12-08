using Clicky.Companion;

namespace Clicky.App;

/// <summary>Populated view models for rendering views with WpfSnapshot.</summary>
public static class DesignData
{
    public static CompanionViewModel PromptEmpty() => new() { LlmModelDisplay = "Claude Sonnet (subscription)" };

    public static CompanionViewModel PromptThinking() => new()
    {
        LlmModelDisplay = "Claude Sonnet (subscription)",
        LastPromptText = "what does this error in the terminal mean?",
        VoiceState = VoiceState.Processing,
    };

    public static CompanionViewModel PromptReply() => new()
    {
        LlmModelDisplay = "Claude Sonnet (subscription)",
        LastPromptText = "what does this error in the terminal mean?",
        ResponseText = "that's a missing .NET 8 runtime. the tests target net8 but only 9 and 10 are installed, so either install the 8 runtime or set DOTNET_ROLL_FORWARD to Major before running them.",
    };

    /// <summary>The card after a reply, with the rate row's comment box open (a thumbs-down picked).</summary>
    public static CompanionViewModel PromptReviewOpen() => new()
    {
        LlmModelDisplay = "card-review-open",
        LastPromptText = "explore my blender scene and fix the uv seams on the pants",
        ResponseText = "the seams run down the outside of each leg, which is why the islands lean. mark a seam on the inner leg instead, then unwrap again. ask me to do it and i can make that change inside blender for you.",
    };

    public static CompanionViewModel PromptLongReply() => new()
    {
        LlmModelDisplay = "Claude Opus (subscription)",
        LastPromptText = "explain everything on this screen in detail, every panel, what it does and how they connect to each other, and what I should look at first",
        ResponseText = string.Join("\n\n", Enumerable.Repeat(
            "the left panel is the solution explorer. it lists every project in the solution and the files inside them; double clicking a file opens it in the editor in the middle. the bottom panel is the output window, which shows build and test results.", 6)),
    };

    public static CompanionViewModel PromptTaskRunning() => new()
    {
        LlmModelDisplay = "Claude Sonnet (subscription)",
        LastPromptText = "@research: what changed in .NET 10 for WPF apps?",
        ResponseText = "Found the release notes; checking the WPF section now.",
        IsAgentRunning = true,
        AgentProgressText = "Reading learn.microsoft.com/dotnet/core/whats-new/dotnet-10…",
    };

    // Island pills: LlmModelDisplay "compact" tells the design-time IslandWindow to render the pill.
    public static CompanionViewModel IslandListening() => new()
    {
        LlmModelDisplay = "compact",
        VoiceState = VoiceState.Listening,
        InputLevel = 0.7,
    };

    public static CompanionViewModel IslandThinking() => new()
    {
        LlmModelDisplay = "compact",
        LastPromptText = "why does my build say the type or namespace could not be found?",
        VoiceState = VoiceState.Processing,
    };

    public static CompanionViewModel IslandTask() => new()
    {
        LlmModelDisplay = "compact",
        IsAgentRunning = true,
        AgentProgressText = "Reading learn.microsoft.com/dotnet/core/whats-new…",
    };

    public static CompanionViewModel IslandDone() => new()
    {
        LlmModelDisplay = "compact",
        ResponseText = "that error means the compiler can't see the project that defines the type. add a project reference, then rebuild.",
    };

    public static CompanionViewModel PromptError() => new()
    {
        LlmModelDisplay = "Claude Sonnet (subscription)",
        LastPromptText = "where is the save button?",
        LastError = "Claude Code exited before finishing the answer. Check that `claude` is installed and signed in (run `claude` then /login).",
    };

    /// <summary>
    /// The right-click report menu as it opens over a reply (a read-only field, so Copy and
    /// Select all come first). WpfSnapshot: --type ReportMenuPreview.
    /// </summary>
    public sealed class ReportMenuPreview : System.Windows.Controls.UserControl
    {
        public ReportMenuPreview()
        {
            var field = new System.Windows.Controls.TextBox { IsReadOnly = true, Text = "reply" };
            var service = new ReportService(new IssueReportStore(System.IO.Path.GetTempPath()),
                () => Array.Empty<KeyValuePair<string, string>>(), () => Array.Empty<SessionTurn>(), (_, _) => { });
            var menu = service.BuildMenu(new System.Windows.Window(), field);
            // A context menu can't be placed in a tree: lay it out alone and show a picture of it.
            menu.ApplyTemplate();
            menu.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            menu.Arrange(new System.Windows.Rect(menu.DesiredSize));
            menu.UpdateLayout();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(menu.DesiredSize.Width), (int)Math.Ceiling(menu.DesiredSize.Height), 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(menu);
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x5A, 0x60, 0x6B));
            Content = new System.Windows.Controls.Border
            {
                Padding = new System.Windows.Thickness(24),
                Child = new System.Windows.Controls.Image { Source = bitmap, Stretch = System.Windows.Media.Stretch.None,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Left, VerticalAlignment = System.Windows.VerticalAlignment.Top },
            };
        }
    }

    /// <summary>The guide card after the guide ended (see GuideCardWindow's design constructor).</summary>
    public static string GuideFinished() => "guide-finished";

    /// <summary>The Allow/Deny window asking to start an agent's plan.</summary>
    public static string PlanApproval() => "plan";
    public static string PlanWithSkills() => "plan-skills";

    /// <summary>The guide card while the app is mapped once, before the first step.</summary>
    public static string GuidePreparing() => "guide-preparing";

    // ===== Panel (the island grown to full size) =====

    public static CompanionViewModel PanelChat() => new() { LlmModelDisplay = "panel" };
    public static CompanionViewModel PanelEmpty() => new() { LlmModelDisplay = "panel-empty" };
    public static CompanionViewModel PanelSettings() => new() { LlmModelDisplay = "panel-settings" };
    public static CompanionViewModel PanelKnowledge() => new() { LlmModelDisplay = "panel-knowledge" };
    public static CompanionViewModel PanelSettingsVoice() => new() { LlmModelDisplay = "panel-settings-voice" };
    public static CompanionViewModel PanelSettingsShortcuts() => new() { LlmModelDisplay = "panel-settings-shortcuts" };
    public static CompanionViewModel PanelSettingsSkills() => new() { LlmModelDisplay = "panel-settings-skills" };
    public static CompanionViewModel PanelSettingsSharing() => new() { LlmModelDisplay = "panel-settings-sharing" };
    public static CompanionViewModel PanelSettingsPrompt() => new() { LlmModelDisplay = "panel-settings-prompt" };
    public static CompanionViewModel PanelSettingsGeneral() => new() { LlmModelDisplay = "panel-settings-general" };
    public static CompanionViewModel PanelSearch() => new() { LlmModelDisplay = "panel-search-dependencies" };
    public static CompanionViewModel PanelSearchNone() => new() { LlmModelDisplay = "panel-search-zebra" };
    public static CompanionViewModel PanelFilterGuides() => new() { LlmModelDisplay = "panel-filter-guides" };

    /// <summary>
    /// A throwaway store with sessions across the day groups (the long title tests
    /// trimming); the newest is current. <paramref name="empty"/> = a new chat.
    /// </summary>
    /// <summary>Three accounts: the default sign-in resting after its limit, a second one in use, a third waiting.</summary>
    internal static ClaudeAccountStore SampleAccounts()
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clicky-design-accounts", Guid.NewGuid().ToString("N"));
        var now = DateTimeOffset.Now;
        var store = new ClaudeAccountStore(root, () => now);
        store.Describe(ClaudeAccount.DefaultId, "me@example.com", "max");
        store.Add("work@example.com", System.IO.Path.Combine(store.AccountsDirectory, "a1b2c3d4"), "pro");
        store.Add("side-project@example.com", System.IO.Path.Combine(store.AccountsDirectory, "e5f6a7b8"), "pro");
        store.MarkLimited("You've hit your 5-hour limit · resets 10:30pm (Europe/Budapest)");
        return store;
    }

    internal static SessionStore SampleSessions(bool empty = false)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "clicky-design-sessions", Guid.NewGuid().ToString("N"));
        var now = DateTimeOffset.Now;
        var clock = now;
        var store = new SessionStore(root, () => clock);

        void Session(TimeSpan ago, params SessionTurn[] turns)
        {
            clock = now - ago;
            store.StartNew();
            foreach (var t in turns) store.Record(t);
        }

        SessionTurn Ask(string q, string a) => new(clock, SessionTurnMode.Ask, q, a);

        Session(TimeSpan.FromDays(12), Ask("how do I export a gif from photoshop", "File, Export, Save for Web (Legacy). Pick GIF in the preset list."));
        Session(TimeSpan.FromDays(5), new SessionTurn(clock, SessionTurnMode.Do, "@research what's new in .NET 10 for WPF",
            "Fluent theme is now built in, plus faster startup and better high-DPI handling.",
            Details: new TurnDetails(Usage: new Clicky.Api.TurnUsage(4_210, 2_380, 61_800, 12_400, 0.284m, 1))));
        Session(TimeSpan.FromDays(3), Ask("what does this excel error mean #SPILL!", "The formula wants to fill several cells and something is in the way. Clear the cells below it."));
        Session(TimeSpan.FromDays(1), new SessionTurn(clock, SessionTurnMode.Guide, "set up a pivot table for this sheet", null));
        Session(TimeSpan.FromHours(3), Ask("why does my build fail with the type or namespace name could not be found even though the project is referenced in the solution", "The reference is in the solution but not in this project. Right-click Dependencies, Add Project Reference, tick the project, rebuild."));
        Session(TimeSpan.FromMinutes(20),
            Ask("why does my build say the type or namespace could not be found?", "That error means the compiler can't see the project that defines the type. Add a project reference, then rebuild.")
                with { Details = new TurnDetails(Usage: new Clicky.Api.TurnUsage(3, 182, 21_450, 0, 0.0184m, 1)) },
            new SessionTurn(clock, SessionTurnMode.Do, "add the reference for me", "Added a reference from Clicky.App to Clicky.Overlay and rebuilt: 0 errors.", Rating: TurnRating.Good,
                Details: new TurnDetails(Usage: new Clicky.Api.TurnUsage(1_204, 3_910, 148_300, 22_100, 0.512m, 1))),
            Ask("and where do I see the references?", "In Solution Explorer: expand the project, then Dependencies, then Projects. The one you just added is there."),
            // A guide that stopped partway: its plan shows which steps were done and where it ended.
            new SessionTurn(clock, SessionTurnMode.Guide, "show me how to set the startup project", "Guide stopped.",
                Details: new TurnDetails(App: "Visual Studio",
                    Steps: new[] { "Right-click the Clicky.App project in Solution Explorer", "Choose Set as Startup Project (not finished)" },
                    Outcome: "not finished, 1 repeated checks",
                    Plan: new[]
                    {
                        "Right-click the Clicky.App project in Solution Explorer",
                        "Choose Set as Startup Project",
                        "Press F5 to run it",
                    },
                    Goal: "Set Clicky.App as the startup project and run it",
                    PlanningUsage: new Clicky.Api.TurnUsage(2_950, 610, 0, 4_800, 0.087m, 1),
                    CheckingUsage: new Clicky.Api.TurnUsage(18_400, 940, 52_000, 6_100, 0.031m, 6))));

        if (empty) store.StartNew();
        return store;
    }
}
