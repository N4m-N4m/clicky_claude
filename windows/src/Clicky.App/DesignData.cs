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
}
