using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Clicky.Api;

/// <summary>
/// Which Claude sign-in the <c>claude</c> processes use. Each extra account is its
/// own Claude Code config folder (<c>CLAUDE_CONFIG_DIR</c>), signed in with
/// <c>claude auth login</c>; Clicky never reads the tokens inside. The app sets the
/// two hooks; by default every process uses Claude Code's normal sign-in.
/// </summary>
public static class ClaudeCodeAccounts
{
    /// <summary>The config folder of the account to use now; null = Claude Code's default sign-in.</summary>
    public static Func<string?> ConfigDirectory { get; set; } = () => null;

    /// <summary>
    /// Called with Claude's message when the account in use hit its usage limit.
    /// Returns true when another account is now in use, so the request is retried on it.
    /// </summary>
    public static Func<string, bool> SwitchAfterLimit { get; set; } = _ => false;

    /// <summary>At most this many switches for one request (each account is tried once).</summary>
    public const int MaxSwitchesPerRequest = 8;

    /// <summary>"You've hit your 5-hour limit · resets 10:30pm", "out of usage credits", …</summary>
    public static bool IsUsageLimit(string? text) =>
        text is not null &&
        text.Contains("limit", StringComparison.OrdinalIgnoreCase) &&
        (text.Contains("hit your", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("usage", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("resets", StringComparison.OrdinalIgnoreCase));

    /// <summary>What <c>claude auth status</c> says about one config folder.</summary>
    public sealed record AuthStatus(bool LoggedIn, string? Email, string? Plan);

    /// <summary>Runs <c>claude auth status --json</c> for <paramref name="configDirectory"/> (null = default).</summary>
    public static async Task<AuthStatus> StatusAsync(string? configDirectory, CancellationToken ct = default)
    {
        var psi = Start(configDirectory, "auth", "status", "--json");
        psi.RedirectStandardOutput = true;
        psi.StandardOutputEncoding = new UTF8Encoding(false);
        psi.CreateNoWindow = true;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start Claude Code.");
        var output = await process.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return ParseStatus(output);
    }

    internal static AuthStatus ParseStatus(string json)
    {
        try
        {
            var start = json.IndexOf('{');
            if (start < 0) return new AuthStatus(false, null, null);
            using var doc = JsonDocument.Parse(json[start..]);
            var root = doc.RootElement;
            string? Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var loggedIn = root.TryGetProperty("loggedIn", out var l) && l.ValueKind == JsonValueKind.True;
            return new AuthStatus(loggedIn, Str("email"), Str("subscriptionType") ?? Str("plan"));
        }
        catch (JsonException)
        {
            return new AuthStatus(false, null, null);
        }
    }

    /// <summary>
    /// Opens a console window running <c>claude auth login</c> for the folder: the browser opens
    /// and the user signs in with the account to add. Completes when the window closes.
    /// </summary>
    public static async Task LoginAsync(string configDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(configDirectory);
        var psi = Start(configDirectory, "auth", "login", "--claudeai");
        psi.CreateNoWindow = false; // its own console: the CLI prints the link and waits there
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start Claude Code.");
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    private static ProcessStartInfo Start(string? configDirectory, params string[] arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ClaudeCodeCliProcess.ExecutablePath,
            UseShellExecute = false,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        ClaudeCodeCliProcess.ApplyEnvironment(psi, configDirectory);
        return psi;
    }
}
