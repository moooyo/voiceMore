using VoiceMore.Core.Context;
using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Injection;

public enum LiveDraftBridgeState
{
    Idle,
    Activating,
    Active,
    Unavailable,
    Closed,
}

/// <summary>
/// Manages real-time underlined marked-text drafting at the active cursor via <see cref="ITsfBridge"/>
/// (<c>VoiceMore.Ime.dll</c>), atomic in-place commit after LLM polishing, tracked-range handoff
/// for next-sentence queueing, and Windows focus-loss draft clearing (Flow10).
/// </summary>
public sealed class LiveDraftSession : IDisposable
{
    private readonly ITsfBridge? _tsfBridge;
    private readonly IContextCapture? _contextCapture;
    private readonly IMouseClickMonitor? _mouseClickMonitor;
    private readonly int _hostPid;
    private readonly SemaphoreSlim _opLock = new(1, 1);

    private LiveDraftBridgeState _bridgeState = LiveDraftBridgeState.Idle;
    private TextSpanRange? _pendingPreexistingMarkedRange;
    private long _sequence;
    private bool _hasMarkedDraftInFlightOrLive;
    private bool _mouseGuardArmed;
    private bool _subscribedToBridge;

    public string SessionId { get; } = Guid.NewGuid().ToString("D");
    public CapturedContext Context { get; }
    public int TargetProcessId => Context.TargetProcessId;
    public nint TargetWindowHandle => Context.TargetWindowHandle;
    public string TargetBundleId => Context.BundleId;

    public string InsertedText { get; private set; } = string.Empty;
    public bool HasUserIntervened { get; private set; }
    public bool HasLostFocus { get; private set; }
    public bool HasClearedDraftOnFocusLoss { get; private set; }
    public bool IsCommittingFinal { get; private set; }
    public bool IsClosed { get; private set; }
    public string? TrackedRangeId { get; private set; }

    public LiveDraftBridgeState BridgeState => _bridgeState;

    public bool IsImeAvailable =>
        !IsClosed
        && !HasUserIntervened
        && !HasLostFocus
        && _tsfBridge is not null
        && _bridgeState is LiveDraftBridgeState.Activating or LiveDraftBridgeState.Active;

    /// <summary>
    /// True while underlined marked text is live (or in flight) at the target cursor, or while
    /// a final atomic IME commit is completing.
    /// </summary>
    public bool HasActiveMarkedDraft
    {
        get
        {
            if (IsClosed || _tsfBridge is null)
            {
                return false;
            }

            if (IsCommittingFinal)
            {
                return true;
            }

            if (HasUserIntervened || HasLostFocus)
            {
                return false;
            }

            return _bridgeState == LiveDraftBridgeState.Active
                && (_hasMarkedDraftInFlightOrLive || !string.IsNullOrEmpty(InsertedText));
        }
    }

    public event Action? MarkedDraftStateChanged;

    public LiveDraftSession(
        CapturedContext context,
        ITsfBridge? tsfBridge = null,
        IContextCapture? contextCapture = null,
        IMouseClickMonitor? mouseClickMonitor = null,
        int? hostPid = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        Context = context;
        _tsfBridge = tsfBridge;
        _contextCapture = contextCapture;
        _mouseClickMonitor = mouseClickMonitor;
        _hostPid = hostPid ?? Environment.ProcessId;
        _pendingPreexistingMarkedRange = context.PreexistingMarkedRange;

        if (_tsfBridge is not null)
        {
            _tsfBridge.UserInterrupted += HandleRemoteImeInterrupted;
            _subscribedToBridge = true;
            _bridgeState = LiveDraftBridgeState.Activating;
        }
        else
        {
            _bridgeState = LiveDraftBridgeState.Unavailable;
        }
    }

