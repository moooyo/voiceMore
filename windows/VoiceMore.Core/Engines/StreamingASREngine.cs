using System.Globalization;
using System.Text;
using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Engines;

public sealed record AsrResult(
    string Text,
    string? Language,
    int ElapsedMs,
    int TailElapsedMs,
    int SegmentCount = 1,
    double SpeechDurationSeconds = 0.0);

public sealed record StreamingProgressUpdate(
    int CompletedSegmentCount,
    string FullLiveTranscript,
    string LatestTranscript,
    bool IsSpeechActive,
    bool TranscriptChanged,
    bool DidCommitSegment);

/// <summary>
/// Manages SileroVAD-driven streaming speech segmentation, cancellable interim ASR passes,
/// silence-verified 0 ms tail reuse, short-recording full-pass reconciliation, and offline fallback.
/// </summary>
public sealed class StreamingASREngine : IDisposable
{
    private readonly ILlamaCppClient _client;
    private readonly IDspEngine? _dspEngine;
    private readonly Func<IVadSession>? _vadSessionFactory;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly object _releaseLock = new();

    private bool _releasePending;
    private InFlightRemoteInterim? _activeRemoteInterim;
    private StreamingSessionState? _session;
    private bool _disposed;

    // Canonical policy values sourced from shared/specs/vad_asr_policy.json.
    public static int SampleRate => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.SampleRate;
    public static int InterimFirstPassSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.InterimFirstPassSamples;
    public static int InterimFastNewSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.InterimFastNewSamples;
    public static int InterimMediumNewSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.InterimMediumNewSamples;
    public static int InterimLongNewSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.InterimLongNewSamples;
    public static int InterimFastUpperBoundSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.InterimFastUpperBoundSamples;
    public static int InterimMediumUpperBoundSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.InterimMediumUpperBoundSamples;
    public static int FinalTailSilencePadSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.FinalTailSilencePadSamples;
    public static int MaxFullRecordingFinalPassSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.MaxFullRecordingFinalPassSamples;
    public static int MaxFullRecordingExtraSilenceSamples => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.MaxFullRecordingExtraSilenceSamples;
    public static int TailReuseMinTrailingSilenceFrames => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.TailReuseMinTrailingSilenceFrames;
    public static int TailReuseMinInterimSilenceFrames => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.TailReuseMinInterimSilenceFrames;
    public static int ContextualPromptPriorTailChars => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.ContextualPromptPriorTailChars;
    public static double MinValidAudioDurationSeconds => SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy.MinValidAudioDurationSeconds;

    public StreamingASREngine(
        ILlamaCppClient client,
        IDspEngine? dspEngine = null,
        Func<IVadSession>? vadSessionFactory = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _dspEngine = dspEngine;
        _vadSessionFactory = vadSessionFactory;
    }

    public bool HasActiveStreamingSession
    {
        get
        {
            _sessionGate.Wait();
            try
            {
                return _session is not null;
            }
            finally
            {
                _sessionGate.Release();
            }
        }
    }

