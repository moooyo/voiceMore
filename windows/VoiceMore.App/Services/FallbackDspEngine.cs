using VoiceMore.Core.Audio;
using VoiceMore.Core.Models;

namespace VoiceMore.App.Services;

/// <summary>
/// Pure-managed fallback <see cref="IDspEngine"/> used strictly if native <c>voicemore_dsp.dll</c>
/// cannot be loaded in an isolated environment so UI startup never crashes.
/// </summary>
internal sealed class FallbackDspEngine : IDspEngine
{
    public uint AbiVersion => 1u;
    public bool IsAec3Stage1Available => false;
    public bool IsVadLoaded => false;
    public bool IsDtlnLoaded => false;

    public void LoadSileroVad(string safetensorsPath) { }
    public void LoadSileroVad(ReadOnlySpan<byte> safetensorsBytes) { }
    public IVadSession CreateVadSession() => new NoOpVadSession();

    public void LoadDtln128(string safetensorsPath) { }
    public void LoadDtln128(ReadOnlySpan<byte> safetensorsBytes) { }
    public IHybridAecSession CreateHybridAecSession() => new NoOpHybridAecSession();

    public float[] TrimSilence(
        ReadOnlySpan<float> samples,
        int sampleRate = 16_000,
        float threshold = 0.008f,
        int windowMs = 20,
        int padMs = 120) =>
        AudioProcessingPure.TrimSilence(samples, sampleRate, threshold, windowMs, padMs);

    public void ApplyWhisperGain(Span<float> samples, float gain = 4.0f) =>
        AudioProcessingPure.ApplyWhisperGain(samples, gain);

    public float[] NormalizeForAsr(
        ReadOnlySpan<float> samples,
        float minPeak = 0.015f,
        float targetPeak = 0.50f,
        float maxGain = 4.0f) =>
        AudioProcessingPure.NormalizeForAsr(samples, minPeak, targetPeak, maxGain);

    public float ComputeNormalizedLevel(ReadOnlySpan<float> samples) =>
        AudioProcessingPure.ComputeNormalizedLevel(samples);

    public byte[] EncodeWavPcm16(ReadOnlySpan<float> samples, int sampleRate = 16_000) =>
        AudioProcessingPure.EncodeWavPcm16(samples, sampleRate);

    public float[] ResampleTo16kMono(
        ReadOnlySpan<float> interleavedSamples,
        int inputFrames,
        int sourceSampleRate,
        int sourceChannels)
    {
        if (inputFrames <= 0 || sourceSampleRate <= 0 || sourceChannels <= 0 || interleavedSamples.IsEmpty)
        {
            return [];
        }

        int outCount = Math.Max(1, (int)Math.Round(inputFrames * 16_000.0 / sourceSampleRate));
        float[] result = new float[outCount];
        double ratio = (double)sourceSampleRate / 16_000.0;
        for (int i = 0; i < outCount; i++)
        {
            int srcFrame = Math.Clamp((int)(i * ratio), 0, inputFrames - 1);
            float sum = 0f;
            int baseIdx = srcFrame * sourceChannels;
            for (int c = 0; c < sourceChannels; c++)
            {
                sum += interleavedSamples[baseIdx + c];
            }

            result[i] = sum / sourceChannels;
        }

        return result;
    }

    public byte[] GenerateSoundFeedbackWav(SoundFeedbackEvent soundEvent) => [];

    public void Dispose() { }

    private sealed class NoOpVadSession : IVadSession
    {
        public float FeedFrame(ReadOnlySpan<float> frame512) => 0f;
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class NoOpHybridAecSession : IHybridAecSession
    {
        public bool HasSeenAudibleReference => false;
        public void Reset() { }
        public void PushReference(ReadOnlySpan<float> samples16kMono, ulong startHostNs) { }
        public float[] PushMicAndProcess(ReadOnlySpan<float> samples16kMono, ulong startHostNs) => samples16kMono.ToArray();
        public float[] Flush() => [];
        public float[] ProcessOffline(ReadOnlySpan<float> micSamples, ReadOnlySpan<float> refSamples) => micSamples.ToArray();
        public void Dispose() { }
    }
}
