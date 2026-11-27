namespace Clicky.Api;

/// <summary>Speech-to-text for push-to-talk: AssemblyAI streaming, or local Whisper.</summary>
public interface ISpeechTranscriber
{
    Task<ITranscriptionSession> StartSessionAsync(IReadOnlyList<string>? keyterms = null, CancellationToken ct = default);
}

/// <summary>One push-to-talk utterance: 16 kHz mono PCM16 frames in, the transcript out.</summary>
public interface ITranscriptionSession : IDisposable
{
    Task SendAudioAsync(ReadOnlyMemory<byte> pcmFrame, CancellationToken ct = default);
    Task<string> RequestFinalTranscriptAsync(CancellationToken ct = default);
    Task CancelAsync();
}

/// <summary>Text-to-speech: ElevenLabs, or the voices built into Windows.</summary>
public interface ISpeechSynthesizer : IDisposable
{
    /// <summary>Speaks one sentence and completes when it has finished playing.</summary>
    Task SpeakAsync(string text, CancellationToken ct = default);

    /// <summary>Stops whatever is playing right now.</summary>
    void StopPlayback();
}
