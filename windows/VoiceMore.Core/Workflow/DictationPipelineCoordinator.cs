using VoiceMore.Core.Context;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Core.Specs;
using VoiceMore.Core.Storage;

namespace VoiceMore.Core.Workflow;

public enum PreflightDecisionKind
{
    Proceed,
    ProceedOfflineToPreserveAudio,
    BlockNoMicPermission,
    BlockNoModels,
    BlockModelsDownloading,
    BlockDownloadIncomplete,
    BlockPreparingModels,
}

public sealed record PreflightCheckResult(
    PreflightDecisionKind Kind,
    VoiceBarState? BlockedVoiceBarState = null)
{
    public bool AllowsRecording =>
        Kind is PreflightDecisionKind.Proceed or PreflightDecisionKind.ProceedOfflineToPreserveAudio;
}

public enum SettingsNavigationDestinationKind
{
    FocusOnboardingWindow,
    OpenSettingsSubpage,
}

public sealed record SettingsNavigationTarget(
    SettingsNavigationDestinationKind Kind,
    string? SettingsPane = null);

public enum SoftDeleteTargetKind
{
    History,
    Dictionary,
}

public sealed record InAppToastInfo(
    Guid Id,
    string Text,
    bool CanUndo,
    TimeSpan Duration);

public sealed record RestoredSoftDeleteInfo(
    SoftDeleteTargetKind Kind,
    long Id);

/// <summary>
/// Manages 5-second undoable soft-deletion for History records and Dictionary entries,
/// plus 1.8-second normal in-app toasts (main-window.md Sections 5, 7.4, 8.2).
/// Guarantees pending physical deletions are committed before overwriting a toast,
/// on page navigation, and on app termination.
/// </summary>
public sealed class SoftDeleteUndoController : IDisposable
{
    public static readonly TimeSpan NormalToastDuration = TimeSpan.FromMilliseconds(1800);
    public static readonly TimeSpan UndoToastDuration = TimeSpan.FromSeconds(5.0);

    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly HashSet<long> _pendingDeletedHistoryIds = [];
    private readonly HashSet<long> _pendingDeletedDictionaryIds = [];

    private ITimer? _toastTimer;
    private InAppToastInfo? _activeToast;
    private SoftDeleteTargetKind? _pendingKind;
    private long? _pendingId;
    private Action? _pendingPhysicalDeleteAction;
    private bool _disposed;

    public event Action<InAppToastInfo?>? ToastChanged;
    public event Action? PendingDeletionsChanged;

    public SoftDeleteUndoController(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public InAppToastInfo? ActiveToast
    {
        get
        {
            lock (_lock)
            {
                return _activeToast;
            }
        }
    }

    public IReadOnlySet<long> PendingDeletedHistoryIds
    {
        get
        {
            lock (_lock)
            {
                return new HashSet<long>(_pendingDeletedHistoryIds);
            }
        }
    }

    public IReadOnlySet<long> PendingDeletedDictionaryIds
    {
        get
        {
            lock (_lock)
            {
                return new HashSet<long>(_pendingDeletedDictionaryIds);
            }
        }
    }

    public bool IsHistoryPendingDelete(long id)
    {
        lock (_lock)
        {
            return _pendingDeletedHistoryIds.Contains(id);
        }
    }

    public bool IsDictionaryEntryPendingDelete(long id)
    {
        lock (_lock)
        {
            return _pendingDeletedDictionaryIds.Contains(id);
        }
    }

    public void SoftDeleteHistory(long id, Action<long> physicalDeleteAction)
    {
        ArgumentNullException.ThrowIfNull(physicalDeleteAction);
        BeginSoftDelete(SoftDeleteTargetKind.History, id, () => physicalDeleteAction(id));
    }

    public void SoftDeleteDictionaryEntry(long id, Action<long> physicalDeleteAction)
    {
        ArgumentNullException.ThrowIfNull(physicalDeleteAction);
        BeginSoftDelete(SoftDeleteTargetKind.Dictionary, id, () => physicalDeleteAction(id));
    }

    /// <summary>
    /// Shows a non-undoable in-app toast for 1.8 s. Any previous undoable soft-delete is
    /// physically committed first so deleted items are never orphaned.
    /// </summary>
    public void ShowToast(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        CommitPendingDeletion();

        InAppToastInfo toast = new(Guid.NewGuid(), text, CanUndo: false, NormalToastDuration);
        lock (_lock)
        {
            CancelTimerLocked();
            _activeToast = toast;
            StartTimerLocked(toast.Id, NormalToastDuration, commitDeleteOnExpire: false);
        }

        ToastChanged?.Invoke(toast);
    }

    /// <summary>
    /// Cancels the 5-second countdown, restores the soft-deleted item, and dismisses the toast.
    /// </summary>
    public RestoredSoftDeleteInfo? UndoPendingDeletion()
    {
        RestoredSoftDeleteInfo? restored = null;
        bool pendingChanged = false;
        bool toastChanged = false;

        lock (_lock)
        {
            if (_pendingKind is { } kind && _pendingId is { } id)
            {
                restored = new RestoredSoftDeleteInfo(kind, id);
                if (kind == SoftDeleteTargetKind.History)
                {
                    pendingChanged = _pendingDeletedHistoryIds.Remove(id);
                }
                else
                {
                    pendingChanged = _pendingDeletedDictionaryIds.Remove(id);
                }

                _pendingKind = null;
                _pendingId = null;
                _pendingPhysicalDeleteAction = null;
            }

            CancelTimerLocked();
            if (_activeToast is not null)
            {
                _activeToast = null;
                toastChanged = true;
            }
        }

        if (pendingChanged)
        {
            PendingDeletionsChanged?.Invoke();
        }

        if (toastChanged)
        {
            ToastChanged?.Invoke(null);
        }

        return restored;
    }

    /// <summary>
    /// Immediately executes any pending physical deletion and clears the pending marker.
    /// </summary>
    public void CommitPendingDeletion() => CommitPendingDeletionInternal(expectedToastId: null);

    private void CommitPendingDeletionInternal(Guid? expectedToastId)
    {
        Action? actionToRun;
        bool pendingChanged = false;
        bool toastChanged = false;

        lock (_lock)
        {
            if (expectedToastId.HasValue
                && (_activeToast is null || _activeToast.Id != expectedToastId.Value))
            {
                return;
            }

            actionToRun = _pendingPhysicalDeleteAction;
            _pendingPhysicalDeleteAction = null;

            if (_pendingKind is { } kind && _pendingId is { } id)
            {
                if (kind == SoftDeleteTargetKind.History)
                {
                    pendingChanged = _pendingDeletedHistoryIds.Remove(id);
                }
                else
                {
                    pendingChanged = _pendingDeletedDictionaryIds.Remove(id);
                }

                _pendingKind = null;
                _pendingId = null;
            }

            if (_activeToast?.CanUndo == true)
            {
                CancelTimerLocked();
                _activeToast = null;
                toastChanged = true;
            }
        }

        actionToRun?.Invoke();

        if (pendingChanged)
        {
            PendingDeletionsChanged?.Invoke();
        }

        if (toastChanged)
        {
            ToastChanged?.Invoke(null);
        }
    }

    public void DismissToast(bool commitPendingDelete = false)
    {
        bool shouldCommitPending = commitPendingDelete;
        if (!shouldCommitPending)
        {
            lock (_lock)
            {
                // Dismissing an undoable delete toast removes the Undo affordance; commit the
                // pending physical delete so the record is never stranded in _pendingDeleted*Ids.
                shouldCommitPending = _pendingPhysicalDeleteAction is not null || _activeToast?.CanUndo == true;
            }
        }

        if (shouldCommitPending)
        {
            CommitPendingDeletion();
        }

        bool changed = false;
        lock (_lock)
        {
            CancelTimerLocked();
            if (_activeToast is not null)
            {
                _activeToast = null;
                changed = true;
            }
        }

        if (changed)
        {
            ToastChanged?.Invoke(null);
        }
    }

    public void Dispose()
    {
        CommitPendingDeletion();
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelTimerLocked();
            _activeToast = null;
        }
    }

    private void BeginSoftDelete(SoftDeleteTargetKind kind, long id, Action physicalDelete)
    {
        CommitPendingDeletion();

        InAppToastInfo toast = new(Guid.NewGuid(), "已删除", CanUndo: true, UndoToastDuration);
        lock (_lock)
        {
            if (kind == SoftDeleteTargetKind.History)
            {
                _pendingDeletedHistoryIds.Add(id);
            }
            else
            {
                _pendingDeletedDictionaryIds.Add(id);
            }

            _pendingKind = kind;
            _pendingId = id;
            _pendingPhysicalDeleteAction = physicalDelete;
            _activeToast = toast;

            CancelTimerLocked();
            StartTimerLocked(toast.Id, UndoToastDuration, commitDeleteOnExpire: true);
        }

        PendingDeletionsChanged?.Invoke();
        ToastChanged?.Invoke(toast);
    }

    private void StartTimerLocked(Guid toastId, TimeSpan duration, bool commitDeleteOnExpire)
    {
        if (_disposed)
        {
            return;
        }

        _toastTimer = _timeProvider.CreateTimer(
            static state =>
            {
                (SoftDeleteUndoController self, Guid id, bool commitOnExpire) =
                    ((SoftDeleteUndoController, Guid, bool))state!;
                self.HandleTimerElapsed(id, commitOnExpire);
            },
            (this, toastId, commitDeleteOnExpire),
            duration,
            Timeout.InfiniteTimeSpan);
    }

    private void HandleTimerElapsed(Guid toastId, bool commitDeleteOnExpire)
    {
        if (commitDeleteOnExpire)
        {
            // Verify toastId and extract pending deletion atomically under _lock to avoid
            // TOCTOU deletion of a newer item deleted between timer unlock and commit.
            CommitPendingDeletionInternal(expectedToastId: toastId);
            return;
        }

        lock (_lock)
        {
            if (_activeToast is null || _activeToast.Id != toastId)
            {
                return;
            }

            CancelTimerLocked();
            _activeToast = null;
        }

        ToastChanged?.Invoke(null);
    }

    private void CancelTimerLocked()
    {
        _toastTimer?.Dispose();
        _toastTimer = null;
    }
}

/// <summary>
/// Central testable orchestrator for Windows Voice More dictation, translation, multi-turn
/// selection editing, next-sentence queueing, VoiceBar state &amp; timer lifecycle, soft-delete
/// 5 s undo, and sleep/lock/termination safety.
/// </summary>
public sealed class DictationPipelineCoordinator : IDisposable
{
    public const int VoiceBarWaveformBarCount = 9;
    public const float WhisperWaveformScale = 0.45f;
    public const float WhisperWaveformMinNormalized = 3.0f / 16.0f;

    public static readonly TimeSpan SlowProcessingLabelDelay = TimeSpan.FromSeconds(2.0);
    public static readonly TimeSpan LockAndLangTipDuration = TimeSpan.FromSeconds(2.2);
    public static readonly TimeSpan DoneFadeDuration = TimeSpan.FromMilliseconds(160);
    public static readonly TimeSpan CopiedToastDuration = TimeSpan.FromSeconds(2.4);
    public static readonly TimeSpan ModelsDownloadingToastDuration = TimeSpan.FromSeconds(2.6);
    public static readonly TimeSpan KeptRawToastDuration = TimeSpan.FromSeconds(3.2);
    public static readonly TimeSpan ErrorToastDuration = TimeSpan.FromSeconds(4.2);

    private readonly IAudioRecorder _audioRecorder;
    private readonly IContextCapture _contextCapture;
    private readonly ITextInjector _textInjector;
    private readonly ITsfBridge? _tsfBridge;
    private readonly IHotkeyMonitor? _hotkeyMonitor;
    private readonly IMouseClickMonitor? _mouseClickMonitor;
    private readonly ISoundFeedback? _soundFeedback;
    private readonly ISystemServices _systemServices;
    private readonly IAudioArchiveStore? _audioArchive;
    private readonly IPostDictationEditObserver? _editObserver;
    private readonly DatabaseStore? _database;
    private readonly SettingsStore? _settingsStore;
    private readonly StreamingASREngine _asrEngine;
    private readonly RewriteLLMEngine _llmEngine;
    private readonly bool _ownsEngines;
    private readonly TimeProvider _timeProvider;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _recordingLifecycleLock = new(1, 1);
    private readonly float[] _waveformLevels = new float[VoiceBarWaveformBarCount];
    private readonly List<float[]> _preStreamingChunks = [];

    private AppSettings _settings;
    private PipelinePhase _phase = PipelinePhase.Idle;
    private VoiceBarState _voiceBarState = VoiceBarState.Hidden;
    private SelectionEditSession? _selectionEditSession;
    private float[] _selectionAudioSamples = [];
    private string _livePreviewText = string.Empty;
    private bool _isLiveCursorDraftActive;
    private bool _isVoiceBarHovered;
    private bool _isCurrentRecordingPracticeMode;
    private bool _isCapturingRecordingAudio;
    private bool _isCurrentRecordingStreaming;
    private int _streamedSampleCount;
    private Guid? _activeStreamingSessionId;
    private Task? _streamingDrainChain;
    private DateTimeOffset _lastHistoryPruneUtc = DateTimeOffset.MinValue;
    private bool _showSlowProcessingLabel;
    private bool _showLockHint;
    private bool _showShiftLanguageTip;
    private bool _isPolishingStage;
    private DictationMode _processingDisplayMode = DictationMode.Dictation;
    private string? _processingTargetLanguageBadge;

