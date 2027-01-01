using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Audio;
using VoiceMore.Platform.NativeDsp;
using Xunit;

namespace VoiceMore.Platform.Tests;

public sealed class NativeDspInteropTests
{
    private static string LocateRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "Resources"))
                && Directory.Exists(Path.Combine(current.FullName, "shared", "test-vectors")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        const string fallback = @"D:\Code\voiceMore";
        if (Directory.Exists(Path.Combine(fallback, "Resources")))
        {
            return fallback;
        }

        throw new DirectoryNotFoundException("Unable to locate Voice More repository root.");
    }

    private static string ResourcesDir => Path.Combine(LocateRepoRoot(), "Resources");

    private static JsonDocument LoadDspReferenceJson()
    {
        string path = Path.Combine(LocateRepoRoot(), "shared", "test-vectors", "dsp_reference.json");
        return JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
    }

    [Fact]
    public void NativeDspEngine_LoadsRealDll_VerifiesAbiVersionAndSafetensorsWeights()
    {
        string vadPath = Path.Combine(ResourcesDir, NativeDspEngine.SileroVadModelFileName);
        string dtlnPath = Path.Combine(ResourcesDir, NativeDspEngine.Dtln128ModelFileName);
        Assert.True(File.Exists(vadPath), $"Missing Silero VAD weights at {vadPath}");
        Assert.True(File.Exists(dtlnPath), $"Missing DTLN-128 weights at {dtlnPath}");

        using NativeDspEngine manual = new(autoLoadModels: false);
        Assert.Equal(1u, manual.AbiVersion);
        Assert.False(manual.IsVadLoaded);
        Assert.False(manual.IsDtlnLoaded);

        manual.LoadSileroVad(vadPath);
        manual.LoadDtln128(dtlnPath);
        Assert.True(manual.IsVadLoaded);
        Assert.True(manual.IsDtlnLoaded);

        // Also verify in-memory safetensors loading path.
        byte[] vadBytes = File.ReadAllBytes(vadPath);
        byte[] dtlnBytes = File.ReadAllBytes(dtlnPath);
        using NativeDspEngine fromMemory = new(autoLoadModels: false);
        fromMemory.LoadSileroVad(vadBytes);
        fromMemory.LoadDtln128(dtlnBytes);
        Assert.True(fromMemory.IsVadLoaded);
        Assert.True(fromMemory.IsDtlnLoaded);

        // Also verify auto-load constructor resolution.
        using NativeDspEngine autoLoaded = new(autoLoadModels: true, resourcesDirectory: ResourcesDir);
        Assert.Equal(1u, autoLoaded.AbiVersion);
        Assert.True(autoLoaded.IsVadLoaded);
        Assert.True(autoLoaded.IsDtlnLoaded);
    }

    [Fact]
    public void SileroVad_MatchesExactReferenceProbabilities_SilenceAndFormant()
    {
        using JsonDocument doc = LoadDspReferenceJson();
        JsonElement vadSpec = doc.RootElement.GetProperty("sileroVAD");
        double tolerance = vadSpec.GetProperty("tolerance").GetDouble();
        Assert.True(tolerance <= 1e-4);

        double[] expectedSilence = vadSpec
            .GetProperty("silence")
            .GetProperty("expectedProbabilities")
            .EnumerateArray()
            .Select(static e => e.GetDouble())
            .ToArray();
        Assert.Equal(4, expectedSilence.Length);

        JsonElement formantSpec = vadSpec.GetProperty("formant");
        double[] expectedFormant = formantSpec
            .GetProperty("expectedProbabilities")
            .EnumerateArray()
            .Select(static e => e.GetDouble())
            .ToArray();
        Assert.Equal(6, expectedFormant.Length);

        using NativeDspEngine engine = new(autoLoadModels: true, resourcesDirectory: ResourcesDir);
        using IVadSession session = engine.CreateVadSession();

        // Invalid frame length must throw ArgumentException cleanly.
        Assert.Throws<ArgumentException>(() => session.FeedFrame(new float[256]));

        // 1. Silence frames (exact reference probabilities, tol <= 1e-4).
        float[] zeroFrame = new float[512];
        for (int i = 0; i < expectedSilence.Length; i++)
        {
            float prob = session.FeedFrame(zeroFrame);
            Assert.True(float.IsFinite(prob));
            double diff = Math.Abs(prob - expectedSilence[i]);
            Assert.True(
                diff <= 1e-4,
                $"Silence frame {i}: actual={prob:F6}, expected={expectedSilence[i]:F6}, diff={diff:E2}");
        }

        // 2. Deterministic multi-harmonic formant wave after Reset() (tol <= 1e-4).
        session.Reset();
        float[] formantFrame = new float[512];
        for (int fi = 0; fi < expectedFormant.Length; fi++)
        {
            for (int n = 0; n < 512; n++)
            {
                double t = (fi * 512 + n) / 16000.0;
                formantFrame[n] = (float)(
                    0.25 * Math.Sin(2.0 * Math.PI * 180.0 * t) +
                    0.15 * Math.Sin(2.0 * Math.PI * 540.0 * t) +
                    0.10 * Math.Sin(2.0 * Math.PI * 1260.0 * t));
            }

            float prob = session.FeedFrame(formantFrame);
            Assert.True(float.IsFinite(prob));
            double diff = Math.Abs(prob - expectedFormant[fi]);
            Assert.True(
                diff <= 1e-4,
                $"Formant frame {fi}: actual={prob:F6}, expected={expectedFormant[fi]:F6}, diff={diff:E2}");
        }
    }

    [Fact]
    public void Dtln128_MatchesExactReferenceSamplesAndRms()
    {
        using JsonDocument doc = LoadDspReferenceJson();
        JsonElement dtlnSpec = doc.RootElement.GetProperty("dtln128");
        int sampleCount = dtlnSpec.GetProperty("sampleCount").GetInt32();
        double tolerance = dtlnSpec.GetProperty("tolerance").GetDouble();
        double expectedRms = dtlnSpec.GetProperty("expectedRms").GetDouble();
        Assert.Equal(1600, sampleCount);
        Assert.True(tolerance <= 5e-4);

        float[] reference = new float[sampleCount];
        float[] nearSignal = new float[sampleCount];

        for (int i = 0; i < sampleCount; i++)
        {
            double t = i / 16000.0;
            reference[i] = (float)(
                0.30 * Math.Sin(2.0 * Math.PI * 220.0 * t) +
                0.15 * Math.Sin(2.0 * Math.PI * 660.0 * t));
        }

        for (int i = 0; i < sampleCount; i++)
        {
            double t = i / 16000.0;
            float echo = i >= 128 ? 0.35f * reference[i - 128] : 0f;
            nearSignal[i] = (float)(0.20 * Math.Sin(2.0 * Math.PI * 440.0 * t)) + echo;
        }

        using NativeDspEngine engine = new(autoLoadModels: true, resourcesDirectory: ResourcesDir);
        float[] output = engine.ProcessDtln128Offline(nearSignal, reference);

        Assert.Equal(sampleCount, output.Length);
        foreach (float sample in output)
        {
            Assert.True(float.IsFinite(sample));
        }

        foreach (JsonElement pt in dtlnSpec.GetProperty("expectedSamples").EnumerateArray())
        {
            int idx = pt.GetProperty("index").GetInt32();
            double expectedVal = pt.GetProperty("value").GetDouble();
            double diff = Math.Abs(output[idx] - expectedVal);
            Assert.True(
                diff <= 5e-4,
                $"DTLN-128 sample[{idx}]: actual={output[idx]:F6}, expected={expectedVal:F6}, diff={diff:E2}");
        }

        double sumSq = 0.0;
        foreach (float sample in output)
        {
            sumSq += (double)sample * sample;
        }

        double actualRms = Math.Sqrt(sumSq / sampleCount);
        double rmsDiff = Math.Abs(actualRms - expectedRms);
        Assert.True(
            rmsDiff <= 5e-4,
            $"DTLN-128 RMS: actual={actualRms:F6}, expected={expectedRms:F6}, diff={rmsDiff:E2}");

        // Verify stateful streaming hop API executes cleanly without error.
        using Dtln128StateHandle state = engine.CreateDtln128State();
        float[] hopOut = new float[128];
        NativeDspEngine.ProcessDtln128Hop(state, nearSignal.AsSpan(0, 128), reference.AsSpan(0, 128), hopOut);
        Assert.All(hopOut, static s => Assert.True(float.IsFinite(s)));
        NativeDspEngine.ResetDtln128State(state);
    }

    [Fact]
    public void HybridAec_SilencePassthroughIsBitExact_AndStreamingEchoIsSuppressed()
    {
        using NativeDspEngine engine = new(autoLoadModels: true, resourcesDirectory: ResourcesDir);
        using IHybridAecSession aec = engine.CreateHybridAecSession();

        // 1. Digital-silence reference bypass must be bit-exact passthrough (non-multiple length 3337).
        const int bypassLen = 3337;
        float[] rawMic = new float[bypassLen];
        float[] silentRef = new float[bypassLen];
        for (int i = 0; i < bypassLen; i++)
        {
            rawMic[i] = (float)(0.25 * Math.Sin(2.0 * Math.PI * 300.0 * i / 16000.0));
        }

        float[] bypassed = aec.ProcessOffline(rawMic, silentRef);
        Assert.Equal(bypassLen, bypassed.Length);
        Assert.False(aec.HasSeenAudibleReference);
        for (int i = 0; i < bypassLen; i++)
        {
            Assert.Equal(rawMic[i], bypassed[i]);
        }

        // 2. Streaming PushReference + PushMicAndProcess + Flush preserves exact length and suppresses aligned echo.
        aec.Reset();
        const int totalSamples = 40337;
        float[] refSig = new float[totalSamples];
        ulong rng = 0x123456789ABCDEF0UL;
        for (int i = 0; i < totalSamples; i++)
        {
            rng = unchecked(rng * 6364136223846793005UL + 1442695040888963407UL);
            int s32 = unchecked((int)(rng >> 33));
            float u = s32 / 2147483647.0f;
            float env = (float)(0.5 + 0.5 * Math.Sin(2.0 * Math.PI * 3.5 * i / 16000.0));
            refSig[i] = u * 0.25f * env;
        }

        const int echoLag = 128; // 8 ms aligned echo for Stage-2 DTLN-128
        float[] echoMic = new float[totalSamples];
        for (int i = echoLag; i < totalSamples; i++)
        {
            echoMic[i] = 0.45f * refSig[i - echoLag];
        }

        List<float> cleaned = new(totalSamples);
        const int chunk = 320;
        ulong hostNs = 1_000_000UL;
        for (int off = 0; off < totalSamples; off += chunk)
        {
            int n = Math.Min(chunk, totalSamples - off);
            aec.PushReference(refSig.AsSpan(off, n), hostNs);
            float[] produced = aec.PushMicAndProcess(echoMic.AsSpan(off, n), hostNs);
            cleaned.AddRange(produced);
            hostNs += (ulong)n * 62_500UL;
        }

        cleaned.AddRange(aec.Flush());

        Assert.Equal(totalSamples, cleaned.Count);
        Assert.True(aec.HasSeenAudibleReference);
        Assert.All(cleaned, static s => Assert.True(float.IsFinite(s)));

        double inSq = 0.0;
        double outSq = 0.0;
        for (int i = 16000; i < totalSamples; i++)
        {
            inSq += (double)echoMic[i] * echoMic[i];
            outSq += (double)cleaned[i] * cleaned[i];
        }

        double inRms = Math.Sqrt(inSq / (totalSamples - 16000));
        double outRms = Math.Sqrt(outSq / (totalSamples - 16000));
        double suppDb = 20.0 * Math.Log10(Math.Max(outRms, 1e-9) / Math.Max(inRms, 1e-9));
        Assert.True(suppDb < -15.0, $"Expected >15 dB echo suppression, measured {suppDb:F2} dB");

        aec.Reset();
        Assert.False(aec.HasSeenAudibleReference);
    }

    [Fact]
    public void SoundFeedback_SynthesizesExactReferenceWavBytes_SilentAndNonIntrusive()
    {
        using JsonDocument doc = LoadDspReferenceJson();
        JsonElement soundSpec = doc.RootElement.GetProperty("soundFeedback");
        int sampleTol = soundSpec.GetProperty("sampleToleranceInt16").GetInt32();

        Dictionary<string, SoundFeedbackEvent> eventMap = new(StringComparer.Ordinal)
        {
            ["recordingStart"] = SoundFeedbackEvent.RecordingStart,
            ["recordingLocked"] = SoundFeedbackEvent.RecordingLocked,
            ["recordingCommit"] = SoundFeedbackEvent.RecordingCommit,
            ["recordingCancel"] = SoundFeedbackEvent.RecordingCancel,
            ["error"] = SoundFeedbackEvent.Error,
        };

        using NativeDspEngine engine = new(autoLoadModels: false);
        // Strictly suppress playback so tests never emit audio chimes on the user's desktop.
        using Win32SoundFeedback feedback = new(engine, suppressPlayback: true);

        foreach (JsonElement evtSpec in soundSpec.GetProperty("events").EnumerateArray())
        {
            string name = evtSpec.GetProperty("event").GetString()!;
            SoundFeedbackEvent soundEvent = eventMap[name];
            int expectedWavBytes = evtSpec.GetProperty("expectedWavBytes").GetInt32();
            int expectedDataBytes = evtSpec.GetProperty("expectedDataBytes").GetInt32();
            int expectedPeakAbs = evtSpec.GetProperty("expectedPeakAbs").GetInt32();

            byte[] wav = engine.GenerateSoundFeedbackWav(soundEvent);
            Assert.Equal(expectedWavBytes, wav.Length);

            // Verify 44-byte RIFF/WAVE PCM16 mono 44.1 kHz header.
            Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
            Assert.Equal((uint)(expectedWavBytes - 8), BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
            Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
            Assert.Equal(16u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(16, 4)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(20, 2)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
            Assert.Equal(44100u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
            Assert.Equal(88200u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(28, 4)));
            Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(32, 2)));
            Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));
            Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
            Assert.Equal((uint)expectedDataBytes, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(40, 4)));

            foreach (JsonElement spot in evtSpec.GetProperty("spotChecks").EnumerateArray())
            {
                int sampleIdx = spot.GetProperty("index").GetInt32();
                int expectedSample = spot.GetProperty("expected").GetInt32();
                short actualSample = BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + sampleIdx * 2, 2));
                Assert.True(
                    Math.Abs(actualSample - expectedSample) <= sampleTol,
                    $"{name}[{sampleIdx}]: actual={actualSample}, expected={expectedSample}");
            }

            int maxAbs = 0;
            for (int off = 44; off + 2 <= wav.Length; off += 2)
            {
                int abs = Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(off, 2)));
                if (abs > maxAbs)
                {
                    maxAbs = abs;
                }
            }

            Assert.True(
                Math.Abs(maxAbs - expectedPeakAbs) <= sampleTol,
                $"{name} peakAbs: actual={maxAbs}, expected={expectedPeakAbs}");

            // Win32SoundFeedback pre-synthesized buffer must match byte-for-byte, and suppressed Play is a no-op.
            Assert.Equal(wav, feedback.GetSynthesizedWav(soundEvent).ToArray());
            feedback.Play(soundEvent, enabled: true);
        }
    }

    [Fact]
    public void AudioProcessingUtilities_NativeInterop_WorksAccurately()
    {
        using NativeDspEngine engine = new(autoLoadModels: false);

        // TrimSilence: 1 s silence + 0.5 s speech + 1 s silence -> 120 ms pad each side => 11840 samples.
        float[] padded = new float[40_000];
        for (int i = 16_000; i < 24_000; i++)
        {
            padded[i] = 0.2f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / 16_000.0f);
        }

        float[] trimmed = engine.TrimSilence(padded, 16_000, 0.008f, 20, 120);
        Assert.Equal(11_840, trimmed.Length);
        Assert.Empty(engine.TrimSilence(new float[8_000]));

        // ApplyWhisperGain & NormalizeForAsr & ComputeNormalizedLevel
        float[] gainBuf = [0.0f, 0.05f, -0.05f];
        engine.ApplyWhisperGain(gainBuf, 4.0f);
        Assert.Equal(MathF.Tanh(0.2f), gainBuf[1], precision: 5);
        Assert.Equal(MathF.Tanh(-0.2f), gainBuf[2], precision: 5);

        float[] norm = engine.NormalizeForAsr([0.25f, -0.125f]);
        Assert.Equal(0.50f, norm[0], precision: 5);
        Assert.Equal(-0.25f, norm[1], precision: 5);

        float level = engine.ComputeNormalizedLevel([0.1f, -0.1f, 0.1f, -0.1f]);
        Assert.InRange(level, 0.714f, 0.715f);

        // Resample 48 kHz stereo -> 16 kHz mono
        const int inFrames = 4800;
        float[] stereo = new float[inFrames * 2];
        for (int i = 0; i < inFrames; i++)
        {
            float sig = 0.5f * MathF.Sin(2.0f * MathF.PI * 1000.0f * i / 48_000.0f);
            stereo[i * 2] = sig + 0.1f;
            stereo[i * 2 + 1] = sig - 0.1f;
        }

        float[] resampled = engine.ResampleTo16kMono(stereo, inFrames, 48_000, 2);
        Assert.Equal(1600, resampled.Length);
        for (int i = 100; i < 1500; i++)
        {
            float expected = 0.5f * MathF.Sin(2.0f * MathF.PI * 1000.0f * i / 16_000.0f);
            Assert.True(Math.Abs(resampled[i] - expected) < 1e-3f);
        }

        // WAV PCM16 encoding
        byte[] wav = engine.EncodeWavPcm16([0.0f, 1.0f, -1.0f], 16_000);
        Assert.Equal(50, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
    }
}
