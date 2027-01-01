namespace VoiceMore.Core.Models;

/// <summary>
/// Stateful per-stream Silero VAD session wrapping <c>vm_silero_vad_state_t</c>.
/// </summary>
public interface IVadSession : IDisposable
{
    /// <summary>Evaluates a 512-sample (32 ms) 16 kHz mono frame and returns speech probability in (0, 1).</summary>
    float FeedFrame(ReadOnlySpan<float> frame512);

    /// <summary>Resets recurrent LSTM and STFT context state for a new utterance.</summary>
    void Reset();
}

/// <summary>
/// Stateful per-recording Hybrid AEC session wrapping <c>vm_hybrid_aec_t</c>
/// (optional Stage-1 WebRTC AEC3 vtable + Stage-2 DTLN-128).
/// </summary>
public interface IHybridAecSession : IDisposable
{
    bool HasSeenAudibleReference { get; }

    void Reset();

    void PushReference(ReadOnlySpan<float> samples16kMono, ulong startHostNs);

    float[] PushMicAndProcess(ReadOnlySpan<float> samples16kMono, ulong startHostNs);

    float[] Flush();

    float[] ProcessOffline(ReadOnlySpan<float> micSamples, ReadOnlySpan<float> refSamples);
}

/// <summary>
/// Native DSP engine abstraction backed by <c>voicemore_dsp.dll</c> (and optional dynamic <c>voicemore_aec3.dll</c>).
/// </summary>
public interface IDspEngine : IDisposable
{
    uint AbiVersion { get; }
    bool IsAec3Stage1Available { get; }
    bool IsVadLoaded { get; }
    bool IsDtlnLoaded { get; }

    void LoadSileroVad(string safetensorsPath);
    void LoadSileroVad(ReadOnlySpan<byte> safetensorsBytes);
    IVadSession CreateVadSession();

    void LoadDtln128(string safetensorsPath);
    void LoadDtln128(ReadOnlySpan<byte> safetensorsBytes);
    IHybridAecSession CreateHybridAecSession();

    float[] TrimSilence(
        ReadOnlySpan<float> samples,
        int sampleRate = 16_000,
        float threshold = 0.008f,
        int windowMs = 20,
        int padMs = 120);

    void ApplyWhisperGain(Span<float> samples, float gain = 4.0f);

    float[] NormalizeForAsr(
        ReadOnlySpan<float> samples,
        float minPeak = 0.015f,
        float targetPeak = 0.50f,
        float maxGain = 4.0f);

    float ComputeNormalizedLevel(ReadOnlySpan<float> samples);

    byte[] EncodeWavPcm16(ReadOnlySpan<float> samples, int sampleRate = 16_000);

    float[] ResampleTo16kMono(
        ReadOnlySpan<float> interleavedSamples,
        int inputFrames,
        int sourceSampleRate,
        int sourceChannels);

    byte[] GenerateSoundFeedbackWav(SoundFeedbackEvent soundEvent);
}

/// <summary>
/// Microphone + optional system loopback audio recorder delivering 16 kHz mono Float32 PCM.
/// </summary>
public interface IAudioRecorder : IDisposable
{
    bool IsRecording { get; }
    bool IsMonitoringLevel { get; }

    /// <summary>Fires on audio capture callbacks with perceptual normalized amplitude in [0, 1].</summary>
    event Action<float>? LevelUpdated;

    /// <summary>Fires with 16 kHz mono Float32 PCM chunks suitable for streaming Silero VAD.</summary>
    event Action<ReadOnlyMemory<float>>? AudioChunkCaptured;

    Task StartRecordingAsync(AudioCaptureConfig config, CancellationToken cancellationToken = default);

    /// <summary>Stops capture, drains tail audio, and returns the complete 16 kHz mono utterance.</summary>
    Task<float[]> StopRecordingAsync(CancellationToken cancellationToken = default);

    void CancelRecording();

    /// <summary>Starts live microphone level monitoring for Settings › Audio and Onboarding Step 3.</summary>
    Task StartLevelMonitorAsync(string deviceUid = "", CancellationToken cancellationToken = default);

    void StopLevelMonitor();
}

/// <summary>
/// Enumerates and monitors audio input endpoints and speaker/headphone output routing.
/// </summary>
public interface IAudioDeviceManager : IDisposable
{
    event Action? DevicesChanged;

    IReadOnlyList<AudioInputDevice> GetInputDevices();
    AudioInputDevice? GetDefaultInputDevice();

    /// <summary>Returns true when default output is speaker-like (can acoustically bleed into the mic).</summary>
    bool IsDefaultOutputSpeaker();

