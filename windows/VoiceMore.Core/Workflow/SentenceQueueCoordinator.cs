using System.Text;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Workflow;

public enum QueuedSentenceStatus
{
    Recording,
    Processing,
    ReadyToCommit,
    Committed,
    FailedOffline,
    Cancelled,
}

public enum SentenceDeliveryOutcome
{
    CommittedInPlace,
    Pasted,
    FocusLostCopiedToClipboard,
    AdminCopiedToClipboard,
    SkippedByUser,
    FailedOffline,
    Cancelled,
}

public sealed class QueuedSentence : IDisposable
{
    public long SequenceId { get; }
    public string Id { get; }
    public CapturedContext Context { get; set; }
    public LiveDraftSession? DraftSession { get; set; }
    public string? TrackId { get; set; }
    public QueuedSentenceStatus Status { get; internal set; }
    public string RawTranscript { get; internal set; } = string.Empty;
    public string FinalText { get; internal set; } = string.Empty;
    public int AsrMs { get; internal set; }
    public int LlmMs { get; internal set; }
    public double AudioDurationSeconds { get; internal set; }
    public float[]? AudioSamples { get; internal set; }
    public bool PolishFailedOfflineFallback { get; internal set; }
    public SentenceDeliveryOutcome? DeliveryOutcome { get; internal set; }
    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>
    /// Cached <see cref="CancellationToken"/> safe to observe even after <see cref="CancelSafe"/>
    /// or <see cref="Dispose"/> has run on another thread.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    internal Func<QueuedSentence, CancellationToken, Task<SentenceDeliveryOutcome>>? PendingCommitAction { get; set; }

    public QueuedSentence(
        long sequenceId,
        string id,
        CapturedContext context,
        QueuedSentenceStatus initialStatus,
        LiveDraftSession? draftSession = null)
    {
        SequenceId = sequenceId;
        Id = id;
        Context = context;
        Status = initialStatus;
        DraftSession = draftSession;
        CancellationToken = Cancellation.Token;
    }

    public bool IsTerminal => Status is QueuedSentenceStatus.Committed
        or QueuedSentenceStatus.FailedOffline
        or QueuedSentenceStatus.Cancelled;

