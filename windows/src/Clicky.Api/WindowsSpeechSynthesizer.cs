using System.Runtime.InteropServices.WindowsRuntime;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Windows.Media.SpeechSynthesis;

namespace Clicky.Api;

/// <summary>
/// Speaks with the voices built into Windows (Settings > Time &amp; language >
/// Speech). Free, offline, no API key. Prefers a natural/neural voice when one
/// is installed, otherwise the system default voice.
/// </summary>
public sealed class WindowsSpeechSynthesizer : ISpeechSynthesizer
{
    private readonly SpeechSynthesizer _synth = new();
    private readonly string? _outputDeviceId;
    private readonly object _lock = new();
    private IWavePlayer? _player;
    private MMDevice? _device;
    private TaskCompletionSource? _playing;

    public WindowsSpeechSynthesizer(string? outputDeviceId = null, string? voiceName = null)
    {
        _outputDeviceId = outputDeviceId;
        var voice = PickVoice(SpeechSynthesizer.AllVoices, voiceName);
        if (voice is not null) _synth.Voice = voice;
    }

    /// <summary>The voice in use, e.g. "Microsoft Aria (Natural) - English (United States)".</summary>
    public string VoiceName => _synth.Voice.DisplayName;

    /// <summary>Installed voice names, for Settings.</summary>
    public static IReadOnlyList<string> InstalledVoices() =>
        SpeechSynthesizer.AllVoices.Select(v => v.DisplayName).ToList();

    internal static VoiceInformation? PickVoice(IReadOnlyList<VoiceInformation> voices, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var match = voices.FirstOrDefault(v => v.DisplayName.Contains(requested, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }

        // A "Natural" voice sounds far better than the classic ones; keep the user's language.
        var language = SpeechSynthesizer.DefaultVoice.Language;
        return voices.FirstOrDefault(v => v.Language == language && v.DisplayName.Contains("Natural", StringComparison.OrdinalIgnoreCase))
            ?? SpeechSynthesizer.DefaultVoice;
    }

    public async Task SpeakAsync(string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        ct.ThrowIfCancellationRequested();

        var wav = await SynthesizeWavAsync(text, ct).ConfigureAwait(false);

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WaveFileReader reader;
        lock (_lock)
        {
            StopLocked();
            reader = new WaveFileReader(new MemoryStream(wav));
            (_player, _device) = ElevenLabsTtsClient.CreateWavePlayer(_outputDeviceId);
            _player.Init(reader);
            _player.PlaybackStopped += (_, _) => finished.TrySetResult();
            _playing = finished;
            _player.Play();
        }

        using (ct.Register(StopPlayback))
        {
            await finished.Task.ConfigureAwait(false);
        }
        reader.Dispose();
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Renders the text to WAV bytes without playing it.</summary>
    public async Task<byte[]> SynthesizeWavAsync(string text, CancellationToken ct = default)
    {
        using var stream = await _synth.SynthesizeTextToStreamAsync(text).AsTask(ct).ConfigureAwait(false);
        var wav = new byte[stream.Size];
        await stream.AsStreamForRead().ReadExactlyAsync(wav, ct).ConfigureAwait(false);
        return wav;
    }

    public void StopPlayback()
    {
        lock (_lock) StopLocked();
    }

    private void StopLocked()
    {
        try { _player?.Stop(); } catch { }
        _player?.Dispose();
        _player = null;
        _device?.Dispose();
        _device = null;
        _playing?.TrySetResult();
        _playing = null;
    }

    public void Dispose()
    {
        StopPlayback();
        _synth.Dispose();
    }
}
