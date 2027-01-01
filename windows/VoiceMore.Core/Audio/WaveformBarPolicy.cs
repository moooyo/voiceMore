namespace VoiceMore.Core.Audio;

/// <summary>
/// Pure waveform bar computation for History audio playback visualization:
/// per-bar RMS, 92nd-percentile normalization, <c>pow(norm, 0.55)</c> compression into <c>[0.18, 1.0]</c>,
/// and deterministic <c>sin/cos</c> fallback bars when audio is missing or silent.
/// </summary>
public static class WaveformBarPolicy
{
    public const int DefaultBarCount = 56;
    private const double NonZeroRmsFloor = 0.0001;
    private const double ReferenceLevelFloor = 0.001;
    private const double Percentile = 0.92;
    private const double CompressionExponent = 0.55;
    private const double MinBarHeight = 0.18;
    private const double BarHeightSpan = 0.82;
    private const double FallbackMinBarHeight = 0.16;
    private const double FallbackBarHeightSpan = 0.84;

    /// <summary>
    /// Extracts normalized per-bar RMS amplitudes in <c>[0.18, 1.0]</c> from PCM samples.
    /// Falls back to <see cref="FallbackBars"/> if the buffer is empty or digitally silent.
    /// </summary>
    public static float[] ComputeBars(
        ReadOnlySpan<float> samples,
        int barCount = DefaultBarCount,
        int fallbackSeed = 0)
    {
        if (barCount <= 0)
        {
            return [];
        }

        if (samples.IsEmpty)
        {
            return FallbackBars(fallbackSeed, barCount);
        }

        double[] sumSquares = new double[barCount];
        int[] counts = new int[barCount];
        int framesPerBar = Math.Max(1, samples.Length / barCount);
        int step = framesPerBar >= 4 ? 4 : 1;

        for (int idx = 0; idx < samples.Length; idx += step)
        {
            double sample = samples[idx];
            if (!double.IsFinite(sample))
            {
                continue;
            }

            int barIndex = Math.Min(barCount - 1, idx / framesPerBar);
            sumSquares[barIndex] += sample * sample;
            counts[barIndex]++;
        }

        double[] rmsValues = new double[barCount];
        List<double> nonZeroRms = new(barCount);
        for (int i = 0; i < barCount; i++)
        {
            double rms = counts[i] > 0 ? Math.Sqrt(sumSquares[i] / counts[i]) : 0.0;
            rmsValues[i] = rms;
            if (rms > NonZeroRmsFloor)
            {
                nonZeroRms.Add(rms);
            }
        }

        if (nonZeroRms.Count == 0)
        {
            return FallbackBars(fallbackSeed, barCount);
        }

        nonZeroRms.Sort();
        int refIndex = Math.Min(nonZeroRms.Count - 1, (int)((nonZeroRms.Count - 1) * Percentile));
        double refLevel = Math.Max(nonZeroRms[refIndex], ReferenceLevelFloor);

        float[] bars = new float[barCount];
        for (int i = 0; i < barCount; i++)
        {
            double norm = Math.Min(1.0, rmsValues[i] / refLevel);
            double curved = Math.Pow(norm, CompressionExponent);
            bars[i] = (float)(MinBarHeight + curved * BarHeightSpan);
        }

        return bars;
    }

    /// <summary>
    /// Computes normalized per-bar RMS amplitudes using a deterministic filename/key seed for silence fallback.
    /// </summary>
    public static float[] ComputeBars(
        ReadOnlySpan<float> samples,
        string fallbackKey,
        int barCount = DefaultBarCount) =>
        ComputeBars(samples, barCount, ComputeDeterministicSeed(fallbackKey));

    /// <summary>
    /// Deterministic <c>sin/cos</c> fallback waveform bars in <c>[0.16, 1.0]</c> matching macOS
    /// <c>AudioArchiveStore.fallbackWaveformBars(seed:barCount:)</c>.
    /// </summary>
    public static float[] FallbackBars(int seed, int barCount = DefaultBarCount)
    {
        if (barCount <= 0)
        {
            return [];
        }

        double baseValue = Math.Abs(seed % 997) + 1;
        float[] bars = new float[barCount];
        for (int i = 0; i < barCount; i++)
        {
            double v = Math.Abs(Math.Sin(i * 0.85 + baseValue) * Math.Cos(i * 0.37 + baseValue * 1.7));
            bars[i] = (float)(FallbackMinBarHeight + v * FallbackBarHeightSpan);
        }

        return bars;
    }

    /// <summary>
    /// Deterministic FNV-1a 32-bit hash of a string key (stable across processes, unlike <see cref="string.GetHashCode()"/>).
    /// </summary>
    public static int ComputeDeterministicSeed(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return 0;
        }

        unchecked
        {
            uint hash = 2166136261u;
            foreach (char ch in key)
            {
                hash ^= ch;
                hash *= 16777619u;
            }

            return (int)hash;
        }
    }
}
