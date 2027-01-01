using VoiceMore.Core.Audio;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Audio;
using VoiceMore.Platform.NativeDsp;
using Xunit;
using Xunit.Abstractions;

namespace VoiceMore.Platform.Tests;

public sealed class MediaFoundationArchiveTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempArchiveDir;

    public MediaFoundationArchiveTests(ITestOutputHelper output)
    {
        _output = output;
        _tempArchiveDir = Path.Combine(
            Path.GetTempPath(),
            $"VoiceMore.PlatformTests.Archive.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempArchiveDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempArchiveDir))
            {
                Directory.Delete(_tempArchiveDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static float[] GenerateSineWave16k(double frequencyHz = 440.0, float amplitude = 0.5f, int sampleCount = 16_000)
    {
        float[] samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            samples[i] = amplitude * MathF.Sin(2.0f * MathF.PI * (float)frequencyHz * i / 16_000.0f);
        }

        return samples;
    }

    private static double ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0.0;
        }

        double sumSq = 0.0;
        foreach (float s in samples)
        {
            sumSq += (double)s * s;
        }

        return Math.Sqrt(sumSq / samples.Length);
    }

    [Fact]
    public async Task SaveDecodeAndWaveformBars_OneSecondSineWave_CreatesM4aOrWavAndDecodesCleanly()
    {
        using NativeDspEngine dsp = new(autoLoadModels: false);
        MediaFoundationAudioArchiveStore store = new(dspEngine: dsp, archiveDirectory: _tempArchiveDir, preferAac: true);

        float[] sine = GenerateSineWave16k(frequencyHz: 440.0, amplitude: 0.5f, sampleCount: 16_000);
        AudioArchiveSaveResult saved = await store.SaveAndEnforceBudgetAsync(sine, sampleRate: 16_000);

        Assert.False(string.IsNullOrWhiteSpace(saved.Filename));
        Assert.Empty(saved.EvictedFilenames);

        string ext = Path.GetExtension(saved.Filename);
        Assert.True(
            string.Equals(ext, ".m4a", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase),
            $"Expected .m4a or .wav archive file, got '{saved.Filename}'.");

        string? resolved = store.ResolveFilePath(saved.Filename);
        Assert.NotNull(resolved);
        Assert.True(File.Exists(resolved));
        Assert.True(new FileInfo(resolved).Length > 0);
        Assert.Equal(new FileInfo(resolved).Length, store.GetTotalDiskBytes());

        // Atomic write-and-rename must leave no hidden temporary files behind.
        Assert.DoesNotContain(
            Directory.GetFiles(_tempArchiveDir),
            static p => Path.GetFileName(p).StartsWith('.'));

        // Decode back to 16 kHz mono Float32 PCM.
        float[] decoded = await store.LoadSamples16kMonoAsync(saved.Filename);
        _output.WriteLine($"Archived file: {saved.Filename} ({new FileInfo(resolved).Length} bytes), decoded {decoded.Length} samples.");
        Assert.InRange(decoded.Length, 14_000, 20_000);
        Assert.All(decoded, static s => Assert.True(float.IsFinite(s)));

        double rms = ComputeRms(decoded);
        Assert.InRange(rms, 0.15, 0.60);

        // Compute 56 normalized waveform bars.
        IReadOnlyList<float> bars = await store.ComputeWaveformBarsAsync(saved.Filename, barCount: 56);
        Assert.Equal(56, bars.Count);
        Assert.All(bars, static b =>
        {
            Assert.True(float.IsFinite(b));
            Assert.InRange(b, 0.0f, 1.0f);
        });
        Assert.Contains(bars, static b => b > 0.2f);
    }

    [Fact]
    public async Task WavFallbackPath_RoundTripsExactSampleCountAndRms()
    {
        using NativeDspEngine dsp = new(autoLoadModels: false);
        MediaFoundationAudioArchiveStore store = new(dspEngine: dsp, archiveDirectory: _tempArchiveDir, preferAac: false);

        float[] sine = GenerateSineWave16k(frequencyHz: 440.0, amplitude: 0.5f, sampleCount: 16_000);
        AudioArchiveSaveResult saved = await store.SaveAndEnforceBudgetAsync(sine, sampleRate: 16_000);

        Assert.EndsWith(".wav", saved.Filename, StringComparison.OrdinalIgnoreCase);

        float[] decoded = await store.LoadSamples16kMonoAsync(saved.Filename);
        Assert.Equal(16_000, decoded.Length);

        double expectedRms = 0.5 / Math.Sqrt(2.0);
        double actualRms = ComputeRms(decoded);
        Assert.True(Math.Abs(actualRms - expectedRms) < 1e-3, $"actual={actualRms:F5}, expected={expectedRms:F5}");

        IReadOnlyList<float> bars = await store.ComputeWaveformBarsAsync(saved.Filename, barCount: 56);
        Assert.Equal(56, bars.Count);
    }

    [Fact]
    public async Task LruEviction_RemovesOldestRecordingsFirst_AndProtectsNewest()
    {
        using NativeDspEngine dsp = new(autoLoadModels: false);
        MediaFoundationAudioArchiveStore store = new(dspEngine: dsp, archiveDirectory: _tempArchiveDir, preferAac: true);

        float[] sine1 = GenerateSineWave16k(330.0, 0.4f, 16_000);
        float[] sine2 = GenerateSineWave16k(440.0, 0.45f, 16_000);
        float[] sine3 = GenerateSineWave16k(550.0, 0.5f, 16_000);

        AudioArchiveSaveResult first = await store.SaveAndEnforceBudgetAsync(sine1);
        AudioArchiveSaveResult second = await store.SaveAndEnforceBudgetAsync(sine2);

        string firstPath = store.ResolveFilePath(first.Filename)!;
        string secondPath = store.ResolveFilePath(second.Filename)!;

        // Assign deterministic staggered timestamps so oldest-first LRU order is unambiguous.
        DateTime baseUtc = DateTime.UtcNow.AddMinutes(-30);
        File.SetLastWriteTimeUtc(firstPath, baseUtc);
        File.SetLastWriteTimeUtc(secondPath, baseUtc.AddMinutes(10));

        long singleFileSize = new FileInfo(secondPath).Length;
        // Budget enough for ~1.5 files: saving the 3rd file must evict the oldest file(s) while protecting the 3rd.
        long tightBudget = singleFileSize + Math.Max(1024L, singleFileSize / 2);

        AudioArchiveSaveResult third = await store.SaveAndEnforceBudgetAsync(sine3, maxDiskBytes: tightBudget);
        string thirdPath = store.ResolveFilePath(third.Filename)!;

        Assert.Contains(first.Filename, third.EvictedFilenames);
        Assert.DoesNotContain(third.Filename, third.EvictedFilenames);
        Assert.False(File.Exists(firstPath));
        Assert.True(File.Exists(thirdPath));
        Assert.True(store.GetTotalDiskBytes() <= tightBudget || store.GetTotalDiskBytes() == new FileInfo(thirdPath).Length);

        // Path traversal guard must reject unsafe paths.
        Assert.Null(store.ResolveFilePath("../escape.m4a"));
        Assert.Null(store.ResolveFilePath(@"..\escape.m4a"));

        store.DeleteAll();
        Assert.Equal(0L, store.GetTotalDiskBytes());
    }
}
