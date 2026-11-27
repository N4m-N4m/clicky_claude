namespace Clicky.Api;

/// <summary>Speech output turned off: replies are text only.</summary>
public sealed class NullSpeechSynthesizer : ISpeechSynthesizer
{
    public Task SpeakAsync(string text, CancellationToken ct = default) => Task.CompletedTask;
    public void StopPlayback() { }
    public void Dispose() { }
}
