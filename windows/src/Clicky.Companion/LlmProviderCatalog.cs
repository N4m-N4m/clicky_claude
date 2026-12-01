namespace Clicky.Companion;

/// <summary>
/// The AI services Clicky can use, all of which sign in through a locally
/// installed CLI (so they run on the user's subscription, not an API key).
/// The tray model menu, Settings and client construction all read this list.
/// </summary>
public static class LlmProviderCatalog
{
    public const string ClaudeCode = "claude-code";
    public const string Codex = "codex";

    public const string DefaultProvider = ClaudeCode;

    public sealed record ModelEntry(string Provider, string Model, string DisplayName);

    public static IReadOnlyList<ProviderChoice> Providers { get; } = new[]
    {
        new ProviderChoice(ClaudeCode, "Claude (your subscription, via Claude Code)"),
        new ProviderChoice(Codex, "OpenAI Codex OAuth"),
    };

    public static IReadOnlyList<ModelEntry> Models { get; } = new[]
    {
        new ModelEntry(ClaudeCode, "sonnet", "Claude Sonnet (subscription)"),
        new ModelEntry(ClaudeCode, "opus", "Claude Opus (subscription)"),
        new ModelEntry(ClaudeCode, "haiku", "Claude Haiku (subscription)"),
        new ModelEntry(Codex, "gpt-5.5", "GPT-5.5 (Codex OAuth)"),
        new ModelEntry(Codex, "gpt-5.4", "GPT-5.4 (Codex OAuth)"),
        new ModelEntry(Codex, "gpt-5.4-mini", "GPT-5.4 Mini (Codex OAuth)"),
        new ModelEntry(Codex, "gpt-5.3-codex", "GPT-5.3 Codex"),
        new ModelEntry(Codex, "gpt-5.3-codex-spark", "GPT-5.3 Codex Spark"),
    };

    public static IReadOnlyList<ModelEntry> ModelsFor(string provider) =>
        Models.Where(m => m.Provider == NormalizeProvider(provider)).ToList();

    /// <summary>Unknown or retired providers (anthropic/openai/zai API keys) fall back to the default.</summary>
    public static string NormalizeProvider(string? provider) =>
        Providers.Any(p => p.Value == provider) ? provider! : DefaultProvider;

    /// <summary>Returns the model if the provider offers it, otherwise that provider's first model.</summary>
    public static string NormalizeModel(string? provider, string? model)
    {
        var models = ModelsFor(NormalizeProvider(provider));
        return models.Any(m => m.Model == model) ? model! : models[0].Model;
    }

    /// <summary>
    /// The quick, cheap model for frequent small calls (a guide's step checks):
    /// the picked model writes the plan, this one follows it.
    /// </summary>
    public static string FastModel(string? provider) => NormalizeProvider(provider) switch
    {
        Codex => "gpt-5.4-mini",
        _ => "haiku",
    };

    public static string DisplayName(string provider, string model) =>
        Models.FirstOrDefault(m => m.Provider == provider && m.Model == model)?.DisplayName ?? model;
}