    /// <summary>
    /// Evaluates all 5 Windows handoff inline-draft eligibility conditions (visual-dictation.md Section 3.2):
    /// <list type="number">
    /// <item><paramref name="enableLiveCursorDraft"/> is ON AND Voice More IME (TSF) is enabled</item>
    /// <item>Mode is <see cref="DictationMode.Dictation"/> (translation and selection-edit never draft inline)</item>
    /// <item>Foreground app is NOT a launcher</item>
    /// <item>Foreground app is NOT in <paramref name="excludedBundleIds"/></item>
    /// <item>Foreground app is NOT a terminal</item>
    /// </list>
    /// Also excludes cross-PID floating overlays, password fields, and elevated/admin targets.
    /// </summary>
    public static bool SupportsLiveCursorDraft(
        CapturedContext context,
        bool enableLiveCursorDraft,
        ImeRegistrationState imeState,
        IReadOnlyList<string>? excludedBundleIds = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!enableLiveCursorDraft || imeState != ImeRegistrationState.Enabled)
        {
            return false;
        }

        if (context.EffectiveMode != DictationMode.Dictation)
        {
            return false;
        }

        if (FocusGuardPolicy.IsLauncherApp(context.BundleId))
        {
            return false;
        }

        if (ExeExcludedMatcher.IsExcluded(context.BundleId, context.ExecutablePath, excludedBundleIds))
        {
            return false;
        }

        if (FocusGuardPolicy.IsTerminalApp(context.BundleId))
        {
            return false;
        }

        if (context.IsPasswordField || context.IsElevatedTarget)
        {
            return false;
        }

        // External non-activating overlays owned by a different PID stay on single-shot paste.
        bool isCrossProcessOverlay = context.FocusedProcessId > 0
            && context.TargetProcessId > 0
            && context.FocusedProcessId != context.TargetProcessId;
        if (isCrossProcessOverlay)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Convenience overload assuming live-cursor draft and IME are enabled (for macOS parity tests).
    /// </summary>
    public static bool SupportsLiveCursorDraft(
        CapturedContext context,
        IReadOnlyList<string>? excludedBundleIds = null) =>
        SupportsLiveCursorDraft(context, enableLiveCursorDraft: true, imeState: ImeRegistrationState.Enabled, excludedBundleIds);

    /// <summary>
    /// Exact 4-way final text delivery decision table matching macOS <c>LiveDraftSession.resolveCommitOutcome</c>
    /// and <c>shared/specs/ime_protocol.json</c>.
    /// </summary>
    public static LiveDraftCommitOutcome ResolveCommitOutcome(
        bool committedInPlace,
        bool hasUserIntervened,
        bool hadInsertedDraft,
        bool isTargetFrontmost)
    {
        if (committedInPlace)
        {
            return LiveDraftCommitOutcome.CommittedInPlace;
        }

        if (hasUserIntervened)
        {
            return LiveDraftCommitOutcome.SkippedByUser;
        }

        if (!hadInsertedDraft && isTargetFrontmost)
        {
            return LiveDraftCommitOutcome.FallbackToPaste;
        }

        return LiveDraftCommitOutcome.FallbackToClipboard;
    }

