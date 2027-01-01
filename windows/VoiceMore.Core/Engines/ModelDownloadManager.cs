using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Engines;

public sealed record ModelDownloadItemProgress(
    string ShortName,
    string FullModelId,
    bool IsAsr,
    LlamaModelStatus Status,
    double TotalGB,
    double DownloadedGB,
    long DownloadedBytes,
    long TotalBytes,
    bool IsCompleted,
    string? ErrorMessage = null)
{
    public int Percentage =>
        IsCompleted
            ? 100
            : TotalGB > 0.0
                ? Math.Clamp((int)Math.Round(DownloadedGB / TotalGB * 100.0, MidpointRounding.AwayFromZero), 0, 100)
                : TotalBytes > 0
                    ? Math.Clamp((int)Math.Round((double)DownloadedBytes / TotalBytes * 100.0, MidpointRounding.AwayFromZero), 0, 100)
                    : 0;
}

public sealed record ModelDownloadSnapshot(
    ModelCollectionState State,
    ModelPackKind? ActivePack,
    bool IsPackDownload,
    double TotalGB,
    double DownloadedGB,
    int Percentage,
    int EstimatedMinutesRemaining,
    bool WasUserPaused,
    IReadOnlyList<ModelDownloadItemProgress> Items,
    string? ErrorMessage = null)
{
    public double ProgressRatio =>
        TotalGB > 0.0 ? Math.Clamp(DownloadedGB / TotalGB, 0.0, 1.0) : (State == ModelCollectionState.Ready ? 1.0 : 0.0);

    public static ModelDownloadSnapshot Empty { get; } = new(
        State: ModelCollectionState.None,
        ActivePack: ModelPackKind.Full,
        IsPackDownload: true,
        TotalGB: ModelPresetInfo.GetPackTotalSizeGB(ModelPackKind.Full),
        DownloadedGB: 0.0,
        Percentage: 0,
        EstimatedMinutesRemaining: ModelDownloadManager.ComputeEtaMinutes(ModelPresetInfo.GetPackTotalSizeGB(ModelPackKind.Full), 0.0),
        WasUserPaused: false,
        Items: []);
}

public sealed record ModelDownloadCompletedEventArgs(
    bool IsPackDownload,
    ModelPackKind? PackKind,
    IReadOnlyList<string> CompletedModelIds,
    bool IsAppWindowForeground)
{
    /// <summary>True when a Voice More window is in the foreground and an in-app toast should be shown.</summary>
    public bool ShouldShowForegroundToast => IsAppWindowForeground;

    /// <summary>True when no Voice More window is foreground and a Windows system notification should be sent.</summary>
    public bool ShouldShowBackgroundNotification => IsPackDownload && !IsAppWindowForeground;

    /// <summary>Exact foreground in-app toast copy matching spec §3.5.4 and §9.</summary>
    public string ForegroundToastText => IsPackDownload ? "模型准备好了" : "模型已下载";
}

/// <summary>
/// Manages concurrent ASR+LLM pack downloads (Full 5.3 GB / Lite 2.2 GB) and single custom model downloads
/// against <c>llama.cpp</c>, tracking user-initiated pauses vs unexpected network interruptions,
/// progress GB / percentage / ETA minutes, and foreground-vs-background completion notifications.
/// </summary>
public sealed class ModelDownloadManager : IDisposable
{
    private const double BytesPerGiB = 1024.0 * 1024.0 * 1024.0;
    private const double EtaGbPerMinute = 0.75;

    private readonly ILlamaCppClient _client;
    private readonly Func<bool> _isAnyAppWindowForeground;
    private readonly object _lock = new();

    private CancellationTokenSource? _sseCts;
    private Task? _sseLoopTask;
    private string _activeBaseUrl = LlamaCppClient.DefaultBaseUrl;
    private ModelPackKind? _activePack = ModelPackKind.Full;
    private bool _isPackDownload = true;
    private bool _userPaused;
    private ModelCollectionState _state = ModelCollectionState.None;
    private string? _lastError;
    private readonly List<TrackedModel> _trackedModels = [];
    private long _operationGeneration;
    private bool _disposed;

    public event Action<ModelDownloadSnapshot>? ProgressChanged;
    public event Action<ModelDownloadCompletedEventArgs>? DownloadCompleted;

