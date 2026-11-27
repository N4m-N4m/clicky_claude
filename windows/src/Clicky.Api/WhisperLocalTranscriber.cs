using System.Text;
using System.Text.RegularExpressions;
using Whisper.net;

namespace Clicky.Api;

/// <summary>
/// Speech-to-text on this PC with whisper.cpp (Whisper.net): free, offline,
/// no API key. Audio is collected while the shortcut is held and transcribed
/// when it is released.
///
/// The model (default <c>base.en</c>, about 140 MB; <c>CLICKY_WHISPER_MODEL</c>
/// picks another, e.g. <c>base</c> or <c>small</c> for other languages) is
/// downloaded once into <c>%APPDATA%\Clicky\models</c>.
/// </summary>
public sealed partial class WhisperLocalTranscriber : ISpeechTranscriber, IDisposable
{
    public const string DefaultModel = "base.en";

    private readonly string _modelName;
    private readonly string _modelDirectory;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private WhisperFactory? _factory;
    private Task? _download;
    private readonly object _downloadLock = new();

    public WhisperLocalTranscriber(string? modelName = null, string? modelDirectory = null, HttpClient? http = null)
    {
        _modelName = string.IsNullOrWhiteSpace(modelName) ? DefaultModel : modelName.Trim();
        _modelDirectory = modelDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Clicky", "models");
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    }

    public string ModelPath => Path.Combine(_modelDirectory, $"ggml-{_modelName}.bin");
    public bool IsModelReady => File.Exists(ModelPath);

    /// <summary>Download progress 0..1 while the model is being fetched.</summary>
    public double DownloadProgress { get; private set; }

    /// <summary>Starts (or joins) the one-time model download.</summary>
    public Task EnsureModelAsync(CancellationToken ct = default)
    {
        if (IsModelReady) return Task.CompletedTask;
        lock (_downloadLock)
        {
            if (_download is null || _download.IsFaulted || _download.IsCanceled)
                _download = DownloadModelAsync(ct);
            return _download;
        }
    }

    private async Task DownloadModelAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_modelDirectory);
        var url = $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{_modelName}.bin";
        var partial = ModelPath + ".partial";
        using (var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? 0;
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = File.Create(partial);
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (total > 0) DownloadProgress = (double)done / total;
            }
        }
        File.Move(partial, ModelPath, overwrite: true);
        DownloadProgress = 1;
    }

    public async Task<ITranscriptionSession> StartSessionAsync(IReadOnlyList<string>? keyterms = null, CancellationToken ct = default)
    {
        if (!IsModelReady)
        {
            _ = EnsureModelAsync(CancellationToken.None);
            throw new InvalidOperationException(
                $"The local speech model is still downloading ({DownloadProgress:P0}). Try again in a moment, or type with Ctrl+Alt+Space.");
        }

        var factory = await LoadFactoryAsync(ct).ConfigureAwait(false);
        return new Session(factory, _modelName.EndsWith(".en", StringComparison.Ordinal));
    }

    private async Task<WhisperFactory> LoadFactoryAsync(CancellationToken ct)
    {
        if (_factory is not null) return _factory;
        await _loadLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return _factory ??= WhisperFactory.FromPath(ModelPath);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>16-bit little-endian PCM to the [-1, 1] floats Whisper expects.</summary>
    internal static float[] Pcm16ToFloat(ReadOnlySpan<byte> pcm)
    {
        var samples = new float[pcm.Length / 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8)) / 32768f;
        return samples;
    }

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*")]
    private static partial Regex NonSpeechMarkers();

    private static readonly HashSet<string> SilenceHallucinations = new(StringComparer.OrdinalIgnoreCase)
    {
        "thank you.", "thanks for watching!", "thank you for watching.", "you", ".", "bye.",
    };

    /// <summary>Joins segments and drops what Whisper "hears" in silence ([BLANK_AUDIO], "Thank you.").</summary>
    internal static string CleanTranscript(IEnumerable<string> segments)
    {
        var text = NonSpeechMarkers().Replace(string.Join(" ", segments), " ");
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return SilenceHallucinations.Contains(text) ? "" : text;
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _factory = null;
    }

    private sealed class Session : ITranscriptionSession
    {
        // Less than this is a tap, not speech.
        private const int MinimumSamples = 16_000 * 3 / 10;

        private readonly WhisperFactory _factory;
        private readonly bool _englishOnlyModel;
        private readonly MemoryStream _pcm = new();
        private bool _cancelled;

        public Session(WhisperFactory factory, bool englishOnlyModel)
        {
            _factory = factory;
            _englishOnlyModel = englishOnlyModel;
        }

        public Task SendAudioAsync(ReadOnlyMemory<byte> pcmFrame, CancellationToken ct = default)
        {
            lock (_pcm) _pcm.Write(pcmFrame.Span);
            return Task.CompletedTask;
        }

        public async Task<string> RequestFinalTranscriptAsync(CancellationToken ct = default)
        {
            byte[] pcm;
            lock (_pcm) pcm = _pcm.ToArray();
            if (_cancelled || pcm.Length / 2 < MinimumSamples) return "";

            var builder = _factory.CreateBuilder()
                .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 2, 8))
                .WithNoContext()
                .WithSingleSegment();
            builder = _englishOnlyModel ? builder.WithLanguage("en") : builder.WithLanguageDetection();

            await using var processor = builder.Build();
            var segments = new List<string>();
            await foreach (var segment in processor.ProcessAsync(Pcm16ToFloat(pcm), ct).ConfigureAwait(false))
                segments.Add(segment.Text);
            return CleanTranscript(segments);
        }

        public Task CancelAsync()
        {
            _cancelled = true;
            return Task.CompletedTask;
        }

        public void Dispose() => _pcm.Dispose();
    }
}