    /// <summary>
    /// Verifies that the TSF bridge has a ready focused client in the target window.
    /// </summary>
    public async Task<bool> EnsureActiveAsync(CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await EnsureActiveLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task<bool> EnsureActiveLockedAsync(CancellationToken cancellationToken)
    {
        if (IsClosed || HasUserIntervened || HasLostFocus || _tsfBridge is null)
        {
            return false;
        }

        if (_bridgeState == LiveDraftBridgeState.Active)
        {
            return true;
        }

        if (_bridgeState is LiveDraftBridgeState.Unavailable or LiveDraftBridgeState.Closed)
        {
            return false;
        }

        if (!IsTargetStillFocused())
        {
            await HandleFocusLostLockedAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        int timeoutMs = SharedSpecLoader.ImeProtocol.TimeoutsMs.ClientReadyTimeoutMs;
        bool ready = await _tsfBridge.PingAsync(SessionId, _hostPid, timeoutMs, cancellationToken).ConfigureAwait(false);
        if (IsClosed || HasUserIntervened || HasLostFocus)
        {
            return false;
        }

        if (_bridgeState == LiveDraftBridgeState.Activating)
        {
            _bridgeState = ready ? LiveDraftBridgeState.Active : LiveDraftBridgeState.Unavailable;
            MarkedDraftStateChanged?.Invoke();
        }

        return _bridgeState == LiveDraftBridgeState.Active;
    }

    /// <summary>
    /// Arms the mouse-click intervention guard after recording finishes (during post-release ASR/polish).
    /// </summary>
    public void ArmRewriteGuard()
    {
        if (IsClosed || _mouseGuardArmed || _mouseClickMonitor is null)
        {
            return;
        }

        _mouseClickMonitor.MouseClicked += HandleMouseClickIntervention;
        _mouseClickMonitor.Start();
        _mouseGuardArmed = true;
    }

    /// <summary>
    /// Synchronously marks that the user intervened so no subsequent apply/commit overwrites manual edits.
    /// </summary>
    public void BeginUserIntervention()
    {
        if (IsClosed || IsCommittingFinal)
        {
            return;
        }

        HasUserIntervened = true;
        MarkedDraftStateChanged?.Invoke();
    }

    /// <summary>
    /// Explicitly commits any live marked draft as raw text before releasing the session so
    /// buffered user keys can replay cleanly on top of the committed raw transcript.
    /// </summary>
    public async Task FinishUserInterventionAsync(CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed || IsCommittingFinal)
            {
                return;
            }

            HasUserIntervened = true;
            DisarmMouseGuard();

            bool hadMarked = _hasMarkedDraftInFlightOrLive || !string.IsNullOrEmpty(InsertedText);
            if (_tsfBridge is not null && _bridgeState == LiveDraftBridgeState.Active && hadMarked)
            {
                try
                {
                    await _tsfBridge.CommitCurrentAsync(SessionId, TargetBundleId, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Teardown continues regardless of cancellation.
                }
            }

            CloseInternal();
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Windows focus-loss draft clearing requirement (Flow10, visual-dictation.md Section 3.3):
    /// when the user switches windows mid-speech or mid-polish, clears any live underlined draft
    /// in the original window and marks the session closed so final text falls back to clipboard.
    /// </summary>
    public async Task HandleFocusLostAsync(CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await HandleFocusLostLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task HandleFocusLostLockedAsync(CancellationToken cancellationToken)
    {
        if (IsClosed || HasUserIntervened || IsCommittingFinal)
        {
            return;
        }

        HasLostFocus = true;
        DisarmMouseGuard();

        bool hadMarked = _hasMarkedDraftInFlightOrLive || !string.IsNullOrEmpty(InsertedText);
        if (hadMarked && _tsfBridge is not null)
        {
            bool cleared = false;
            try
            {
                cleared = await _tsfBridge.CancelAsync(SessionId, TargetBundleId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Best-effort clear on focus leave.
            }

            HasClearedDraftOnFocusLoss = cleared;
        }

        CloseInternal();
    }

    /// <summary>
    /// Incrementally updates the underlined TSF marked text at the cursor to match <paramref name="targetText"/>.
    /// Automatically clears the draft in the original window if foreground focus moved away.
    /// </summary>
    public async Task<bool> ApplyAsync(
        string targetText,
        bool polishStyle = false,
        CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed || HasUserIntervened || HasLostFocus || !string.IsNullOrEmpty(TrackedRangeId) || _tsfBridge is null)
            {
                return false;
            }

            if (_bridgeState == LiveDraftBridgeState.Activating)
            {
                bool active = await EnsureActiveLockedAsync(cancellationToken).ConfigureAwait(false);
                if (!active || IsClosed || HasUserIntervened || HasLostFocus)
                {
                    return false;
                }
            }

            if (_bridgeState != LiveDraftBridgeState.Active)
            {
                return false;
            }

            if (!IsTargetStillFocused())
            {
                await HandleFocusLostLockedAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (!string.IsNullOrEmpty(targetText))
            {
                _hasMarkedDraftInFlightOrLive = true;
                MarkedDraftStateChanged?.Invoke();
            }

            long seq = Interlocked.Increment(ref _sequence);
            bool ok = await _tsfBridge.UpdateMarkedAsync(
                SessionId,
                seq,
                targetText,
                TargetBundleId,
                _hostPid,
                polishStyle,
                _pendingPreexistingMarkedRange,
                cancellationToken).ConfigureAwait(false);

            if (!ok)
            {
                if (string.IsNullOrEmpty(InsertedText))
                {
                    _hasMarkedDraftInFlightOrLive = false;
                }

                MarkedDraftStateChanged?.Invoke();
                return false;
            }

            _pendingPreexistingMarkedRange = null;
            InsertedText = targetText;
            _hasMarkedDraftInFlightOrLive = !string.IsNullOrEmpty(targetText);
            MarkedDraftStateChanged?.Invoke();
            return true;
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Atomically chooses between tracked-range replacement (if pinned for queueing) and
    /// active composition commit under the session operation lock.
    /// </summary>
    public async Task<bool> CommitOrReplaceTrackedAsync(string finalText, CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrEmpty(TrackedRangeId))
            {
                return await ReplaceTrackedLockedAsync(finalText, cancellationToken).ConfigureAwait(false);
            }

            return await CommitLockedAsync(finalText, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Commits the final polished text atomically via <see cref="ITsfBridge"/>.
    /// If foreground focus was lost before commit, clears the original window's draft and returns <c>false</c>.
    /// </summary>
    public async Task<bool> CommitAsync(string finalText, CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CommitLockedAsync(finalText, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task<bool> CommitLockedAsync(string finalText, CancellationToken cancellationToken)
    {
        if (IsClosed || HasUserIntervened || HasLostFocus || _tsfBridge is null)
        {
            Finish();
            return false;
        }

        if (_bridgeState == LiveDraftBridgeState.Activating)
        {
            bool active = await EnsureActiveLockedAsync(cancellationToken).ConfigureAwait(false);
            if (!active || IsClosed || HasUserIntervened || HasLostFocus)
            {
                Finish();
                return false;
            }
        }

        if (!IsTargetStillFocused())
        {
            await HandleFocusLostLockedAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (_bridgeState != LiveDraftBridgeState.Active)
        {
            Finish();
            return false;
        }

        IsCommittingFinal = true;
        _hasMarkedDraftInFlightOrLive = true;
        MarkedDraftStateChanged?.Invoke();

        try
        {
            bool ok = await _tsfBridge.CommitAsync(
                SessionId,
                finalText,
                TargetBundleId,
                _pendingPreexistingMarkedRange,
                cancellationToken).ConfigureAwait(false);

            _pendingPreexistingMarkedRange = null;
            if (ok)
            {
                InsertedText = finalText;
            }

            return ok;
        }
        finally
        {
            IsCommittingFinal = false;
            CloseInternal();
        }
    }

    /// <summary>
    /// Commits the current raw draft into a TSF tracked range so a queued next sentence can
    /// start composing immediately without needing simultaneous dual TSF compositions.
    /// </summary>
    public async Task<bool> TrackCommitForQueueAsync(
        string trackId,
        string rawText,
        CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed || HasUserIntervened || HasLostFocus || _tsfBridge is null || _bridgeState != LiveDraftBridgeState.Active)
            {
                return false;
            }

            if (!IsTargetStillFocused())
            {
                await HandleFocusLostLockedAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            bool ok = await _tsfBridge.TrackCommitAsync(SessionId, trackId, rawText, TargetBundleId, cancellationToken)
                .ConfigureAwait(false);
            if (ok)
            {
                TrackedRangeId = trackId;
                InsertedText = rawText;
                _hasMarkedDraftInFlightOrLive = false;
                MarkedDraftStateChanged?.Invoke();
            }

            return ok;
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Replaces a previously tracked raw-text range atomically with polished text once
    /// background LLM polishing completes (returns <c>false</c> if the user modified the range).
    /// </summary>
    public async Task<bool> ReplaceTrackedAsync(string polishedText, CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReplaceTrackedLockedAsync(polishedText, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _opLock.Release();
        }
    }

    private async Task<bool> ReplaceTrackedLockedAsync(string polishedText, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(TrackedRangeId) || _tsfBridge is null || HasUserIntervened)
        {
            CloseInternal();
            return false;
        }

        if (!IsTargetStillFocused())
        {
            HasLostFocus = true;
            CloseInternal();
            return false;
        }

        IsCommittingFinal = true;
        try
        {
            bool ok = await _tsfBridge.ReplaceTrackedAsync(
                SessionId,
                TrackedRangeId,
                polishedText,
                TargetBundleId,
                cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                InsertedText = polishedText;
            }

            return ok;
        }
        finally
        {
            IsCommittingFinal = false;
            TrackedRangeId = null;
            CloseInternal();
        }
    }

    /// <summary>
    /// Cancels an active live draft, clearing any underlined marked text at the cursor.
    /// </summary>
    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed)
            {
                return;
            }

            DisarmMouseGuard();

            bool shouldClear = _tsfBridge is not null
                && (_bridgeState == LiveDraftBridgeState.Active || _hasMarkedDraftInFlightOrLive || !string.IsNullOrEmpty(InsertedText));

            if (shouldClear)
            {
                try
                {
                    await _tsfBridge!.CancelAsync(SessionId, TargetBundleId, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Ignore cancellation during teardown.
                }
            }

            InsertedText = string.Empty;
            CloseInternal();
        }
        finally
        {
            _opLock.Release();
        }
    }

    /// <summary>
    /// Termination safety: commits or clears any active marked draft so underlined TSF composition
    /// residue is never stranded when the application exits (visual-dictation.md Section 7.5).
    /// </summary>
    public async Task TerminateAsync(bool commitCurrent, CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed)
            {
                return;
            }

            DisarmMouseGuard();

            bool hadMarked = _hasMarkedDraftInFlightOrLive || !string.IsNullOrEmpty(InsertedText);
            if (_tsfBridge is not null && hadMarked)
            {
                try
                {
                    if (commitCurrent)
                    {
                        await _tsfBridge.CommitCurrentAsync(SessionId, TargetBundleId, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _tsfBridge.CancelAsync(SessionId, TargetBundleId, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Best-effort cleanup on shutdown.
                }
            }

            CloseInternal();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public void Finish() => CloseInternal();

    public void Dispose() => CloseInternal();

    private bool IsTargetStillFocused()
    {
        if (_contextCapture is null)
        {
            return true;
        }

        return _contextCapture.IsTargetForeground(TargetProcessId, TargetWindowHandle);
    }

    private void HandleMouseClickIntervention()
    {
        if (IsClosed || IsCommittingFinal)
        {
            return;
        }

        if (!IsTargetStillFocused())
        {
            _ = HandleFocusLostAsync();
            return;
        }

        BeginUserIntervention();
        _ = FinishUserInterventionAsync();
    }

    private void HandleRemoteImeInterrupted(string interruptedSessionId)
    {
        if (IsClosed || IsCommittingFinal)
        {
            return;
        }

        if (!string.IsNullOrEmpty(interruptedSessionId)
            && !string.Equals(interruptedSessionId, SessionId, StringComparison.Ordinal))
        {
            return;
        }

        // VoiceMore.Ime.dll emits userInterrupted on both focus-loss (OnSetFocus(FALSE)) and
        // in-window editing keys. Distinguish focus loss so Flow 10 clipboard fallback triggers cleanly.
        if (!IsTargetStillFocused())
        {
            _ = HandleFocusLostAsync();
            return;
        }

        HasUserIntervened = true;
        CloseInternal();
    }

    private void DisarmMouseGuard()
    {
        if (!_mouseGuardArmed || _mouseClickMonitor is null)
        {
            return;
        }

        _mouseClickMonitor.MouseClicked -= HandleMouseClickIntervention;
        _mouseClickMonitor.Stop();
        _mouseGuardArmed = false;
    }

    private void CloseInternal()
    {
        if (IsClosed)
        {
            return;
        }

        IsClosed = true;
        _hasMarkedDraftInFlightOrLive = false;
        _bridgeState = LiveDraftBridgeState.Closed;
        DisarmMouseGuard();

        if (_subscribedToBridge && _tsfBridge is not null)
        {
            _tsfBridge.UserInterrupted -= HandleRemoteImeInterrupted;
            _subscribedToBridge = false;
        }

        MarkedDraftStateChanged?.Invoke();
    }
}