    public ModelDownloadManager(
        ILlamaCppClient client,
        Func<bool>? isAnyAppWindowForeground = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
        _isAnyAppWindowForeground = isAnyAppWindowForeground ?? (static () => true);
    }

    public ModelDownloadSnapshot CurrentSnapshot
    {
        get
        {
            lock (_lock)
            {
                return BuildSnapshotLocked();
            }
        }
    }

    /// <summary>Awaits completion of the currently active background SSE monitor task, if any.</summary>
    public Task WaitForMonitorCompletionAsync()
    {
        lock (_lock)
        {
            return _sseLoopTask ?? Task.CompletedTask;
        }
    }

    public bool TryGetModelProgress(string shortOrFullId, out ModelDownloadItemProgress? progress)
    {
        if (string.IsNullOrWhiteSpace(shortOrFullId))
        {
            progress = null;
            return false;
        }

        string resolved = LlamaCppClient.ResolveFullModelId(shortOrFullId);
        lock (_lock)
        {
            foreach (TrackedModel tracked in _trackedModels)
            {
                if (MatchesModelId(tracked, shortOrFullId, resolved))
                {
                    progress = tracked.ToProgress();
                    return true;
                }
            }
        }

        progress = null;
        return false;
    }

    /// <summary>
    /// Computes ETA in minutes matching the specification formula: <c>max(1, ceil((totalGB - downloadedGB) / 0.75))</c>.
    /// </summary>
    public static int ComputeEtaMinutes(double totalGB, double downloadedGB)
    {
        double remaining = Math.Max(0.0, totalGB - downloadedGB);
        return Math.Max(1, (int)Math.Ceiling(remaining / EtaGbPerMinute));
    }

    /// <summary>
    /// Builds the exact Windows background system notification title and body (spec §9)
    /// reflecting the user's activation mode and primary dictation shortcut.
    /// </summary>
    public static (string Title, string Body) BuildReadyNotificationContent(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string prefix = settings.HotkeyActivationMode == HotkeyActivationMode.SingleTapToggle
            ? "按一下"
            : "按住";

        string keyDisplay = settings.DictationShortcuts.Count > 0
            ? settings.DictationShortcuts[0].DisplayName
            : "听写键";

        string body = ShortcutBinding.FormatInChineseSentence(prefix, keyDisplay, "就能说话");
        return ("模型准备好了", body);
    }

    // MARK: - Pack & Single Model Download Actions

    public Task StartPackDownloadAsync(
        string baseUrl,
        ModelPackKind packKind,
        CancellationToken cancellationToken = default)
    {
        (LlamaModelPresetSpec asr, LlamaModelPresetSpec llm) = ResolvePackPresets(packKind);
        return StartConcurrentDownloadInternalAsync(
            baseUrl: baseUrl,
            targets:
            [
                new TrackedModel(asr.ShortName, asr.FullModelId, isAsr: true, presetSizeGB: asr.SizeGB),
                new TrackedModel(llm.ShortName, llm.FullModelId, isAsr: false, presetSizeGB: llm.SizeGB),
            ],
            isPackDownload: true,
            packKind: packKind,
            cancellationToken: cancellationToken);
    }

    public Task StartModelsDownloadAsync(
        string baseUrl,
        string asrModelId,
        string llmModelId,
        CancellationToken cancellationToken = default)
    {
        TrackedModel asr = CreateTrackedModel(asrModelId, isAsr: true);
        TrackedModel llm = CreateTrackedModel(llmModelId, isAsr: false);
        ModelPackKind? inferredPack = InferPackKind(asr.ShortName, llm.ShortName);

        return StartConcurrentDownloadInternalAsync(
            baseUrl: baseUrl,
            targets: [asr, llm],
            isPackDownload: true,
            packKind: inferredPack,
            cancellationToken: cancellationToken);
    }

