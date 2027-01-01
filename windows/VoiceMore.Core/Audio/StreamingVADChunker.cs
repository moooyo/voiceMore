using System.Text;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Audio;

/// <summary>
/// Configuration parameters for <see cref="StreamingVADChunker"/>, loaded from
/// <c>shared/specs/vad_asr_policy.json</c>.
/// </summary>
public sealed record StreamingVadConfig
{
    public int SampleRate { get; init; } = 16_000;
    public int FrameSize { get; init; } = 512;
    public float SpeechThreshold { get; init; } = 0.50f;
    public int PreRollFrames { get; init; } = 12;
    public int TrailingPadFrames { get; init; } = 5;
    public int MinSpeechFrames { get; init; } = 5;
    public int MinCommitSpeechFrames { get; init; } = 64;
    public int CommitSilenceFrames { get; init; } = 50;
    public int ShortSpeechCommitSilenceFrames { get; init; } = 62;
    public int MaxSegmentFrames { get; init; } = 938;

    public static StreamingVadConfig Standard { get; } =
        FromSpec(SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.Standard);

    /// <summary>Lower speech probability threshold and longer pre-roll for quiet / whispered dictation.</summary>
    public static StreamingVadConfig Whisper { get; } =
        FromSpec(SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.Whisper);

    public static StreamingVadConfig FromSpec(VadConfigSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return new StreamingVadConfig
        {
            SampleRate = spec.SampleRate,
            FrameSize = spec.FrameSize,
            SpeechThreshold = spec.SpeechThreshold,
            PreRollFrames = spec.PreRollFrames,
            TrailingPadFrames = spec.TrailingPadFrames,
            MinSpeechFrames = spec.MinSpeechFrames,
            MinCommitSpeechFrames = spec.MinCommitSpeechFrames,
            CommitSilenceFrames = spec.CommitSilenceFrames,
            ShortSpeechCommitSilenceFrames = spec.ShortSpeechCommitSilenceFrames,
            MaxSegmentFrames = spec.MaxSegmentFrames,
        };
    }
}

