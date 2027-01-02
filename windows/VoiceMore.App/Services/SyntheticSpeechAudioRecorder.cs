using VoiceMore.Core.Audio;
using VoiceMore.Core.Models;

namespace VoiceMore.App.Services;

/// <summary>
/// Deterministic 16 kHz mono formant speech <see cref="IAudioRecorder"/> used strictly when
/// <c>--e2e-synthetic-audio</c> is passed so real foreground E2E runs never discard silent mic captures
/// while exercising the full production DSP, SileroVAD, ASR upload, and LLM pipeline.
/// </summary>
public sealed class SyntheticSpeechAudioRecorder : IAudioRecorder
{
    public const int SampleRate = 16_000;
    private const int ChunkSamples = 512; // 32 ms per SileroVAD frame
    private const int ChunkIntervalMs = 32;
    private const int MinimumUtteranceSamples = 12_800; // 0.80 s guaranteed speech body
    private const int TrailingSilenceSamples = 3_200; // 200 ms trailing silence for VAD settle

    // Vowel formant targets (F1, F2, F3 in Hz) and bandwidths (B1, B2, B3 in Hz)
    private static readonly (double F1, double F2, double F3, double B1, double B2, double B3)[] VowelFormants =
    [
        (730.0, 1090.0, 2440.0, 80.0, 95.0, 140.0), // /a/
        (530.0, 1840.0, 2480.0, 70.0, 100.0, 140.0), // /e/
        (570.0, 840.0, 2410.0, 75.0, 90.0, 130.0),  // /o/
        (300.0, 2290.0, 3010.0, 60.0, 110.0, 160.0), // /i/
        (440.0, 1020.0, 2240.0, 70.0, 90.0, 130.0), // /u/
    ];

    private static readonly float[] CachedSpeechLoop = GenerateFormantSpeechBuffer(SampleRate * 3);

    private readonly IDspEngine _dspEngine;
    private readonly object _lock = new();

    private CancellationTokenSource? _recordingCts;
    private Task? _recordingLoopTask;
    private List<float>? _recordedSamples;
    private AudioCaptureConfig? _activeConfig;

    private CancellationTokenSource? _monitorCts;
    private bool _disposed;

    public SyntheticSpeechAudioRecorder(IDspEngine dspEngine)
    {
        ArgumentNullException.ThrowIfNull(dspEngine);
        _dspEngine = dspEngine;
    }

    public bool IsRecording
    {
        get
        {
            lock (_lock)
            {
                return _recordingCts is not null;
            }
        }
    }

    public bool IsMonitoringLevel
    {
        get
        {
            lock (_lock)
            {
                return _monitorCts is not null;
            }
        }
    }

    public event Action<float>? LevelUpdated;
    public event Action<ReadOnlyMemory<float>>? AudioChunkCaptured;

    /// <summary>Exposes the deterministic 16 kHz formant speech waveform for verification.</summary>
    public static ReadOnlySpan<float> SpeechLoopSamples => CachedSpeechLoop;

    public Task StartRecordingAsync(AudioCaptureConfig config, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(config);
        cancellationToken.ThrowIfCancellationRequested();

        CancelRecording();

        CancellationTokenSource cts = new();
        List<float> buffer = new(SampleRate * 4);

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _recordingCts = cts;
            _recordedSamples = buffer;
            _activeConfig = config;
            _recordingLoopTask = Task.Run(() => RunRecordingLoopAsync(cts, buffer, config), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task<float[]> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        List<float>? buffer;
        AudioCaptureConfig? config;

        lock (_lock)
        {
            cts = _recordingCts;
            loopTask = _recordingLoopTask;
            buffer = _recordedSamples;
            config = _activeConfig;
            _recordingCts = null;
            _recordingLoopTask = null;
            _recordedSamples = null;
            _activeConfig = null;
        }

        if (cts is null || buffer is null)
        {
            return [];
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ignore.
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore cancellation/timeout during shutdown.
            }
        }

        cts.Dispose();

        float[] result;
        lock (buffer)
        {
            // Guarantee at least MinimumUtteranceSamples of deterministic speech plus trailing silence
            // so even quick hold-to-talk bursts pass minimum duration and VAD settle checks reliably.
            int cursor = buffer.Count % CachedSpeechLoop.Length;
            while (buffer.Count < MinimumUtteranceSamples)
            {
                int remaining = MinimumUtteranceSamples - buffer.Count;
                int toCopy = Math.Min(remaining, CachedSpeechLoop.Length - cursor);
                for (int i = 0; i < toCopy; i++)
                {
                    buffer.Add(CachedSpeechLoop[cursor + i]);
                }

                cursor = (cursor + toCopy) % CachedSpeechLoop.Length;
            }

            for (int i = 0; i < TrailingSilenceSamples; i++)
            {
                buffer.Add(0f);
            }

            result = buffer.ToArray();
        }

        if (config?.WhisperMode == true)
        {
            _dspEngine.ApplyWhisperGain(result);
        }

        return result;
    }

