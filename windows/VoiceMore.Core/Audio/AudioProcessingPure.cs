using System.Buffers.Binary;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Audio;

/// <summary>
/// Pure C# audio processing utilities mirroring <c>AudioProcessing</c> in <c>AudioRecorder.swift</c>
/// and <c>shared/specs/vad_asr_policy.json</c>.
/// </summary>
public static class AudioProcessingPure
{
    /// <summary>
    /// Trims leading and trailing silence below <paramref name="threshold"/> RMS while keeping
    /// <paramref name="padMs"/> padding around detected speech. Returns an empty array for pure silence.
    /// </summary>
    public static float[] TrimSilence(
        ReadOnlySpan<float> samples,
        int sampleRate = 16_000,
        float threshold = 0.008f,
        int windowMs = 20,
        int padMs = 120)
    {
        if (samples.IsEmpty || sampleRate <= 0)
        {
            return [];
        }

        int windowSize = Math.Max(1, sampleRate * windowMs / 1000);
        int padSamples = Math.Max(0, sampleRate * padMs / 1000);

        int? firstSpeechIndex = null;
        int? lastSpeechIndex = null;

        int offset = 0;
        while (offset < samples.Length)
        {
            int end = Math.Min(offset + windowSize, samples.Length);
            float sumSq = 0f;
            for (int i = offset; i < end; i++)
            {
                float s = samples[i];
                sumSq += s * s;
            }

            float rms = MathF.Sqrt(sumSq / (end - offset));
            if (rms >= threshold)
            {
                firstSpeechIndex ??= offset;
                lastSpeechIndex = end;
            }

            offset = end;
        }

        if (firstSpeechIndex is null || lastSpeechIndex is null)
        {
            return [];
        }

        int paddedStart = Math.Max(0, firstSpeechIndex.Value - padSamples);
        int paddedEnd = Math.Min(samples.Length, lastSpeechIndex.Value + padSamples);
        return samples[paddedStart..paddedEnd].ToArray();
    }

    /// <summary>
    /// Boosts quiet / whispered speech in place by <paramref name="gain"/> (~+12 dB default) with smooth
    /// <c>tanh(x * gain)</c> soft-limiting so whispers reach clear ASR amplitude without harsh clipping.
    /// </summary>
    public static void ApplyWhisperGain(Span<float> samples, float gain = 4.0f)
    {
        if (gain <= 1.0f)
        {
            return;
        }

        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = MathF.Tanh(samples[i] * gain);
        }
    }

    /// <summary>
    /// Non-mutating variant of <see cref="ApplyWhisperGain(Span{float}, float)"/>.
    /// </summary>
    public static float[] ApplyWhisperGainCopy(ReadOnlySpan<float> samples, float gain = 4.0f)
    {
        if (samples.IsEmpty)
        {
            return [];
        }

        float[] copy = samples.ToArray();
        ApplyWhisperGain(copy.AsSpan(), gain);
        return copy;
    }

    /// <summary>
    /// Gently boosts quiet speech toward <paramref name="targetPeak"/> (-6 dBFS default) with linear gain
    /// capped at <paramref name="maxGain"/> (+12 dB default), leaving silence below <paramref name="minPeak"/>
    /// and already-loud audio untouched.
    /// </summary>
    public static float[] NormalizeForAsr(
        ReadOnlySpan<float> samples,
        float minPeak = 0.015f,
        float targetPeak = 0.50f,
        float maxGain = 4.0f)
    {
        if (samples.IsEmpty)
        {
            return [];
        }

        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        if (peak < minPeak)
        {
            return samples.ToArray();
        }

        float gain = MathF.Min(maxGain, targetPeak / peak);
        float minAppliedGain = SharedSpecLoader.Instance.VadAsrPolicyValue.AudioProcessing.NormalizeForASR.MinAppliedGainExclusive;
        if (gain <= minAppliedGain)
        {
            return samples.ToArray();
        }

        float[] normalized = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            normalized[i] = samples[i] * gain;
        }

        return normalized;
    }

    /// <summary>
    /// Converts PCM samples to a perceptual normalized meter level in <c>[0, 1]</c>
    /// mapped across <c>-50 dB</c> to <c>-8 dB</c>.
    /// </summary>
    public static float ComputeNormalizedLevel(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0f;
        }

        float sumSq = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            sumSq += s * s;
        }

        ComputeNormalizedLevelSpec spec = SharedSpecLoader.Instance.VadAsrPolicyValue.AudioProcessing.ComputeNormalizedLevel;
        float rms = MathF.Sqrt(sumSq / samples.Length);
        float db = 20f * MathF.Log10(MathF.Max(rms, spec.RmsFloor));
        float normalized = (db - spec.MinDb) / spec.DbSpan;
        return Math.Clamp(normalized, 0f, 1f);
    }

    /// <summary>
    /// Encodes 16 kHz (or specified sample rate) mono Float32 samples into a standard 44-byte RIFF/WAVE
    /// signed 16-bit little-endian PCM payload matching <c>dsp_reference.json</c>.
    /// </summary>
    public static byte[] EncodeWavPcm16(ReadOnlySpan<float> samples, int sampleRate = 16_000)
    {
        const int headerSize = 44;
        int dataSize = samples.Length * sizeof(short);
        byte[] wav = new byte[headerSize + dataSize];
        Span<byte> span = wav.AsSpan();

        // "RIFF"
        span[0] = (byte)'R';
        span[1] = (byte)'I';
        span[2] = (byte)'F';
        span[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], (uint)(36 + dataSize));

        // "WAVE"
        span[8] = (byte)'W';
        span[9] = (byte)'A';
        span[10] = (byte)'V';
        span[11] = (byte)'E';

        // "fmt "
        span[12] = (byte)'f';
        span[13] = (byte)'m';
        span[14] = (byte)'t';
        span[15] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], 1); // Mono
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], (uint)(sampleRate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], 2); // Block align
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], 16); // Bits per sample

        // "data"
        span[36] = (byte)'d';
        span[37] = (byte)'a';
        span[38] = (byte)'t';
        span[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], (uint)dataSize);

        for (int i = 0; i < samples.Length; i++)
        {
            float clamped = Math.Clamp(samples[i], -1.0f, 1.0f);
            short pcm = (short)MathF.Round(clamped * 32767.0f, MidpointRounding.AwayFromZero);
            BinaryPrimitives.WriteInt16LittleEndian(span[(headerSize + i * 2)..], pcm);
        }

        return wav;
    }
}

/// <summary>
/// Truncates live VoiceBar draft text from the trailing end using the exact 44-unit visual width budget
/// (<c>charCode &gt; 255</c> = <c>2.0</c>, otherwise <c>1.1</c>), prepending <c>…</c> when clipped.
/// </summary>
public static class VoiceBarTailTruncator
{
    public const double DefaultMaxUnits = 44.0;
    public const double WideCharUnits = 2.0;
    public const double NarrowCharUnits = 1.1;

    public static string TruncateTail(string? text, double maxUnits = DefaultMaxUnits)
    {
        if (string.IsNullOrEmpty(text) || maxUnits <= 0.0)
        {
            return string.Empty;
        }

        double units = 0.0;
        int index = text.Length;
        while (index > 0 && units < maxUnits)
        {
            index--;
            char ch = text[index];
            if (index > 0 && char.IsLowSurrogate(ch) && char.IsHighSurrogate(text[index - 1]))
            {
                index--;
                units += WideCharUnits;
            }
            else
            {
                units += ch > 255 ? WideCharUnits : NarrowCharUnits;
            }
        }

        return index > 0 ? "…" + text[index..] : text;
    }
}