    private ITimer? _slowProcessingTimer;
    private ITimer? _hintRetractTimer;
    private ITimer? _voiceBarDismissTimer;
    private ulong _voiceBarDismissGeneration;
    private ulong _slowProcessingGeneration;
    private ulong _hintRetractGeneration;

    private bool _disposed;

    public SentenceQueueCoordinator SentenceQueue { get; }
    public SoftDeleteUndoController SoftDelete { get; }
    public FnFallbackPolicy FnFallback { get; }
    public MarkedDraftKeyGateController<RawKeyInputEvent> MarkedDraftKeyGate { get; }

    public ServerConnectionState ServerState { get; set; } = ServerConnectionState.On;
    public ModelCollectionState ModelState { get; set; } = ModelCollectionState.Ready;
    public int DownloadPercent { get; set; }
    public bool IsPreparingModels { get; set; }
    public PersonalStyleProfile StyleProfile { get; set; } = new();
    public IReadOnlyList<DictionaryEntry> DictionaryEntries { get; set; } = [];
    public IReadOnlyList<AppStyleRule> AppStyleRules { get; set; } = [];

    public AppSettings Settings
    {
        get => _settingsStore?.Current ?? _settings;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _settings = value;
            _settingsStore?.Save(value);
        }
    }

    public PipelinePhase Phase
    {
        get
        {
            lock (_stateLock)
            {
                return _phase;
            }
        }
    }

    public VoiceBarState CurrentVoiceBarState
    {
        get
        {
            lock (_stateLock)
            {
                return _voiceBarState;
            }
        }
    }

    public SelectionEditSession? ActiveSelectionEditSession
    {
        get
        {
            lock (_stateLock)
            {
                return _selectionEditSession;
            }
        }
    }

    public bool IsVoiceBarHovered
    {
        get
        {
            lock (_stateLock)
            {
                return _isVoiceBarHovered;
            }
        }
    }

    public event Action<PipelinePhase>? PhaseChanged;
    public event Action<VoiceBarState>? VoiceBarStateChanged;
    public event Action<SelectionEditSession?>? SelectionEditSessionChanged;
    public event Action<TranslationLanguage>? TranslationLanguageCycled;
    public event Action<DictationRecord>? HistoryRecordSaved;
    public event Action<IReadOnlyList<LearnedCorrection>>? AutoCorrectionsLearned;
    public event Action<SettingsNavigationTarget>? OpenSettingsRequested;

    public DictationPipelineCoordinator(
        IAudioRecorder audioRecorder,
        IContextCapture contextCapture,
        ITextInjector textInjector,
        ISystemServices systemServices,
        ILlamaCppClient llamaClient,
        ITsfBridge? tsfBridge = null,
        IHotkeyMonitor? hotkeyMonitor = null,
        IMouseClickMonitor? mouseClickMonitor = null,
        ISoundFeedback? soundFeedback = null,
        IAudioArchiveStore? audioArchive = null,
        IPostDictationEditObserver? editObserver = null,
        IDspEngine? dspEngine = null,
        DatabaseStore? database = null,
        SettingsStore? settingsStore = null,
        StreamingASREngine? asrEngine = null,
        RewriteLLMEngine? llmEngine = null,
        AppSettings? initialSettings = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(audioRecorder);
        ArgumentNullException.ThrowIfNull(contextCapture);
        ArgumentNullException.ThrowIfNull(textInjector);
        ArgumentNullException.ThrowIfNull(systemServices);
        ArgumentNullException.ThrowIfNull(llamaClient);

        _audioRecorder = audioRecorder;
        _contextCapture = contextCapture;
        _textInjector = textInjector;
        _systemServices = systemServices;
        _tsfBridge = tsfBridge;
        _hotkeyMonitor = hotkeyMonitor;
        _mouseClickMonitor = mouseClickMonitor;
        _soundFeedback = soundFeedback;
        _audioArchive = audioArchive;
        _editObserver = editObserver;
        _database = database;
        _settingsStore = settingsStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _settings = initialSettings ?? settingsStore?.Current ?? new AppSettings();

        if (asrEngine is not null && llmEngine is not null)
        {
            _asrEngine = asrEngine;
            _llmEngine = llmEngine;
            _ownsEngines = false;
        }
        else
        {
            _asrEngine = asrEngine ?? new StreamingASREngine(llamaClient, dspEngine);
            _llmEngine = llmEngine ?? new RewriteLLMEngine(llamaClient);
            _ownsEngines = asrEngine is null;
        }

        SentenceQueue = new SentenceQueueCoordinator(_textInjector);
        SoftDelete = new SoftDeleteUndoController(_timeProvider);
        FnFallback = new FnFallbackPolicy(_systemServices);
        MarkedDraftKeyGate = new MarkedDraftKeyGateController<RawKeyInputEvent>(
            isTargetFrontmost: (pid, hwnd) => _contextCapture.IsTargetForeground(pid, hwnd),
            timeProvider: _timeProvider);

        Array.Fill(_waveformLevels, 0.25f);

        _audioRecorder.LevelUpdated += HandleAudioLevelUpdated;
        _audioRecorder.AudioChunkCaptured += HandleAudioChunkCaptured;
        _systemServices.SystemSuspendingOrLocking += HandleSystemSuspendingOrLocking;
        if (_hotkeyMonitor is not null)
        {
            _hotkeyMonitor.MarkedDraftKeyBuffered += HandleMarkedDraftKeyBuffered;
        }
    }

    #region Pre-Flight & Navigation Routing Policies

    /// <summary>
    /// Evaluates pre-flight checks in strict specification priority (visual-dictation.md Section 7.3):
    /// 1. Microphone permission -&gt; block
    /// 2. llama.cpp connectivity -&gt; ALLOW recording so audio is preserved in History after release
    /// 3. Model availability / download state -&gt; block with exact VoiceBar state
    /// </summary>
    public static PreflightCheckResult EvaluatePreflight(
        bool hasMicrophonePermission,
        ServerConnectionState serverState,
        ModelCollectionState modelState,
        int downloadPercent = 0,
        bool isPreparingModels = false,
        string? hotkeyDisplay = null)
    {
        string hotkey = string.IsNullOrWhiteSpace(hotkeyDisplay) ? ShortcutBinding.RightFn.DisplayName : hotkeyDisplay;

        // 1. Microphone permission
        if (!hasMicrophonePermission)
        {
            return new PreflightCheckResult(
                PreflightDecisionKind.BlockNoMicPermission,
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.ErrorNoMicPermission,
                    StatusText = "需要麦克风权限",
                    ActionButtonText = "打开设置",
                    ActionTargetSettingsPane = "general",
                    HotkeyDisplay = hotkey,
                    AutoDismissDuration = ErrorToastDuration,
                    HoverPausesDismiss = true,
                });
        }

        // 2. llama.cpp unreachable -> allow recording to preserve audio in History!
        if (serverState == ServerConnectionState.Off)
        {
            return new PreflightCheckResult(PreflightDecisionKind.ProceedOfflineToPreserveAudio);
        }

        // 3. Models
        if (modelState == ModelCollectionState.None)
        {
            return new PreflightCheckResult(
                PreflightDecisionKind.BlockNoModels,
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.ErrorNoModels,
                    StatusText = "还没有模型",
                    ActionButtonText = "打开设置",
                    ActionTargetSettingsPane = "models",
                    HotkeyDisplay = hotkey,
                    AutoDismissDuration = ErrorToastDuration,
                    HoverPausesDismiss = true,
                });
        }

        if (modelState == ModelCollectionState.Run)
        {
            int pct = Math.Clamp(downloadPercent, 0, 100);
            return new PreflightCheckResult(
                PreflightDecisionKind.BlockModelsDownloading,
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.ModelsDownloading,
                    StatusText = $"模型还在下载，{pct}%",
                    DownloadPercent = pct,
                    HotkeyDisplay = hotkey,
                    AutoDismissDuration = ModelsDownloadingToastDuration,
                    HoverPausesDismiss = false,
                });
        }

        if (modelState is ModelCollectionState.Stop or ModelCollectionState.Cut)
        {
            return new PreflightCheckResult(
                PreflightDecisionKind.BlockDownloadIncomplete,
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.ErrorDownloadIncomplete,
                    StatusText = "模型没下载完",
                    ActionButtonText = "打开设置",
                    ActionTargetSettingsPane = "models",
                    HotkeyDisplay = hotkey,
                    AutoDismissDuration = ErrorToastDuration,
                    HoverPausesDismiss = true,
                });
        }

        if (isPreparingModels)
        {
            return new PreflightCheckResult(
                PreflightDecisionKind.BlockPreparingModels,
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.PreparingModels,
                    StatusText = "正在准备模型",
                    HotkeyDisplay = hotkey,
                    AutoDismissDuration = null,
                    HoverPausesDismiss = false,
                });
        }

        return new PreflightCheckResult(PreflightDecisionKind.Proceed);
    }

    public PreflightCheckResult EvaluatePreflight() =>
        EvaluatePreflight(
            _systemServices.HasMicrophonePermission(),
            ServerState,
            ModelState,
            DownloadPercent,
            IsPreparingModels,
            Settings.PrimaryDictationShortcutDisplay);

    /// <summary>
    /// Routes VoiceBar's "打开设置" button (visual-dictation.md Section 7.3):
    /// brings Onboarding to front if open; otherwise opens Settings › <c>general</c> for mic permission
    /// or Settings › <c>models</c> for all model/download/llama.cpp errors.
    /// </summary>
    public static SettingsNavigationTarget ResolveOpenSettingsTarget(VoiceBarState state, bool isOnboardingOpen)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (isOnboardingOpen)
        {
            return new SettingsNavigationTarget(SettingsNavigationDestinationKind.FocusOnboardingWindow);
        }

        string pane = state.Kind == VoiceBarStateKind.ErrorNoMicPermission
            ? "general"
            : (string.IsNullOrWhiteSpace(state.ActionTargetSettingsPane) ? "models" : state.ActionTargetSettingsPane);

        return new SettingsNavigationTarget(SettingsNavigationDestinationKind.OpenSettingsSubpage, pane);
    }

    public SettingsNavigationTarget TriggerOpenSettingsFromVoiceBar(bool isOnboardingOpen = false)
    {
        VoiceBarState current = CurrentVoiceBarState;
        SettingsNavigationTarget target = ResolveOpenSettingsTarget(current, isOnboardingOpen);

        CancelVoiceBarDismissTimer();
        lock (_stateLock)
        {
            _isVoiceBarHovered = false;
        }

        if (!Phase.IsBusy)
        {
            SetPhase(PipelinePhase.Idle);
            SetVoiceBarState(VoiceBarState.Hidden);
        }

        OpenSettingsRequested?.Invoke(target);
        return target;
    }

    #endregion

    #region Hotkey, Recording, Streaming & Queue Orchestration

    public Task HandleHotkeyEventAsync(HotkeyEvent hotkeyEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hotkeyEvent);
        return hotkeyEvent.Kind switch
        {
            HotkeyEventKind.StartRecording => BeginRecordingAsync(hotkeyEvent.Mode, hotkeyEvent.Locked, isPracticeMode: false, cancellationToken),
            HotkeyEventKind.SwitchMode => UpgradeActiveRecordingAsync(hotkeyEvent.Mode, hotkeyEvent.Locked, cancellationToken),
            HotkeyEventKind.LockRecording => HandleLockRecordingAsync(hotkeyEvent.Mode, cancellationToken),
            HotkeyEventKind.StopAndCommit => StopAndCommitRecordingAsync(cancellationToken),
            HotkeyEventKind.CancelRecording => CancelActiveRecordingAsync(playSound: true),
            HotkeyEventKind.EscapePressed => HandleEscapeAsync(cancellationToken),
            _ => Task.CompletedTask,
        };
    }

    /// <summary>
    /// Starts a new dictation, translation, or selection-edit recording.
    /// Supports immediate interruption of prior toasts AND queueing while earlier sentences are still processing.
    /// </summary>
    public async Task<bool> BeginRecordingAsync(
        HotkeyMode mode = HotkeyMode.Dictation,
        bool locked = false,
        bool isPracticeMode = false,
        CancellationToken cancellationToken = default)
    {
        await _recordingLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await BeginRecordingLockedAsync(mode, locked, isPracticeMode, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _recordingLifecycleLock.Release();
        }
    }

    private async Task<bool> BeginRecordingLockedAsync(
        HotkeyMode mode,
        bool locked,
        bool isPracticeMode,
        CancellationToken cancellationToken)
    {
        if (SentenceQueue.HasActiveRecording)
        {
            return false;
        }

        AppSettings settings = Settings;
        PreflightCheckResult preflight = EvaluatePreflight();
        if (!preflight.AllowsRecording)
        {
            _hotkeyMonitor?.ForceIdle();
            _soundFeedback?.Play(SoundFeedbackEvent.Error, settings.EnableInteractionSounds);

            if (preflight.BlockedVoiceBarState is { } blockedBar)
            {
                SetPhase(blockedBar.Kind == VoiceBarStateKind.PreparingModels
                    ? PipelinePhase.LoadingModels(blockedBar.StatusText)
                    : PipelinePhase.Error(blockedBar.StatusText, blockedBar.ActionTargetSettingsPane));
                SetVoiceBarState(blockedBar, armDismissTimer: blockedBar.AutoDismissDuration.HasValue);
            }

            return false;
        }

        // Immediate interruption of any prior non-busy toast.
        CancelVoiceBarDismissTimer();
        CancelSlowProcessingTimer();
        _editObserver?.Cancel();

        // If an earlier sentence is still processing with an active TSF marked draft, pin it to a
        // tracked range (or detach it if not yet drafting) so the new sentence can compose cleanly.
        await PinPriorSentenceDraftForQueueingAsync(cancellationToken).ConfigureAwait(false);

        bool canStream = settings.EnableStreamingVAD
            && preflight.Kind == PreflightDecisionKind.Proceed
            && _asrEngine.IsVadAvailable
            && !_asrEngine.HasActiveStreamingSession;

        lock (_stateLock)
        {
            _isVoiceBarHovered = false;
            _livePreviewText = string.Empty;
            _isLiveCursorDraftActive = false;
            _isCurrentRecordingPracticeMode = isPracticeMode;
            _isCapturingRecordingAudio = true;
            _isCurrentRecordingStreaming = canStream;
            _streamedSampleCount = 0;
            _activeStreamingSessionId = null;
            _streamingDrainChain = null;
            _preStreamingChunks.Clear();
            Array.Fill(_waveformLevels, settings.EnableWhisperMode ? WhisperWaveformMinNormalized : 0.25f);
        }

        // Start audio capture BEFORE cross-process UIA context capture so opening syllables are never lost.
        AudioCaptureConfig audioConfig = new(
            DeviceUid: settings.SelectedMicrophoneUID,
            BackgroundAudioMode: settings.BackgroundAudioMode,
            WhisperMode: settings.EnableWhisperMode);

        try
        {
            await _audioRecorder.StartRecordingAsync(audioConfig, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_stateLock)
            {
                _isCapturingRecordingAudio = false;
                _isCurrentRecordingStreaming = false;
                _preStreamingChunks.Clear();
            }

            _hotkeyMonitor?.ForceIdle();
            _soundFeedback?.Play(SoundFeedbackEvent.Error, settings.EnableInteractionSounds);
            SetPhase(PipelinePhase.Error(ex.Message, "audio"));
            SetVoiceBarState(
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.ErrorServerUnreachable,
                    StatusText = "无法启动麦克风录音",
                    ActionButtonText = "打开设置",
                    ActionTargetSettingsPane = "audio",
                    HotkeyDisplay = settings.PrimaryDictationShortcutDisplay,
                    AutoDismissDuration = ErrorToastDuration,
                    HoverPausesDismiss = true,
                },
                armDismissTimer: true);
            return false;
        }

        CapturedContext captured;
        SelectionEditSession? existingEdit = ActiveSelectionEditSession;
        if (Phase.Kind == PipelinePhaseKind.SelectionPreview && mode == HotkeyMode.Dictation && existingEdit is not null)
        {
            captured = existingEdit.Context;
        }
        else
        {
            if (mode == HotkeyMode.Translation)
            {
                SetSelectionEditSession(null);
            }
            else if (existingEdit is not null && Phase.Kind != PipelinePhaseKind.SelectionPreview)
            {
                SetSelectionEditSession(null);
            }

            DictationMode? requested = mode == HotkeyMode.Translation ? DictationMode.Translation : null;
            TranslationLanguage? targetLang = mode == HotkeyMode.Translation ? settings.ActiveTranslationLanguage : null;
            IReadOnlyList<AppStyleRule> rules = GetStyleRulesSnapshot();

            captured = await _contextCapture.CaptureActiveContextAsync(
                requestedMode: requested,
                targetLanguage: targetLang,
                styleOverrides: rules,
                captureSelection: settings.EnableSelectionEdit && mode != HotkeyMode.Translation && !isPracticeMode,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        ImeRegistrationState imeState = _tsfBridge?.GetRegistrationState() ?? ImeRegistrationState.None;
        LiveDraftSession? draftSession = null;
        if (!isPracticeMode
            && _tsfBridge is not null
            && LiveDraftSession.SupportsLiveCursorDraft(
                captured,
                settings.EnableLiveCursorDraft,
                imeState,
                settings.ImeExcludedBundleIDs))
        {
            draftSession = new LiveDraftSession(captured, _tsfBridge, _contextCapture, _mouseClickMonitor);
            draftSession.MarkedDraftStateChanged += SyncMarkedDraftKeyGate;
            _ = draftSession.EnsureActiveAsync(cancellationToken);
        }

        QueuedSentence sentence = SentenceQueue.BeginRecordingSentence(captured, draftSession);

        lock (_stateLock)
        {
            _isLiveCursorDraftActive = draftSession is not null;
            _showLockHint = locked && captured.EffectiveMode == DictationMode.Dictation;
            _showShiftLanguageTip = captured.EffectiveMode == DictationMode.Translation
                && settings.TranslationTargetLanguages.Count > 1;
        }

        SetPhase(PipelinePhase.Recording(locked));
        _soundFeedback?.Play(
            locked ? SoundFeedbackEvent.RecordingLocked : SoundFeedbackEvent.RecordingStart,
            settings.EnableInteractionSounds);

        UpdateRecordingVoiceBarState(sentence, locked, settings);
        if (_showLockHint || _showShiftLanguageTip)
        {
            StartHintRetractTimer();
        }

        if (canStream)
        {
            string asrContext = PromptBuilder.BuildAsrContext(GetDictionarySnapshot());
            string? forcedLang = string.IsNullOrWhiteSpace(settings.ForcedLanguage) ? null : settings.ForcedLanguage;
            try
            {
                Guid? sid = await _asrEngine.BeginStreamingSessionAsync(
                    baseUrl: settings.LlamaBaseURL,
                    modelId: settings.AsrModelID,
                    baseContext: asrContext,
                    forcedLanguage: forcedLang,
                    enableInterimAsr: true,
                    whisperMode: settings.EnableWhisperMode,
                    normalizeAudio: !settings.EnableWhisperMode,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                lock (_stateLock)
                {
                    if (sid.HasValue && _isCapturingRecordingAudio)
                    {
                        _activeStreamingSessionId = sid;
                        _isCurrentRecordingStreaming = true;
                        // Flush opening chunks captured during startup in exact FIFO order so
                        // _streamedSampleCount stays aligned with allSamples[0.._streamedSampleCount).
                        foreach (float[] buffered in _preStreamingChunks)
                        {
                            EnqueueStreamingChunkLocked(sentence, sid.Value, buffered);
                        }
                    }
                    else
                    {
                        _activeStreamingSessionId = null;
                        _isCurrentRecordingStreaming = false;
                    }

                    _preStreamingChunks.Clear();
                }
            }
            catch
            {
                lock (_stateLock)
                {
                    _activeStreamingSessionId = null;
                    _isCurrentRecordingStreaming = false;
                    _preStreamingChunks.Clear();
                }
            }
        }
        else
        {
            lock (_stateLock)
            {
                _preStreamingChunks.Clear();
            }
        }

        SyncHotkeyInterceptionFlags();
        SyncMarkedDraftKeyGate();
        return true;
    }

    private async Task HandleLockRecordingAsync(HotkeyMode mode, CancellationToken cancellationToken)
    {
        await _recordingLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            QueuedSentence? active = SentenceQueue.ActiveRecordingSentence;
            if (active is not null)
            {
                AppSettings settings = Settings;
                lock (_stateLock)
                {
                    _showLockHint = active.Context.EffectiveMode == DictationMode.Dictation;
                }

                SetPhase(PipelinePhase.Recording(locked: true));
                _soundFeedback?.Play(SoundFeedbackEvent.RecordingLocked, settings.EnableInteractionSounds);
                UpdateRecordingVoiceBarState(active, locked: true, settings);
                if (_showLockHint)
                {
                    StartHintRetractTimer();
                }

                SyncHotkeyInterceptionFlags();
                return;
            }

            await BeginRecordingLockedAsync(mode, locked: true, isPracticeMode: false, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _recordingLifecycleLock.Release();
        }
    }

    /// <summary>
    /// Handles mid-hold chord upgrade (e.g., Right Fn -&gt; Right Fn + Shift within 0.45 s)
    /// while preserving already recorded audio.
    /// </summary>
    public async Task UpgradeActiveRecordingAsync(
        HotkeyMode mode,
        bool locked,
        CancellationToken cancellationToken = default)
    {
        await _recordingLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            QueuedSentence? active = SentenceQueue.ActiveRecordingSentence;
            if (active is null)
            {
                return;
            }

            AppSettings settings = Settings;
            if (mode == HotkeyMode.Translation)
            {
                active.Context = active.Context with
                {
                    SelectedText = string.Empty,
                    RequestedMode = DictationMode.Translation,
                    TranslationTargetLanguage = settings.ActiveTranslationLanguage,
                };
                SetSelectionEditSession(null);

                if (active.DraftSession is { } existingDraft)
                {
                    active.DraftSession = null;
                    lock (_stateLock)
                    {
                        _isLiveCursorDraftActive = false;
                    }

                    await existingDraft.CancelAsync(cancellationToken).ConfigureAwait(false);
                }

                lock (_stateLock)
                {
                    _showShiftLanguageTip = settings.TranslationTargetLanguages.Count > 1;
                    _showLockHint = false;
                }
            }

            if (locked)
            {
                SetPhase(PipelinePhase.Recording(locked: true));
                _soundFeedback?.Play(SoundFeedbackEvent.RecordingLocked, settings.EnableInteractionSounds);
            }

            UpdateRecordingVoiceBarState(active, locked || Phase.IsLocked, settings);
            if (_showShiftLanguageTip)
            {
                StartHintRetractTimer();
            }

            SyncHotkeyInterceptionFlags();
            SyncMarkedDraftKeyGate();
        }
        finally
        {
            _recordingLifecycleLock.Release();
        }
    }

    /// <summary>
    /// Cycles to the next configured translation target language when pressing standalone <c>Shift</c>
    /// during Translation recording (visual-dictation.md Section 4). Persists the active language.
    /// </summary>
    public TranslationLanguage? CycleTranslationLanguage()
    {
        AppSettings settings = Settings;
        IReadOnlyList<TranslationLanguage> configured = TranslationCatalog.LanguagesForCodes(settings.TranslationTargetLanguages);
        if (configured.Count <= 1)
        {
            return null;
        }

        int currentIdx = 0;
        for (int i = 0; i < configured.Count; i++)
        {
            if (string.Equals(configured[i].Code, settings.ActiveTranslationLanguageCode, StringComparison.OrdinalIgnoreCase))
            {
                currentIdx = i;
                break;
            }
        }

        TranslationLanguage next = configured[(currentIdx + 1) % configured.Count];
        AppSettings updated = settings with { ActiveTranslationLanguageCode = next.Code };
        Settings = updated;

        QueuedSentence? active = SentenceQueue.ActiveRecordingSentence;
        if (active is not null && active.Context.EffectiveMode == DictationMode.Translation)
        {
            active.Context = active.Context with { TranslationTargetLanguage = next };
            UpdateRecordingVoiceBarState(active, Phase.IsLocked, updated);
        }

        TranslationLanguageCycled?.Invoke(next);
        return next;
    }

    /// <summary>
    /// Stops active microphone recording, transitions the sentence to processing, and kicks off
    /// ASR -&gt; LLM -&gt; strict-FIFO commit delivery while allowing subsequent sentences to queue.
    /// </summary>
    public async Task StopAndCommitRecordingAsync(CancellationToken cancellationToken = default)
    {
        QueuedSentence? sentence;
        AppSettings settingsSnapshot;
        bool wasStreaming;
        int streamedSampleCount;
        Guid? activeStreamId;
        bool isPracticeMode;
        float[] allSamples;
        double durationSeconds;

        await _recordingLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            sentence = SentenceQueue.ActiveRecordingSentence;
            if (sentence is null)
            {
                return;
            }

            settingsSnapshot = Settings;
            Task? pendingStreamDrain;

            lock (_stateLock)
            {
                wasStreaming = _isCurrentRecordingStreaming && _activeStreamingSessionId.HasValue;
                streamedSampleCount = _streamedSampleCount;
                activeStreamId = _activeStreamingSessionId;
                isPracticeMode = _isCurrentRecordingPracticeMode;
                pendingStreamDrain = _streamingDrainChain;
                _isCapturingRecordingAudio = false;
                _isCurrentRecordingStreaming = false;
                _streamedSampleCount = 0;
                _activeStreamingSessionId = null;
                _streamingDrainChain = null;
                _preStreamingChunks.Clear();
                _showLockHint = false;
                _showShiftLanguageTip = false;
            }

            CancelHintRetractTimer();
            if (wasStreaming)
            {
                _asrEngine.MarkReleasePending();
            }

            _soundFeedback?.Play(SoundFeedbackEvent.RecordingCommit, settingsSnapshot.EnableInteractionSounds);

            try
            {
                allSamples = await _audioRecorder.StopRecordingAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                allSamples = [];
            }

            if (pendingStreamDrain is not null)
            {
                try
                {
                    await pendingStreamDrain.ConfigureAwait(false);
                }
                catch
                {
                    // Ignore streaming drain exceptions; offline fallback handles full buffer.
                }
            }

            durationSeconds = (double)allSamples.Length / StreamingASREngine.SampleRate;
            if (allSamples.Length == 0 || durationSeconds < StreamingASREngine.MinValidAudioDurationSeconds)
            {
                if (wasStreaming && activeStreamId.HasValue)
                {
                    _asrEngine.CancelStreamingSession(activeStreamId.Value);
                }

                SentenceQueueBatchSummary? shortSummary = await SentenceQueue.DiscardSentenceAsync(sentence.SequenceId)
                    .ConfigureAwait(false);
                if (shortSummary is not null)
                {
                    ApplyBatchSummaryToUi(shortSummary, settingsSnapshot);
                }
                else
                {
                    RestorePostCancelOrEmptyUi();
                }

                return;
            }

            if (!SentenceQueue.TransitionToProcessing(sentence.SequenceId, allSamples, durationSeconds))
            {
                // Sentence was cancelled concurrently (e.g., Esc or system lock) while stopping audio.
                if (wasStreaming && activeStreamId.HasValue)
                {
                    _asrEngine.CancelStreamingSession(activeStreamId.Value);
                }

                RestorePostCancelOrEmptyUi();
                return;
            }

            sentence.DraftSession?.ArmRewriteGuard();

            lock (_stateLock)
            {
                _showSlowProcessingLabel = false;
                _isPolishingStage = false;
                _processingDisplayMode = sentence.Context.EffectiveMode;
                _processingTargetLanguageBadge = sentence.Context.EffectiveMode == DictationMode.Translation
                    ? (sentence.Context.TranslationTargetLanguage ?? settingsSnapshot.ActiveTranslationLanguage).ShortBadge
                    : null;
            }

            SetPhase(PipelinePhase.Transcribing);
            UpdateProcessingVoiceBarState(settingsSnapshot);
            StartSlowProcessingLabelTimer();
            SyncHotkeyInterceptionFlags();
            SyncMarkedDraftKeyGate();
        }
        finally
        {
            _recordingLifecycleLock.Release();
        }

        ReadOnlyMemory<float> remainingSamples = wasStreaming && streamedSampleCount < allSamples.Length
            ? allSamples.AsMemory(streamedSampleCount)
            : ReadOnlyMemory<float>.Empty;

        await ProcessQueuedSentenceAsync(
            sentence,
            remainingSamples,
            allSamples,
            durationSeconds,
            wasStreaming,
            isPracticeMode,
            settingsSnapshot).ConfigureAwait(false);
    }

    public async Task CancelActiveRecordingAsync(bool playSound = true)
    {
        await _recordingLifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            CancelActiveRecordingLocked(playSound);
        }
        finally
        {
            _recordingLifecycleLock.Release();
        }
    }

    private void CancelActiveRecordingLocked(bool playSound)
    {
        QueuedSentence? active = SentenceQueue.ActiveRecordingSentence;
        if (active is null)
        {
            return;
        }

        Guid? activeStreamId;
        lock (_stateLock)
        {
            activeStreamId = _activeStreamingSessionId;
            _isCapturingRecordingAudio = false;
            _isCurrentRecordingStreaming = false;
            _streamedSampleCount = 0;
            _activeStreamingSessionId = null;
            _streamingDrainChain = null;
            _preStreamingChunks.Clear();
            _showLockHint = false;
            _showShiftLanguageTip = false;
            _livePreviewText = string.Empty;
            _isLiveCursorDraftActive = false;
        }

        CancelHintRetractTimer();
        if (activeStreamId.HasValue)
        {
            _asrEngine.MarkReleasePending();
            _asrEngine.CancelStreamingSession(activeStreamId.Value);
        }

        _audioRecorder.CancelRecording();

        SentenceQueueEscapeResult escResult = SentenceQueue.HandleEscape();

        if (playSound)
        {
            _soundFeedback?.Play(SoundFeedbackEvent.RecordingCancel, Settings.EnableInteractionSounds);
        }

        if (escResult.CompletedBatchSummary is { } completedSummary)
        {
            ApplyBatchSummaryToUi(completedSummary, Settings);
        }
        else
        {
            RestorePostCancelOrEmptyUi();
        }
    }

    /// <summary>
    /// Routes <c>Esc</c> across all Windows states (visual-dictation.md Sections 2.3 &amp; 6):
    /// <list type="bullet">
    /// <item>Recording inside Selection-Edit follow-up -&gt; cancel only follow-up, return to card</item>
    /// <item>Recording normal/queued -&gt; cancel ONLY current sentence; earlier queued sentences finish</item>
    /// <item>Selection-Edit card open -&gt; discard rewrite</item>
    /// <item>Processing (not recording) -&gt; cancel ALL queued sentences, clear inline drafts, dismiss VoiceBar</item>
    /// </list>
    /// </summary>
    public async Task HandleEscapeAsync(CancellationToken cancellationToken = default)
    {
        await _recordingLifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (SentenceQueue.HasActiveRecording)
            {
                CancelActiveRecordingLocked(playSound: true);
                return;
            }

            if (Phase.Kind == PipelinePhaseKind.SelectionPreview && ActiveSelectionEditSession is not null)
            {
                CancelSelectionEditSession();
                return;
            }

            if (SentenceQueue.HasActiveSentences || Phase.Kind is PipelinePhaseKind.Transcribing or PipelinePhaseKind.Rewriting)
            {
                CancelSlowProcessingTimer();
                _asrEngine.CancelStreamingSession();
                SentenceQueue.HandleEscape();
                _soundFeedback?.Play(SoundFeedbackEvent.RecordingCancel, Settings.EnableInteractionSounds);
                ResetIdleUi();
            }
        }
        finally
        {
            _recordingLifecycleLock.Release();
        }
    }

    /// <summary>
    /// Routes <c>Enter</c> when Selection-Edit preview card is open (visual-dictation.md Section 2.3).
    /// </summary>
    public Task HandleEnterAsync(CancellationToken cancellationToken = default)
    {
        if (Phase.Kind == PipelinePhaseKind.SelectionPreview && ActiveSelectionEditSession is not null)
        {
            return ReplaceSelectionEditDraftAsync(cancellationToken);
        }

        return Task.CompletedTask;
    }

    #endregion

    #region Selection-Edit Multi-Turn Session Controls (Continue / Undo / Copy / Replace / Cancel)

    public async Task<bool> StartSelectionFollowUpRecordingAsync(
        bool locked = true,
        CancellationToken cancellationToken = default)
    {
        if (Phase.Kind != PipelinePhaseKind.SelectionPreview || ActiveSelectionEditSession is null)
        {
            return false;
        }

        bool started = await BeginRecordingAsync(HotkeyMode.Dictation, locked, isPracticeMode: false, cancellationToken)
            .ConfigureAwait(false);
        if (started && locked)
        {
            _hotkeyMonitor?.ForceLocked(HotkeyMode.Dictation);
        }

        return started;
    }

    public bool UndoSelectionEditTurn()
    {
        SelectionEditSession? current = ActiveSelectionEditSession;
        if (current is null || !current.CanUndo)
        {
            return false;
        }

        SelectionEditSession reverted = current.WithUndoTurn();
        SetSelectionEditSession(reverted);
        ShowSelectionEditPreviewVoiceBar(reverted);
        return true;
    }

    public async Task<bool> CopySelectionEditDraftAsync(CancellationToken cancellationToken = default)
    {
        SelectionEditSession? session = ActiveSelectionEditSession;
        if (session is null)
        {
            return false;
        }

        string finalText = session.CurrentDraft;
        float[] audioSamples = TakeSelectionAudioSamples();
        SetSelectionEditSession(null);

        _textInjector.CopyToClipboard(finalText);
        _soundFeedback?.Play(SoundFeedbackEvent.RecordingCommit, Settings.EnableInteractionSounds);

        await PersistHistoryRecordAsync(
            context: session.Context,
            mode: DictationMode.SelectionEdit,
            rawTranscript: session.CombinedInstructions,
            finalText: finalText,
            selectedText: session.OriginalSelection,
            asrMs: session.TotalAsrMs,
            llmMs: session.TotalLlmMs,
            audioDurationSeconds: session.TotalAudioDuration,
            targetLanguage: string.Empty,
            audioSamples: audioSamples,
            isPracticeMode: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        SetPhase(PipelinePhase.Copied(SentenceQueueCoordinator.SingleCopiedToast));
        SetVoiceBarState(
            new VoiceBarState
            {
                Kind = VoiceBarStateKind.Copied,
                StatusText = SentenceQueueCoordinator.SingleCopiedToast,
                HotkeyDisplay = Settings.PrimaryDictationShortcutDisplay,
                AutoDismissDuration = CopiedToastDuration,
                HoverPausesDismiss = false,
            },
            armDismissTimer: true);

        SyncHotkeyInterceptionFlags();
        return true;
    }

    public async Task<bool> ReplaceSelectionEditDraftAsync(CancellationToken cancellationToken = default)
    {
        SelectionEditSession? session = ActiveSelectionEditSession;
        if (session is null)
        {
            return false;
        }

        string finalText = session.CurrentDraft;
        float[] audioSamples = TakeSelectionAudioSamples();
        SetSelectionEditSession(null);

        bool elevatedBlocked = session.Context.IsElevatedTarget && !_systemServices.IsProcessElevated();
        bool pasted = false;

        if (elevatedBlocked)
        {
            _textInjector.CopyToClipboard(finalText);
        }
        else if (_contextCapture.IsTargetForeground(session.TargetProcessId, session.TargetWindowHandle))
        {
            pasted = await _textInjector.InjectViaPasteAsync(finalText, cancellationToken).ConfigureAwait(false);
            if (!pasted)
            {
                _textInjector.CopyToClipboard(finalText);
            }
        }
        else
        {
            _textInjector.CopyToClipboard(finalText);
        }

        _soundFeedback?.Play(SoundFeedbackEvent.RecordingCommit, Settings.EnableInteractionSounds);

        await PersistHistoryRecordAsync(
            context: session.Context,
            mode: DictationMode.SelectionEdit,
            rawTranscript: session.CombinedInstructions,
            finalText: finalText,
            selectedText: session.OriginalSelection,
            asrMs: session.TotalAsrMs,
            llmMs: session.TotalLlmMs,
            audioDurationSeconds: session.TotalAudioDuration,
            targetLanguage: string.Empty,
            audioSamples: audioSamples,
            isPracticeMode: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (elevatedBlocked)
        {
            SetPhase(PipelinePhase.AdminCopied(SentenceQueueCoordinator.AdminCopiedToast));
            SetVoiceBarState(
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.AdminWindowCopied,
                    StatusText = SentenceQueueCoordinator.AdminCopiedToast,
                    HotkeyDisplay = Settings.PrimaryDictationShortcutDisplay,
                    AutoDismissDuration = CopiedToastDuration,
                    HoverPausesDismiss = false,
                },
                armDismissTimer: true);
        }
        else if (pasted)
        {
            // Spec §5 & §7.2: On replace, card immediately fades out in 160 ms with NO "完成" text.
            SetPhase(PipelinePhase.Completed(string.Empty));
            SetVoiceBarState(
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.Done,
                    StatusText = string.Empty,
                    HotkeyDisplay = Settings.PrimaryDictationShortcutDisplay,
                    AutoDismissDuration = DoneFadeDuration,
                    HoverPausesDismiss = false,
                },
                armDismissTimer: true);
        }
        else
        {
            SetPhase(PipelinePhase.Copied(SentenceQueueCoordinator.SingleCopiedToast));
            SetVoiceBarState(
                new VoiceBarState
                {
                    Kind = VoiceBarStateKind.Copied,
                    StatusText = SentenceQueueCoordinator.SingleCopiedToast,
                    HotkeyDisplay = Settings.PrimaryDictationShortcutDisplay,
                    AutoDismissDuration = CopiedToastDuration,
                    HoverPausesDismiss = false,
                },
                armDismissTimer: true);
        }

        SyncHotkeyInterceptionFlags();
        return pasted;
    }

    public void CancelSelectionEditSession()
    {
        if (ActiveSelectionEditSession is null && Phase.Kind != PipelinePhaseKind.SelectionPreview)
        {
            return;
        }

        TakeSelectionAudioSamples();
        SetSelectionEditSession(null);
        _soundFeedback?.Play(SoundFeedbackEvent.RecordingCancel, Settings.EnableInteractionSounds);
        ResetIdleUi();
    }

    #endregion

    #region User Intervention, Hover-Pause, Sleep/Lock & Termination Safety

    /// <summary>
    /// Handles a manual keystroke or click detected while an inline marked draft is active.
    /// Commits raw text cleanly and flushes buffered FIFO keys once TSF settles.
    /// </summary>
    public async Task HandleUserIntervenedOnDraftAsync(
        ulong? bufferedGeneration = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<QueuedSentence> snapshot = SentenceQueue.GetActiveSnapshot();
        foreach (QueuedSentence item in snapshot)
        {
            if (item.DraftSession is { IsCommittingFinal: false } draft)
            {
                draft.BeginUserIntervention();
            }
        }

        try
        {
            foreach (QueuedSentence item in snapshot)
            {
                if (item.DraftSession is { } draft)
                {
                    await draft.FinishUserInterventionAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (bufferedGeneration.HasValue)
            {
                MarkedDraftKeyGate.FlushBufferedKeyEvents(
                    replay: true,
                    expectedGeneration: bufferedGeneration.Value,
                    verifyTargetFocus: true);
                _hotkeyMonitor?.FlushBufferedKeyEvents(
                    replay: true,
                    expectedGeneration: bufferedGeneration.Value,
                    verifyTargetFocus: true);
            }

            SyncMarkedDraftKeyGate();
        }
    }

    private void HandleMarkedDraftKeyBuffered(ulong generation, int targetPid, nint targetHwnd) =>
        _ = HandleUserIntervenedOnDraftAsync(bufferedGeneration: generation);

    /// <summary>
    /// Copies the polished text from the "已保留原话" toast's "复制成稿" button.
    /// </summary>
    public void CopyKeptRawFinalText()
    {
        string? text = CurrentVoiceBarState.PolishedTextForCopy ?? Phase.FinalText;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        _textInjector.CopyToClipboard(text);
        SetPhase(PipelinePhase.Copied(SentenceQueueCoordinator.SingleCopiedToast));
        SetVoiceBarState(
            new VoiceBarState
            {
                Kind = VoiceBarStateKind.Copied,
                StatusText = SentenceQueueCoordinator.SingleCopiedToast,
                HotkeyDisplay = Settings.PrimaryDictationShortcutDisplay,
                AutoDismissDuration = CopiedToastDuration,
                HoverPausesDismiss = false,
            },
            armDismissTimer: true);
    }

    /// <summary>
    /// Pauses auto-dismiss countdown when the pointer hovers over "已保留原话" or any error toast,
    /// and restarts the countdown when the pointer leaves (visual-dictation.md Section 7.3).
    /// </summary>
    public void SetVoiceBarHovered(bool hovered)
    {
        VoiceBarState state;
        lock (_stateLock)
        {
            _isVoiceBarHovered = hovered;
            state = _voiceBarState;
        }

        if (!state.HoverPausesDismiss || !state.AutoDismissDuration.HasValue)
        {
            return;
        }

        if (hovered)
        {
            CancelVoiceBarDismissTimer();
        }
        else
        {
            StartVoiceBarDismissTimer(state.AutoDismissDuration.Value);
        }
    }

    /// <summary>
    /// Sleep / lock-screen safety (visual-dictation.md Section 7.5):
    /// - Recording -&gt; cancel recording.
    /// - Processing -&gt; keep raw transcript if an inline draft exists at cursor; otherwise cancel.
    /// </summary>
    public async Task HandleSystemSleepOrLockAsync()
    {
        MarkedDraftKeyGate.FlushBufferedKeyEvents(replay: false);

        if (SentenceQueue.HasActiveRecording || Phase.Kind == PipelinePhaseKind.Recording)
        {
            _hotkeyMonitor?.ForceIdle();
            await CancelActiveRecordingAsync(playSound: false).ConfigureAwait(false);
        }

        if (SentenceQueue.HasActiveSentences || Phase.Kind is PipelinePhaseKind.Transcribing or PipelinePhaseKind.Rewriting)
        {
            IReadOnlyList<QueuedSentence> remaining = SentenceQueue.GetActiveSnapshot();
            bool hasInlineDraft = remaining.Any(static s =>
                s.DraftSession is not null
                && (s.DraftSession.HasActiveMarkedDraft || !string.IsNullOrEmpty(s.DraftSession.InsertedText)));

            if (hasInlineDraft)
            {
                foreach (QueuedSentence item in remaining)
                {
                    if (item.DraftSession is { } draft)
                    {
                        await draft.FinishUserInterventionAsync().ConfigureAwait(false);
                    }
                }
            }

            await SentenceQueue.CancelAllAsync().ConfigureAwait(false);
            ResetIdleUi();
        }
    }

    /// <summary>
    /// App exit safety (visual-dictation.md Section 7.5):
    /// commits pending 5 s soft-deletions and guarantees every active inline draft is either
    /// committed or cleared so underlined TSF composition residue is never stranded.
    /// </summary>
    public async Task PrepareForTerminationAsync()
    {
        SoftDelete.CommitPendingDeletion();
        MarkedDraftKeyGate.Reset(replayIfTargetStillFocused: false);

        IReadOnlyList<QueuedSentence> active = SentenceQueue.GetActiveSnapshot();
        foreach (QueuedSentence item in active)
        {
            if (item.DraftSession is { } draft)
            {
                bool commitCurrent = item.Status != QueuedSentenceStatus.Recording
                    && !string.IsNullOrEmpty(draft.InsertedText);
                await draft.TerminateAsync(commitCurrent).ConfigureAwait(false);
            }
        }

        await SentenceQueue.CancelAllAsync().ConfigureAwait(false);
        _asrEngine.CancelStreamingSession();
        _audioRecorder.CancelRecording();
        _editObserver?.Cancel();
        _mouseClickMonitor?.Stop();
        _hotkeyMonitor?.Stop();
        ResetIdleUi();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _audioRecorder.LevelUpdated -= HandleAudioLevelUpdated;
        _audioRecorder.AudioChunkCaptured -= HandleAudioChunkCaptured;
        _systemServices.SystemSuspendingOrLocking -= HandleSystemSuspendingOrLocking;
        if (_hotkeyMonitor is not null)
        {
            _hotkeyMonitor.MarkedDraftKeyBuffered -= HandleMarkedDraftKeyBuffered;
        }

        CancelSlowProcessingTimer();
        CancelHintRetractTimer();
        CancelVoiceBarDismissTimer();

        SoftDelete.Dispose();
        SentenceQueue.Dispose();
        MarkedDraftKeyGate.Dispose();
        if (_ownsEngines)
        {
            _asrEngine.Dispose();
        }
    }

    #endregion

    #region Internal Pipeline Execution

    private async Task ProcessQueuedSentenceAsync(
        QueuedSentence sentence,
        ReadOnlyMemory<float> remainingSamples,
        float[] allSamples,
        double durationSeconds,
        bool wasStreaming,
        bool isPracticeMode,
        AppSettings settings)
    {
        CancellationToken ct = sentence.CancellationToken;
        IReadOnlyList<DictionaryEntry> dictionarySnapshot = GetDictionarySnapshot();
        string asrContext = PromptBuilder.BuildAsrContext(dictionarySnapshot);
        string? forcedLang = string.IsNullOrWhiteSpace(settings.ForcedLanguage) ? null : settings.ForcedLanguage;

        AsrResult asr;
        try
        {
            if (wasStreaming)
            {
                asr = await _asrEngine.FinishOrFallbackToOfflineAsync(
                    remainingSamples: remainingSamples,
                    fullRecordingSamples: allSamples,
                    baseUrl: settings.LlamaBaseURL,
                    modelId: settings.AsrModelID,
                    baseContext: asrContext,
                    forcedLanguage: forcedLang,
                    normalizeAudio: !settings.EnableWhisperMode,
                    whisperMode: settings.EnableWhisperMode,
                    cancellationToken: ct).ConfigureAwait(false);
            }
            else
            {
                asr = await _asrEngine.TranscribeOfflineAsync(
                    samples: allSamples,
                    baseUrl: settings.LlamaBaseURL,
                    modelId: settings.AsrModelID,
                    context: asrContext,
                    forcedLanguage: forcedLang,
                    normalizeAudio: !settings.EnableWhisperMode,
                    whisperMode: settings.EnableWhisperMode,
                    trimSilence: true,
                    cancellationToken: ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (IsServerUnreachableException(ex))
        {
            ServerState = ServerConnectionState.Off;
            bool shouldPreserve = !isPracticeMode
                && settings.ShouldSaveHistory
                && sentence.Context.EffectiveMode != DictationMode.SelectionEdit
                && allSamples.Length > 0;

            SentenceQueueBatchSummary? offlineSummary = await SentenceQueue.MarkSentenceOfflineFailureAsync(
                sentence.SequenceId,
                shouldPreserveAudio: shouldPreserve,
                preserveAudioAsync: async (s, token) =>
                {
                    DictationRecord? saved = await PersistHistoryRecordAsync(
                        context: s.Context,
                        mode: s.Context.EffectiveMode,
                        rawTranscript: string.Empty,
                        finalText: string.Empty,
                        selectedText: s.Context.SelectedText,
                        asrMs: 0,
                        llmMs: 0,
                        audioDurationSeconds: s.AudioDurationSeconds,
                        targetLanguage: s.Context.EffectiveMode == DictationMode.Translation
                            ? (s.Context.TranslationTargetLanguage?.Code ?? string.Empty)
                            : string.Empty,
                        audioSamples: s.AudioSamples ?? [],
                        isPracticeMode: false,
                        cancellationToken: token).ConfigureAwait(false);
                    return saved is not null;
                },
                cancellationToken: CancellationToken.None).ConfigureAwait(false);

            if (offlineSummary is not null)
            {
                ApplyBatchSummaryToUi(offlineSummary, settings);
            }

            return;
        }
        catch
        {
            bool savedRecording = false;
            if (!isPracticeMode
                && settings.ShouldSaveHistory
                && sentence.Context.EffectiveMode != DictationMode.SelectionEdit
                && allSamples.Length > 0)
            {
                DictationRecord? preserved = await PersistHistoryRecordAsync(
                    context: sentence.Context,
                    mode: sentence.Context.EffectiveMode,
                    rawTranscript: string.Empty,
                    finalText: string.Empty,
                    selectedText: sentence.Context.SelectedText,
                    asrMs: 0,
                    llmMs: 0,
                    audioDurationSeconds: durationSeconds,
                    targetLanguage: sentence.Context.EffectiveMode == DictationMode.Translation
                        ? (sentence.Context.TranslationTargetLanguage?.Code ?? string.Empty)
                        : string.Empty,
                    audioSamples: allSamples,
                    isPracticeMode: false,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
                savedRecording = preserved is not null;
            }

            SentenceQueueBatchSummary? errSummary = await SentenceQueue.DiscardSentenceAsync(sentence.SequenceId)
                .ConfigureAwait(false);
            if (errSummary is { ClipboardFallbackTexts.Count: > 0 })
            {
                ApplyBatchSummaryToUi(errSummary, settings);
            }
            else if (!SentenceQueue.HasActiveSentences)
            {
                ShowGenericPipelineError(savedRecording ? "识别失败，录音已保留" : "识别失败", "models", settings);
            }

            return;
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(asr.Text))
        {
            SentenceQueueBatchSummary? emptySummary = await SentenceQueue.DiscardSentenceAsync(sentence.SequenceId)
                .ConfigureAwait(false);
            if (emptySummary is not null)
            {
                ApplyBatchSummaryToUi(emptySummary, settings);
            }
            else if (!SentenceQueue.HasActiveSentences)
            {
                RestorePostCancelOrEmptyUi();
            }

            return;
        }

        CapturedContext effectiveContext = sentence.Context;
        DictationMode mode = effectiveContext.EffectiveMode;
        string targetLangCode = mode == DictationMode.Translation
            ? (effectiveContext.TranslationTargetLanguage ?? settings.ActiveTranslationLanguage).Code
            : string.Empty;

        bool shouldRunLlm = settings.EnableLLMRewrite
            || mode == DictationMode.Translation
            || mode == DictationMode.SelectionEdit;

        if (shouldRunLlm
            && sentence.DraftSession is { } draftForRaw
            && string.IsNullOrEmpty(draftForRaw.TrackedRangeId)
            && !SentenceQueue.HasActiveRecording
            && !string.Equals(draftForRaw.InsertedText, asr.Text, StringComparison.Ordinal))
        {
            await draftForRaw.ApplyAsync(asr.Text, polishStyle: true, cancellationToken: ct).ConfigureAwait(false);
        }

        string finalText = asr.Text;
        int llmMs = 0;
        bool polishFailedOfflineFallback = false;

        if (shouldRunLlm)
        {
            lock (_stateLock)
            {
                _isPolishingStage = true;
                _processingDisplayMode = mode;
                _processingTargetLanguageBadge = mode == DictationMode.Translation
                    ? (effectiveContext.TranslationTargetLanguage ?? settings.ActiveTranslationLanguage).ShortBadge
                    : null;
            }

            if (!SentenceQueue.HasActiveRecording)
            {
                SetPhase(PipelinePhase.Rewriting);
                UpdateProcessingVoiceBarState(settings);
            }

            IReadOnlyList<SelectionEditTurn>? priorTurns = mode == DictationMode.SelectionEdit
                ? ActiveSelectionEditSession?.Turns
                : null;
            string personalStyle = settings.EnablePersonalStyleLearning ? StyleProfile.StyleSummary : string.Empty;

            try
            {
                LlmResult llm = await _llmEngine.RewriteAsync(
                    mode: mode,
                    rawTranscript: asr.Text,
                    context: effectiveContext,
                    dictionary: dictionarySnapshot,
                    baseUrl: settings.LlamaBaseURL,
                    modelId: settings.LlmModelID,
                    personalStyleSummary: personalStyle,
                    globalInstruction: settings.CustomGlobalInstruction,
                    selectionPriorTurns: priorTurns,
                    cancellationToken: ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    return;
                }

                llmMs = llm.ElapsedMs;
                if (llm.WasTruncated)
                {
                    if (mode == DictationMode.SelectionEdit)
                    {
                        SentenceQueueBatchSummary? truncSummary = await SentenceQueue.DiscardSentenceAsync(sentence.SequenceId)
                            .ConfigureAwait(false);
                        if (truncSummary is { ClipboardFallbackTexts.Count: > 0 })
                        {
                            ApplyBatchSummaryToUi(truncSummary, settings);
                        }
                        else
                        {
                            ShowGenericPipelineError("选中的内容太长，无法完整改写", null, settings);
                        }

                        return;
                    }

                    if (mode == DictationMode.Dictation
                        && (string.IsNullOrEmpty(llm.Text) || llm.Text.Length < asr.Text.Length / 2))
                    {
                        finalText = asr.Text;
                    }
                    else if (!string.IsNullOrEmpty(llm.Text))
                    {
                        finalText = llm.Text;
                    }
                }
                else if (!string.IsNullOrEmpty(llm.Text))
                {
                    finalText = llm.Text;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                bool unreachable = IsServerUnreachableException(ex);
                if (unreachable)
                {
                    ServerState = ServerConnectionState.Off;
                }

                if (mode == DictationMode.SelectionEdit)
                {
                    SentenceQueueBatchSummary? selSummary = await SentenceQueue.DiscardSentenceAsync(sentence.SequenceId)
                        .ConfigureAwait(false);
                    if (selSummary is { ClipboardFallbackTexts.Count: > 0 })
                    {
                        ApplyBatchSummaryToUi(selSummary, settings);
                    }
                    else
                    {
                        ShowGenericPipelineError(
                            unreachable ? SentenceQueueCoordinator.AsrOfflineUnsavedToast : "改写失败",
                            "models",
                            settings);
                    }

                    return;
                }

                if (mode == DictationMode.Translation)
                {
                    await PersistHistoryRecordAsync(
                        context: effectiveContext,
                        mode: DictationMode.Translation,
                        rawTranscript: asr.Text,
                        finalText: asr.Text,
                        selectedText: effectiveContext.SelectedText,
                        asrMs: asr.TailElapsedMs,
                        llmMs: 0,
                        audioDurationSeconds: durationSeconds,
                        targetLanguage: targetLangCode,
                        audioSamples: allSamples,
                        isPracticeMode: isPracticeMode,
                        cancellationToken: CancellationToken.None).ConfigureAwait(false);

                    SentenceQueueBatchSummary? transSummary = await SentenceQueue.DiscardSentenceAsync(sentence.SequenceId)
                        .ConfigureAwait(false);
                    if (transSummary is { ClipboardFallbackTexts.Count: > 0 })
                    {
                        ApplyBatchSummaryToUi(transSummary, settings);
                    }
                    else
                    {
                        ShowGenericPipelineError(
                            unreachable ? SentenceQueueCoordinator.AsrOfflineUnsavedToast : "翻译失败",
                            "models",
                            settings);
                    }

                    return;
                }

                // Dictation fallback: write raw transcript and report llama.cpp error toast (Flow12).
                finalText = asr.Text;
                polishFailedOfflineFallback = unreachable;
            }
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        // Selection-Edit enters interactive multi-turn preview card (never auto-dismisses).
        if (mode == DictationMode.SelectionEdit)
        {
            await SentenceQueue.DiscardSentenceAsync(sentence.SequenceId).ConfigureAwait(false);
            CancelSlowProcessingTimer();

            SelectionEditTurn turn = SelectionEditTurn.Create(
                instruction: asr.Text,
                result: finalText,
                asrMs: asr.TailElapsedMs,
                llmMs: llmMs,
                audioDurationSeconds: durationSeconds);

            SelectionEditSession updatedSession = ActiveSelectionEditSession is { } existing
                ? existing.WithAddedTurn(turn)
                : new SelectionEditSession(
                    TargetProcessId: effectiveContext.TargetProcessId,
                    Context: effectiveContext,
                    OriginalSelection: effectiveContext.SelectedText,
                    Turns: [turn],
                    TargetWindowHandle: effectiveContext.TargetWindowHandle);

            lock (_stateLock)
            {
                _selectionAudioSamples = allSamples;
            }

            SetSelectionEditSession(updatedSession);
            SetPhase(PipelinePhase.SelectionPreview);
            ShowSelectionEditPreviewVoiceBar(updatedSession);
            SyncHotkeyInterceptionFlags();
            return;
        }

        // Dictation & Translation commit strictly in FIFO order via SentenceQueueCoordinator.
        SentenceQueueBatchSummary? summary = await SentenceQueue.CompleteSentenceProcessingAsync(
            sequenceId: sentence.SequenceId,
            rawTranscript: asr.Text,
            finalText: finalText,
            deliverAsync: (item, token) => DeliverSentenceAsync(item, isPracticeMode, settings, token),
            asrMs: asr.TailElapsedMs,
            llmMs: llmMs,
            polishFailedOfflineFallback: polishFailedOfflineFallback,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);

        if (summary is not null)
        {
            ApplyBatchSummaryToUi(summary, settings);
        }
        else if (!SentenceQueue.HasActiveRecording && SentenceQueue.HasActiveSentences)
        {
            UpdateProcessingVoiceBarState(settings);
        }

        SyncHotkeyInterceptionFlags();
        SyncMarkedDraftKeyGate();
    }

    private async Task<SentenceDeliveryOutcome> DeliverSentenceAsync(
        QueuedSentence sentence,
        bool isPracticeMode,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        CapturedContext context = sentence.Context;
        string finalText = sentence.FinalText;
        SentenceDeliveryOutcome outcome;

        if (context.IsElevatedTarget && !_systemServices.IsProcessElevated())
        {
            if (sentence.DraftSession is { } elevatedDraft)
            {
                await elevatedDraft.CancelAsync(cancellationToken).ConfigureAwait(false);
            }

            outcome = SentenceDeliveryOutcome.AdminCopiedToClipboard;
        }
        else if (sentence.DraftSession is { } draft)
        {
            bool committedInPlace = await draft.CommitOrReplaceTrackedAsync(finalText, cancellationToken)
                .ConfigureAwait(false);

            bool isFrontmost = _contextCapture.IsTargetForeground(context.TargetProcessId, context.TargetWindowHandle);
            LiveDraftCommitOutcome commitOutcome = LiveDraftSession.ResolveCommitOutcome(
                committedInPlace: committedInPlace,
                hasUserIntervened: draft.HasUserIntervened,
                hadInsertedDraft: !string.IsNullOrEmpty(draft.InsertedText),
                isTargetFrontmost: isFrontmost);

            switch (commitOutcome)
            {
                case LiveDraftCommitOutcome.CommittedInPlace:
                    outcome = SentenceDeliveryOutcome.CommittedInPlace;
                    break;

                case LiveDraftCommitOutcome.SkippedByUser:
                    outcome = SentenceDeliveryOutcome.SkippedByUser;
                    break;

                case LiveDraftCommitOutcome.FallbackToPaste:
                    bool pasted = await _textInjector.InjectViaPasteAsync(finalText, cancellationToken).ConfigureAwait(false);
                    outcome = pasted
                        ? SentenceDeliveryOutcome.Pasted
                        : SentenceDeliveryOutcome.FocusLostCopiedToClipboard;
                    break;

                default:
                    outcome = SentenceDeliveryOutcome.FocusLostCopiedToClipboard;
                    break;
            }
        }
        else
        {
            bool isFrontmost = _contextCapture.IsTargetForeground(context.TargetProcessId, context.TargetWindowHandle);
            if (isFrontmost)
            {
                bool pasted = await _textInjector.InjectViaPasteAsync(finalText, cancellationToken).ConfigureAwait(false);
                outcome = pasted
                    ? SentenceDeliveryOutcome.Pasted
                    : SentenceDeliveryOutcome.FocusLostCopiedToClipboard;
            }
            else
            {
                outcome = SentenceDeliveryOutcome.FocusLostCopiedToClipboard;
            }
        }

        string targetLangCode = context.EffectiveMode == DictationMode.Translation
            ? (context.TranslationTargetLanguage ?? settings.ActiveTranslationLanguage).Code
            : string.Empty;

        await PersistHistoryRecordAsync(
            context: context,
            mode: context.EffectiveMode,
            rawTranscript: sentence.RawTranscript,
            finalText: finalText,
            selectedText: context.SelectedText,
            asrMs: sentence.AsrMs,
            llmMs: sentence.LlmMs,
            audioDurationSeconds: sentence.AudioDurationSeconds,
            targetLanguage: targetLangCode,
            audioSamples: sentence.AudioSamples ?? [],
            isPracticeMode: isPracticeMode,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);

        bool deliveredCleanly = outcome is SentenceDeliveryOutcome.CommittedInPlace or SentenceDeliveryOutcome.Pasted;
        if (deliveredCleanly
            && !isPracticeMode
            && !sentence.PolishFailedOfflineFallback
            && context.EffectiveMode == DictationMode.Dictation
            && !context.IsFloatingOverlay
            && !settings.IncognitoMode
            && settings.EnableAutoDictionaryLearning
            && !FocusGuardPolicy.ShouldSkipAutoDictionaryLearning(context)
            && _editObserver is not null)
        {
            _editObserver.ScheduleObservation(
                targetProcessId: context.TargetProcessId,
                bundleId: context.BundleId,
                insertedText: finalText,
                onLearned: HandleAutoLearnedCorrections);
        }

        return outcome;
    }

    private async Task PinPriorSentenceDraftForQueueingAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<QueuedSentence> snapshot = SentenceQueue.GetActiveSnapshot();
        foreach (QueuedSentence prior in snapshot)
        {
            if (prior.Status is not (QueuedSentenceStatus.Processing or QueuedSentenceStatus.ReadyToCommit)
                || prior.DraftSession is not { TrackedRangeId: null } priorDraft)
            {
                continue;
            }

            if (priorDraft.HasActiveMarkedDraft)
            {
                string raw = !string.IsNullOrEmpty(priorDraft.InsertedText) ? priorDraft.InsertedText : prior.RawTranscript;
                if (!string.IsNullOrEmpty(raw))
                {
                    string trackId = $"track-{prior.SequenceId}";
                    bool pinned = await priorDraft.TrackCommitForQueueAsync(trackId, raw, cancellationToken)
                        .ConfigureAwait(false);
                    if (pinned)
                    {
                        prior.TrackId = trackId;
                        continue;
                    }
                }
            }

            // Prior sentence has no active tracked composition yet: detach and close its TSF draft
            // session so its late ASR completion cannot hijack the next queued sentence's live draft.
            prior.DraftSession = null;
            await priorDraft.CancelAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void ApplyBatchSummaryToUi(SentenceQueueBatchSummary summary, AppSettings settings)
    {
        CancelSlowProcessingTimer();
        string hotkey = settings.PrimaryDictationShortcutDisplay;

        switch (summary.SuggestedVoiceBarKind)
        {
            case VoiceBarStateKind.Done:
                SetPhase(PipelinePhase.Completed(string.Empty));
                SetVoiceBarState(
                    new VoiceBarState
                    {
                        Kind = VoiceBarStateKind.Done,
                        StatusText = string.Empty,
                        HotkeyDisplay = hotkey,
                        AutoDismissDuration = DoneFadeDuration,
                        HoverPausesDismiss = false,
                    },
                    armDismissTimer: true);
                break;

            case VoiceBarStateKind.Copied:
            {
                string text = summary.VoiceBarToast ?? SentenceQueueCoordinator.SingleCopiedToast;
                SetPhase(PipelinePhase.Copied(text));
                SetVoiceBarState(
                    new VoiceBarState
                    {
                        Kind = VoiceBarStateKind.Copied,
                        StatusText = text,
                        HotkeyDisplay = hotkey,
                        AutoDismissDuration = CopiedToastDuration,
                        HoverPausesDismiss = false,
                    },
                    armDismissTimer: true);
                break;
            }

            case VoiceBarStateKind.AdminWindowCopied:
                SetPhase(PipelinePhase.AdminCopied(SentenceQueueCoordinator.AdminCopiedToast));
                SetVoiceBarState(
                    new VoiceBarState
                    {
                        Kind = VoiceBarStateKind.AdminWindowCopied,
                        StatusText = SentenceQueueCoordinator.AdminCopiedToast,
                        HotkeyDisplay = hotkey,
                        AutoDismissDuration = CopiedToastDuration,
                        HoverPausesDismiss = false,
                    },
                    armDismissTimer: true);
                break;

            case VoiceBarStateKind.KeptRaw:
            {
                string polished = summary.KeptRawFinalText ?? string.Empty;
                SetPhase(PipelinePhase.KeptRaw(polished));
                SetVoiceBarState(
                    new VoiceBarState
                    {
                        Kind = VoiceBarStateKind.KeptRaw,
                        StatusText = SentenceQueueCoordinator.KeptRawToast,
                        ActionButtonText = "复制成稿",
                        PolishedTextForCopy = polished,
                        HotkeyDisplay = hotkey,
                        AutoDismissDuration = KeptRawToastDuration,
                        HoverPausesDismiss = true,
                    },
                    armDismissTimer: true);
                break;
            }

            case VoiceBarStateKind.ErrorServerUnreachable:
            {
                string msg = summary.VoiceBarToast ?? SentenceQueueCoordinator.AsrOfflineUnsavedToast;
                _soundFeedback?.Play(SoundFeedbackEvent.Error, settings.EnableInteractionSounds);
                SetPhase(PipelinePhase.Error(msg, "models"));
                SetVoiceBarState(
                    new VoiceBarState
                    {
                        Kind = VoiceBarStateKind.ErrorServerUnreachable,
                        StatusText = msg,
                        ActionButtonText = "打开设置",
                        ActionTargetSettingsPane = "models",
                        HotkeyDisplay = hotkey,
                        AutoDismissDuration = ErrorToastDuration,
                        HoverPausesDismiss = true,
                    },
                    armDismissTimer: true);
                break;
            }

            default:
                ResetIdleUi();
                break;
        }
    }

    private void ShowGenericPipelineError(string message, string? fixPane, AppSettings settings)
    {
        CancelSlowProcessingTimer();
        _soundFeedback?.Play(SoundFeedbackEvent.Error, settings.EnableInteractionSounds);
        SetPhase(PipelinePhase.Error(message, fixPane));
        SetVoiceBarState(
            new VoiceBarState
            {
                Kind = VoiceBarStateKind.ErrorServerUnreachable,
                StatusText = message,
                ActionButtonText = fixPane is not null ? "打开设置" : null,
                ActionTargetSettingsPane = fixPane,
                HotkeyDisplay = settings.PrimaryDictationShortcutDisplay,
                AutoDismissDuration = ErrorToastDuration,
                HoverPausesDismiss = true,
            },
            armDismissTimer: true);
    }

    private async Task<DictationRecord?> PersistHistoryRecordAsync(
        CapturedContext context,
        DictationMode mode,
        string rawTranscript,
        string finalText,
        string selectedText,
        int asrMs,
        int llmMs,
        double audioDurationSeconds,
        string targetLanguage,
        float[] audioSamples,
        bool isPracticeMode,
        CancellationToken cancellationToken)
    {
        AppSettings settings = Settings;
        if (isPracticeMode || !settings.ShouldSaveHistory || _database is null)
        {
            return null;
        }

        ulong expectedEpoch = _database.CurrentHistoryClearEpoch();
        string audioFilename = string.Empty;

        if (audioSamples.Length > 0 && _audioArchive is not null)
        {
            long maxBytes = Math.Max(AppSettings.MinAudioArchiveMaxMB, settings.AudioArchiveMaxMB) * 1024L * 1024L;
            try
            {
                AudioArchiveSaveResult saved = await _audioArchive.SaveAndEnforceBudgetAsync(
                    audioSamples,
                    StreamingASREngine.SampleRate,
                    maxBytes,
                    cancellationToken).ConfigureAwait(false);
                audioFilename = saved.Filename;
                if (saved.EvictedFilenames.Count > 0)
                {
                    await _database.ClearAudioFileReferencesAsync(saved.EvictedFilenames, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch
            {
                // Preserve transcript record even if audio archival fails.
            }
        }

        // Never insert a blank zombie record when audio preservation failed (e.g. missing archive or I/O error).
        if (string.IsNullOrEmpty(rawTranscript)
            && string.IsNullOrEmpty(finalText)
            && string.IsNullOrEmpty(audioFilename))
        {
            return null;
        }

        DictationRecord? record = await _database.AppendHistoryIfCurrentAsync(
            appName: context.AppName,
            bundleId: context.BundleId,
            mode: mode,
            rawTranscript: rawTranscript,
            finalText: finalText,
            selectedText: selectedText,
            asrMs: asrMs,
            llmMs: llmMs,
            audioDurationSeconds: audioDurationSeconds,
            expectedClearEpoch: expectedEpoch,
            audioFile: audioFilename,
            targetLanguage: targetLanguage,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (record is null)
        {
            if (!string.IsNullOrEmpty(audioFilename))
            {
                _audioArchive?.Delete(audioFilename);
            }

            return null;
        }

        HistoryRecordSaved?.Invoke(record);

        // Enforce configured history retention policy periodically (at most once per hour),
        // matching macOS AppState.persistHistoryRecord.
        if (settings.HistoryRetention.GetCutoffDate() is { } retentionCutoff)
        {
            DateTimeOffset nowUtc = _timeProvider.GetUtcNow();
            bool shouldPrune;
            lock (_stateLock)
            {
                shouldPrune = (nowUtc - _lastHistoryPruneUtc) >= TimeSpan.FromHours(1);
                if (shouldPrune)
                {
                    _lastHistoryPruneUtc = nowUtc;
                }
            }

            if (shouldPrune)
            {
                try
                {
                    IReadOnlyList<string> prunedAudioFiles = await _database
                        .PruneHistoryAsync(retentionCutoff, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (_audioArchive is not null)
                    {
                        foreach (string expiredFile in prunedAudioFiles)
                        {
                            _audioArchive.Delete(expiredFile);
                        }
                    }
                }
                catch
                {
                    // Best-effort retention pruning; never fail the saved dictation record.
                }
            }
        }

        return record;
    }

    private void HandleAutoLearnedCorrections(IReadOnlyList<LearnedCorrection> corrections)
    {
        if (corrections.Count == 0)
        {
            return;
        }

        AppSettings settings = Settings;
        if (settings.IncognitoMode || !settings.EnableAutoDictionaryLearning)
        {
            return;
        }

        List<LearnedCorrection> newlyLearned = [];
        HashSet<(string Spoken, string Written)> existingKeys = new(TupleIgnoreCaseComparer.Instance);

        if (_database is not null)
        {
            try
            {
                foreach (DictionaryEntry entry in _database.ListDictionaryEntries())
                {
                    existingKeys.Add((entry.SpokenForm.Trim(), entry.WrittenForm.Trim()));
                }
            }
            catch
            {
                // Proceed with in-batch deduplication if listing fails.
            }
        }

        foreach (LearnedCorrection c in corrections)
        {
            string spoken = c.SpokenForm.Trim();
            string written = c.WrittenForm.Trim();
            if (string.IsNullOrEmpty(written) || !existingKeys.Add((spoken, written)))
            {
                continue;
            }

            if (_database is not null)
            {
                try
                {
                    _database.AddDictionaryEntry(
                        spokenForm: spoken,
                        writtenForm: written,
                        notes: string.Empty,
                        source: DictionaryEntrySource.AutoLearned);
                    newlyLearned.Add(c);
                }
                catch
                {
                    // Ignore store errors on best-effort learning.
                }
            }
            else
            {
                newlyLearned.Add(c);
            }
        }

        if (newlyLearned.Count > 0)
        {
            AutoCorrectionsLearned?.Invoke(newlyLearned);
        }
    }

    private sealed class TupleIgnoreCaseComparer : IEqualityComparer<(string Spoken, string Written)>
    {
        public static readonly TupleIgnoreCaseComparer Instance = new();

        public bool Equals((string Spoken, string Written) x, (string Spoken, string Written) y) =>
            string.Equals(x.Spoken, y.Spoken, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Written, y.Written, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Spoken, string Written) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Spoken),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Written));
    }

    private void HandleAudioLevelUpdated(float level)
    {
        QueuedSentence? active = SentenceQueue.ActiveRecordingSentence;
        if (active is null)
        {
            return;
        }

        AppSettings settings = Settings;
        float scaled = settings.EnableWhisperMode
            ? Math.Max(WhisperWaveformMinNormalized, Math.Clamp(level, 0.0f, 1.0f) * WhisperWaveformScale)
            : Math.Clamp(level, 0.08f, 1.0f);

        lock (_stateLock)
        {
            Array.Copy(_waveformLevels, 1, _waveformLevels, 0, VoiceBarWaveformBarCount - 1);
            _waveformLevels[^1] = scaled;
        }

        UpdateRecordingVoiceBarState(active, Phase.IsLocked, settings);
    }

    private void HandleAudioChunkCaptured(ReadOnlyMemory<float> chunk)
    {
        if (chunk.IsEmpty)
        {
            return;
        }

        float[] copy = chunk.ToArray();
        lock (_stateLock)
        {
            if (!_isCapturingRecordingAudio || !_isCurrentRecordingStreaming)
            {
                return;
            }

            if (_activeStreamingSessionId is { } sid && SentenceQueue.ActiveRecordingSentence is { } active)
            {
                EnqueueStreamingChunkLocked(active, sid, copy);
            }
            else
            {
                // Buffer opening audio captured before BeginStreamingSessionAsync completes so
                // sample 0..K-1 is streamed in exact FIFO order and _streamedSampleCount stays exact.
                _preStreamingChunks.Add(copy);
            }
        }
    }

    private void EnqueueStreamingChunkLocked(QueuedSentence active, Guid streamSessionId, float[] copy)
    {
        _streamedSampleCount += copy.Length;
        Task previous = _streamingDrainChain ?? Task.CompletedTask;
        _streamingDrainChain = previous.ContinueWith(
            _ => FeedStreamingChunkAsync(active, streamSessionId, copy),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default).Unwrap();
    }

    private async Task FeedStreamingChunkAsync(QueuedSentence sentence, Guid streamSessionId, float[] chunk)
    {
        CancellationToken ct = sentence.CancellationToken;
        if (sentence.Status != QueuedSentenceStatus.Recording || ct.IsCancellationRequested)
        {
            return;
        }

        try
        {
            StreamingProgressUpdate? update = await _asrEngine.ProcessStreamingSamplesAsync(
                chunk,
                allowInterim: true,
                cancellationToken: ct).ConfigureAwait(false);

            if (update is null || !update.TranscriptChanged || string.IsNullOrEmpty(update.FullLiveTranscript))
            {
                return;
            }

            lock (_stateLock)
            {
                _livePreviewText = update.FullLiveTranscript;
            }

            if (sentence.DraftSession is { } draft && sentence.Status == QueuedSentenceStatus.Recording)
            {
                bool applied = await draft.ApplyAsync(update.FullLiveTranscript, polishStyle: false, ct)
                    .ConfigureAwait(false);
                lock (_stateLock)
                {
                    _isLiveCursorDraftActive = applied || draft.IsImeAvailable;
                }
            }

            UpdateRecordingVoiceBarState(sentence, Phase.IsLocked, Settings);
        }
        catch (OperationCanceledException)
        {
            // Expected on cancel or release.
        }
        catch
        {
            // Disable streaming on transient error and cancel/dispose the engine's IVadSession so
            // subsequent recordings are never permanently stuck with HasActiveStreamingSession == true.
            lock (_stateLock)
            {
                if (_activeStreamingSessionId == streamSessionId)
                {
                    _isCurrentRecordingStreaming = false;
                    _activeStreamingSessionId = null;
                }
            }

            _asrEngine.CancelStreamingSession(streamSessionId);
        }
    }

    private void HandleSystemSuspendingOrLocking() =>
        _ = HandleSystemSleepOrLockAsync();

    #endregion

    #region VoiceBar State Builders & Timers

    private void UpdateRecordingVoiceBarState(QueuedSentence sentence, bool locked, AppSettings settings)
    {
        DictationMode mode = sentence.Context.EffectiveMode;
        string hotkey = settings.PrimaryDictationShortcutDisplay;
        bool whisper = settings.EnableWhisperMode;

        float[] levels;
        string preview;
        bool liveDraftActive;
        bool showLockHint;
        bool showShiftTip;
        lock (_stateLock)
        {
            levels = [.. _waveformLevels];
            preview = _livePreviewText;
            liveDraftActive = _isLiveCursorDraftActive;
            showLockHint = _showLockHint;
            showShiftTip = _showShiftLanguageTip;
        }

        string truncatedDraft = VoiceBarState.TruncateDraftTail(preview);
        VoiceBarStateKind kind;
        string statusText = string.Empty;
        string? langBadge = null;

        if (mode == DictationMode.Translation)
        {
            kind = VoiceBarStateKind.TranslationRecording;
            langBadge = (sentence.Context.TranslationTargetLanguage ?? settings.ActiveTranslationLanguage).ShortBadge;
        }
        else if (mode == DictationMode.SelectionEdit)
        {
            kind = VoiceBarStateKind.SelectionEditRecording;
            statusText = whisper ? "改写 · 轻声" : "改写";
        }
        else if (locked)
        {
            kind = VoiceBarStateKind.LockedRecording;
            if (showLockHint)
            {
                statusText = ShortcutBinding.FormatInChineseSentence("再按", hotkey, "结束");
            }
            else if (whisper)
            {
                statusText = "轻声";
            }
        }
        else if (whisper)
        {
            kind = VoiceBarStateKind.WhisperRecording;
            statusText = "轻声";
        }
        else if (!liveDraftActive && !string.IsNullOrEmpty(truncatedDraft))
        {
            kind = VoiceBarStateKind.FallbackDraftRecording;
        }
        else
        {
            kind = VoiceBarStateKind.Recording;
        }

        SetVoiceBarState(new VoiceBarState
        {
            Kind = kind,
            Mode = mode,
            IsLocked = locked,
            IsWhisper = whisper,
            ShowLockHint = showLockHint && locked && mode == DictationMode.Dictation,
            ShowShiftLanguageTip = showShiftTip && mode == DictationMode.Translation,
            DraftText = liveDraftActive && mode == DictationMode.Dictation ? string.Empty : truncatedDraft,
            StatusText = statusText,
            TargetLanguageBadge = langBadge,
            HotkeyDisplay = hotkey,
            ActivationMode = settings.HotkeyActivationMode,
            QueuedSentenceCount = SentenceQueue.QueuedProcessingCount,
            WaveformLevels = levels,
        });
    }

    private void UpdateProcessingVoiceBarState(AppSettings settings)
    {
        bool showSlowLabel;
        bool isPolishing;
        DictationMode mode;
        string? langBadge;
        lock (_stateLock)
        {
            showSlowLabel = _showSlowProcessingLabel;
            isPolishing = _isPolishingStage;
            mode = _processingDisplayMode;
            langBadge = _processingTargetLanguageBadge;
        }

        string slowLabel = string.Empty;
        if (showSlowLabel)
        {
            slowLabel = !isPolishing
                ? "识别中"
                : mode switch
                {
                    DictationMode.Translation => "翻译中",
                    DictationMode.SelectionEdit => "改写中",
                    _ => "润色中",
                };
        }

        SetVoiceBarState(new VoiceBarState
        {
            Kind = VoiceBarStateKind.Processing,
            Mode = mode,
            IsPolishingStage = isPolishing,
            ShowSlowProcessingLabel = showSlowLabel,
            StatusText = slowLabel,
            TargetLanguageBadge = mode == DictationMode.Translation ? langBadge : null,
            HotkeyDisplay = settings.PrimaryDictationShortcutDisplay,
            ActivationMode = settings.HotkeyActivationMode,
            QueuedSentenceCount = SentenceQueue.QueuedProcessingCount,
        });
    }

    private void ShowSelectionEditPreviewVoiceBar(SelectionEditSession session)
    {
        AppSettings settings = Settings;
        SetVoiceBarState(new VoiceBarState
        {
            Kind = VoiceBarStateKind.SelectionEditPreview,
            Mode = DictationMode.SelectionEdit,
            HotkeyDisplay = settings.PrimaryDictationShortcutDisplay,
            ActivationMode = settings.HotkeyActivationMode,
            SelectionEditInstructions = session.RecentCardInstructions,
            SelectionEditResult = session.CurrentDraft,
            CanUndoSelectionEdit = session.CanUndo,
            AutoDismissDuration = null,
            HoverPausesDismiss = false,
        });
    }

    private void StartSlowProcessingLabelTimer()
    {
        ulong gen;
        lock (_stateLock)
        {
            _slowProcessingTimer?.Dispose();
            if (_disposed)
            {
                return;
            }

            gen = ++_slowProcessingGeneration;
            _slowProcessingTimer = _timeProvider.CreateTimer(
                static state =>
                {
                    (DictationPipelineCoordinator self, ulong expectedGen) = ((DictationPipelineCoordinator, ulong))state!;
                    self.OnSlowProcessingTimerElapsed(expectedGen);
                },
                (this, gen),
                SlowProcessingLabelDelay,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void OnSlowProcessingTimerElapsed(ulong expectedGen)
    {
        bool shouldUpdate;
        lock (_stateLock)
        {
            if (_disposed || _slowProcessingGeneration != expectedGen)
            {
                return;
            }

            _slowProcessingTimer?.Dispose();
            _slowProcessingTimer = null;
            shouldUpdate = _phase.Kind is PipelinePhaseKind.Transcribing or PipelinePhaseKind.Rewriting;
            if (shouldUpdate)
            {
                _showSlowProcessingLabel = true;
            }
        }

        if (shouldUpdate && !SentenceQueue.HasActiveRecording)
        {
            UpdateProcessingVoiceBarState(Settings);
        }
    }

    private void CancelSlowProcessingTimer()
    {
        lock (_stateLock)
        {
            _slowProcessingGeneration++;
            _slowProcessingTimer?.Dispose();
            _slowProcessingTimer = null;
            _showSlowProcessingLabel = false;
        }
    }

    private void StartHintRetractTimer()
    {
        lock (_stateLock)
        {
            _hintRetractTimer?.Dispose();
            if (_disposed)
            {
                return;
            }

            ulong gen = ++_hintRetractGeneration;
            _hintRetractTimer = _timeProvider.CreateTimer(
                static state =>
                {
                    (DictationPipelineCoordinator self, ulong expectedGen) = ((DictationPipelineCoordinator, ulong))state!;
                    self.OnHintRetractTimerElapsed(expectedGen);
                },
                (this, gen),
                LockAndLangTipDuration,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void OnHintRetractTimerElapsed(ulong expectedGen)
    {
        bool shouldRefresh;
        lock (_stateLock)
        {
            if (_disposed || _hintRetractGeneration != expectedGen)
            {
                return;
            }

            _hintRetractTimer?.Dispose();
            _hintRetractTimer = null;
            shouldRefresh = _showLockHint || _showShiftLanguageTip;
            _showLockHint = false;
            _showShiftLanguageTip = false;
        }

        if (shouldRefresh && SentenceQueue.ActiveRecordingSentence is { } active)
        {
            UpdateRecordingVoiceBarState(active, Phase.IsLocked, Settings);
        }
    }

    private void CancelHintRetractTimer()
    {
        lock (_stateLock)
        {
            _hintRetractGeneration++;
            _hintRetractTimer?.Dispose();
            _hintRetractTimer = null;
        }
    }

    private void StartVoiceBarDismissTimer(TimeSpan duration)
    {
        lock (_stateLock)
        {
            _voiceBarDismissTimer?.Dispose();
            if (_disposed)
            {
                return;
            }

            if (_isVoiceBarHovered && _voiceBarState.HoverPausesDismiss)
            {
                return;
            }

            ulong gen = ++_voiceBarDismissGeneration;
            _voiceBarDismissTimer = _timeProvider.CreateTimer(
                static state =>
                {
                    (DictationPipelineCoordinator self, ulong expectedGen) = ((DictationPipelineCoordinator, ulong))state!;
                    self.OnVoiceBarDismissTimerElapsed(expectedGen);
                },
                (this, gen),
                duration,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void OnVoiceBarDismissTimerElapsed(ulong expectedGen)
    {
        bool shouldHide;
        lock (_stateLock)
        {
            if (_disposed || _voiceBarDismissGeneration != expectedGen)
            {
                return;
            }

            _voiceBarDismissTimer?.Dispose();
            _voiceBarDismissTimer = null;
            shouldHide = !_phase.IsBusy && _phase.Kind != PipelinePhaseKind.SelectionPreview;
        }

        if (shouldHide)
        {
            ResetIdleUi();
        }
    }

    private void CancelVoiceBarDismissTimer()
    {
        lock (_stateLock)
        {
            _voiceBarDismissGeneration++;
            _voiceBarDismissTimer?.Dispose();
            _voiceBarDismissTimer = null;
        }
    }

    private void RestorePostCancelOrEmptyUi()
    {
        if (ActiveSelectionEditSession is { } editSession)
        {
            SetPhase(PipelinePhase.SelectionPreview);
            ShowSelectionEditPreviewVoiceBar(editSession);
        }
        else if (SentenceQueue.HasActiveSentences)
        {
            SetPhase(PipelinePhase.Transcribing);
            UpdateProcessingVoiceBarState(Settings);
        }
        else
        {
            ResetIdleUi();
        }

        SyncHotkeyInterceptionFlags();
        SyncMarkedDraftKeyGate();
    }

    private void ResetIdleUi()
    {
        CancelSlowProcessingTimer();
        CancelHintRetractTimer();
        CancelVoiceBarDismissTimer();

        lock (_stateLock)
        {
            _isVoiceBarHovered = false;
            _livePreviewText = string.Empty;
            _isLiveCursorDraftActive = false;
            _showLockHint = false;
            _showShiftLanguageTip = false;
        }

        SetPhase(PipelinePhase.Idle);
        SetVoiceBarState(VoiceBarState.Hidden);
        SyncHotkeyInterceptionFlags();
        SyncMarkedDraftKeyGate();
    }

    private void SetPhase(PipelinePhase next)
    {
        bool changed;
        lock (_stateLock)
        {
            changed = !Equals(_phase, next);
            _phase = next;
        }

        if (changed)
        {
            PhaseChanged?.Invoke(next);
        }
    }

    private void SetVoiceBarState(VoiceBarState next, bool armDismissTimer = false)
    {
        lock (_stateLock)
        {
            _voiceBarState = next;
        }

        if (armDismissTimer && next.AutoDismissDuration.HasValue)
        {
            StartVoiceBarDismissTimer(next.AutoDismissDuration.Value);
        }

        VoiceBarStateChanged?.Invoke(next);
    }

    private void SetSelectionEditSession(SelectionEditSession? session)
    {
        lock (_stateLock)
        {
            _selectionEditSession = session;
        }

        SelectionEditSessionChanged?.Invoke(session);
    }

    private float[] TakeSelectionAudioSamples()
    {
        lock (_stateLock)
        {
            float[] samples = _selectionAudioSamples;
            _selectionAudioSamples = [];
            return samples;
        }
    }

    private void SyncHotkeyInterceptionFlags()
    {
        if (_hotkeyMonitor is null)
        {
            return;
        }

        PipelinePhaseKind kind = Phase.Kind;
        bool hasQueued = SentenceQueue.HasActiveSentences;
        QueuedSentence? activeRec = SentenceQueue.ActiveRecordingSentence;
        bool isRecordingTranslation = activeRec is not null && activeRec.Context.EffectiveMode == DictationMode.Translation;

        _hotkeyMonitor.ShouldInterceptEscape = MultiModeHotkeyStateMachine.ShouldInterceptEscape(kind, hasQueued);
        _hotkeyMonitor.ShouldInterceptEnter = MultiModeHotkeyStateMachine.ShouldInterceptEnter(kind);
        _hotkeyMonitor.ShouldInterceptStandaloneShift = isRecordingTranslation
            && Settings.TranslationTargetLanguages.Count > 1;
    }

    private void SyncMarkedDraftKeyGate()
    {
        IReadOnlyList<QueuedSentence> snapshot = SentenceQueue.GetActiveSnapshot();
        LiveDraftSession? armed = snapshot
            .Select(static s => s.DraftSession)
            .LastOrDefault(static d => d is { HasActiveMarkedDraft: true });

        bool isArmed = armed is not null;
        int targetPid = armed?.TargetProcessId ?? 0;
        nint targetHwnd = armed?.TargetWindowHandle ?? 0;

        MarkedDraftKeyGate.SetArmed(isArmed, targetPid, targetHwnd);
        _hotkeyMonitor?.SetMarkedDraftKeyGateArmed(isArmed, targetPid, targetHwnd);
    }

    private IReadOnlyList<DictionaryEntry> GetDictionarySnapshot()
    {
        if (DictionaryEntries.Count > 0 || _database is null)
        {
            return DictionaryEntries;
        }

        try
        {
            return _database.ListDictionaryEntries();
        }
        catch
        {
            return DictionaryEntries;
        }
    }

    private IReadOnlyList<AppStyleRule> GetStyleRulesSnapshot()
    {
        if (AppStyleRules.Count > 0 || _database is null)
        {
            return AppStyleRules;
        }

        try
        {
            return _database.ListAppStyleRules();
        }
        catch
        {
            return AppStyleRules;
        }
    }

    private static bool IsServerUnreachableException(Exception ex)
    {
        if (ex is LlamaCppException llamaEx)
        {
            return llamaEx.Kind is LlamaCppErrorKind.ServerUnreachable or LlamaCppErrorKind.InvalidBaseUrl;
        }

        return ex is HttpRequestException or TimeoutException;
    }

    #endregion
}
