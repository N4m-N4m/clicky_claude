using Clicky.App;
using Clicky.Companion;
using Clicky.Overlay;
using Xunit;

namespace Clicky.Tests;

public class IslandMotionTests
{
    private static byte[] Tone(double amplitude, int samples = 800)
    {
        var bytes = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var s = (short)(Math.Sin(i * 0.3) * amplitude * short.MaxValue);
            bytes[2 * i] = (byte)(s & 0xFF);
            bytes[2 * i + 1] = (byte)((s >> 8) & 0xFF);
        }
        return bytes;
    }

    [Fact]
    public void Silence_measures_zero() => Assert.Equal(0, InputLevelMeter.Measure(new byte[1600]));

    [Fact]
    public void Empty_frame_measures_zero() => Assert.Equal(0, InputLevelMeter.Measure(ReadOnlySpan<byte>.Empty));

    [Fact]
    public void Louder_speech_measures_higher_and_stays_in_range()
    {
        var quiet = InputLevelMeter.Measure(Tone(0.01));
        var normal = InputLevelMeter.Measure(Tone(0.1));
        var loud = InputLevelMeter.Measure(Tone(0.9));
        Assert.True(quiet < normal && normal <= loud);
        Assert.InRange(quiet, 0, 1);
        Assert.Equal(1, loud);
    }

    [Fact]
    public void Spring_reaches_its_target_and_settles()
    {
        var spring = new Spring(36) { Target = 560 };
        for (var i = 0; i < 120; i++) spring.Step(1 / 60.0);
        Assert.True(spring.IsSettled);
        Assert.Equal(560, spring.Value);
    }

    [Fact]
    public void Spring_survives_a_long_frame_without_blowing_up()
    {
        var spring = new Spring(0) { Target = 100 };
        spring.Step(0.5); // a hitch: sub-stepping keeps it stable
        Assert.InRange(spring.Value, 0, 130);
    }

    [Fact]
    public void Spring_can_be_retargeted_mid_flight_without_a_jump()
    {
        var spring = new Spring(0) { Target = 100 };
        for (var i = 0; i < 6; i++) spring.Step(1 / 60.0);
        var before = spring.Value;
        spring.Target = 40;
        spring.Step(1 / 60.0);
        Assert.True(Math.Abs(spring.Value - before) < 15);
    }
}
