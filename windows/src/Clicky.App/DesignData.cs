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

    // ===== Panel (the island grown to full size) =====

    public static CompanionViewModel PanelChat() => new() { LlmModelDisplay = "panel" };
    public static CompanionViewModel PanelEmpty() => new() { LlmModelDisplay = "panel-empty" };
    public static CompanionViewModel PanelSettings() => new() { LlmModelDisplay = "panel-settings" };
    public static CompanionViewModel PanelKnowledge() => new() { LlmModelDisplay = "panel-knowledge" };

    /// <summary>
    /// A throwaway store with sessions across the day groups (the long title tests
    /// trimming); the newest is current. <paramref name="empty"/> = a new chat.
    /// </summary>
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
        Session(TimeSpan.FromDays(3), Ask("what does this excel error mean #SPILL!", "The formula wants to fill several cells and something is in the way. Clear the cells below it."));
        Session(TimeSpan.FromDays(1), new SessionTurn(clock, SessionTurnMode.Guide, "set up a pivot table for this sheet", null));
        Session(TimeSpan.FromHours(3), Ask("why does my build fail with the type or namespace name could not be found even though the project is referenced in the solution", "The reference is in the solution but not in this project. Right-click Dependencies, Add Project Reference, tick the project, rebuild."));
        Session(TimeSpan.FromMinutes(20),
            Ask("why does my build say the type or namespace could not be found?", "That error means the compiler can't see the project that defines the type. Add a project reference, then rebuild."),
            new SessionTurn(clock, SessionTurnMode.Do, "add the reference for me", "Added a reference from Clicky.App to Clicky.Overlay and rebuilt: 0 errors."),
            Ask("and where do I see the references?", "In Solution Explorer: expand the project, then Dependencies, then Projects. The one you just added is there."));

        if (empty) store.StartNew();
        return store;
    }
}