/// <summary>
/// Stateful frame-by-frame speech chunker driven by Silero VAD probabilities (512 samples = 32 ms @ 16 kHz).
/// Emits completed speech segments on natural pauses so ASR runs in the background while the user keeps talking.
/// </summary>
public sealed class StreamingVADChunker
{
    private static readonly Lazy<HashSet<int>> UnstableTrailingPunctuationSet = new(
        static () =>
        {
            HashSet<int> set = [];
            foreach (string token in SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.UnstableInterimTrailingPunctuation)
            {
                foreach (Rune r in token.EnumerateRunes())
                {
                    set.Add(r.Value);
                }
            }

            return set;
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<(int Low, int High)[]> CjkScalarRanges = new(
        static () => SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.CjkScalarRanges
            .Where(static range => range.Count >= 2)
            .Select(static range => (range[0], range[1]))
            .ToArray(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly List<float[]> _preRoll = [];
    private readonly List<float[]> _currentFrames = [];
    private bool _inSpeech;
    private int _speechFrameCount;
    private int _consecutiveSilenceFrames;

    public StreamingVADChunker(StreamingVadConfig? config = null)
    {
        Config = config ?? StreamingVadConfig.Standard;
    }

    public static StreamingVadConfig StandardConfig => StreamingVadConfig.Standard;

    public static StreamingVadConfig WhisperConfig => StreamingVadConfig.Whisper;

    public StreamingVadConfig Config { get; }

    public bool IsCurrentlySpeaking =>
        _inSpeech
        && _consecutiveSilenceFrames < SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.SpeakingMaxConsecutiveSilenceFramesExclusive;

    /// <summary>Consecutive trailing silence frames buffered after the last voiced frame in the active segment.</summary>
    public int TrailingSilenceFrames => _inSpeech ? _consecutiveSilenceFrames : 0;

    /// <summary>Total voiced frames accumulated in the active uncommitted speech segment.</summary>
    public int BufferedSpeechFrameCount => _inSpeech ? _speechFrameCount : 0;

    /// <summary>
    /// Snapshot of currently buffered uncommitted speech samples for live interim ASR preview.
    /// Excludes excess trailing silence beyond <see cref="StreamingVadConfig.TrailingPadFrames"/>
    /// so silence pauses never grow the interim sample count or trigger redundant ASR passes.
    /// </summary>
    public float[] CurrentSpeechSamples()
    {
        if (!_inSpeech || _speechFrameCount < Config.MinSpeechFrames)
        {
            return [];
        }

        int trimCount = Math.Max(0, _consecutiveSilenceFrames - Config.TrailingPadFrames);
        int activeCount = Math.Max(0, _currentFrames.Count - trimCount);
        if (activeCount <= 0)
        {
            return [];
        }

        return FlattenFrames(_currentFrames, activeCount);
    }

    /// <summary>
    /// Feeds one 512-sample frame and its Silero VAD speech probability.
    /// Returns a finalized audio segment when a natural pause or max chunk limit is reached.
    /// </summary>
    public float[]? Push(ReadOnlySpan<float> frame, float speechProbability)
    {
        float[] frameCopy = frame.ToArray();
        bool isSpeech = speechProbability >= Config.SpeechThreshold;

        if (!_inSpeech)
        {
            if (isSpeech)
            {
                _inSpeech = true;
                _speechFrameCount = 1;
                _consecutiveSilenceFrames = 0;
                _currentFrames.Clear();
                _currentFrames.AddRange(_preRoll);
                _currentFrames.Add(frameCopy);
                _preRoll.Clear();
            }
            else if (Config.PreRollFrames > 0)
            {
                _preRoll.Add(frameCopy);
                if (_preRoll.Count > Config.PreRollFrames)
                {
                    _preRoll.RemoveRange(0, _preRoll.Count - Config.PreRollFrames);
                }
            }

            return null;
        }

        // Currently in a speech segment.
        _currentFrames.Add(frameCopy);

        if (isSpeech)
        {
            _speechFrameCount++;
            _consecutiveSilenceFrames = 0;
        }
        else
        {
            _consecutiveSilenceFrames++;
        }

        // Hard-split marathon monologues with no pauses so latency stays bounded.
        if (_currentFrames.Count >= Config.MaxSegmentFrames)
        {
            return FinalizeCurrentSegment(trimExcessSilence: true);
        }

        // Natural pause detected.
        if (_consecutiveSilenceFrames >= Config.CommitSilenceFrames)
        {
            if (_speechFrameCount >= Config.MinCommitSpeechFrames)
            {
                return FinalizeCurrentSegment(trimExcessSilence: true);
            }

            if (_speechFrameCount < Config.MinSpeechFrames)
            {
                // Short noise click / breath burst: discard cleanly.
                ResetCurrent();
                return null;
            }

            // Short speech (0.2s-2.0s) followed by an extended pause: commit cleanly instead of
            // accumulating silence indefinitely.
            if (_consecutiveSilenceFrames >= Config.ShortSpeechCommitSilenceFrames)
            {
                return FinalizeCurrentSegment(trimExcessSilence: true);
            }
        }

        return null;
    }

    /// <summary>Feeds one frame array and its Silero VAD speech probability.</summary>
    public float[]? Push(float[] frame, float speechProbability)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return Push(frame.AsSpan(), speechProbability);
    }

    /// <summary>Flushes any remaining speech audio when the user releases the hotkey.</summary>
    public float[]? Flush()
    {
        if (!_inSpeech || _speechFrameCount < Config.MinSpeechFrames)
        {
            ResetAll();
            return null;
        }

        float[] result = FinalizeCurrentSegment(trimExcessSilence: true);
        _preRoll.Clear();
        return result;
    }

    public void ResetAll()
    {
        ResetCurrent();
        _preRoll.Clear();
    }

    /// <summary>
    /// Joins sequentially transcribed chunk texts without inserting awkward extra spaces around CJK prose.
    /// </summary>
    public static string JoinTranscripts(IEnumerable<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        List<string> cleaned = [];
        foreach (string? segment in segments)
        {
            string trimmed = segment?.Trim() ?? string.Empty;
            if (trimmed.Length > 0)
            {
                cleaned.Add(trimmed);
            }
        }

        if (cleaned.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder result = new(cleaned[0]);
        string previous = cleaned[0];
        for (int i = 1; i < cleaned.Count; i++)
        {
            string next = cleaned[i];
            if (NeedsSpaceBetween(previous, next))
            {
                result.Append(' ');
            }

            result.Append(next);
            previous = next;
        }

        return result.ToString();
    }

    /// <summary>
    /// Removes tentative sentence-final punctuation from uncommitted live interim ASR text
    /// so subsequent incremental updates remain clean appends rather than delete-and-retype churn.
    /// </summary>
    public static string StripUnstableInterimTrailingPunctuation(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        HashSet<int> unstable = UnstableTrailingPunctuationSet.Value;
        string trimmed = text.Trim();
        List<Rune> runes = new(trimmed.Length);
        foreach (Rune r in trimmed.EnumerateRunes())
        {
            runes.Add(r);
        }

        int end = runes.Count;
        while (end > 0 && unstable.Contains(runes[end - 1].Value))
        {
            end--;
        }

        if (end == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(end);
        for (int i = 0; i < end; i++)
        {
            sb.Append(runes[i]);
        }

        return sb.ToString().Trim();
    }

    private float[] FinalizeCurrentSegment(bool trimExcessSilence)
    {
        int emitCount = _currentFrames.Count;
        if (trimExcessSilence && _consecutiveSilenceFrames > Config.TrailingPadFrames)
        {
            int trimCount = _consecutiveSilenceFrames - Config.TrailingPadFrames;
            if (trimCount < emitCount)
            {
                emitCount -= trimCount;
            }
        }

        float[] flattened = FlattenFrames(_currentFrames, emitCount);
        ResetCurrent();
        return flattened;
    }

    private void ResetCurrent()
    {
        _currentFrames.Clear();
        _inSpeech = false;
        _speechFrameCount = 0;
        _consecutiveSilenceFrames = 0;
    }

    private static float[] FlattenFrames(List<float[]> frames, int count)
    {
        int totalSamples = 0;
        for (int i = 0; i < count; i++)
        {
            totalSamples += frames[i].Length;
        }

        if (totalSamples == 0)
        {
            return [];
        }

        float[] flattened = new float[totalSamples];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            float[] frame = frames[i];
            frame.AsSpan().CopyTo(flattened.AsSpan(offset));
            offset += frame.Length;
        }

        return flattened;
    }

    private static bool NeedsSpaceBetween(string left, string right)
    {
        if (!TryGetLastRune(left, out Rune lastScalar) || !TryGetFirstRune(right, out Rune firstScalar))
        {
            return false;
        }

        // If either side is CJK or CJK punctuation, do not insert an ASCII space.
        return !IsCjk(lastScalar) && !IsCjk(firstScalar);
    }

    private static bool TryGetFirstRune(string text, out Rune rune)
    {
        foreach (Rune r in text.EnumerateRunes())
        {
            rune = r;
            return true;
        }

        rune = default;
        return false;
    }

    private static bool TryGetLastRune(string text, out Rune rune)
    {
        Rune last = default;
        bool found = false;
        foreach (Rune r in text.EnumerateRunes())
        {
            last = r;
            found = true;
        }

        rune = last;
        return found;
    }

    private static bool IsCjk(Rune scalar)
    {
        int value = scalar.Value;
        foreach ((int low, int high) in CjkScalarRanges.Value)
        {
            if (value >= low && value <= high)
            {
                return true;
            }
        }

        return false;
    }
}
