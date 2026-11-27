using Clicky.Api;
using Clicky.Companion;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Xunit;
using Xunit.Abstractions;

namespace Clicky.Tests;

public class LocalSpeechTests
{
    private readonly ITestOutputHelper _output;

    public LocalSpeechTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData("auto", true, "assemblyai")]
    [InlineData("auto", false, "local")]
    [InlineData("assemblyai", false, "local")] // chosen but key missing: fall back to free
    [InlineData("local", true, "local")]
    [InlineData("off", true, "off")]
    [InlineData(null, false, "local")]
    public void ResolveInput(string? setting, bool hasKey, string expected) =>
        Assert.Equal(expected, SpeechServices.ResolveInput(setting, hasKey));

    [Theory]
    [InlineData("auto", true, "elevenlabs")]
    [InlineData("auto", false, "windows")]
    [InlineData("elevenlabs", false, "windows")]
    [InlineData("windows", true, "windows")]
    [InlineData("off", false, "off")]
    public void ResolveOutput(string? setting, bool hasKey, string expected) =>
        Assert.Equal(expected, SpeechServices.ResolveOutput(setting, hasKey));

    [Fact]
    public void Pcm16ToFloat_ScalesLittleEndianSamples()
    {
        var pcm = new byte[] { 0x00, 0x00, 0xFF, 0x7F, 0x00, 0x80 }; // 0, 32767, -32768
        var samples = WhisperLocalTranscriber.Pcm16ToFloat(pcm);
        Assert.Equal(0f, samples[0]);
        Assert.InRange(samples[1], 0.9999f, 1f);
        Assert.Equal(-1f, samples[2]);
    }

    [Theory]
    [InlineData(new[] { " Open the settings", " menu." }, "Open the settings menu.")]
    [InlineData(new[] { "[BLANK_AUDIO]" }, "")]
    [InlineData(new[] { " Thank you." }, "")]
    [InlineData(new[] { "(keyboard clicking) where is", " the save button?" }, "where is the save button?")]
    public void CleanTranscript_DropsSilenceHallucinations(string[] segments, string expected) =>
        Assert.Equal(expected, WhisperLocalTranscriber.CleanTranscript(segments));

    [Fact]
    public async Task WhisperSession_WithoutModel_ExplainsDownload()
    {
        var dir = Path.Combine(Path.GetTempPath(), "clicky-whisper-" + Guid.NewGuid().ToString("N"));
        using var whisper = new WhisperLocalTranscriber("base.en", dir, new HttpClient(new FailingHandler()));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => whisper.StartSessionAsync());
        Assert.Contains("downloading", ex.Message);
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
    }

    /// <summary>
    /// Real local round trip, no microphone or speakers: Windows voice speaks a
    /// sentence to WAV, it is resampled to the 16 kHz PCM16 frames the mic
    /// produces, and local Whisper transcribes it. Opt-in: CLICKY_LIVE_SPEECH=1
    /// (downloads the ~140 MB model once).
    /// </summary>
    [Fact]
    public async Task Live_WindowsVoiceToWhisper_RoundTrip()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_LIVE_SPEECH") != "1") return;

        using var voice = new WindowsSpeechSynthesizer();
        _output.WriteLine("voice: " + voice.VoiceName);
        var wav = await voice.SynthesizeWavAsync("Clicky, open the settings window and point at the save button.");
        Assert.True(wav.Length > 10_000);

        var pcm = ToMicFormat(wav);
        using var whisper = new WhisperLocalTranscriber();
        var download = System.Diagnostics.Stopwatch.StartNew();
        await whisper.EnsureModelAsync();
        _output.WriteLine($"model ready in {download.Elapsed.TotalSeconds:0.0}s at {whisper.ModelPath}");

        var session = await whisper.StartSessionAsync();
        for (var offset = 0; offset < pcm.Length; offset += 1600)
            await session.SendAudioAsync(pcm.AsMemory(offset, Math.Min(1600, pcm.Length - offset)));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var transcript = await session.RequestFinalTranscriptAsync();
        _output.WriteLine($"transcript in {sw.Elapsed.TotalSeconds:0.00}s: {transcript}");

        Assert.Contains("settings", transcript, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("save button", transcript, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] ToMicFormat(byte[] wav)
    {
        using var reader = new WaveFileReader(new MemoryStream(wav));
        ISampleProvider samples = reader.ToSampleProvider();
        if (samples.WaveFormat.Channels > 1) samples = samples.ToMono();
        var resampled = new WdlResamplingSampleProvider(samples, 16_000).ToWaveProvider16();
        using var output = new MemoryStream();
        var buffer = new byte[3200];
        int read;
        while ((read = resampled.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, read);
        return output.ToArray();
    }
}