    public bool IsVadAvailable =>
        _vadSessionFactory is not null || (_dspEngine is not null && _dspEngine.IsVadLoaded);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CancelStreamingSession();
        _sessionGate.Wait();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _session?.VadSession.Dispose();
            _session = null;
        }
        finally
        {
            _sessionGate.Release();
            _sessionGate.Dispose();
        }
    }

    // MARK: - Pure Policy Predicates (100% parity with ASREngine.swift & vad_and_asr_policy.json)

    /// <summary>
    /// Dynamic interim refresh step: 4,800 samples (&lt;4 s), 6,400 samples (4–8 s), 8,000 samples (&gt;=8 s).
    /// </summary>
    public static int GetInterimNewSamplesThreshold(int liveSampleCount)
    {
        AsrPolicySpec policy = SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy;
        if (liveSampleCount < policy.InterimFastUpperBoundSamples)
        {
            return policy.InterimFastNewSamples;
        }

        if (liveSampleCount < policy.InterimMediumUpperBoundSamples)
        {
            return policy.InterimMediumNewSamples;
        }

        return policy.InterimLongNewSamples;
    }

    /// <summary>
    /// Returns true when an in-flight interim pass cannot satisfy post-release silence-verified
    /// reuse and should be cancelled on hotkey release. Silence-settled passes (&gt;=3 frames / 96 ms)
    /// are allowed to finish to avoid creating a zombie server job behind a redundant final pass.
    /// </summary>
    public static bool ShouldCancelInFlightInterimOnRelease(int trailingSilenceFramesAtStart) =>
        trailingSilenceFramesAtStart < TailReuseMinInterimSilenceFrames;

    /// <summary>
    /// Pure safety predicate deciding whether the last interim transcript already covered the complete
    /// final utterance plus trailing silence so the post-release tail ASR pass can be skipped at 0 ms.
    /// </summary>
    public static bool CanReuseSilenceVerifiedInterim(
        string rawInterimText,
        int currentTrailingSilenceFrames,
        int currentSpeechFrames,
        int lastInterimSpeechFrames,
        int lastInterimTrailingSilenceFrames) =>
        !string.IsNullOrEmpty(rawInterimText)
        && currentTrailingSilenceFrames >= TailReuseMinTrailingSilenceFrames
        && lastInterimSpeechFrames > 0
        && lastInterimSpeechFrames == currentSpeechFrames
        && lastInterimTrailingSilenceFrames >= TailReuseMinInterimSilenceFrames;

    /// <summary>
    /// Returns true when a single-segment final tail pass should transcribe the complete
    /// uncropped recording (&lt;=20 s and &lt;=3 s extra silence beyond VAD slice) to avoid onset cropping.
    /// </summary>
    public static bool ShouldUseFullRecordingForFinalPass(
        int completedSegmentCount,
        int fullRecordingSampleCount,
        int tailSegmentSampleCount) =>
        completedSegmentCount == 0
        && fullRecordingSampleCount > tailSegmentSampleCount
        && fullRecordingSampleCount <= MaxFullRecordingFinalPassSamples
        && (fullRecordingSampleCount - tailSegmentSampleCount) <= MaxFullRecordingExtraSilenceSamples;

    /// <summary>
    /// Returns true when a short/medium recording (&lt;=20 s) was split mid-utterance by an extended
    /// pause during live streaming and should be reconciled in one unified full-recording pass on release.
    /// </summary>
    public static bool ShouldReconcileSplitRecordingWithFullPass(
        int completedSegmentCount,
        int fullRecordingSampleCount) =>
        completedSegmentCount > 0
        && fullRecordingSampleCount > 0
        && fullRecordingSampleCount <= MaxFullRecordingFinalPassSamples;

    /// <summary>
    /// Appends the trailing 80 characters of the last committed segment to the base ASR hotword prompt.
    /// </summary>
    public static string BuildContextualPrompt(string? baseContext, IReadOnlyList<string>? priorTexts)
    {
        string baseStr = baseContext ?? string.Empty;
        if (priorTexts is null || priorTexts.Count == 0)
        {
            return baseStr;
        }

        string last = priorTexts[^1];
        if (string.IsNullOrEmpty(last))
        {
            return baseStr;
        }

        string tail = TakeSuffixGraphemes(last, ContextualPromptPriorTailChars);
        return string.IsNullOrEmpty(baseStr) ? tail : $"{baseStr}\n{tail}";
    }

    /// <summary>
    /// Joins sequentially transcribed segments without inserting awkward ASCII spaces adjacent to CJK characters.
    /// </summary>
    public static string JoinTranscripts(IEnumerable<string>? segments)
    {
        if (segments is null)
        {
            return string.Empty;
        }

        List<string> cleaned = [];
        foreach (string seg in segments)
        {
            string trimmed = (seg ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                cleaned.Add(trimmed);
            }
        }

        if (cleaned.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(cleaned[0]);
        for (int i = 1; i < cleaned.Count; i++)
        {
            string next = cleaned[i];
            if (NeedsSpaceBetween(sb.ToString(), next))
            {
                sb.Append(' ');
            }

            sb.Append(next);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Removes tentative sentence-final punctuation from uncommitted live interim ASR text.
    /// </summary>
    public static string StripUnstableInterimTrailingPunctuation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        IReadOnlyList<string> unstableList = SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.UnstableInterimTrailingPunctuation;
        string result = text.Trim();

        while (result.Length > 0)
        {
            bool stripped = false;
            foreach (string punct in unstableList)
            {
                if (!string.IsNullOrEmpty(punct) && result.EndsWith(punct, StringComparison.Ordinal))
                {
                    result = result[..^punct.Length];
                    stripped = true;
                    break;
                }
            }

            if (!stripped)
            {
                break;
            }
        }

        return result.Trim();
    }

    // MARK: - Single-Shot Offline Transcription

    public async Task<AsrResult> TranscribeOfflineAsync(
        ReadOnlyMemory<float> samples,
        string baseUrl,
        string modelId,
        string context = "",
        string? forcedLanguage = null,
        bool normalizeAudio = true,
        bool whisperMode = false,
        bool trimSilence = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.IsEmpty)
        {
            return new AsrResult(string.Empty, null, 0, 0, 0, 0.0);
        }

        float[] working = samples.ToArray();
        if (trimSilence)
        {
            TrimSilenceSpec trimSpec = SharedSpecLoader.Instance.VadAsrPolicyValue.AudioProcessing.TrimSilence;
            float threshold = whisperMode ? trimSpec.WhisperThreshold : trimSpec.DefaultThreshold;
            working = TrimSilenceInternal(working, SampleRate, threshold, trimSpec.DefaultWindowMs, trimSpec.DefaultPadMs);
            if (working.Length == 0)
            {
                return new AsrResult(string.Empty, null, 0, 0, 0, 0.0);
            }
        }

        float[] prepared = PrepareSamplesForAsr(working, normalizeAudio);
        AsrChunkResult chunk = await TranscribeChunkAsync(
            baseUrl, modelId, prepared, context, forcedLanguage, cancellationToken).ConfigureAwait(false);

        return new AsrResult(
            Text: chunk.Text,
            Language: chunk.Language,
            ElapsedMs: chunk.ElapsedMs,
            TailElapsedMs: chunk.ElapsedMs,
            SegmentCount: string.IsNullOrEmpty(chunk.Text) ? 0 : 1,
            SpeechDurationSeconds: (double)working.Length / SampleRate);
    }

    // MARK: - Live Streaming Lifecycle

    public void MarkReleasePending()
    {
        lock (_releaseLock)
        {
            _releasePending = true;
            if (_activeRemoteInterim is not null
                && ShouldCancelInFlightInterimOnRelease(_activeRemoteInterim.TrailingSilenceFramesAtStart))
            {
                _activeRemoteInterim.CancelSafe();
            }
        }
    }

    public async Task<Guid?> BeginStreamingSessionAsync(
        string baseUrl,
        string modelId,
        string baseContext = "",
        string? forcedLanguage = null,
        bool enableInterimAsr = true,
        bool whisperMode = false,
        bool normalizeAudio = true,
        VadConfigSpec? vadConfig = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        CancelActiveInterimAndResetReleaseFlag();

        IVadSession? vadSession = CreateVadSessionOrNull();
        if (vadSession is null)
        {
            return null;
        }

        VadConfigSpec config = vadConfig
            ?? (whisperMode
                ? SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.Whisper
                : SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.Standard);

        Guid sessionId = Guid.NewGuid();
        StreamingSessionState newSession = new(
            id: sessionId,
            baseUrl: baseUrl,
            modelId: modelId,
            baseContext: baseContext ?? string.Empty,
            forcedLanguage: forcedLanguage,
            enableInterimAsr: enableInterimAsr,
            whisperMode: whisperMode,
            normalizeAudio: normalizeAudio,
            vadSession: vadSession,
            chunker: new InternalVadChunker(config));

        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _session?.VadSession.Dispose();
            _session = newSession;
        }
        catch
        {
            vadSession.Dispose();
            throw;
        }
        finally
        {
            _sessionGate.Release();
        }

        return sessionId;
    }

    public void CancelStreamingSession(Guid? id = null)
    {
        if (_disposed)
        {
            return;
        }

        _sessionGate.Wait();
        try
        {
            if (_session is null)
            {
                CancelActiveInterimAndResetReleaseFlag();
                return;
            }

            if (id.HasValue && _session.Id != id.Value)
            {
                return;
            }

            CancelActiveInterimAndResetReleaseFlag();
            _session.VadSession.Dispose();
            _session = null;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<StreamingProgressUpdate?> ProcessStreamingSamplesAsync(
        ReadOnlyMemory<float> newSamples,
        bool allowInterim = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Guid sessionId;
        List<float[]> readySegments = [];
        string baseUrl;
        string modelId;
        string baseContext;
        string? forcedLanguage;
        bool normalizeAudio;
        bool enableInterimAsr;

        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StreamingSessionState? active = _session;
            if (active is null)
            {
                return null;
            }

            if (newSamples.IsEmpty)
            {
                return BuildProgressSnapshot(active, transcriptChanged: false, didCommitSegment: false);
            }

            sessionId = active.Id;
            baseUrl = active.BaseUrl;
            modelId = active.ModelId;
            baseContext = active.BaseContext;
            forcedLanguage = active.ForcedLanguage;
            normalizeAudio = active.NormalizeAudio;
            enableInterimAsr = active.EnableInterimAsr;

            ReadOnlySpan<float> span = newSamples.Span;
            for (int i = 0; i < span.Length; i++)
            {
                active.PendingSamples.Add(span[i]);
            }

            int frameSize = active.Chunker.Config.FrameSize;
            int offset = 0;
            while (offset + frameSize <= active.PendingSamples.Count)
            {
                float[] frame = new float[frameSize];
                active.PendingSamples.CopyTo(offset, frame, 0, frameSize);
                offset += frameSize;

                float prob = active.VadSession.FeedFrame(frame);
                float[]? ready = active.Chunker.Push(frame, prob);
                if (ready is not null)
                {
                    readySegments.Add(ready);
                }
            }

            if (offset > 0)
            {
                active.PendingSamples.RemoveRange(0, offset);
            }
        }
        finally
        {
            _sessionGate.Release();
        }

        // 1. Transcribe any finalized VAD segments in strict order.
        bool committedInThisCall = false;
        foreach (float[] readySegment in readySegments)
        {
            string ctx;
            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_session is null || _session.Id != sessionId)
                {
                    return null;
                }

                ctx = BuildContextualPrompt(_session.BaseContext, _session.CompletedTexts);
            }
            finally
            {
                _sessionGate.Release();
            }

            float[] preparedSegment = PrepareSamplesForAsr(readySegment, normalizeAudio);
            AsrChunkResult res = await TranscribeChunkAsync(
                baseUrl, modelId, preparedSegment, ctx, forcedLanguage, cancellationToken).ConfigureAwait(false);

            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_session is null || _session.Id != sessionId)
                {
                    return null;
                }

                _session.TotalAsrMs += res.ElapsedMs;
                _session.TotalSpeechSamples += readySegment.Length;
                if (!string.IsNullOrEmpty(res.Text))
                {
                    _session.CompletedTexts.Add(res.Text);
                }

                _session.DetectedLanguage ??= res.Language;
                _session.ClearInterimState();
                committedInThisCall = true;
            }
            finally
            {
                _sessionGate.Release();
            }
        }

        // 2. Optionally run a cancellable interim ASR pass on the active uncommitted phrase.
        bool isReleasing;
        lock (_releaseLock)
        {
            isReleasing = _releasePending;
        }

        if (allowInterim && enableInterimAsr && !committedInThisCall && !isReleasing)
        {
            float[]? liveSamplesToRun = null;
            int speechFramesAtStart = 0;
            int trailingSilenceAtStart = 0;
            string interimContext = baseContext;

            await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_session is null || _session.Id != sessionId)
                {
                    return null;
                }

                float[] liveSamples = _session.Chunker.CurrentSpeechSamples();
                speechFramesAtStart = _session.Chunker.BufferedSpeechFrameCount;
                trailingSilenceAtStart = _session.Chunker.TrailingSilenceFrames;

                int delta = liveSamples.Length - _session.LastInterimSampleCount;
                int threshold = _session.LastInterimSampleCount == 0
                    ? InterimFirstPassSamples
                    : GetInterimNewSamplesThreshold(liveSamples.Length);

                // Trigger one final settle pass once >=96 ms trailing silence confirms a phrase pause
                // so the last syllable appears immediately and post-release tail ASR can reuse it at 0 ms.
                bool needsSilenceSettle = _session.LastInterimSampleCount > 0
                    && trailingSilenceAtStart >= TailReuseMinInterimSilenceFrames
                    && (_session.LastInterimTrailingSilenceFrames < TailReuseMinInterimSilenceFrames
                        || speechFramesAtStart > _session.LastInterimSpeechFrames)
                    && liveSamples.Length > _session.LastInterimSampleCount;

                if (liveSamples.Length >= InterimFirstPassSamples && (delta >= threshold || needsSilenceSettle))
                {
                    liveSamplesToRun = liveSamples;
                    interimContext = BuildContextualPrompt(_session.BaseContext, _session.CompletedTexts);
                }
            }
            finally
            {
                _sessionGate.Release();
            }

            if (liveSamplesToRun is not null)
            {
                float[] preparedLive = PrepareSamplesForAsr(liveSamplesToRun, normalizeAudio);
                await RunCancellableRemoteInterimAsync(
                    sessionId: sessionId,
                    preparedSamples: preparedLive,
                    rawLiveSampleCount: liveSamplesToRun.Length,
                    baseUrl: baseUrl,
                    modelId: modelId,
                    context: interimContext,
                    forcedLanguage: forcedLanguage,
                    speechFramesAtStart: speechFramesAtStart,
                    trailingSilenceFramesAtStart: trailingSilenceAtStart,
                    callerCancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        // 3. Emit combined live transcript snapshot.
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is null || _session.Id != sessionId)
            {
                return null;
            }

            List<string> combinedParts = [.. _session.CompletedTexts];
            if (!string.IsNullOrEmpty(_session.DisplayInterimText))
            {
                combinedParts.Add(_session.DisplayInterimText);
            }

            string fullTranscript = JoinTranscripts(combinedParts);
            bool changed = !string.Equals(fullTranscript, _session.LastEmittedFullTranscript, StringComparison.Ordinal);
            _session.LastEmittedFullTranscript = fullTranscript;

            return BuildProgressSnapshot(_session, transcriptChanged: changed, didCommitSegment: committedInThisCall);
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    public async Task<AsrResult> FinishStreamingSessionAsync(
        ReadOnlyMemory<float> remainingSamples,
        ReadOnlyMemory<float>? fullRecordingSamples = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 1. Wait for any in-flight remote interim, cancelling only if it predates trailing-silence settle.
        InFlightRemoteInterim? inFlight;
        lock (_releaseLock)
        {
            inFlight = _activeRemoteInterim;
            if (inFlight is not null
                && ShouldCancelInFlightInterimOnRelease(inFlight.TrailingSilenceFramesAtStart))
            {
                inFlight.CancelSafe();
            }
        }

        if (inFlight is not null)
        {
            await inFlight.Task.ConfigureAwait(false);
        }

        // 2. Drain remaining samples through VAD without starting a throwaway interim pass.
        if (!remainingSamples.IsEmpty)
        {
            await ProcessStreamingSamplesAsync(remainingSamples, allowInterim: false, cancellationToken).ConfigureAwait(false);
        }

        lock (_releaseLock)
        {
            _releasePending = false;
        }

        // 3. Detach session for finalization and guarantee IVadSession disposal.
        StreamingSessionState? active;
        await _sessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            active = _session;
            _session = null;
        }
        finally
        {
            _sessionGate.Release();
        }

        if (active is null)
        {
            return new AsrResult(string.Empty, null, 0, 0, 0, 0.0);
        }

        using (active.VadSession)
        {
            // Pad any trailing sub-frame pending samples with zeros and feed through VAD.
            int frameSize = active.Chunker.Config.FrameSize;
            if (active.PendingSamples.Count > 0)
            {
                float[] padded = new float[frameSize];
                int copyCount = Math.Min(active.PendingSamples.Count, frameSize);
                active.PendingSamples.CopyTo(0, padded, 0, copyCount);
                active.PendingSamples.Clear();

                float prob = active.VadSession.FeedFrame(padded);
                float[]? readySegment = active.Chunker.Push(padded, prob);
                if (readySegment is not null)
                {
                    string ctx = BuildContextualPrompt(active.BaseContext, active.CompletedTexts);
                    float[] prepared = PrepareSamplesForAsr(readySegment, active.NormalizeAudio);
                    AsrChunkResult res = await TranscribeChunkAsync(
                        active.BaseUrl, active.ModelId, prepared, ctx, active.ForcedLanguage, cancellationToken).ConfigureAwait(false);

                    active.TotalAsrMs += res.ElapsedMs;
                    active.TotalSpeechSamples += readySegment.Length;
                    if (!string.IsNullOrEmpty(res.Text))
                    {
                        active.CompletedTexts.Add(res.Text);
                    }

                    active.DetectedLanguage ??= res.Language;
                    active.ClearInterimState();
                }
            }

            int tailMs = 0;
            int trailingSilenceFrames = active.Chunker.TrailingSilenceFrames;
            bool canReuseInterim = CanReuseSilenceVerifiedInterim(
                rawInterimText: active.RawInterimText,
                currentTrailingSilenceFrames: trailingSilenceFrames,
                currentSpeechFrames: active.Chunker.BufferedSpeechFrameCount,
                lastInterimSpeechFrames: active.LastInterimSpeechFrames,
                lastInterimTrailingSilenceFrames: active.LastInterimTrailingSilenceFrames);

            float[]? tailSegment = active.Chunker.Flush();
            AsrPolicySpec policy = SharedSpecLoader.Instance.VadAsrPolicyValue.AsrPolicy;

            // Branch 1: Short/medium split recording (<= 20 s) -> unified full-recording reconciliation pass.
            if (fullRecordingSamples.HasValue
                && ShouldReconcileSplitRecordingWithFullPass(active.CompletedTexts.Count, fullRecordingSamples.Value.Length))
            {
                float[] fullArray = fullRecordingSamples.Value.ToArray();
                float trimThreshold = active.WhisperMode
                    ? policy.ReconcileOuterTrimThresholdWhisper
                    : policy.ReconcileOuterTrimThresholdStandard;
                float[] outerTrimmed = TrimSilenceInternal(
                    fullArray,
                    SampleRate,
                    trimThreshold,
                    windowMs: SharedSpecLoader.Instance.VadAsrPolicyValue.AudioProcessing.TrimSilence.DefaultWindowMs,
                    padMs: policy.ReconcileOuterTrimPadMs);

                float[] reconciled = outerTrimmed.Length > 0 ? outerTrimmed : fullArray;
                if (trailingSilenceFrames < TailReuseMinInterimSilenceFrames)
                {
                    reconciled = AppendZeroSilencePad(reconciled, FinalTailSilencePadSamples);
                }

                float[] preparedFull = PrepareSamplesForAsr(reconciled, active.NormalizeAudio);
                AsrChunkResult res = await TranscribeChunkAsync(
                    active.BaseUrl, active.ModelId, preparedFull, active.BaseContext, active.ForcedLanguage, cancellationToken).ConfigureAwait(false);

                tailMs = res.ElapsedMs;
                active.TotalAsrMs += res.ElapsedMs;
                if (tailSegment is { Length: > 0 })
                {
                    active.TotalSpeechSamples += tailSegment.Length;
                }

                if (!string.IsNullOrEmpty(res.Text))
                {
                    active.CompletedTexts.Clear();
                    active.CompletedTexts.Add(res.Text);
                    if (res.Language is not null)
                    {
                        active.DetectedLanguage = res.Language;
                    }
                }
                else if (tailSegment is { Length: > 0 } && canReuseInterim)
                {
                    active.CompletedTexts.Add(active.RawInterimText);
                }
            }
            // Branch 2: Silence-verified 0 ms tail reuse.
            else if (tailSegment is { Length: > 0 } && canReuseInterim)
            {
                active.TotalSpeechSamples += tailSegment.Length;
                active.CompletedTexts.Add(active.RawInterimText);
            }
            // Branch 3: Final tail pass (preferring full uncropped recording when <=20 s & <=3 s extra silence).
            else if (tailSegment is { Length: > 0 })
            {
                bool useFull = fullRecordingSamples.HasValue
                    && ShouldUseFullRecordingForFinalPass(
                        completedSegmentCount: active.CompletedTexts.Count,
                        fullRecordingSampleCount: fullRecordingSamples.Value.Length,
                        tailSegmentSampleCount: tailSegment.Length);

                float[] finalSamples = useFull ? fullRecordingSamples!.Value.ToArray() : tailSegment;
                if (trailingSilenceFrames < TailReuseMinInterimSilenceFrames)
                {
                    finalSamples = AppendZeroSilencePad(finalSamples, FinalTailSilencePadSamples);
                }

                float[] preparedFinal = PrepareSamplesForAsr(finalSamples, active.NormalizeAudio);
                string ctx = BuildContextualPrompt(active.BaseContext, active.CompletedTexts);
                AsrChunkResult res = await TranscribeChunkAsync(
                    active.BaseUrl, active.ModelId, preparedFinal, ctx, active.ForcedLanguage, cancellationToken).ConfigureAwait(false);

                tailMs = res.ElapsedMs;
                active.TotalAsrMs += res.ElapsedMs;
                active.TotalSpeechSamples += tailSegment.Length;
                if (!string.IsNullOrEmpty(res.Text))
                {
                    active.CompletedTexts.Add(res.Text);
                }

                active.DetectedLanguage ??= res.Language;
            }

            string joined = JoinTranscripts(active.CompletedTexts);
            return new AsrResult(
                Text: joined,
                Language: active.DetectedLanguage,
                ElapsedMs: active.TotalAsrMs,
                TailElapsedMs: tailMs,
                SegmentCount: active.CompletedTexts.Count,
                SpeechDurationSeconds: (double)active.TotalSpeechSamples / SampleRate);
        }
    }

    /// <summary>
    /// Finishes the active streaming session if present; if streaming was never initialized or fails
    /// mid-session (e.g., transient error), cleanly falls back to a full-recording offline ASR pass
    /// so zero spoken audio is lost.
    /// </summary>
    public async Task<AsrResult> FinishOrFallbackToOfflineAsync(
        ReadOnlyMemory<float> remainingSamples,
        ReadOnlyMemory<float> fullRecordingSamples,
        string baseUrl,
        string modelId,
        string baseContext = "",
        string? forcedLanguage = null,
        bool normalizeAudio = true,
        bool whisperMode = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        Guid? activeSessionId = _session?.Id;
        if (activeSessionId.HasValue)
        {
            try
            {
                return await FinishStreamingSessionAsync(remainingSamples, fullRecordingSamples, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancelStreamingSession(activeSessionId.Value);
                throw;
            }
            catch
            {
                CancelStreamingSession(activeSessionId.Value);
                // Fall through to full-recording offline fallback.
            }
        }

        return await TranscribeOfflineAsync(
            samples: fullRecordingSamples,
            baseUrl: baseUrl,
            modelId: modelId,
            context: baseContext,
            forcedLanguage: forcedLanguage,
            normalizeAudio: normalizeAudio,
            whisperMode: whisperMode,
            trimSilence: true,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // MARK: - Internal Execution & DSP Helpers

    private async Task RunCancellableRemoteInterimAsync(
        Guid sessionId,
        float[] preparedSamples,
        int rawLiveSampleCount,
        string baseUrl,
        string modelId,
        string context,
        string? forcedLanguage,
        int speechFramesAtStart,
        int trailingSilenceFramesAtStart,
        CancellationToken callerCancellationToken)
    {
        lock (_releaseLock)
        {
            if (_releasePending || callerCancellationToken.IsCancellationRequested)
            {
                return;
            }
        }

        CancellationTokenSource interimCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        Task completionTask = ExecuteInterimAndCommitStateAsync(
            sessionId,
            preparedSamples,
            rawLiveSampleCount,
            baseUrl,
            modelId,
            context,
            forcedLanguage,
            speechFramesAtStart,
            trailingSilenceFramesAtStart,
            interimCts);

        InFlightRemoteInterim inFlight = new(completionTask, interimCts, trailingSilenceFramesAtStart);
        lock (_releaseLock)
        {
            _activeRemoteInterim = inFlight;
            if (_releasePending && ShouldCancelInFlightInterimOnRelease(trailingSilenceFramesAtStart))
            {
                inFlight.CancelSafe();
            }
        }

        try
        {
            await completionTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_releaseLock)
            {
                if (ReferenceEquals(_activeRemoteInterim, inFlight))
                {
                    _activeRemoteInterim = null;
                }
            }

            interimCts.Dispose();
        }
    }

    private async Task ExecuteInterimAndCommitStateAsync(
        Guid sessionId,
        float[] preparedSamples,
        int rawLiveSampleCount,
        string baseUrl,
        string modelId,
        string context,
        string? forcedLanguage,
        int speechFramesAtStart,
        int trailingSilenceFramesAtStart,
        CancellationTokenSource interimCts)
    {
        AsrChunkResult result;
        try
        {
            result = await TranscribeChunkAsync(
                baseUrl, modelId, preparedSamples, context, forcedLanguage, interimCts.Token).ConfigureAwait(false);

            if (interimCts.IsCancellationRequested)
            {
                return;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Transient interim failure must not abort live dictation; final tail pass retries.
            return;
        }

        try
        {
            await _sessionGate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_disposed || _session is null || _session.Id != sessionId)
            {
                return;
            }

            _session.LastInterimSampleCount = rawLiveSampleCount;
            _session.LastInterimSpeechFrames = speechFramesAtStart;
            _session.LastInterimTrailingSilenceFrames = trailingSilenceFramesAtStart;

            if (!string.IsNullOrEmpty(result.Text))
            {
                _session.RawInterimText = result.Text;
                string stabilized = StripUnstableInterimTrailingPunctuation(result.Text);
                _session.DisplayInterimText = string.IsNullOrEmpty(stabilized) ? result.Text : stabilized;
            }

            _session.DetectedLanguage ??= result.Language;
        }
        finally
        {
            _sessionGate.Release();
        }
    }

    private async Task<AsrChunkResult> TranscribeChunkAsync(
        string baseUrl,
        string modelId,
        float[] samples,
        string context,
        string? forcedLanguage,
        CancellationToken cancellationToken)
    {
        if (_client is LlamaCppClient concrete)
        {
            return await concrete.TranscribeDetailedAsync(
                baseUrl, modelId, samples, context, forcedLanguage, cancellationToken).ConfigureAwait(false);
        }

        LlamaTranscriptionResult basic = await _client.TranscribeAsync(
            baseUrl, modelId, samples, context, forcedLanguage, cancellationToken).ConfigureAwait(false);
        return new AsrChunkResult(basic.Text.Trim(), null, basic.ElapsedMs);
    }

    private IVadSession? CreateVadSessionOrNull()
    {
        if (_vadSessionFactory is not null)
        {
            return _vadSessionFactory();
        }

        if (_dspEngine is not null && _dspEngine.IsVadLoaded)
        {
            return _dspEngine.CreateVadSession();
        }

        return null;
    }

    private void CancelActiveInterimAndResetReleaseFlag()
    {
        lock (_releaseLock)
        {
            _releasePending = false;
            _activeRemoteInterim?.CancelSafe();
            _activeRemoteInterim = null;
        }
    }

    private float[] PrepareSamplesForAsr(float[] samples, bool normalize)
    {
        if (!normalize || samples.Length == 0)
        {
            return samples;
        }

        NormalizeForAsrSpec spec = SharedSpecLoader.Instance.VadAsrPolicyValue.AudioProcessing.NormalizeForASR;
        if (_dspEngine is not null)
        {
            return _dspEngine.NormalizeForAsr(samples, spec.MinPeak, spec.TargetPeak, spec.MaxGain);
        }

        return NormalizeForAsrManaged(samples, spec);
    }

    private float[] TrimSilenceInternal(float[] samples, int sampleRate, float threshold, int windowMs, int padMs)
    {
        if (_dspEngine is not null)
        {
            return _dspEngine.TrimSilence(samples, sampleRate, threshold, windowMs, padMs);
        }

        return TrimSilenceManaged(samples, sampleRate, threshold, windowMs, padMs);
    }

    private static float[] AppendZeroSilencePad(float[] source, int padSamples)
    {
        float[] padded = new float[source.Length + padSamples];
        Array.Copy(source, padded, source.Length);
        return padded;
    }

    private static float[] NormalizeForAsrManaged(float[] samples, NormalizeForAsrSpec spec)
    {
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        if (peak < spec.MinPeak)
        {
            return samples;
        }

        float gain = MathF.Min(spec.MaxGain, spec.TargetPeak / peak);
        if (gain <= spec.MinAppliedGainExclusive)
        {
            return samples;
        }

        float[] result = new float[samples.Length];
        for (int i = 0; i < samples.Length; i++)
        {
            result[i] = samples[i] * gain;
        }

        return result;
    }

    private static float[] TrimSilenceManaged(float[] samples, int sampleRate, float threshold, int windowMs, int padMs)
    {
        if (samples.Length == 0)
        {
            return [];
        }

        int windowSize = Math.Max(1, sampleRate * windowMs / 1000);
        int padSamples = sampleRate * padMs / 1000;

        int? firstSpeech = null;
        int? lastSpeech = null;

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
                firstSpeech ??= offset;
                lastSpeech = end;
            }

            offset = end;
        }

        if (!firstSpeech.HasValue || !lastSpeech.HasValue)
        {
            return [];
        }

        int paddedStart = Math.Max(0, firstSpeech.Value - padSamples);
        int paddedEnd = Math.Min(samples.Length, lastSpeech.Value + padSamples);
        float[] slice = new float[paddedEnd - paddedStart];
        Array.Copy(samples, paddedStart, slice, 0, slice.Length);
        return slice;
    }

    private static StreamingProgressUpdate BuildProgressSnapshot(
        StreamingSessionState active,
        bool transcriptChanged,
        bool didCommitSegment)
    {
        string latest = !string.IsNullOrEmpty(active.DisplayInterimText)
            ? active.DisplayInterimText
            : active.CompletedTexts.Count > 0 ? active.CompletedTexts[^1] : string.Empty;

        return new StreamingProgressUpdate(
            CompletedSegmentCount: active.CompletedTexts.Count,
            FullLiveTranscript: active.LastEmittedFullTranscript,
            LatestTranscript: latest,
            IsSpeechActive: active.Chunker.IsCurrentlySpeaking,
            TranscriptChanged: transcriptChanged,
            DidCommitSegment: didCommitSegment);
    }

    private static bool NeedsSpaceBetween(string left, string right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
        {
            return false;
        }

        Rune lastRune = default;
        foreach (Rune r in left.EnumerateRunes())
        {
            lastRune = r;
        }

        Rune firstRune = default;
        foreach (Rune r in right.EnumerateRunes())
        {
            firstRune = r;
            break;
        }

        return !IsCjkJoinScalar(lastRune) && !IsCjkJoinScalar(firstRune);
    }

    private static bool IsCjkJoinScalar(Rune rune)
    {
        IReadOnlyList<IReadOnlyList<int>> ranges = SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.CjkScalarRanges;
        int val = rune.Value;
        for (int i = 0; i < ranges.Count; i++)
        {
            IReadOnlyList<int> range = ranges[i];
            if (range.Count == 2 && val >= range[0] && val <= range[1])
            {
                return true;
            }
        }

        return false;
    }

    private static string TakeSuffixGraphemes(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxLength)
        {
            return text;
        }

        List<int> indices = [];
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            indices.Add(enumerator.ElementIndex);
        }

        if (indices.Count <= maxLength)
        {
            return text;
        }

        return text[indices[^maxLength]..];
    }

    // MARK: - Internal Session & Frame Chunker Types

    private sealed class InFlightRemoteInterim(
        Task task,
        CancellationTokenSource cts,
        int trailingSilenceFramesAtStart)
    {
        public Task Task { get; } = task;
        public int TrailingSilenceFramesAtStart { get; } = trailingSilenceFramesAtStart;

        public void CancelSafe()
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already completed and disposed.
            }
        }
    }

    private sealed class StreamingSessionState(
        Guid id,
        string baseUrl,
        string modelId,
        string baseContext,
        string? forcedLanguage,
        bool enableInterimAsr,
        bool whisperMode,
        bool normalizeAudio,
        IVadSession vadSession,
        InternalVadChunker chunker)
    {
        public Guid Id { get; } = id;
        public string BaseUrl { get; } = baseUrl;
        public string ModelId { get; } = modelId;
        public string BaseContext { get; } = baseContext;
        public string? ForcedLanguage { get; } = forcedLanguage;
        public bool EnableInterimAsr { get; } = enableInterimAsr;
        public bool WhisperMode { get; } = whisperMode;
        public bool NormalizeAudio { get; } = normalizeAudio;
        public IVadSession VadSession { get; } = vadSession;
        public InternalVadChunker Chunker { get; } = chunker;
        public List<float> PendingSamples { get; } = [];
        public List<string> CompletedTexts { get; } = [];
        public string RawInterimText { get; set; } = string.Empty;
        public string DisplayInterimText { get; set; } = string.Empty;
        public int LastInterimSampleCount { get; set; }
        public int LastInterimSpeechFrames { get; set; }
        public int LastInterimTrailingSilenceFrames { get; set; }
        public string LastEmittedFullTranscript { get; set; } = string.Empty;
        public string? DetectedLanguage { get; set; }
        public int TotalAsrMs { get; set; }
        public int TotalSpeechSamples { get; set; }

        public void ClearInterimState()
        {
            RawInterimText = string.Empty;
            DisplayInterimText = string.Empty;
            LastInterimSampleCount = 0;
            LastInterimSpeechFrames = 0;
            LastInterimTrailingSilenceFrames = 0;
        }
    }

    private sealed class InternalVadChunker(VadConfigSpec config)
    {
        private readonly Queue<float[]> _preRoll = new();
        private readonly List<float[]> _currentFrames = [];
        private readonly int _speakingMaxSilence =
            SharedSpecLoader.Instance.VadAsrPolicyValue.StreamingVAD.SpeakingMaxConsecutiveSilenceFramesExclusive;

        private bool _inSpeech;
        private int _speechFrameCount;
        private int _consecutiveSilenceFrames;

        public VadConfigSpec Config { get; } = config;
        public bool IsCurrentlySpeaking => _inSpeech && _consecutiveSilenceFrames < _speakingMaxSilence;
        public int TrailingSilenceFrames => _inSpeech ? _consecutiveSilenceFrames : 0;
        public int BufferedSpeechFrameCount => _inSpeech ? _speechFrameCount : 0;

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

        public float[]? Push(float[] frame, float speechProbability)
        {
            bool isSpeech = speechProbability >= Config.SpeechThreshold;

            if (!_inSpeech)
            {
                if (isSpeech)
                {
                    _inSpeech = true;
                    _speechFrameCount = 1;
                    _consecutiveSilenceFrames = 0;
                    _currentFrames.Clear();
                    while (_preRoll.Count > 0)
                    {
                        _currentFrames.Add(_preRoll.Dequeue());
                    }

                    _currentFrames.Add(frame);
                }
                else if (Config.PreRollFrames > 0)
                {
                    _preRoll.Enqueue(frame);
                    while (_preRoll.Count > Config.PreRollFrames)
                    {
                        _preRoll.Dequeue();
                    }
                }

                return null;
            }

            _currentFrames.Add(frame);
            if (isSpeech)
            {
                _speechFrameCount++;
                _consecutiveSilenceFrames = 0;
            }
            else
            {
                _consecutiveSilenceFrames++;
            }

            if (_currentFrames.Count >= Config.MaxSegmentFrames)
            {
                return FinalizeCurrentSegment(trimExcessSilence: true);
            }

            if (_consecutiveSilenceFrames >= Config.CommitSilenceFrames)
            {
                if (_speechFrameCount >= Config.MinCommitSpeechFrames)
                {
                    return FinalizeCurrentSegment(trimExcessSilence: true);
                }

                if (_speechFrameCount < Config.MinSpeechFrames)
                {
                    ResetCurrent();
                    return null;
                }

                if (_consecutiveSilenceFrames >= Config.ShortSpeechCommitSilenceFrames)
                {
                    return FinalizeCurrentSegment(trimExcessSilence: true);
                }
            }

            return null;
        }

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

        private void ResetAll()
        {
            ResetCurrent();
            _preRoll.Clear();
        }

        private float[] FinalizeCurrentSegment(bool trimExcessSilence)
        {
            int countToEmit = _currentFrames.Count;
            if (trimExcessSilence && _consecutiveSilenceFrames > Config.TrailingPadFrames)
            {
                int trimCount = _consecutiveSilenceFrames - Config.TrailingPadFrames;
                if (trimCount < countToEmit)
                {
                    countToEmit -= trimCount;
                }
            }

            float[] flattened = FlattenFrames(_currentFrames, countToEmit);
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

        private static float[] FlattenFrames(List<float[]> frames, int frameCount)
        {
            int total = 0;
            for (int i = 0; i < frameCount; i++)
            {
                total += frames[i].Length;
            }

            float[] flat = new float[total];
            int pos = 0;
            for (int i = 0; i < frameCount; i++)
            {
                float[] f = frames[i];
                Array.Copy(f, 0, flat, pos, f.Length);
                pos += f.Length;
            }

            return flat;
        }
    }
}