    public void CancelRecording()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _recordingCts;
            _recordingCts = null;
            _recordingLoopTask = null;
            _recordedSamples = null;
            _activeConfig = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore.
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    public Task StartLevelMonitorAsync(string deviceUid = "", CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        StopLevelMonitor();

        CancellationTokenSource cts = new();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _monitorCts = cts;
            _ = Task.Run(() => RunLevelMonitorLoopAsync(cts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public void StopLevelMonitor()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _monitorCts;
            _monitorCts = null;
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore.
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelRecording();
        StopLevelMonitor();
    }

    private async Task RunRecordingLoopAsync(
        CancellationTokenSource cts,
        List<float> buffer,
        AudioCaptureConfig config)
    {
        CancellationToken ct = cts.Token;
        int cursor = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                float[] chunk = new float[ChunkSamples];
                for (int i = 0; i < ChunkSamples; i++)
                {
                    chunk[i] = CachedSpeechLoop[cursor];
                    cursor++;
                    if (cursor >= CachedSpeechLoop.Length)
                    {
                        cursor = 0;
                    }
                }

                if (config.WhisperMode)
                {
                    _dspEngine.ApplyWhisperGain(chunk);
                }

                lock (buffer)
                {
                    buffer.AddRange(chunk);
                }

                float level = ComputeSafeLevel(chunk);
                try { LevelUpdated?.Invoke(level); } catch { }
                try { AudioChunkCaptured?.Invoke(chunk); } catch { }

                await Task.Delay(ChunkIntervalMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop/cancel.
        }
    }

    private async Task RunLevelMonitorLoopAsync(CancellationToken ct)
    {
        int cursor = 0;
        float[] chunk = new float[ChunkSamples];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                for (int i = 0; i < ChunkSamples; i++)
                {
                    chunk[i] = CachedSpeechLoop[cursor];
                    cursor = (cursor + 1) % CachedSpeechLoop.Length;
                }

                float level = ComputeSafeLevel(chunk);
                try { LevelUpdated?.Invoke(level); } catch { }
                await Task.Delay(33, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop.
        }
    }

    private float ComputeSafeLevel(ReadOnlySpan<float> chunk)
    {
        try
        {
            return _dspEngine.ComputeNormalizedLevel(chunk);
        }
        catch
        {
            return AudioProcessingPure.ComputeNormalizedLevel(chunk);
        }
    }

    /// <summary>
    /// Generates a natural speech-like 16 kHz formant-filtered glottal pulse stream with prosodic
    /// pitch modulation and multi-vowel formant transitions (reliably detected as speech by SileroVAD).
    /// </summary>
    private static float[] GenerateFormantSpeechBuffer(int totalSamples)
    {
        float[] output = new float[totalSamples];

        // Parallel 3-formant resonator states (y1, y2 per formant)
        double f1y1 = 0, f1y2 = 0;
        double f2y1 = 0, f2y2 = 0;
        double f3y1 = 0, f3y2 = 0;
        double prevGlottal = 0;
        double glottalPhase = 0;
        uint rng = 0x564D_1234u;

        // 130 ms per syllable with continuous diphthong formant glides + brief consonant onset
        // so SileroVAD sustains high speech probability (>0.65) across every window.
        const double syllableSeconds = 0.13;

        for (int n = 0; n < totalSamples; n++)
        {
            double t = (double)n / SampleRate;
            double syllablePos = t / syllableSeconds;
            int syllableNum = (int)Math.Floor(syllablePos);
            int vowelIdx = syllableNum % VowelFormants.Length;
            int nextVowelIdx = (vowelIdx + 2) % VowelFormants.Length;
            double frac = syllablePos - syllableNum;
            double glide = 0.5 - 0.5 * Math.Cos(Math.PI * Math.Clamp(frac, 0.0, 1.0));

            var v0 = VowelFormants[vowelIdx];
            var v1 = VowelFormants[nextVowelIdx];
            double f1 = Lerp(v0.F1, v1.F1, glide);
            double f2 = Lerp(v0.F2, v1.F2, glide);
            double f3 = Lerp(v0.F3, v1.F3, glide);
            double b1 = Lerp(v0.B1, v1.B1, glide);
            double b2 = Lerp(v0.B2, v1.B2, glide);
            double b3 = Lerp(v0.B3, v1.B3, glide);

            // Pitch contour: natural Mandarin/English speaking F0 around 135..205 Hz with rapid lexical tone motion
            double f0 = 158.0 + 34.0 * Math.Sin(2.0 * Math.PI * 3.1 * t) + 14.0 * Math.Sin(2.0 * Math.PI * 6.7 * t);
            glottalPhase += f0 / SampleRate;
            if (glottalPhase >= 1.0)
            {
                glottalPhase -= 1.0;
            }

            // Rosenberg glottal pulse (open phase 0..0.40, closing 0.40..0.56, closed 0.56..1.0)
            double glottal;
            if (glottalPhase < 0.40)
            {
                double x = glottalPhase / 0.40;
                glottal = 0.5 * (1.0 - Math.Cos(Math.PI * x));
            }
            else if (glottalPhase < 0.56)
            {
                double x = (glottalPhase - 0.40) / 0.16;
                glottal = Math.Cos(0.5 * Math.PI * x);
            }
            else
            {
                glottal = 0.0;
            }

            // Radiation derivative + brief unvoiced consonant/fricative burst during syllable onset (0..12%)
            double dGlottal = glottal - prevGlottal;
            prevGlottal = glottal;

            rng ^= rng << 13;
            rng ^= rng >> 17;
            rng ^= rng << 5;
            double white = (rng & 0xFFFFu) / 32768.0 - 1.0;
            double noiseAmp = frac < 0.12 ? 0.18 : 0.03;
            double voiceAmp = frac < 0.08 ? 0.35 : 1.0;

            double excitation = voiceAmp * dGlottal + noiseAmp * white;

            // Apply 3 resonant formant filters
            double y1 = ApplyResonator(excitation, f1, b1, ref f1y1, ref f1y2);
            double y2 = ApplyResonator(excitation, f2, b2, ref f2y1, ref f2y2);
            double y3 = ApplyResonator(excitation, f3, b3, ref f3y1, ref f3y2);

            // Sharp natural syllable envelope (attack + decay, dip at boundary)
            double env = Math.Sin(Math.PI * Math.Clamp(frac, 0.0, 1.0));
            env = 0.20 + 0.80 * Math.Pow(env, 0.65);
            double sample = (0.55 * y1 + 0.32 * y2 + 0.13 * y3) * env;
            output[n] = (float)sample;
        }

        // Normalize peak to 0.42 so waveform is lively, unclipped, and well above TrimSilence threshold
        float maxAbs = 0f;
        for (int i = 0; i < totalSamples; i++)
        {
            float a = MathF.Abs(output[i]);
            if (a > maxAbs) maxAbs = a;
        }

        if (maxAbs > 1e-6f)
        {
            float gain = 0.42f / maxAbs;
            for (int i = 0; i < totalSamples; i++)
            {
                output[i] *= gain;
            }
        }

        return output;
    }

    private static double ApplyResonator(double x, double freqHz, double bandwidthHz, ref double y1, ref double y2)
    {
        double r = Math.Exp(-Math.PI * bandwidthHz / SampleRate);
        double c = -(r * r);
        double b = 2.0 * r * Math.Cos(2.0 * Math.PI * freqHz / SampleRate);
        double a = 1.0 - b - c;
        double y = a * x + b * y1 + c * y2;
        y2 = y1;
        y1 = y;
        return y;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
