using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Core.Storage;
using VoiceMore.Core.Workflow;
using Xunit;

namespace VoiceMore.Tests;

/// <summary>
/// Targeted regression tests locking all security, concurrency, DSP, and pipeline
/// defects fixed during the final adversarial review.
/// </summary>
public sealed class ReviewRegressionTests
{
    [Fact]
    public void HotkeyRecorder_CapsLockSoloRejected_AndRightAltPlusCapsLockPreservesCapsLock()
    {
        HotkeyRecorderSession soloSession = new();
        soloSession.BeginListening(HotkeyMode.Dictation);
        HotkeyValidationResult solo = soloSession.HandleRawKey(
            new RawKeyInputEvent(ShortcutBinding.VkCapital, 0x3A, false, true, ModifierFlags.None),
            [ShortcutBinding.RightFn],
            []);

        Assert.Equal(HotkeyValidationStatus.Rejected, solo.Status);
        Assert.Equal("单独一个键会影响打字，加上 Ctrl 或 Alt", solo.ErrorMessage);
        Assert.True(soloSession.IsListening);

        HotkeyRecorderSession chordSession = new();
        chordSession.BeginListening(HotkeyMode.Dictation);
        HotkeyValidationResult chord = chordSession.HandleRawKey(
            new RawKeyInputEvent(ShortcutBinding.VkCapital, 0x3A, false, true, ModifierFlags.RightAlt),
            [ShortcutBinding.RightFn],
            []);

        Assert.Equal(HotkeyValidationStatus.Accepted, chord.Status);
        Assert.NotNull(chord.Binding);
        Assert.Equal(ShortcutBinding.VkCapital, chord.Binding!.VirtualKey);
        Assert.Contains("CapsLock", chord.Binding.DisplayName, StringComparison.Ordinal);
    }

    [Fact]
    public void LlamaCppClient_ParseSseEvent_FallsBackToJsonTypeWhenEventIsMessage()
    {
        LlamaSseEvent? parsed = LlamaCppClient.ParseSseEvent(
            "message",
            """{"type":"download_progress","model":"qwen3-asr","downloaded_bytes":100,"total_bytes":200}""");

        Assert.NotNull(parsed);
        Assert.Equal(LlamaSseEventKind.DownloadProgress, parsed!.Kind);
        Assert.Equal("qwen3-asr", parsed.ModelId);
        Assert.Equal(100, parsed.DownloadedBytes);
        Assert.Equal(200, parsed.TotalBytes);
    }