    public Task StartSingleModelDownloadAsync(
        string baseUrl,
        string shortOrFullModelId,
        bool isAsr,
        CancellationToken cancellationToken = default)
    {
        TrackedModel target = CreateTrackedModel(shortOrFullModelId, isAsr);
        return StartConcurrentDownloadInternalAsync(
            baseUrl: baseUrl,
            targets: [target],
            isPackDownload: false,
            packKind: null,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Pauses all actively downloading models via <c>POST /models/unload</c> and marks the pause as user-initiated
    /// so UI displays <c>下载已暂停</c> rather than <c>下载中断了</c>.
    /// </summary>
    public async Task PauseAsync(string? baseUrl = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string targetBaseUrl;
        List<string> modelIdsToPause;
        CancellationTokenSource? oldSse;

        lock (_lock)
        {
            _operationGeneration++;
            _userPaused = true;
            _lastError = null;
            targetBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? _activeBaseUrl : baseUrl;
            modelIdsToPause = _trackedModels
                .Where(static m => !m.IsCompleted)
                .Select(static m => m.FullModelId)
                .ToList();
            oldSse = _sseCts;
            _sseCts = null;

            foreach (TrackedModel m in _trackedModels)
            {
                if (!m.IsCompleted)
                {
                    m.Status = LlamaModelStatus.Incomplete;
                }
            }

            _state = modelIdsToPause.Count > 0 ? ModelCollectionState.Stop : _state;
        }

        CancelAndDisposeCts(oldSse);
        NotifyProgressChanged();

        List<Task> unloadTasks = [];
        foreach (string id in modelIdsToPause)
        {
            unloadTasks.Add(TryUnloadBestEffortAsync(targetBaseUrl, id, cancellationToken));
        }

        if (unloadTasks.Count > 0)
        {
            await Task.WhenAll(unloadTasks).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resumes a previously paused or interrupted download by re-issuing <c>POST /models</c>
    /// for all incomplete/missing models in the current job.
    /// </summary>
    public async Task ResumeAsync(string? baseUrl = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string targetBaseUrl;
        List<TrackedModel> targets;
        bool isPack;
        ModelPackKind? pack;

        lock (_lock)
        {
            targetBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? _activeBaseUrl : baseUrl;
            isPack = _isPackDownload;
            pack = _activePack;
            targets = _trackedModels
                .Select(static m => m.Clone())
                .ToList();
        }

        if (targets.Count == 0)
        {
            await StartPackDownloadAsync(targetBaseUrl, pack ?? ModelPackKind.Full, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await StartConcurrentDownloadInternalAsync(
            baseUrl: targetBaseUrl,
            targets: targets,
            isPackDownload: isPack,
            packKind: pack,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Pauses any active downloads when the application is exiting so partial progress is preserved
    /// and the next launch reports <c>下载已暂停</c>.
    /// </summary>
    public Task PauseForShutdownAsync(string? baseUrl = null, CancellationToken cancellationToken = default)
    {
        bool isRunning;
        lock (_lock)
        {
            isRunning = _state == ModelCollectionState.Run;
        }

        return isRunning ? PauseAsync(baseUrl, cancellationToken) : Task.CompletedTask;
    }

    /// <summary>
    /// Synchronizes local download state against <c>GET /models</c> for the configured ASR and LLM model IDs
    /// using the exact status derivation rules from the Windows platform specification.
    /// </summary>
    public async Task<ModelDownloadSnapshot> RefreshFromServerAsync(
        string baseUrl,
        string configuredAsrModelId,
        string configuredLlmModelId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        IReadOnlyList<LlamaModelInfo> serverModels = await _client.ListModelsAsync(baseUrl, cancellationToken)
            .ConfigureAwait(false);

        ModelDownloadCompletedEventArgs? completedArgs = null;
        ModelDownloadSnapshot snapshot;

        lock (_lock)
        {
            ModelCollectionState previousState = _state;
            _activeBaseUrl = baseUrl;

            // Ensure tracked list reflects the configured pair unless a single custom model download is actively running.
            if (_isPackDownload || _trackedModels.Count == 0)
            {
                SyncConfiguredTargetsLocked(configuredAsrModelId, configuredLlmModelId);
            }

            ApplyServerModelListLocked(serverModels);
            RecomputeAggregateStateLocked();

            if (previousState == ModelCollectionState.Run && _state == ModelCollectionState.Ready)
            {
                completedArgs = BuildCompletedEventArgsLocked();
            }

            snapshot = BuildSnapshotLocked();
        }

        ProgressChanged?.Invoke(snapshot);
        if (completedArgs is not null)
        {
            DownloadCompleted?.Invoke(completedArgs);
        }

        return snapshot;
    }

    /// <summary>
    /// Applies a single SSE event to the tracked download state (also exposed for deterministic unit tests).
    /// </summary>
    public ModelDownloadSnapshot ApplySseEvent(LlamaSseEvent sseEvent)
    {
        ArgumentNullException.ThrowIfNull(sseEvent);

        ModelDownloadCompletedEventArgs? completedArgs = null;
        ModelDownloadSnapshot snapshot;

        lock (_lock)
        {
            ModelCollectionState previousState = _state;
            TrackedModel? match = FindTrackedModelLocked(sseEvent.ModelId);
            if (match is not null)
            {
                switch (sseEvent.Kind)
                {
                    case LlamaSseEventKind.DownloadProgress:
                        match.Status = LlamaModelStatus.Downloading;
                        match.ErrorMessage = null;
                        if (sseEvent.TotalBytes > 0)
                        {
                            match.TotalBytes = sseEvent.TotalBytes;
                        }

                        if (sseEvent.DownloadedBytes >= 0)
                        {
                            match.DownloadedBytes = sseEvent.TotalBytes > 0
                                ? Math.Min(sseEvent.DownloadedBytes, sseEvent.TotalBytes)
                                : sseEvent.DownloadedBytes;
                        }

                        match.IsCompleted = false;
                        break;

                    case LlamaSseEventKind.DownloadFinished:
                        match.Status = LlamaModelStatus.Unloaded;
                        match.ErrorMessage = null;
                        if (sseEvent.TotalBytes > 0)
                        {
                            match.TotalBytes = sseEvent.TotalBytes;
                            match.DownloadedBytes = sseEvent.TotalBytes;
                        }
                        else if (match.TotalBytes > 0)
                        {
                            match.DownloadedBytes = match.TotalBytes;
                        }

                        match.IsCompleted = true;
                        break;

                    case LlamaSseEventKind.DownloadFailed:
                        match.Status = LlamaModelStatus.Incomplete;
                        match.IsCompleted = false;
                        match.ErrorMessage = sseEvent.ErrorMessage ?? "Download failed.";
                        _lastError = match.ErrorMessage;
                        break;

                    case LlamaSseEventKind.ModelStatus:
                        if (sseEvent.Status.HasValue)
                        {
                            ApplyStatusToTrackedModel(match, sseEvent.Status.Value, sseEvent.DownloadedBytes, sseEvent.TotalBytes);
                        }

                        break;
                }

                RecomputeAggregateStateLocked();

                if (previousState == ModelCollectionState.Run && _state == ModelCollectionState.Ready)
                {
                    completedArgs = BuildCompletedEventArgsLocked();
                }
            }

            snapshot = BuildSnapshotLocked();
        }

        ProgressChanged?.Invoke(snapshot);
        if (completedArgs is not null)
        {
            DownloadCompleted?.Invoke(completedArgs);
        }

        return snapshot;
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _operationGeneration++;
            cts = _sseCts;
            _sseCts = null;
        }

        CancelAndDisposeCts(cts);
    }

    // MARK: - Internal Implementation

    private async Task StartConcurrentDownloadInternalAsync(
        string baseUrl,
        List<TrackedModel> targets,
        bool isPackDownload,
        ModelPackKind? packKind,
        CancellationToken cancellationToken)
    {
        long myGeneration;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            myGeneration = ++_operationGeneration;
        }

        // Snapshot current server state first so already-downloaded models are not restarted unnecessarily.
        IReadOnlyList<LlamaModelInfo>? existingModels = null;
        try
        {
            existingModels = await _client.ListModelsAsync(baseUrl, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Proceed to POST /models directly; if server is offline POST will surface the failure cleanly.
        }

        CancellationTokenSource? oldSse;
        List<TrackedModel> toStart = [];
        ModelDownloadCompletedEventArgs? alreadyCompletedArgs = null;

        lock (_lock)
        {
            // Abort if PauseAsync, Dispose, or a newer download superseded this start while ListModelsAsync ran.
            if (_disposed || _operationGeneration != myGeneration)
            {
                return;
            }

            oldSse = _sseCts;
            _sseCts = null;

            _activeBaseUrl = baseUrl;
            _isPackDownload = isPackDownload;
            _activePack = packKind;
            _userPaused = false;
            _lastError = null;

            _trackedModels.Clear();
            _trackedModels.AddRange(targets);

            if (existingModels is not null)
            {
                ApplyServerModelListLocked(existingModels);
            }

            foreach (TrackedModel tracked in _trackedModels)
            {
                if (!tracked.IsCompleted)
                {
                    tracked.Status = LlamaModelStatus.Downloading;
                    tracked.ErrorMessage = null;
                    toStart.Add(tracked);
                }
            }

            if (toStart.Count == 0)
            {
                _state = ModelCollectionState.Ready;
                alreadyCompletedArgs = BuildCompletedEventArgsLocked();
            }
            else
            {
                _state = ModelCollectionState.Run;
            }
        }

        CancelAndDisposeCts(oldSse);
        NotifyProgressChanged();

        if (alreadyCompletedArgs is not null)
        {
            DownloadCompleted?.Invoke(alreadyCompletedArgs);
            return;
        }

        // Start SSE monitor BEFORE or concurrently with POST /models so fast progress/finish events are never missed.
        CancellationTokenSource sseCts = new();
        lock (_lock)
        {
            if (_disposed || _operationGeneration != myGeneration)
            {
                sseCts.Dispose();
                return;
            }

            _sseCts = sseCts;
            _sseLoopTask = Task.Run(() => MonitorSseStreamAsync(baseUrl, myGeneration, sseCts.Token), CancellationToken.None);
        }

        // Issue concurrent POST /models requests for all incomplete models (ASR + LLM in parallel).
        try
        {
            await Task.WhenAll(toStart.Select(m => _client.StartModelDownloadAsync(baseUrl, m.FullModelId, cancellationToken)))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CancellationTokenSource? cancelledSse = null;
            bool shouldNotify = false;
            lock (_lock)
            {
                if (_operationGeneration == myGeneration)
                {
                    cancelledSse = _sseCts;
                    _sseCts = null;
                    foreach (TrackedModel m in _trackedModels)
                    {
                        if (!m.IsCompleted)
                        {
                            m.Status = LlamaModelStatus.Incomplete;
                        }
                    }

                    if (_state == ModelCollectionState.Run)
                    {
                        _state = _userPaused ? ModelCollectionState.Stop : ModelCollectionState.Cut;
                    }

                    shouldNotify = true;
                }
            }

            CancelAndDisposeCts(cancelledSse);
            if (shouldNotify)
            {
                NotifyProgressChanged();
            }

            throw;
        }
        catch (Exception ex)
        {
            CancellationTokenSource? failedSse = null;
            bool shouldNotify = false;
            lock (_lock)
            {
                // Ignore stale failure if superseded by PauseAsync, Dispose, or a newer download generation.
                if (_operationGeneration == myGeneration && !_disposed)
                {
                    failedSse = _sseCts;
                    _sseCts = null;
                    _lastError = ex.Message;
                    foreach (TrackedModel m in _trackedModels)
                    {
                        if (!m.IsCompleted)
                        {
                            m.Status = LlamaModelStatus.Incomplete;
                            m.ErrorMessage = ex.Message;
                        }
                    }

                    _state = _userPaused ? ModelCollectionState.Stop : ModelCollectionState.Cut;
                    shouldNotify = true;
                }
            }

            CancelAndDisposeCts(failedSse);
            if (shouldNotify)
            {
                NotifyProgressChanged();
            }
        }
    }

    private async Task MonitorSseStreamAsync(string baseUrl, long generation, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (LlamaSseEvent ev in _client.StreamModelEventsAsync(baseUrl, cancellationToken).ConfigureAwait(false))
            {
                bool stale;
                lock (_lock)
                {
                    stale = _disposed || _operationGeneration != generation;
                }

                if (stale)
                {
                    return;
                }

                ApplySseEvent(ev);

                bool done;
                lock (_lock)
                {
                    done = _disposed
                        || _operationGeneration != generation
                        || _state is ModelCollectionState.Ready or ModelCollectionState.Stop or ModelCollectionState.Cut;
                }

                if (done)
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // Stream cut unexpectedly: probe /models once to distinguish completed vs interrupted.
            await ReconcileAfterStreamEndedAsync(baseUrl, generation, ex.Message, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Stream closed cleanly before Ready: reconcile final status from /models.
        await ReconcileAfterStreamEndedAsync(baseUrl, generation, streamError: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReconcileAfterStreamEndedAsync(
        string baseUrl,
        long generation,
        string? streamError,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        IReadOnlyList<LlamaModelInfo>? serverModels = null;
        try
        {
            serverModels = await _client.ListModelsAsync(baseUrl, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Server unreachable after SSE disconnect.
        }

        ModelDownloadCompletedEventArgs? completedArgs = null;
        ModelDownloadSnapshot snapshot;

        lock (_lock)
        {
            if (_disposed
                || cancellationToken.IsCancellationRequested
                || _operationGeneration != generation
                || _state != ModelCollectionState.Run)
            {
                return;
            }

            ModelCollectionState previousState = _state;
            if (serverModels is not null)
            {
                ApplyServerModelListLocked(serverModels);
                RecomputeAggregateStateLocked();
            }

            // If still Running after SSE ended without completion, treat as paused (if user paused) or interrupted (cut).
            if (_state == ModelCollectionState.Run)
            {
                _lastError = streamError ?? "Download stream disconnected.";
                foreach (TrackedModel m in _trackedModels)
                {
                    if (!m.IsCompleted)
                    {
                        m.Status = LlamaModelStatus.Incomplete;
                    }
                }

                _state = _userPaused ? ModelCollectionState.Stop : ModelCollectionState.Cut;
            }

            if (previousState == ModelCollectionState.Run && _state == ModelCollectionState.Ready)
            {
                completedArgs = BuildCompletedEventArgsLocked();
            }

            snapshot = BuildSnapshotLocked();
        }

        ProgressChanged?.Invoke(snapshot);
        if (completedArgs is not null)
        {
            DownloadCompleted?.Invoke(completedArgs);
        }
    }

    private async Task TryUnloadBestEffortAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken)
    {
        try
        {
            await _client.UnloadModelAsync(baseUrl, fullModelId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort pause command.
        }
    }

    private void SyncConfiguredTargetsLocked(string asrModelId, string llmModelId)
    {
        TrackedModel newAsr = CreateTrackedModel(asrModelId, isAsr: true);
        TrackedModel newLlm = CreateTrackedModel(llmModelId, isAsr: false);

        PreserveExistingProgress(newAsr);
        PreserveExistingProgress(newLlm);

        _trackedModels.Clear();
        _trackedModels.Add(newAsr);
        _trackedModels.Add(newLlm);
        _isPackDownload = true;
        _activePack = InferPackKind(newAsr.ShortName, newLlm.ShortName);
    }

    private void PreserveExistingProgress(TrackedModel candidate)
    {
        foreach (TrackedModel existing in _trackedModels)
        {
            if (string.Equals(existing.FullModelId, candidate.FullModelId, StringComparison.OrdinalIgnoreCase))
            {
                candidate.DownloadedBytes = existing.DownloadedBytes;
                candidate.TotalBytes = existing.TotalBytes;
                candidate.Status = existing.Status;
                candidate.IsCompleted = existing.IsCompleted;
                candidate.ErrorMessage = existing.ErrorMessage;
                return;
            }
        }
    }

    private void ApplyServerModelListLocked(IReadOnlyList<LlamaModelInfo> serverModels)
    {
        foreach (TrackedModel tracked in _trackedModels)
        {
            LlamaModelInfo? found = FindServerModel(serverModels, tracked);
            if (found is null)
            {
                tracked.IsCompleted = false;
                tracked.Status = LlamaModelStatus.Unknown;
                continue;
            }

            ApplyStatusToTrackedModel(tracked, found.Status, found.DownloadedBytes, found.TotalBytes);
        }
    }

    private static void ApplyStatusToTrackedModel(
        TrackedModel tracked,
        LlamaModelStatus status,
        long downloadedBytes,
        long totalBytes)
    {
        tracked.Status = status;
        if (totalBytes > 0)
        {
            tracked.TotalBytes = totalBytes;
        }

        if (downloadedBytes > 0)
        {
            tracked.DownloadedBytes = totalBytes > 0
                ? Math.Min(downloadedBytes, totalBytes)
                : downloadedBytes;
        }

        switch (status)
        {
            case LlamaModelStatus.Loaded:
            case LlamaModelStatus.Loading:
            case LlamaModelStatus.Unloaded:
            case LlamaModelStatus.Sleeping:
                tracked.IsCompleted = true;
                tracked.ErrorMessage = null;
                if (tracked.TotalBytes > 0)
                {
                    tracked.DownloadedBytes = tracked.TotalBytes;
                }

                break;

            case LlamaModelStatus.Downloading:
                tracked.IsCompleted = false;
                tracked.ErrorMessage = null;
                break;

            case LlamaModelStatus.Incomplete:
                tracked.IsCompleted = false;
                break;

            default:
                tracked.IsCompleted = false;
                break;
        }
    }

    private void RecomputeAggregateStateLocked()
    {
        if (_trackedModels.Count == 0)
        {
            _state = ModelCollectionState.None;
            return;
        }

        if (_trackedModels.Any(static m => m.Status == LlamaModelStatus.Downloading))
        {
            _state = ModelCollectionState.Run;
            return;
        }

        if (_trackedModels.Any(static m => m.Status == LlamaModelStatus.Incomplete || !string.IsNullOrEmpty(m.ErrorMessage)))
        {
            _state = _userPaused ? ModelCollectionState.Stop : ModelCollectionState.Cut;
            return;
        }

        if (_trackedModels.All(static m => m.IsCompleted))
        {
            _state = ModelCollectionState.Ready;
            _userPaused = false;
            _lastError = null;
            return;
        }

        _state = ModelCollectionState.None;
    }

    private ModelDownloadSnapshot BuildSnapshotLocked()
    {
        ModelDownloadItemProgress[] items = _trackedModels.Select(static m => m.ToProgress()).ToArray();
        double totalGB = items.Length > 0
            ? items.Sum(static i => i.TotalGB)
            : (_activePack.HasValue ? ModelPresetInfo.GetPackTotalSizeGB(_activePack.Value) : 0.0);

        double downloadedGB = _state == ModelCollectionState.Ready
            ? totalGB
            : items.Sum(static i => i.DownloadedGB);

        int percentage = _state == ModelCollectionState.Ready
            ? 100
            : totalGB > 0.0
                ? Math.Clamp((int)Math.Round(downloadedGB / totalGB * 100.0, MidpointRounding.AwayFromZero), 0, 100)
                : 0;

        int etaMinutes = ComputeEtaMinutes(totalGB, downloadedGB);

        return new ModelDownloadSnapshot(
            State: _state,
            ActivePack: _activePack,
            IsPackDownload: _isPackDownload,
            TotalGB: Math.Round(totalGB, 2),
            DownloadedGB: Math.Round(Math.Min(downloadedGB, totalGB), 2),
            Percentage: percentage,
            EstimatedMinutesRemaining: etaMinutes,
            WasUserPaused: _userPaused,
            Items: items,
            ErrorMessage: _lastError);
    }

    private ModelDownloadCompletedEventArgs BuildCompletedEventArgsLocked() => new(
        IsPackDownload: _isPackDownload,
        PackKind: _activePack,
        CompletedModelIds: _trackedModels.Select(static m => m.FullModelId).ToArray(),
        IsAppWindowForeground: _isAnyAppWindowForeground());

    private void NotifyProgressChanged()
    {
        ModelDownloadSnapshot snapshot;
        lock (_lock)
        {
            snapshot = BuildSnapshotLocked();
        }

        ProgressChanged?.Invoke(snapshot);
    }

    private TrackedModel? FindTrackedModelLocked(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        string resolved = LlamaCppClient.ResolveFullModelId(modelId);
        foreach (TrackedModel m in _trackedModels)
        {
            if (MatchesModelId(m, modelId, resolved))
            {
                return m;
            }
        }

        return null;
    }

    private static LlamaModelInfo? FindServerModel(IReadOnlyList<LlamaModelInfo> serverModels, TrackedModel tracked)
    {
        foreach (LlamaModelInfo info in serverModels)
        {
            string infoResolved = LlamaCppClient.ResolveFullModelId(info.Id, tracked.IsAsr);
            if (MatchesModelId(tracked, info.Id, infoResolved))
            {
                return info;
            }
        }

        return null;
    }

    private static bool MatchesModelId(TrackedModel tracked, string rawId, string resolvedId) =>
        string.Equals(tracked.FullModelId, rawId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(tracked.ShortName, rawId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(tracked.FullModelId, resolvedId, StringComparison.OrdinalIgnoreCase);

    private static TrackedModel CreateTrackedModel(string shortOrFullId, bool isAsr)
    {
        string trimmed = (shortOrFullId ?? string.Empty).Trim();
        ModelPresetInfo? preset = ModelPresetInfo.FindByShortOrFullId(trimmed, isAsr);
        if (preset is not null)
        {
            return new TrackedModel(preset.ShortName, preset.FullModelId, isAsr, preset.SizeGB);
        }

        string full = LlamaCppClient.ResolveFullModelId(trimmed, isAsr);
        return new TrackedModel(trimmed, full, isAsr, presetSizeGB: 0.0);
    }

    private static (LlamaModelPresetSpec Asr, LlamaModelPresetSpec Llm) ResolvePackPresets(ModelPackKind packKind)
    {
        WindowsLlamaPresetsSpec presets = SharedSpecLoader.Instance.CatalogsValue.WindowsLlamaPresets;
        string packKey = packKind == ModelPackKind.Lite ? "lite" : "recommended";
        LlamaModelPackSpec packSpec = presets.Packs[packKey];

        LlamaModelPresetSpec asr = presets.AsrModels.First(
            m => string.Equals(m.ShortName, packSpec.AsrShortName, StringComparison.OrdinalIgnoreCase));
        LlamaModelPresetSpec llm = presets.LlmModels.First(
            m => string.Equals(m.ShortName, packSpec.LlmShortName, StringComparison.OrdinalIgnoreCase));
        return (asr, llm);
    }

    private static ModelPackKind? InferPackKind(string asrShortName, string llmShortName)
    {
        WindowsLlamaPresetsSpec presets = SharedSpecLoader.Instance.CatalogsValue.WindowsLlamaPresets;
        foreach ((string key, LlamaModelPackSpec pack) in presets.Packs)
        {
            if (string.Equals(pack.AsrShortName, asrShortName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(pack.LlmShortName, llmShortName, StringComparison.OrdinalIgnoreCase))
            {
                return string.Equals(key, "lite", StringComparison.OrdinalIgnoreCase)
                    ? ModelPackKind.Lite
                    : ModelPackKind.Full;
            }
        }

        return null;
    }

    private static void CancelAndDisposeCts(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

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

    private sealed class TrackedModel(string shortName, string fullModelId, bool isAsr, double presetSizeGB)
    {
        public string ShortName { get; } = shortName;
        public string FullModelId { get; } = fullModelId;
        public bool IsAsr { get; } = isAsr;
        public double PresetSizeGB { get; } = presetSizeGB;
        public LlamaModelStatus Status { get; set; } = LlamaModelStatus.Unknown;
        public long DownloadedBytes { get; set; }
        public long TotalBytes { get; set; }
        public bool IsCompleted { get; set; }
        public string? ErrorMessage { get; set; }

        public TrackedModel Clone() => new(ShortName, FullModelId, IsAsr, PresetSizeGB)
        {
            Status = Status,
            DownloadedBytes = DownloadedBytes,
            TotalBytes = TotalBytes,
            IsCompleted = IsCompleted,
            ErrorMessage = ErrorMessage,
        };

        public ModelDownloadItemProgress ToProgress()
        {
            double totalGB = PresetSizeGB > 0.0
                ? PresetSizeGB
                : (TotalBytes > 0 ? TotalBytes / BytesPerGiB : 0.0);

            double downloadedGB;
            if (IsCompleted)
            {
                downloadedGB = totalGB;
            }
            else if (PresetSizeGB > 0.0 && TotalBytes > 0)
            {
                double ratio = Math.Clamp((double)DownloadedBytes / TotalBytes, 0.0, 1.0);
                downloadedGB = PresetSizeGB * ratio;
            }
            else
            {
                downloadedGB = DownloadedBytes > 0 ? DownloadedBytes / BytesPerGiB : 0.0;
            }

            return new ModelDownloadItemProgress(
                ShortName: ShortName,
                FullModelId: FullModelId,
                IsAsr: IsAsr,
                Status: Status,
                TotalGB: totalGB,
                DownloadedGB: totalGB > 0.0 ? Math.Min(downloadedGB, totalGB) : downloadedGB,
                DownloadedBytes: DownloadedBytes,
                TotalBytes: TotalBytes,
                IsCompleted: IsCompleted,
                ErrorMessage: ErrorMessage);
        }
    }
}