    /// <summary>Returns true when active non-VoiceMore audio sessions are currently playing on the default output.</summary>
    bool IsSystemAudioPlaying();

    void StartObserving();
    void StopObserving();
}

/// <summary>
/// Plays synthesized low-latency audio chimes for dictation lifecycle events.
/// </summary>
public interface ISoundFeedback : IDisposable
{
    void Play(SoundFeedbackEvent soundEvent, bool enabled);
}

/// <summary>
/// Persists compressed recordings (<c>.m4a</c>, or <c>.wav</c> fallback on Windows N) with rolling LRU disk budget.
/// </summary>
public interface IAudioArchiveStore
{
    string ArchiveDirectory { get; }

    string? ResolveFilePath(string filename);

    Task<AudioArchiveSaveResult> SaveAndEnforceBudgetAsync(
        ReadOnlyMemory<float> samples,
        int sampleRate = 16_000,
        long maxDiskBytes = 500L * 1024L * 1024L,
        CancellationToken cancellationToken = default);

    Task<float[]> LoadSamples16kMonoAsync(string filename, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<float>> ComputeWaveformBarsAsync(
        string filename,
        int barCount = 56,
        CancellationToken cancellationToken = default);

    void Delete(string filename);
    void Delete(IEnumerable<string> filenames);
    void DeleteAll();

    long GetTotalDiskBytes();

    IReadOnlyList<string> EnforceDiskBudget(long maxBytes, IReadOnlySet<string>? protectedFilenames = null);
}

/// <summary>
/// Controls History detail audio playback with progress reporting.
/// </summary>
public interface IAudioPlaybackController : IDisposable
{
    long? PlayingRecordId { get; }
    double Progress { get; }

    event Action? StateChanged;

    Task TogglePlayAsync(long recordId, string filePath, CancellationToken cancellationToken = default);
    void Stop();
}

/// <summary>
/// Captures foreground window identity, UIPI elevation, writing scene, and selected text via UI Automation.
/// </summary>
public interface IContextCapture
{
    Task<CapturedContext> CaptureActiveContextAsync(
        DictationMode? requestedMode = null,
        TranslationLanguage? targetLanguage = null,
        IReadOnlyList<AppStyleRule>? styleOverrides = null,
        bool captureSelection = true,
        CancellationToken cancellationToken = default);

    bool IsTargetForeground(int targetProcessId, nint targetWindowHandle = 0);

    IReadOnlyList<RunningAppInfo> GetRunningApps();
}

/// <summary>
/// Injects text via clipboard-preserving synthetic paste (with Windows Clipboard History suppression)
/// and performs direct user-facing clipboard copies.
/// </summary>
public interface ITextInjector
{
    /// <summary>
    /// Saves the current clipboard (up to 16 MB), places transient text with Win+V suppression formats,
    /// sends layout-aware <c>Ctrl+V</c>, and restores the previous clipboard after 500 ms if untouched.
    /// </summary>
    Task<bool> InjectViaPasteAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Copies text directly for user paste without suppression or automatic restoration.</summary>
    void CopyToClipboard(string text);

    Task<string?> ReadClipboardTextAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Host-side IPC bridge and registration manager for the native <c>VoiceMore.Ime.dll</c> TSF text service.
/// </summary>
public interface ITsfBridge : IDisposable
{
    ImeRegistrationState GetRegistrationState();

    Task<bool> InstallAndRegisterAsync(CancellationToken cancellationToken = default);
    Task<bool> UninstallAsync(CancellationToken cancellationToken = default);

    Task<bool> StartServerAsync(CancellationToken cancellationToken = default);
    Task StopServerAsync();

    event Action<string>? UserInterrupted;
    event Action<bool, string>? ClientReadyChanged;

    Task<bool> PingAsync(string sessionId, int hostPid, int timeoutMs, CancellationToken cancellationToken = default);

    Task<bool> UpdateMarkedAsync(
        string sessionId,
        long seq,
        string text,
        string targetApp,
        int hostPid,
        bool polishStyle = false,
        TextSpanRange? preexistingMarkedRange = null,
        CancellationToken cancellationToken = default);

    Task<bool> CommitAsync(
        string sessionId,
        string text,
        string targetApp,
        TextSpanRange? preexistingMarkedRange = null,
        CancellationToken cancellationToken = default);

