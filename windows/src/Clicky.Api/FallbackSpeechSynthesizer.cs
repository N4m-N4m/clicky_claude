namespace Clicky.Api;

/// <summary>
/// Speaks with <paramref name="primary"/> (ElevenLabs) and, the first time it fails (a voice the
/// plan doesn't allow, credits used up, no network), switches to <paramref name="fallback"/> (a
/// Windows voice) for good, says why once through <see cref="FellBack"/>, and speaks the same
/// sentence again with it. A failing cloud voice must never leave a guide or a reply silent.
/// </summary>
public sealed class FallbackSpeechSynthesizer(ISpeechSynthesizer primary, Func<ISpeechSynthesizer> fallback) : ISpeechSynthesizer
{
    private readonly object _lock = new();
    private ISpeechSynthesizer _current = primary;
    private bool _fellBack;

    /// <summary>Raised once, with the primary's error, when speech moves to the fallback voice.</summary>
    public event Action<Exception>? FellBack;

    public bool UsingFallback { get { lock (_lock) return _fellBack; } }

    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        ISpeechSynthesizer voice;
        lock (_lock) voice = _current;
        try
        {
            await voice.SpeakAsync(text, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested && SwitchFrom(voice))
        {
            FellBack?.Invoke(ex);
            ISpeechSynthesizer next;
            lock (_lock) next = _current;
            await next.SpeakAsync(text, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Moves to the fallback once; false when already there (then the error is real).</summary>
    private bool SwitchFrom(ISpeechSynthesizer failed)
    {
        lock (_lock)
        {
            if (_fellBack || !ReferenceEquals(failed, primary)) return false;
            _fellBack = true;
            _current = fallback();
            return true;
        }
    }

    public void StopPlayback()
    {
        lock (_lock) _current.StopPlayback();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            primary.Dispose();
            if (!ReferenceEquals(_current, primary)) _current.Dispose();
        }
    }
}
