using Clicky.Api;
using Clicky.Companion;
using Xunit;

namespace Clicky.Tests;

/// <summary>A refused cloud voice falls back to a Windows voice instead of leaving guides silent.</summary>
public class VoiceFallbackTests
{
    private sealed class FakeVoice(Exception? fails = null) : ISpeechSynthesizer
    {
        public List<string> Said { get; } = new();
        public int Stops { get; private set; }

        public Task SpeakAsync(string text, CancellationToken ct = default)
        {
            if (fails is not null) throw fails;
            Said.Add(text);
            return Task.CompletedTask;
        }

        public void StopPlayback() => Stops++;
        public void Dispose() { }
    }

    private static readonly HttpRequestException Refused = new(
        """ElevenLabs TTS failed (402): {"detail":{"type":"payment_required","code":"paid_plan_required","message":"Free users cannot use library voices via the API. Please upgrade your subscription to use this voice.","status":"payment_required"}}""");

    [Fact]
    public async Task FailingCloudVoice_SwitchesOnce_AndRepeatsTheSentence()
    {
        var windows = new FakeVoice();
        var made = 0;
        var voice = new FallbackSpeechSynthesizer(new FakeVoice(Refused), () => { made++; return windows; });
        var reasons = new List<Exception>();
        voice.FellBack += reasons.Add;

        await voice.SpeakAsync("Step one");
        await voice.SpeakAsync("Step two");
        voice.StopPlayback();

        Assert.Equal(new[] { "Step one", "Step two" }, windows.Said);
        Assert.Single(reasons);
        Assert.Equal(1, made);
        Assert.True(voice.UsingFallback);
        Assert.Equal(1, windows.Stops);
    }

    [Fact]
    public async Task Cancelling_IsNotAFailure()
    {
        var voice = new FallbackSpeechSynthesizer(new FakeVoice(new OperationCanceledException()), () => new FakeVoice());
        await Assert.ThrowsAsync<OperationCanceledException>(() => voice.SpeakAsync("x"));
        Assert.False(voice.UsingFallback);
    }

    [Fact]
    public async Task FallbackFailing_IsReported_NotLooped()
    {
        var voice = new FallbackSpeechSynthesizer(new FakeVoice(Refused), () => new FakeVoice(new InvalidOperationException("no voices")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => voice.SpeakAsync("x"));
    }

    [Fact]
    public void LibraryVoiceOnAFreePlan_IsExplained()
    {
        var why = SettingsViewModel.ElevenLabsProblem(Refused);
        Assert.Contains("Voice Library", why);
        Assert.Contains("pNInz6obpgDQGcFmaJgB", why);
        Assert.StartsWith("Couldn't reach ElevenLabs", SettingsViewModel.ElevenLabsProblem(new HttpRequestException("No such host is known")));
    }

    [Fact]
    public void VoicePicker_PutsVoicesThePlanCanUseFirst_AndMarksLibraryVoices()
    {
        var json = """
            {"voices":[
              {"voice_id":"lib1","name":"Zed","category":"professional"},
              {"voice_id":"adam","name":"Adam","category":"premade"},
              {"voice_id":"mine","name":"My clone","category":"cloned"}]}
            """;
        var voices = SettingsViewModel.ParseVoices(json);

        Assert.Equal(new[] { "adam", "mine", "lib1" }, voices.Select(v => v.Id));
        Assert.Equal("Zed · Voice Library, needs a paid plan", voices[2].Display);
        Assert.Equal("Adam", voices[0].Display);
        Assert.Empty(SettingsViewModel.ParseVoices("not json"));
    }
}
