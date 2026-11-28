namespace Clicky.Companion;

/// <summary>
/// Turns one PCM16 mono frame into a 0..1 loudness for the island's waveform.
/// Speech sits around -40..-10 dBFS, so that range is stretched over 0..1.
/// </summary>
public static class InputLevelMeter
{
    private const double FloorDb = -50;
    private const double CeilingDb = -12;

    public static double Measure(ReadOnlySpan<byte> pcm16)
    {
        var samples = pcm16.Length / 2;
        if (samples == 0) return 0;

        double sum = 0;
        for (var i = 0; i < samples; i++)
        {
            var s = (short)(pcm16[2 * i] | (pcm16[2 * i + 1] << 8)) / 32768.0;
            sum += s * s;
        }

        var rms = Math.Sqrt(sum / samples);
        if (rms <= 0) return 0;
        var db = 20 * Math.Log10(rms);
        return Math.Clamp((db - FloorDb) / (CeilingDb - FloorDb), 0, 1);
    }
}