    Task<bool> CommitCurrentAsync(string sessionId, string targetApp, CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(string sessionId, string targetApp, CancellationToken cancellationToken = default);

    /// <summary>Commits raw text and pins a tracked range for queued next-sentence replacement.</summary>
    Task<bool> TrackCommitAsync(
        string sessionId,
        string trackId,
        string rawText,
        string targetApp,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces an unmodified tracked range atomically with polished text.</summary>
    Task<bool> ReplaceTrackedAsync(
        string sessionId,
        string trackId,
        string polishedText,
        string targetApp,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Global low-level keyboard hook + Raw Input monitor driving dictation/translation triggers
/// and Settings/Onboarding shortcut capture.
/// </summary>
public interface IHotkeyMonitor : IDisposable
{
    bool IsRunning { get; }
    bool IsSuspended { get; set; }
    bool ShouldInterceptEscape { get; set; }
    bool ShouldInterceptEnter { get; set; }
    bool ShouldInterceptStandaloneShift { get; set; }

    event Action<HotkeyEvent>? HotkeyTriggered;
    event Action? EscapePressed;
    event Action? EnterPressed;
    event Action? StandaloneShiftPressed;

    /// <summary>Fired whenever hardware Right Fn is observed (scancode, isExtended).</summary>
    event Action<ushort, bool>? RightFnReceived;

    /// <summary>Fired during shortcut recording or Onboarding Step 4 key test.</summary>
    event Action<RawKeyInputEvent>? RawKeyCaptured;

    /// <summary>Fired when the first editing key enters the marked-draft FIFO buffer (generation, targetPid, targetHwnd).</summary>
    event Action<ulong, int, nint>? MarkedDraftKeyBuffered;

    void UpdateConfiguration(
        HotkeyActivationMode activationMode,
        IReadOnlyList<ShortcutBinding> dictationShortcuts,
        IReadOnlyList<ShortcutBinding> translationShortcuts);

    void SetMarkedDraftKeyGateArmed(bool enabled, int targetProcessId = 0, nint targetWindowHandle = 0);
    void FlushBufferedKeyEvents(bool replay, ulong? expectedGeneration = null, bool verifyTargetFocus = false);

    void ForceIdle();
    void ForceLocked(HotkeyMode mode);

    void Start();
    void Stop();
}

/// <summary>
/// Detects global mouse clicks during live cursor drafting so manual cursor relocation aborts overwrite.
/// </summary>
public interface IMouseClickMonitor : IDisposable
{
    event Action? MouseClicked;

    void Start();
    void Stop();
}

/// <summary>
/// Observes the focused text field across post-dictation checkpoints (2 / 4.5 / 8 / 12 s)
/// to learn user spelling corrections into the Personal Dictionary.
/// </summary>
public interface IPostDictationEditObserver : IDisposable
{
    void ScheduleObservation(
        int targetProcessId,
        string bundleId,
        string insertedText,
        Action<IReadOnlyList<LearnedCorrection>> onLearned,
        IReadOnlyList<double>? checkpointsSeconds = null);

    void Cancel();
}

/// <summary>
/// Platform-level Windows OS services (permissions, elevation, keyboard layout, startup, deep links, power/lock, notifications).
/// </summary>
public interface ISystemServices
{
    event Action? SystemSuspendingOrLocking;
    event Action? SystemResumedOrUnlocked;

    bool HasMicrophonePermission();
    bool IsProcessElevated();
    bool IsAltGrKeyboardLayout();

    bool GetLaunchAtLoginEnabled();
    bool SetLaunchAtLoginEnabled(bool enabled);

    void RestartAsAdministrator();
    void OpenMicrophonePrivacySettings();
    void OpenLanguageSettings();
    void OpenUrl(string url);

    void ShowModelReadyNotification(string title, string body);
}

/// <summary>
/// Local HTTP + SSE client for <c>llama.cpp</c> server health, model lifecycle, ASR, and LLM chat completions.
/// </summary>
public interface ILlamaCppClient
{
    Task<LlamaHealthResult> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LlamaModelInfo>> ListModelsAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task StartModelDownloadAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default);

    Task LoadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default);

    Task UnloadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default);

    IAsyncEnumerable<LlamaSseEvent> StreamModelEventsAsync(string baseUrl, CancellationToken cancellationToken = default);

    Task<LlamaTranscriptionResult> TranscribeAsync(
        string baseUrl,
        string modelId,
        ReadOnlyMemory<float> samples16kMono,
        string? prompt = null,
        string? language = null,
        CancellationToken cancellationToken = default);

    Task<LlamaChatCompletionResult> CompleteChatAsync(
        string baseUrl,
        string modelId,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double temperature = 0.0,
        bool enableThinking = false,
        CancellationToken cancellationToken = default);
}