    public void CancelSafe()
    {
        try
        {
            Cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    public void Dispose()
    {
        // Only signal cancellation; do not dispose the underlying CTS synchronously while
        // concurrent pipeline/streaming tasks may still register or observe CancellationToken
        // (CTS without timers or WaitHandles holds no OS handles and is reclaimed by GC).
        CancelSafe();
    }
}

public sealed record SentenceQueueEscapeResult(
    IReadOnlyList<string> CancelledIds,
    IReadOnlyList<string> SurvivingIds,
    bool CancelledOnlyActiveRecording,
    SentenceQueueBatchSummary? CompletedBatchSummary = null);

public sealed record SentenceQueueBatchSummary(
    IReadOnlyList<string> CommittedOrderIds,
    IReadOnlyList<string> ClipboardFallbackTexts,
    string? CombinedClipboardText,
    string? VoiceBarToast,
    VoiceBarStateKind SuggestedVoiceBarKind,
    string? KeptRawFinalText,
    int OfflineFailureCount,
    int OfflineSavedAudioCount,
    bool HadAdminFallback,
    bool HadPolishOfflineFallback);

/// <summary>
/// Coordinates Windows next-sentence queueing (visual-dictation.md Section 6):
/// <list type="bullet">
/// <item>Allows starting a new sentence while earlier sentence(s) are still transcribing/polishing</item>
/// <item>Enforces strict FIFO commit ordering via monotonic sequence IDs (sentence N+1 never commits before N)</item>
/// <item>Handles Esc: cancels ONLY active recording when recording; cancels ALL queued sentences when idle</item>
/// <item>Handles window-lost clipboard fallback with exact Chinese toasts (<c>上一句已复制，按 Ctrl+V 粘贴</c> / <c>两句都已复制，按 Ctrl+V 粘贴</c>)</item>
/// <item>Preserves audio recordings for every queued sentence when <c>llama.cpp</c> is unreachable</item>
/// </list>
/// </summary>
public sealed class SentenceQueueCoordinator : IDisposable
{
    public const string SingleCopiedToast = "已复制，按 Ctrl+V 粘贴";
    public const string PreviousCopiedToast = "上一句已复制，按 Ctrl+V 粘贴";
    public const string BothCopiedToast = "两句都已复制，按 Ctrl+V 粘贴";
    public const string AdminCopiedToast = "管理员窗口不能直接写入，已复制";
    public const string KeptRawToast = "已保留原话";
    public const string PolishOfflineToast = "连不上 llama.cpp，已写入原话";
    public const string AsrOfflineSavedToast = "连不上 llama.cpp，录音已保留";
    public const string AsrOfflineUnsavedToast = "连不上 llama.cpp";

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _drainSemaphore = new(1, 1);
    private readonly Action<string>? _copyToClipboard;

    private readonly List<QueuedSentence> _activeQueue = [];
    private long _nextSequenceId;

    // Current batch accumulator (reset once the queue drains completely to empty).
    private readonly List<string> _batchCommitOrder = [];
    private readonly List<string> _batchClipboardTexts = [];
    private readonly List<string> _batchAdminClipboardTexts = [];
    private int _batchInjectedCount;
    private int _batchAdminCopiedCount;
    private int _batchPolishOfflineCount;
    private int _batchOfflineFailureCount;
    private int _batchOfflineSavedAudioCount;
    private bool _batchLastOutcomeWasFocusLost;
    private string? _batchKeptRawFinalText;

    public event Action? QueueChanged;
    public event Action<SentenceQueueBatchSummary>? BatchCompleted;

    public SentenceQueueCoordinator(ITextInjector? textInjector = null)
        : this(textInjector is not null ? textInjector.CopyToClipboard : null)
    {
    }

    public SentenceQueueCoordinator(Action<string>? copyToClipboard)
    {
        _copyToClipboard = copyToClipboard;
    }

    public bool HasActiveRecording
    {
        get
        {
            lock (_stateLock)
            {
                return _activeQueue.Any(static s => s.Status == QueuedSentenceStatus.Recording);
            }
        }
    }

    public QueuedSentence? ActiveRecordingSentence
    {
        get
        {
            lock (_stateLock)
            {
                return _activeQueue.LastOrDefault(static s => s.Status == QueuedSentenceStatus.Recording);
            }
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_stateLock)
            {
                return _activeQueue.Count;
            }
        }
    }

    public int QueuedProcessingCount
    {
        get
        {
            lock (_stateLock)
            {
                return _activeQueue.Count(static s => s.Status is QueuedSentenceStatus.Processing or QueuedSentenceStatus.ReadyToCommit);
            }
        }
    }

    public bool HasActiveSentences => ActiveCount > 0;

    public IReadOnlyList<QueuedSentence> GetActiveSnapshot()
    {
        lock (_stateLock)
        {
            return [.. _activeQueue];
        }
    }

    /// <summary>
    /// Enqueues a new sentence in the <see cref="QueuedSentenceStatus.Recording"/> state with a
    /// strictly monotonic sequence ID. Permitted even while earlier sentences are still processing.
    /// </summary>
    public QueuedSentence BeginRecordingSentence(
        CapturedContext context,
        LiveDraftSession? draftSession = null,
        string? customId = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        QueuedSentence sentence;
        lock (_stateLock)
        {
            long seq = ++_nextSequenceId;
            string id = string.IsNullOrWhiteSpace(customId) ? $"s{seq}" : customId;
            sentence = new QueuedSentence(seq, id, context, QueuedSentenceStatus.Recording, draftSession);
            _activeQueue.Add(sentence);
        }

        QueueChanged?.Invoke();
        return sentence;
    }

    /// <summary>
    /// Enqueues a sentence directly in the <see cref="QueuedSentenceStatus.Processing"/> state
    /// (useful for deterministic queue tests or pre-captured utterances).
    /// </summary>
    public QueuedSentence EnqueueProcessingSentence(
        CapturedContext context,
        float[]? audioSamples = null,
        double audioDurationSeconds = 0.0,
        LiveDraftSession? draftSession = null,
        string? customId = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        QueuedSentence sentence;
        lock (_stateLock)
        {
            long seq = ++_nextSequenceId;
            string id = string.IsNullOrWhiteSpace(customId) ? $"s{seq}" : customId;
            sentence = new QueuedSentence(seq, id, context, QueuedSentenceStatus.Processing, draftSession)
            {
                AudioSamples = audioSamples,
                AudioDurationSeconds = audioDurationSeconds,
            };
            _activeQueue.Add(sentence);
        }

        QueueChanged?.Invoke();
        return sentence;
    }

    /// <summary>
    /// Transitions a recording sentence into <see cref="QueuedSentenceStatus.Processing"/>.
    /// </summary>
    public bool TransitionToProcessing(
        long sequenceId,
        float[]? audioSamples = null,
        double audioDurationSeconds = 0.0)
    {
        bool changed = false;
        lock (_stateLock)
        {
            QueuedSentence? sentence = FindLocked(sequenceId);
            if (sentence is not null && sentence.Status == QueuedSentenceStatus.Recording)
            {
                sentence.Status = QueuedSentenceStatus.Processing;
                sentence.AudioSamples = audioSamples;
                sentence.AudioDurationSeconds = audioDurationSeconds;
                changed = true;
            }
        }

        if (changed)
        {
            QueueChanged?.Invoke();
        }

        return changed;
    }

    /// <summary>
    /// Discards a sentence silently (e.g., recording shorter than 0.25 s or empty ASR transcript)
    /// and drains any subsequent ready sentences in FIFO order.
    /// </summary>
    public async Task<SentenceQueueBatchSummary?> DiscardSentenceAsync(long sequenceId)
    {
        QueuedSentence? removed;
        lock (_stateLock)
        {
            removed = FindLocked(sequenceId);
            if (removed is not null)
            {
                removed.Status = QueuedSentenceStatus.Cancelled;
                removed.DeliveryOutcome = SentenceDeliveryOutcome.Cancelled;
                _activeQueue.Remove(removed);
            }
        }

        if (removed is not null)
        {
            removed.CancelSafe();
            if (removed.DraftSession is not null)
            {
                await removed.DraftSession.CancelAsync().ConfigureAwait(false);
            }

            removed.Dispose();
            QueueChanged?.Invoke();
        }

        return await DrainReadyCommitsAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a sentence as ready to commit with its final text and triggers strict FIFO draining.
    /// Sentence <c>N + 1</c> will wait until sentence <c>N</c> finishes committing or reaches a terminal state.
    /// </summary>
    public async Task<SentenceQueueBatchSummary?> CompleteSentenceProcessingAsync(
        long sequenceId,
        string rawTranscript,
        string finalText,
        Func<QueuedSentence, CancellationToken, Task<SentenceDeliveryOutcome>> deliverAsync,
        int asrMs = 0,
        int llmMs = 0,
        bool polishFailedOfflineFallback = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deliverAsync);

        bool accepted = false;
        lock (_stateLock)
        {
            QueuedSentence? sentence = FindLocked(sequenceId);
            if (sentence is not null
                && !sentence.IsTerminal
                && !sentence.CancellationToken.IsCancellationRequested)
            {
                sentence.RawTranscript = rawTranscript;
                sentence.FinalText = finalText;
                sentence.AsrMs = asrMs;
                sentence.LlmMs = llmMs;
                sentence.PolishFailedOfflineFallback = polishFailedOfflineFallback;
                sentence.PendingCommitAction = deliverAsync;
                sentence.Status = QueuedSentenceStatus.ReadyToCommit;
                accepted = true;
            }
        }

        if (!accepted)
        {
            return null;
        }

        QueueChanged?.Invoke();
        return await DrainReadyCommitsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records an offline <c>llama.cpp</c> ASR failure for a queued sentence, preserving its audio
    /// recording via <paramref name="preserveAudioAsync"/> when eligible so zero queued speech is lost.
    /// </summary>
    public async Task<SentenceQueueBatchSummary?> MarkSentenceOfflineFailureAsync(
        long sequenceId,
        bool shouldPreserveAudio,
        Func<QueuedSentence, CancellationToken, Task<bool>>? preserveAudioAsync = null,
        CancellationToken cancellationToken = default)
    {
        QueuedSentence? sentence;
        lock (_stateLock)
        {
            sentence = FindLocked(sequenceId);
            if (sentence is null || sentence.IsTerminal)
            {
                return null;
            }

            sentence.Status = QueuedSentenceStatus.FailedOffline;
            sentence.DeliveryOutcome = SentenceDeliveryOutcome.FailedOffline;
        }

        if (sentence.DraftSession is not null)
        {
            await sentence.DraftSession.CancelAsync(cancellationToken).ConfigureAwait(false);
        }

        bool savedAudio = false;
        if (shouldPreserveAudio
            && sentence.Context.EffectiveMode != DictationMode.SelectionEdit
            && preserveAudioAsync is not null)
        {
            savedAudio = await preserveAudioAsync(sentence, cancellationToken).ConfigureAwait(false);
        }

        lock (_stateLock)
        {
            _batchOfflineFailureCount++;
            if (savedAudio)
            {
                _batchOfflineSavedAudioCount++;
            }

            _activeQueue.Remove(sentence);
        }

        sentence.Dispose();
        QueueChanged?.Invoke();
        return await DrainReadyCommitsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles <c>Esc</c> per visual-dictation.md Section 6 Rule 6:
    /// <list type="bullet">
    /// <item>While actively recording: cancels ONLY the current recording sentence; earlier queued sentences survive.</item>
    /// <item>While NOT recording: cancels ALL queued sentences.</item>
    /// </list>
    /// </summary>
    public SentenceQueueEscapeResult HandleEscape()
    {
        List<QueuedSentence> toCancel = [];
        List<string> survivingIds = [];
        bool cancelledOnlyRecording;
        SentenceQueueBatchSummary? completedBatch = null;

        lock (_stateLock)
        {
            QueuedSentence? activeRec = _activeQueue.LastOrDefault(static s => s.Status == QueuedSentenceStatus.Recording);
            if (activeRec is not null)
            {
                cancelledOnlyRecording = true;
                activeRec.Status = QueuedSentenceStatus.Cancelled;
                activeRec.DeliveryOutcome = SentenceDeliveryOutcome.Cancelled;
                _activeQueue.Remove(activeRec);
                toCancel.Add(activeRec);

                foreach (QueuedSentence remaining in _activeQueue)
                {
                    survivingIds.Add(remaining.Id);
                }

                // If cancelling the active recording empties the queue, finalize (and reset) any
                // accumulated batch state from earlier sentences so it never leaks into later dictations.
                if (_activeQueue.Count == 0)
                {
                    completedBatch = TryFinalizeBatchLocked();
                }
            }
            else
            {
                cancelledOnlyRecording = false;
                foreach (QueuedSentence queued in _activeQueue)
                {
                    queued.Status = QueuedSentenceStatus.Cancelled;
                    queued.DeliveryOutcome = SentenceDeliveryOutcome.Cancelled;
                    toCancel.Add(queued);
                }

                _activeQueue.Clear();
                ResetBatchStateLocked();
            }
        }

        List<string> cancelledIds = new(toCancel.Count);
        foreach (QueuedSentence sentence in toCancel)
        {
            cancelledIds.Add(sentence.Id);
            sentence.CancelSafe();
            if (sentence.DraftSession is not null)
            {
                _ = sentence.DraftSession.CancelAsync();
            }

            sentence.Dispose();
        }

        if (toCancel.Count > 0)
        {
            QueueChanged?.Invoke();
        }

        if (completedBatch is not null)
        {
            BatchCompleted?.Invoke(completedBatch);
        }

        return new SentenceQueueEscapeResult(cancelledIds, survivingIds, cancelledOnlyRecording, completedBatch);
    }

    /// <summary>
    /// Cancels all active and queued sentences (e.g., on system sleep/lock or app exit).
    /// </summary>
    public async Task CancelAllAsync()
    {
        List<QueuedSentence> all;
        lock (_stateLock)
        {
            all = [.. _activeQueue];
            _activeQueue.Clear();
            ResetBatchStateLocked();
        }

        foreach (QueuedSentence sentence in all)
        {
            sentence.Status = QueuedSentenceStatus.Cancelled;
            sentence.DeliveryOutcome = SentenceDeliveryOutcome.Cancelled;
            sentence.CancelSafe();
            if (sentence.DraftSession is not null)
            {
                await sentence.DraftSession.CancelAsync().ConfigureAwait(false);
            }

            sentence.Dispose();
        }

        if (all.Count > 0)
        {
            QueueChanged?.Invoke();
        }
    }

    /// <summary>
    /// Drains ready sentences strictly from the head of the queue in FIFO sequence order.
    /// Returns a <see cref="SentenceQueueBatchSummary"/> once the entire queue finishes draining.
    /// </summary>
    public async Task<SentenceQueueBatchSummary?> DrainReadyCommitsAsync(CancellationToken cancellationToken = default)
    {
        await _drainSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        SentenceQueueBatchSummary? completedBatch = null;

        try
        {
            while (true)
            {
                QueuedSentence? headToCommit;
                lock (_stateLock)
                {
                    if (_activeQueue.Count == 0)
                    {
                        completedBatch = TryFinalizeBatchLocked();
                        break;
                    }

                    QueuedSentence head = _activeQueue[0];
                    if (head.Status == QueuedSentenceStatus.ReadyToCommit)
                    {
                        headToCommit = head;
                    }
                    else
                    {
                        // Strict FIFO barrier: head is still Recording or Processing, so later sentences MUST wait.
                        break;
                    }
                }

                if (headToCommit is null)
                {
                    break;
                }

                SentenceDeliveryOutcome outcome;
                CancellationToken sentenceToken = headToCommit.CancellationToken;
                if (sentenceToken.IsCancellationRequested)
                {
                    outcome = SentenceDeliveryOutcome.Cancelled;
                }
                else
                {
                    Func<QueuedSentence, CancellationToken, Task<SentenceDeliveryOutcome>>? commitAction = headToCommit.PendingCommitAction;
                    outcome = commitAction is not null
                        ? await commitAction(headToCommit, sentenceToken).ConfigureAwait(false)
                        : SentenceDeliveryOutcome.Pasted;
                }

                string? clipboardPayloadToWrite = null;
                lock (_stateLock)
                {
                    headToCommit.DeliveryOutcome = outcome;
                    headToCommit.Status = outcome == SentenceDeliveryOutcome.Cancelled
                        ? QueuedSentenceStatus.Cancelled
                        : (outcome == SentenceDeliveryOutcome.FailedOffline
                            ? QueuedSentenceStatus.FailedOffline
                            : QueuedSentenceStatus.Committed);
                    headToCommit.PendingCommitAction = null;

                    _activeQueue.Remove(headToCommit);

                    if (outcome != SentenceDeliveryOutcome.Cancelled)
                    {
                        _batchCommitOrder.Add(headToCommit.Id);

                        if (headToCommit.PolishFailedOfflineFallback)
                        {
                            _batchPolishOfflineCount++;
                        }

                        switch (outcome)
                        {
                            case SentenceDeliveryOutcome.CommittedInPlace:
                            case SentenceDeliveryOutcome.Pasted:
                                _batchInjectedCount++;
                                _batchLastOutcomeWasFocusLost = false;
                                break;

                            case SentenceDeliveryOutcome.FocusLostCopiedToClipboard:
                                _batchLastOutcomeWasFocusLost = true;
                                if (!string.IsNullOrEmpty(headToCommit.FinalText))
                                {
                                    _batchClipboardTexts.Add(headToCommit.FinalText);
                                    clipboardPayloadToWrite = JoinSentencesForClipboard(_batchClipboardTexts);
                                }

                                break;

                            case SentenceDeliveryOutcome.AdminCopiedToClipboard:
                                _batchAdminCopiedCount++;
                                _batchLastOutcomeWasFocusLost = false;
                                if (!string.IsNullOrEmpty(headToCommit.FinalText))
                                {
                                    _batchAdminClipboardTexts.Add(headToCommit.FinalText);
                                    clipboardPayloadToWrite = JoinSentencesForClipboard(_batchAdminClipboardTexts);
                                }

                                break;

                            case SentenceDeliveryOutcome.SkippedByUser:
                                _batchKeptRawFinalText = headToCommit.FinalText;
                                _batchLastOutcomeWasFocusLost = false;
                                break;

                            case SentenceDeliveryOutcome.FailedOffline:
                                _batchOfflineFailureCount++;
                                _batchLastOutcomeWasFocusLost = false;
                                break;
                        }
                    }

                    if (_activeQueue.Count == 0)
                    {
                        completedBatch = TryFinalizeBatchLocked();
                    }
                }

                if (!string.IsNullOrEmpty(clipboardPayloadToWrite))
                {
                    _copyToClipboard?.Invoke(clipboardPayloadToWrite);
                }

                headToCommit.Dispose();
                QueueChanged?.Invoke();

                if (completedBatch is not null)
                {
                    break;
                }
            }
        }
        finally
        {
            _drainSemaphore.Release();
        }

        if (completedBatch is not null)
        {
            BatchCompleted?.Invoke(completedBatch);
        }

        return completedBatch;
    }

    /// <summary>
    /// Joins multiple fallback sentences for clipboard copy, inserting a space between adjacent
    /// ASCII/Latin segments while concatenating CJK text cleanly without spurious spaces.
    /// </summary>
    public static string JoinSentencesForClipboard(IReadOnlyList<string> texts)
    {
        if (texts.Count == 0)
        {
            return string.Empty;
        }

        if (texts.Count == 1)
        {
            return texts[0];
        }

        StringBuilder sb = new();
        foreach (string raw in texts)
        {
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                char prev = sb[^1];
                char next = raw[0];
                bool needsSpace = !char.IsWhiteSpace(prev)
                    && !char.IsWhiteSpace(next)
                    && prev <= 0x024F
                    && next <= 0x024F;
                if (needsSpace)
                {
                    sb.Append(' ');
                }
            }

            sb.Append(raw);
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            foreach (QueuedSentence s in _activeQueue)
            {
                s.CancelSafe();
                s.Dispose();
            }

            _activeQueue.Clear();
            ResetBatchStateLocked();
        }

        _drainSemaphore.Dispose();
    }

    private QueuedSentence? FindLocked(long sequenceId)
    {
        foreach (QueuedSentence item in _activeQueue)
        {
            if (item.SequenceId == sequenceId)
            {
                return item;
            }
        }

        return null;
    }

    private SentenceQueueBatchSummary? TryFinalizeBatchLocked()
    {
        bool hasAnyActivity = _batchCommitOrder.Count > 0
            || _batchClipboardTexts.Count > 0
            || _batchOfflineFailureCount > 0
            || _batchAdminCopiedCount > 0
            || _batchKeptRawFinalText is not null;

        if (!hasAnyActivity)
        {
            return null;
        }

        string[] commitOrder = [.. _batchCommitOrder];
        string[] clipboardTexts = [.. _batchClipboardTexts];
        string? combinedClipboard = clipboardTexts.Length > 0 ? JoinSentencesForClipboard(clipboardTexts) : null;

        (string? toast, VoiceBarStateKind kind) = ResolveBatchToastLocked(clipboardTexts.Length);

        SentenceQueueBatchSummary summary = new(
            CommittedOrderIds: commitOrder,
            ClipboardFallbackTexts: clipboardTexts,
            CombinedClipboardText: combinedClipboard,
            VoiceBarToast: toast,
            SuggestedVoiceBarKind: kind,
            KeptRawFinalText: _batchKeptRawFinalText,
            OfflineFailureCount: _batchOfflineFailureCount,
            OfflineSavedAudioCount: _batchOfflineSavedAudioCount,
            HadAdminFallback: _batchAdminCopiedCount > 0,
            HadPolishOfflineFallback: _batchPolishOfflineCount > 0);

        ResetBatchStateLocked();
        return summary;
    }

    private (string? Toast, VoiceBarStateKind Kind) ResolveBatchToastLocked(int focusLostCount)
    {
        if (focusLostCount >= 2 && _batchInjectedCount == 0)
        {
            string toast = focusLostCount == 2
                ? BothCopiedToast
                : $"{focusLostCount} 句都已复制，按 Ctrl+V 粘贴";
            return (toast, VoiceBarStateKind.Copied);
        }

        if (focusLostCount >= 1 && _batchInjectedCount >= 1 && !_batchLastOutcomeWasFocusLost)
        {
            return (PreviousCopiedToast, VoiceBarStateKind.Copied);
        }

        if (focusLostCount == 1)
        {
            return (SingleCopiedToast, VoiceBarStateKind.Copied);
        }

        if (focusLostCount >= 2)
        {
            string toast = focusLostCount == 2
                ? BothCopiedToast
                : $"{focusLostCount} 句都已复制，按 Ctrl+V 粘贴";
            return (toast, VoiceBarStateKind.Copied);
        }

        if (_batchAdminCopiedCount > 0)
        {
            return (AdminCopiedToast, VoiceBarStateKind.AdminWindowCopied);
        }

        if (_batchPolishOfflineCount > 0)
        {
            return (PolishOfflineToast, VoiceBarStateKind.ErrorServerUnreachable);
        }

        if (_batchOfflineFailureCount > 0)
        {
            return (_batchOfflineSavedAudioCount > 0 ? AsrOfflineSavedToast : AsrOfflineUnsavedToast,
                VoiceBarStateKind.ErrorServerUnreachable);
        }

        if (!string.IsNullOrEmpty(_batchKeptRawFinalText))
        {
            return (KeptRawToast, VoiceBarStateKind.KeptRaw);
        }

        return (null, VoiceBarStateKind.Done);
    }

    private void ResetBatchStateLocked()
    {
        _batchCommitOrder.Clear();
        _batchClipboardTexts.Clear();
        _batchAdminClipboardTexts.Clear();
        _batchInjectedCount = 0;
        _batchAdminCopiedCount = 0;
        _batchPolishOfflineCount = 0;
        _batchOfflineFailureCount = 0;
        _batchOfflineSavedAudioCount = 0;
        _batchLastOutcomeWasFocusLost = false;
        _batchKeptRawFinalText = null;
    }
}
