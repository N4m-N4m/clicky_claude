using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clicky.Api;

/// <summary>
/// What model calls used: tokens in and out (cache reads and writes kept apart, since they
/// are priced differently), the cost Claude Code reports (the API price; on a subscription
/// it is what the turn would have cost, not a charge) and how many calls it took.
/// </summary>
public sealed record TurnUsage(
    long InputTokens = 0,
    long OutputTokens = 0,
    long CacheReadTokens = 0,
    long CacheWriteTokens = 0,
    decimal CostUsd = 0,
    int Calls = 0)
{
    public static readonly TurnUsage None = new();

    [JsonIgnore]
    public bool IsEmpty => Calls == 0 && InputTokens == 0 && OutputTokens == 0;

    /// <summary>Everything the model read: fresh input plus cached and newly cached context.</summary>
    [JsonIgnore]
    public long TotalInput => InputTokens + CacheReadTokens + CacheWriteTokens;

    /// <summary>What was used after <paramref name="before"/> was read from the same running total.</summary>
    public TurnUsage Since(TurnUsage before) => new(
        Math.Max(0, InputTokens - before.InputTokens),
        Math.Max(0, OutputTokens - before.OutputTokens),
        Math.Max(0, CacheReadTokens - before.CacheReadTokens),
        Math.Max(0, CacheWriteTokens - before.CacheWriteTokens),
        Math.Max(0, CostUsd - before.CostUsd),
        Math.Max(0, Calls - before.Calls));

    /// <summary>The usage of a source (zero for clients that don't count).</summary>
    public static TurnUsage Of(object? client) => (client as IUsageSource)?.Used ?? None;

    public static TurnUsage operator +(TurnUsage a, TurnUsage b) => new(
        a.InputTokens + b.InputTokens,
        a.OutputTokens + b.OutputTokens,
        a.CacheReadTokens + b.CacheReadTokens,
        a.CacheWriteTokens + b.CacheWriteTokens,
        a.CostUsd + b.CostUsd,
        a.Calls + b.Calls);

    /// <summary>"12.4k in · 830 out · $0.031" (no cost part when none was reported).</summary>
    public string Display()
    {
        var text = $"{Tokens(TotalInput)} in · {Tokens(OutputTokens)} out";
        if (CostUsd > 0) text += " · $" + CostUsd.ToString(CostUsd < 0.01m ? "0.000" : "0.00", CultureInfo.InvariantCulture);
        return text;
    }

    public static string Tokens(long count) => count switch
    {
        < 1000 => count.ToString(CultureInfo.InvariantCulture),
        < 100_000 => (count / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + "k",
        < 1_000_000 => (count / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k",
        _ => (count / 1_000_000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M",
    };

    /// <summary>
    /// Reads a Claude Code <c>result</c> line's <c>usage</c> and <c>total_cost_usd</c>.
    /// Null when the line carries neither.
    /// </summary>
    public static TurnUsage? FromClaudeResult(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return null;
        var hasUsage = result.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object;
        var cost = result.TryGetProperty("total_cost_usd", out var c) && c.TryGetDecimal(out var dc) ? dc : 0m;
        if (!hasUsage && cost == 0) return null;

        long Read(string key) =>
            hasUsage && usage.TryGetProperty(key, out var v) && v.TryGetInt64(out var n) ? n : 0;

        return new TurnUsage(
            Read("input_tokens"),
            Read("output_tokens"),
            Read("cache_read_input_tokens"),
            Read("cache_creation_input_tokens"),
            cost,
            Calls: 1);
    }
}

/// <summary>
/// A model client that counts what its calls used. The count only grows, so a caller
/// reads it before and after a turn and keeps the difference (see <see cref="TurnUsage.Since"/>).
/// </summary>
public interface IUsageSource
{
    TurnUsage Used { get; }
}

/// <summary>A thread-safe running total for an <see cref="IUsageSource"/>.</summary>
public sealed class UsageCounter
{
    private readonly object _lock = new();
    private TurnUsage _total = TurnUsage.None;

    public TurnUsage Total { get { lock (_lock) return _total; } }

    public void Add(TurnUsage? usage)
    {
        if (usage is null) return;
        lock (_lock) _total += usage;
    }
}