    [Fact]
    public async Task DatabaseStore_AppStyleRule_WindowsExeBundleIdIsCaseInsensitiveWithoutZombies()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"voicemore_case_{Guid.NewGuid():N}.sqlite");
        try
        {
            using DatabaseStore store = new(dbPath);
            await store.UpsertAppStyleRuleAsync(new AppStyleRule("Code.exe", "VS Code", WritingScene.Code));
            await store.UpsertAppStyleRuleAsync(new AppStyleRule("code.exe", "VS Code", WritingScene.Document, "Concise"));

            IReadOnlyList<AppStyleRule> afterUpsert = await store.ListAppStyleRulesAsync();
            Assert.Single(afterUpsert);
            Assert.Equal("code.exe", afterUpsert[0].BundleId);
            Assert.Equal(WritingScene.Document, afterUpsert[0].Scene);

            await store.DeleteAppStyleRuleAsync("CODE.EXE");
            IReadOnlyList<AppStyleRule> afterDelete = await store.ListAppStyleRulesAsync();
            Assert.Empty(afterDelete);
        }
        finally
        {
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    [Fact]
    public void SettingsStore_DoesNotCacheDefaultsOrOverwriteFileWhenLockedExclusively()
    {
        string path = Path.Combine(Path.GetTempPath(), $"voicemore_settings_{Guid.NewGuid():N}.json");
        try
        {
            SettingsStore writer = new(path);
            writer.Save(new AppSettings
            {
                HasCompletedOnboarding = true,
                LlamaBaseURL = "http://127.0.0.1:9191",
            });

            SettingsStore reader = new(path);
            using (FileStream exclusiveLock = new(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Transient exclusive lock returns fallback without poisoning _cached.
                AppSettings fallback = reader.Current;
                Assert.False(fallback.HasCompletedOnboarding);

                // Update must refuse to clobber user settings with defaults while file is unreadable.
                Assert.ThrowsAny<IOException>(() => reader.Update(static s => s with { EnableWhisperMode = true }));
            }

            // Once lock clears, reader reads real persisted settings from disk.
            AppSettings recovered = reader.Current;
            Assert.True(recovered.HasCompletedOnboarding);
            Assert.Equal("http://127.0.0.1:9191", recovered.LlamaBaseURL);
        }
        finally
        {
            TryDeleteFile(path);
        }
    }

    [Fact]
    public void SoftDeleteUndoController_DismissToastCommitsPendingDeleteAndStaleTimerDoesNotDeleteNewItem()
    {
        List<long> physicallyDeleted = [];
        using SoftDeleteUndoController ctrl = new();

        // DismissToast() with default parameter must commit pending deletion instead of stranding it.
        ctrl.SoftDeleteHistory(101, id => physicallyDeleted.Add(id));
        Assert.True(ctrl.IsHistoryPendingDelete(101));

        ctrl.DismissToast();
        Assert.False(ctrl.IsHistoryPendingDelete(101));
        Assert.Equal([101L], physicallyDeleted);

        // Second item deleted right after undoing first must remain pending (no stale-timer delete).
        ctrl.SoftDeleteHistory(202, id => physicallyDeleted.Add(id));
        Assert.NotNull(ctrl.UndoPendingDeletion());
        ctrl.SoftDeleteHistory(303, id => physicallyDeleted.Add(id));
        Assert.True(ctrl.IsHistoryPendingDelete(303));
        Assert.DoesNotContain(303L, physicallyDeleted);

        ctrl.CommitPendingDeletion();
        Assert.Contains(303L, physicallyDeleted);
    }

    [Fact]
    public async Task SentenceQueue_HandleEscapeFinalizesCompletedBatch_AndAdminFallbackJoinsQueuedSentences()
    {
        List<string> clipboardWrites = [];
        using SentenceQueueCoordinator queue = new(text => clipboardWrites.Add(text));

        // 1. S1 commits with FocusLostCopiedToClipboard while S2 is actively recording.
        CapturedContext ctx = new() { AppName = "Notepad", BundleId = "notepad.exe", Scene = WritingScene.Chat };
        QueuedSentence s1 = queue.BeginRecordingSentence(ctx);
        queue.TransitionToProcessing(s1.SequenceId, [0.1f], 1.0);
        QueuedSentence s2 = queue.BeginRecordingSentence(ctx);

        await queue.CompleteSentenceProcessingAsync(
            s1.SequenceId,
            "first",
            "First sentence.",
            static (_, _) => Task.FromResult(SentenceDeliveryOutcome.FocusLostCopiedToClipboard));

        // Esc cancels S2 and empties queue -> S1's batch MUST be finalized & reset!
        SentenceQueueEscapeResult esc = queue.HandleEscape();
        Assert.True(esc.CancelledOnlyActiveRecording);
        Assert.NotNull(esc.CompletedBatchSummary);
        Assert.Equal(["First sentence."], esc.CompletedBatchSummary!.ClipboardFallbackTexts);

        // Subsequent unrelated S3 succeeding cleanly must NOT inherit S1's stale clipboard fallback!
        QueuedSentence s3 = queue.BeginRecordingSentence(ctx);
        queue.TransitionToProcessing(s3.SequenceId, [0.1f], 1.0);
        SentenceQueueBatchSummary? s3Batch = await queue.CompleteSentenceProcessingAsync(
            s3.SequenceId,
            "third",
            "Third sentence.",
            static (_, _) => Task.FromResult(SentenceDeliveryOutcome.Pasted));

        Assert.NotNull(s3Batch);
        Assert.Empty(s3Batch!.ClipboardFallbackTexts);
        Assert.Equal(VoiceBarStateKind.Done, s3Batch.SuggestedVoiceBarKind);

        // 2. AdminCopiedToClipboard with 2 queued sentences must join both instead of overwriting S1.
        clipboardWrites.Clear();
        QueuedSentence a1 = queue.BeginRecordingSentence(ctx with { IsElevatedTarget = true });
        queue.TransitionToProcessing(a1.SequenceId, [0.1f], 1.0);
        QueuedSentence a2 = queue.BeginRecordingSentence(ctx with { IsElevatedTarget = true });
        queue.TransitionToProcessing(a2.SequenceId, [0.1f], 1.0);

        await queue.CompleteSentenceProcessingAsync(
            a1.SequenceId,
            "hello",
            "Hello.",
            static (_, _) => Task.FromResult(SentenceDeliveryOutcome.AdminCopiedToClipboard));
        await queue.CompleteSentenceProcessingAsync(
            a2.SequenceId,
            "world",
            "World.",
            static (_, _) => Task.FromResult(SentenceDeliveryOutcome.AdminCopiedToClipboard));

        Assert.Equal("Hello. World.", clipboardWrites[^1]);
    }

    [Fact]
    public async Task LiveDraftSession_FocusLossRemoteInterruptTriggersClipboardFallback_AndCancelFalseReflectsTruth()
    {
        StubContextCapture contextCapture = new() { TargetIsForeground = true };
        StubTsfBridge bridge = new() { CancelResult = false };
        CapturedContext ctx = new()
        {
            AppName = "Notepad",
            BundleId = "notepad.exe",
            Scene = WritingScene.Chat,
            TargetProcessId = 42,
            TargetWindowHandle = 1001,
        };

        using LiveDraftSession session = new(ctx, bridge, contextCapture);
        Assert.True(await session.EnsureActiveAsync());
        Assert.True(await session.ApplyAsync("hello draft"));

        // Simulate Alt+Tab away -> target is no longer foreground -> IME fires UserInterrupted.
        contextCapture.TargetIsForeground = false;
        bridge.FireUserInterrupted(session.SessionId);

        // Wait briefly for HandleFocusLostAsync to complete.
        for (int i = 0; i < 40 && !session.IsClosed; i++)
        {
            await Task.Delay(5);
        }

        Assert.True(session.HasLostFocus);
        Assert.False(session.HasUserIntervened);
        Assert.False(session.HasClearedDraftOnFocusLoss); // CancelAsync returned false!

        LiveDraftCommitOutcome outcome = LiveDraftSession.ResolveCommitOutcome(
            committedInPlace: false,
            hasUserIntervened: session.HasUserIntervened,
            hadInsertedDraft: !string.IsNullOrEmpty(session.InsertedText),
            isTargetFrontmost: false);
        Assert.Equal(LiveDraftCommitOutcome.FallbackToClipboard, outcome);
    }

    [Fact]
    public async Task ModelDownloadManager_CancellationCleansUpSseAndPauseDuringListIsNotOverwritten()
    {
        BlockingDownloadClient client = new();
        using ModelDownloadManager manager = new(client);

        // 1. PauseAsync called while ListModelsAsync is awaiting must NOT be overwritten to Run.
        Task startTask = manager.StartPackDownloadAsync("http://127.0.0.1:8080", ModelPackKind.Full);
        await client.ListModelsEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await manager.PauseAsync("http://127.0.0.1:8080");
        client.ReleaseListModels.TrySetResult([new LlamaModelInfo("qwen3-asr", LlamaModelStatus.Incomplete, "asr", 0, 100)]);
        await startTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(0, client.StartDownloadCalls);
        Assert.NotEqual(ModelCollectionState.Run, manager.CurrentSnapshot.State);

        // 2. Caller cancellation during POST /models must cancel SSE and exit Run state.
        BlockingDownloadClient cancelClient = new() { BlockStartDownload = true };
        cancelClient.ReleaseListModels.TrySetResult([new LlamaModelInfo("qwen3-asr", LlamaModelStatus.Incomplete, "asr", 0, 100)]);
        using ModelDownloadManager cancelManager = new(cancelClient);

        using CancellationTokenSource cts = new();
        Task dlTask = cancelManager.StartSingleModelDownloadAsync("http://127.0.0.1:8080", "qwen3-asr", isAsr: true, cts.Token);
        await cancelClient.StartDownloadEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dlTask);
        Assert.NotEqual(ModelCollectionState.Run, cancelManager.CurrentSnapshot.State);
        await cancelManager.WaitForMonitorCompletionAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Pipeline_AutoDictionaryDeduplicates_AndSkipsWhenIncognitoEnabledLater_AndWiresHotkeyKeyGate()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"voicemore_pipe_{Guid.NewGuid():N}.sqlite");
        try
        {
            using DatabaseStore db = new(dbPath);
            StubAudioRecorder recorder = new();
            StubContextCapture contextCapture = new() { TargetIsForeground = true };
            StubTsfBridge tsfBridge = new();
            StubTextInjector injector = new();
            StubHotkeyMonitor hotkeyMonitor = new();
            StubSystemServices systemServices = new();
            StubEditObserver editObserver = new();
            StubLlamaClient llama = new();

            using DictationPipelineCoordinator coordinator = new(
                audioRecorder: recorder,
                contextCapture: contextCapture,
                textInjector: injector,
                systemServices: systemServices,
                llamaClient: llama,
                initialSettings: new AppSettings
                {
                    EnableStreamingVAD = false,
                    EnableLLMRewrite = false,
                    EnableLiveCursorDraft = true,
                    EnableAutoDictionaryLearning = true,
                    IncognitoMode = false,
                },
                tsfBridge: tsfBridge,
                hotkeyMonitor: hotkeyMonitor,
                editObserver: editObserver,
                database: db);

            Assert.True(await coordinator.BeginRecordingAsync());
            // Apply a live draft so MarkedDraftKeyGate arms on IHotkeyMonitor.
            QueuedSentence active = coordinator.SentenceQueue.ActiveRecordingSentence!;
            Assert.NotNull(active.DraftSession);
            Assert.True(await active.DraftSession!.EnsureActiveAsync());
            Assert.True(await active.DraftSession.ApplyAsync("voice more"));
            Assert.True(hotkeyMonitor.IsKeyGateArmed);

            // Simulate user editing key buffered by Win32HotkeyMonitor -> triggers commit + flush.
            hotkeyMonitor.FireKeyBuffered(1UL, active.DraftSession.TargetProcessId, active.DraftSession.TargetWindowHandle);
            for (int i = 0; i < 40 && hotkeyMonitor.FlushCount == 0; i++)
            {
                await Task.Delay(5);
            }

            Assert.True(hotkeyMonitor.FlushCount >= 1);
            await coordinator.CancelActiveRecordingAsync(playSound: false);

            // Start a clean dictation that succeeds and schedules post-dictation observation.
            Assert.True(await coordinator.BeginRecordingAsync());
            await coordinator.StopAndCommitRecordingAsync();

            Assert.NotNull(editObserver.LastCallback);

            // Emit duplicate corrections twice -> DB must contain only 1 row!
            LearnedCorrection dup = new("voice more", "VoiceMore");
            editObserver.LastCallback!([dup, dup]);
            editObserver.LastCallback!([dup]);
            Assert.Single(db.ListDictionaryEntries());

            // Enable IncognitoMode before a later checkpoint fires -> must NOT insert!
            coordinator.Settings = coordinator.Settings with { IncognitoMode = true };
            editObserver.LastCallback!([new LearnedCorrection("foo bar", "FooBar")]);
            Assert.Single(db.ListDictionaryEntries());
        }
        finally
        {
            TryDeleteFile(dbPath);
            TryDeleteFile(dbPath + "-wal");
            TryDeleteFile(dbPath + "-shm");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temp cleanup errors.
        }
    }

    private sealed class StubContextCapture : IContextCapture
    {
        public bool TargetIsForeground { get; set; } = true;

        public Task<CapturedContext> CaptureActiveContextAsync(
            DictationMode? requestedMode = null,
            TranslationLanguage? targetLanguage = null,
            IReadOnlyList<AppStyleRule>? styleOverrides = null,
            bool captureSelection = true,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CapturedContext
            {
                AppName = "Notepad",
                BundleId = "notepad.exe",
                RequestedMode = requestedMode ?? DictationMode.Dictation,
                Scene = WritingScene.Chat,
                TargetProcessId = 42,
                TargetWindowHandle = 1001,
            });

        public bool IsTargetForeground(int targetProcessId, nint targetWindowHandle) => TargetIsForeground;
        public IReadOnlyList<RunningAppInfo> GetRunningApps() => [];
    }

    private sealed class StubTsfBridge : ITsfBridge
    {
        public bool CancelResult { get; set; } = true;
        public bool IsServerRunning => true;
        public event Action<string>? UserInterrupted;
        public event Action<bool, string>? ClientReadyChanged
        {
            add { }
            remove { }
        }

        public void FireUserInterrupted(string sessionId) => UserInterrupted?.Invoke(sessionId);
        public ImeRegistrationState GetRegistrationState() => ImeRegistrationState.Enabled;
        public Task<bool> InstallAndRegisterAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UninstallAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> StartServerAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task StopServerAsync() => Task.CompletedTask;
        public Task<bool> PingAsync(string sid, int hostPid, int timeoutMs, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> UpdateMarkedAsync(string sid, long seq, string text, string app, int pid, bool polish, TextSpanRange? pre, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CommitAsync(string sid, string text, string app, TextSpanRange? pre, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CommitCurrentAsync(string sid, string app, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CancelAsync(string sid, string app, CancellationToken ct = default) => Task.FromResult(CancelResult);
        public Task<bool> TrackCommitAsync(string sid, string tid, string text, string app, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ReplaceTrackedAsync(string sid, string tid, string text, string app, CancellationToken ct = default) => Task.FromResult(true);
        public void Dispose() { }
    }

    private sealed class StubAudioRecorder : IAudioRecorder
    {
        public bool IsRecording { get; private set; }
        public bool IsMonitoringLevel => false;
        public event Action<float>? LevelUpdated
        {
            add { }
            remove { }
        }
        public event Action<ReadOnlyMemory<float>>? AudioChunkCaptured
        {
            add { }
            remove { }
        }

        public Task StartRecordingAsync(AudioCaptureConfig config, CancellationToken ct = default)
        {
            IsRecording = true;
            return Task.CompletedTask;
        }

        public Task<float[]> StopRecordingAsync(CancellationToken ct = default)
        {
            IsRecording = false;
            float[] samples = new float[8000]; // 0.5 s at 16 kHz
            Array.Fill(samples, 0.2f);
            return Task.FromResult(samples);
        }

        public void CancelRecording() => IsRecording = false;
        public Task StartLevelMonitorAsync(string? deviceUid, CancellationToken ct = default) => Task.CompletedTask;
        public void StopLevelMonitor() { }
        public void Dispose() { }
    }

    private sealed class StubTextInjector : ITextInjector
    {
        public Task<bool> InjectViaPasteAsync(string text, CancellationToken ct = default) => Task.FromResult(true);
        public void CopyToClipboard(string text) { }
        public Task<string?> ReadClipboardTextAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public void Dispose() { }
    }

    private sealed class StubHotkeyMonitor : IHotkeyMonitor
    {
        public bool IsRunning { get; private set; }
        public bool IsSuspended { get; set; }
        public bool ShouldInterceptEscape { get; set; }
        public bool ShouldInterceptEnter { get; set; }
        public bool ShouldInterceptStandaloneShift { get; set; }
        public bool IsKeyGateArmed { get; private set; }
        public int FlushCount { get; private set; }

        public event Action<HotkeyEvent>? HotkeyTriggered
        {
            add { }
            remove { }
        }
        public event Action? EscapePressed
        {
            add { }
            remove { }
        }
        public event Action? EnterPressed
        {
            add { }
            remove { }
        }
        public event Action? StandaloneShiftPressed
        {
            add { }
            remove { }
        }
        public event Action<ushort, bool>? RightFnReceived
        {
            add { }
            remove { }
        }
        public event Action<RawKeyInputEvent>? RawKeyCaptured
        {
            add { }
            remove { }
        }
        public event Action<ulong, int, nint>? MarkedDraftKeyBuffered;

        public void FireKeyBuffered(ulong gen, int pid, nint hwnd) => MarkedDraftKeyBuffered?.Invoke(gen, pid, hwnd);
        public void UpdateConfiguration(HotkeyActivationMode m, IReadOnlyList<ShortcutBinding> d, IReadOnlyList<ShortcutBinding> t) { }
        public void SetMarkedDraftKeyGateArmed(bool enabled, int targetProcessId = 0, nint targetWindowHandle = 0) => IsKeyGateArmed = enabled;
        public void FlushBufferedKeyEvents(bool replay, ulong? expectedGeneration = null, bool verifyTargetFocus = false) => FlushCount++;
        public void ForceIdle() { }
        public void ForceLocked(HotkeyMode mode) { }
        public void Start() => IsRunning = true;
        public void Stop() => IsRunning = false;
        public void Dispose() { }
    }

    private sealed class StubSystemServices : ISystemServices
    {
        public event Action? SystemSuspendingOrLocking
        {
            add { }
            remove { }
        }
        public event Action? SystemResumedOrUnlocked
        {
            add { }
            remove { }
        }
        public bool IsProcessElevated() => false;
        public bool IsAltGrKeyboardLayout() => false;
        public bool HasMicrophonePermission() => true;
        public bool GetLaunchAtLoginEnabled() => false;
        public bool SetLaunchAtLoginEnabled(bool enabled) => true;
        public void OpenMicrophonePrivacySettings() { }
        public void OpenLanguageSettings() { }
        public void OpenUrl(string url) { }
        public void RestartAsAdministrator() { }
        public void ShowModelReadyNotification(string title, string body) { }
    }

    private sealed class StubEditObserver : IPostDictationEditObserver
    {
        public Action<IReadOnlyList<LearnedCorrection>>? LastCallback { get; private set; }

        public void ScheduleObservation(
            int targetProcessId,
            string bundleId,
            string insertedText,
            Action<IReadOnlyList<LearnedCorrection>> onLearned,
            IReadOnlyList<double>? checkpointsSeconds = null) =>
            LastCallback = onLearned;

        public void Cancel() { }
        public void Dispose() { }
    }

    private sealed class StubLlamaClient : ILlamaCppClient
    {
        public Task<LlamaHealthResult> CheckHealthAsync(string baseUrl, CancellationToken ct = default) =>
            Task.FromResult(new LlamaHealthResult(LlamaHealthState.Ready, "1.0.0"));
        public Task<IReadOnlyList<LlamaModelInfo>> ListModelsAsync(string baseUrl, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<LlamaModelInfo>>([]);
        public Task StartModelDownloadAsync(string baseUrl, string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public Task LoadModelAsync(string baseUrl, string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnloadModelAsync(string baseUrl, string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public async IAsyncEnumerable<LlamaSseEvent> StreamModelEventsAsync(
            string baseUrl,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task<LlamaTranscriptionResult> TranscribeAsync(
            string baseUrl, string modelId, ReadOnlyMemory<float> samples, string? prompt = null, string? language = null, CancellationToken ct = default) =>
            Task.FromResult(new LlamaTranscriptionResult("voice more test", 10));
        public Task<LlamaChatCompletionResult> CompleteChatAsync(
            string baseUrl, string modelId, string systemPrompt, string userPrompt, int maxTokens, double temperature = 0.0, bool enableThinking = false, CancellationToken ct = default) =>
            Task.FromResult(new LlamaChatCompletionResult(userPrompt, 10));
    }

    private sealed class BlockingDownloadClient : ILlamaCppClient
    {
        public TaskCompletionSource<bool> ListModelsEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<LlamaModelInfo>> ReleaseListModels { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> StartDownloadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool BlockStartDownload { get; set; }
        public int StartDownloadCalls { get; private set; }

        public Task<LlamaHealthResult> CheckHealthAsync(string baseUrl, CancellationToken ct = default) =>
            Task.FromResult(new LlamaHealthResult(LlamaHealthState.Ready, "1.0.0"));

        public async Task<IReadOnlyList<LlamaModelInfo>> ListModelsAsync(string baseUrl, CancellationToken ct = default)
        {
            ListModelsEntered.TrySetResult(true);
            return await ReleaseListModels.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        public async Task StartModelDownloadAsync(string baseUrl, string modelId, CancellationToken ct = default)
        {
            StartDownloadCalls++;
            StartDownloadEntered.TrySetResult(true);
            if (BlockStartDownload)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
        }

        public Task LoadModelAsync(string baseUrl, string modelId, CancellationToken ct = default) => Task.CompletedTask;
        public Task UnloadModelAsync(string baseUrl, string modelId, CancellationToken ct = default) => Task.CompletedTask;

        public async IAsyncEnumerable<LlamaSseEvent> StreamModelEventsAsync(
            string baseUrl,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            yield break;
        }

        public Task<LlamaTranscriptionResult> TranscribeAsync(
            string baseUrl, string modelId, ReadOnlyMemory<float> samples, string? prompt = null, string? language = null, CancellationToken ct = default) =>
            Task.FromResult(new LlamaTranscriptionResult("", 0));

        public Task<LlamaChatCompletionResult> CompleteChatAsync(
            string baseUrl, string modelId, string systemPrompt, string userPrompt, int maxTokens, double temperature = 0.0, bool enableThinking = false, CancellationToken ct = default) =>
            Task.FromResult(new LlamaChatCompletionResult("", 0));
    }
}
