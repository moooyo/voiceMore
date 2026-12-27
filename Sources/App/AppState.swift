import AppKit
import Foundation
import Observation

enum PipelinePhase: Equatable, Sendable {
    case idle
    case loadingModels(String)
    case recording(locked: Bool)
    case transcribing
    case rewriting
    case selectionPreview
    case completed(String)
    case error(String)

    var isBusy: Bool {
        switch self {
        case .recording, .transcribing, .rewriting: true
        default: false
        }
    }
}

@MainActor
@Observable
final class AppState {
    var settings: AppSettings
    var permissions: PermissionStatus = PermissionManager.currentStatus()
    var imeStatus: IMEInstallStatus = InputSourceSwitcher.status()
    var phase: PipelinePhase = .idle
    var isHotkeyActive: Bool = false

    var asrLoaded: Bool = false
    var vadLoaded: Bool = false
    var llmLoaded: Bool = false
    var isLoadingModels: Bool = false
    var modelStatusMessage: String = String(localized: "Models not loaded")
    var llmDownloadProgress: Double = 0

    var waveformLevels: [Float] = Array(repeating: 0.08, count: 16)
    var activeContext: CapturedContext?
    var selectionEditSession: SelectionEditSession?
    var liveSegmentCount: Int = 0
    var livePreviewText: String = ""
    var isLiveCursorDraftActive: Bool = false

    var configuredTranslationLanguages: [TranslationLanguage] {
        TranslationCatalog.languages(forCodes: settings.translationTargetLanguages)
    }

    var activeTranslationLanguage: TranslationLanguage {
        settings.activeTranslationLanguage
    }

    var availableMicrophones: [AudioInputDevice] = []
    var isTestingMicrophone: Bool = false
    var micTestLevel: Float = 0

    var launchAtLoginStatus: LaunchAtLoginStatus = .disabled
    var cachedModels: [CachedModelInfo] = []
    var isScanningCache: Bool = false

    var omlxAvailableModels: [OMLXModelInfo] = []
    var omlxConnected: Bool = false
    var isCheckingOMLX: Bool = false

    var styleProfile: PersonalStyleProfile = PersonalStyleProfile.load()
    var isDistillingStyle: Bool = false
    var retryingHistoryID: Int64?
    var audioArchiveBytes: Int64 = 0
    var usageStats: UsageStatistics = .empty
    var showOnboardingWizard: Bool = false
    let audioPlayback = AudioPlaybackController()

    var dictionaryEntries: [DictionaryEntry] = []
    var appStyleRules: [AppStyleRule] = []
    var historyRecords: [DictationRecord] = []

    var lastError: String?

    private let database: DatabaseStore?
    private let audioArchive: AudioArchiveStore?
    private let editObserver = PostDictationEditObserver()
    private let audioRecorder = AudioRecorder()
    private let micTestRecorder = AudioRecorder()
    private let asrEngine = LocalASREngine()
    private let llmEngine = LocalLLMEngine()
    private let omlxClient = OMLXClient()
    private var hotkeyMonitor: HotkeyMonitor?
    private var deviceObserver: AudioDeviceObserver?
    private let capsuleController = FloatingCapsuleController()
    private var dismissTask: Task<Void, Never>?
    private var modelLoadTask: Task<Void, Never>?
    private var permissionTimer: Timer?
    private var streamingTask: Task<Void, Never>?
    private var activeStreamingSessionID: UUID?
    private var streamingLoopRunning: Bool = false
    private var usingStreamingForCurrentRecording: Bool = false
    private var liveDraftSession: LiveDraftSession?
    private var pendingRewriteDraftSession: LiveDraftSession?
    private var isDashboardVisible: Bool = false
    private var recordingStartedAt: TimeInterval = 0
    private var lastStyleDistillCount: Int = 0
    private var styleProfileGeneration: UInt64 = 0
    private var lastRetentionPruneAt: TimeInterval = 0
    private var activeSelectionAudioSamples: [Float] = []

    var currentAudioCaptureConfig: AudioCaptureConfig {
        AudioCaptureConfig(
            deviceUID: settings.selectedMicrophoneUID,
            backgroundAudioMode: settings.backgroundAudioMode,
            whisperMode: settings.enableWhisperMode
        )
    }

    var configuredModelIDs: Set<String> {
        var ids: Set<String> = [settings.vadModelID]
        switch settings.asrBackend {
        case .localMLX:
            ids.insert(settings.asrModelID)
        case .omlx:
            if let hfID = OMLXClient.huggingFaceRepoID(fromOMLXModelID: settings.omlxASRModelID) {
                ids.insert(hfID)
            }
        }
        switch settings.llmBackend {
        case .localMLX:
            ids.insert(settings.llmModelID)
            if let draftID = ModelCatalog.draftModelID(for: settings.llmModelID) {
                ids.insert(draftID)
            }
        case .omlx:
            if let hfID = OMLXClient.huggingFaceRepoID(fromOMLXModelID: settings.omlxLLMModelID) {
                ids.insert(hfID)
            }
        }
        return ids
    }

    var totalCachedModelBytes: Int64 {
        cachedModels.reduce(0) { $0 + $1.sizeBytes }
    }

    var isModelCacheMutationBlocked: Bool {
        isLoadingModels || phase.isBusy || isDistillingStyle || retryingHistoryID != nil
    }

    init() {
        self.settings = AppSettings.load()
        let isRunningTests = ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil

        if !isRunningTests {
            do {
                self.database = try DatabaseStore()
            } catch {
                self.database = nil
                self.lastError = error.localizedDescription
            }
            self.audioArchive = try? AudioArchiveStore()
            self.lastStyleDistillCount = styleProfile.lastDistilledRecordCount
            applyHistoryRetentionPolicy()
            reloadDatabase()
            refreshAnalytics()
            refreshStyleBaseline()
            refreshAudioArchiveSize()
            launchAtLoginStatus = DesktopPreferences.launchAtLoginStatus()
            DesktopPreferences.applyAppearance(settings.appearance)
            refreshMicrophones()
            deviceObserver = AudioDeviceManager.observeDeviceChanges { [weak self] in
                Task { @MainActor in
                    self?.refreshMicrophones()
                }
            }
            refreshModelCache()
            capsuleController.bind(appState: self)
            if settings.enableLiveCursorDraft {
                imeStatus = InputSourceSwitcher.status()
                InputSourceSwitcher.warmUpIMEIfInstalled()
            }
            setupHotkeyMonitor()
            startPermissionPolling()

            refreshOMLXModels()
            if settings.enableAutoPreload {
                startPreloadModels()
            }
        } else {
            self.database = nil
            self.audioArchive = nil
        }
    }

    // MARK: - Lifecycle, Permissions & Desktop Preferences

    func refreshPermissions() {
        let updated = PermissionManager.currentStatus()
        let becameReady = !permissions.inputMonitoring && updated.inputMonitoring
        permissions = updated
        imeStatus = InputSourceSwitcher.status()
        launchAtLoginStatus = DesktopPreferences.launchAtLoginStatus()

        if !isHotkeyActive && (updated.inputMonitoring || updated.accessibility) {
            startHotkeyMonitor()
        } else if becameReady {
            startHotkeyMonitor()
        }
    }

    func setLaunchAtLogin(_ enabled: Bool) {
        do {
            launchAtLoginStatus = try DesktopPreferences.setLaunchAtLogin(enabled)
            lastError = nil
        } catch {
            launchAtLoginStatus = DesktopPreferences.launchAtLoginStatus()
            lastError = error.localizedDescription
        }
    }

    func setDashboardVisible(_ visible: Bool) {
        isDashboardVisible = visible
        DesktopPreferences.applyDockPolicy(showInDock: settings.showInDock, isDashboardVisible: visible)
        if !visible {
            stopMicrophoneTest()
        }
    }

    func refreshMicrophones() {
        availableMicrophones = AudioDeviceManager.listInputDevices()
    }

    func toggleMicrophoneTest() {
        if isTestingMicrophone {
            stopMicrophoneTest()
        } else {
            startMicrophoneTest()
        }
    }

    func startMicrophoneTest() {
        guard !phase.isBusy else { return }
        permissions = PermissionManager.currentStatus()
        guard permissions.microphone else {
            lastError = String(localized: "Microphone permission required")
            return
        }
        do {
            try micTestRecorder.start(config: currentAudioCaptureConfig) { [weak self] level in
                Task { @MainActor in
                    guard let self, self.isTestingMicrophone else { return }
                    self.micTestLevel = level
                }
            }
            isTestingMicrophone = true
            lastError = nil
        } catch {
            isTestingMicrophone = false
            micTestLevel = 0
            lastError = error.localizedDescription
        }
    }

    func stopMicrophoneTest() {
        guard isTestingMicrophone else { return }
        micTestRecorder.stopAndDiscard()
        isTestingMicrophone = false
        micTestLevel = 0
    }

    func installAndEnableIME() {
        imeStatus = InputSourceSwitcher.installAndEnableBundledIME()
        if !imeStatus.isReady {
            InputSourceSwitcher.openInputSourcesSettings()
        }
    }

    private func startPermissionPolling() {
        permissionTimer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            Task { @MainActor in
                self?.refreshPermissions()
            }
        }
    }

    private func setupHotkeyMonitor() {
        let monitor = HotkeyMonitor(
            activationMode: settings.hotkeyActivationMode,
            dictationShortcuts: settings.dictationShortcuts,
            translationShortcuts: settings.translationShortcuts,
            onEvent: { [weak self] event in
                Task { @MainActor in
                    self?.handleHotkeyEvent(event)
                }
            },
            onUserKeyDown: { [weak self] in
                Task { @MainActor in
                    self?.pendingRewriteDraftSession?.markUserIntervened()
                }
            }
        )
        self.hotkeyMonitor = monitor
        startHotkeyMonitor()
    }

    func refreshAnalytics() {
        usageStats = UsageAnalytics.compute(from: historyRecords)
    }

    func startHotkeyMonitor() {
        guard let hotkeyMonitor else { return }
        isHotkeyActive = hotkeyMonitor.start()
    }

    func setHotkeysSuspended(_ suspended: Bool) {
        hotkeyMonitor?.setSuspended(suspended)
    }

    func addShortcut(_ binding: ShortcutBinding, for mode: HotkeyMode) {
        updateSettings { s in
            switch mode {
            case .dictation:
                guard !s.dictationShortcuts.contains(where: { $0.isEquivalent(to: binding) }) else { return }
                s.dictationShortcuts.append(binding)
            case .translation:
                guard !s.translationShortcuts.contains(where: { $0.isEquivalent(to: binding) }) else { return }
                s.translationShortcuts.append(binding)
            }
        }
    }

    func removeShortcut(id: UUID, for mode: HotkeyMode) {
        updateSettings { s in
            switch mode {
            case .dictation:
                guard s.dictationShortcuts.count > 1 else { return }
                s.dictationShortcuts.removeAll { $0.id == id }
            case .translation:
                s.translationShortcuts.removeAll { $0.id == id }
            }
        }
    }

    func resetShortcutsToDefaults() {
        updateSettings { s in
            s.hotkeyActivationMode = .holdAndDoubleTapLock
            s.dictationShortcuts = [.leftFn]
            s.translationShortcuts = [.fnLeftShift]
        }
    }

    func selectTranslationLanguage(_ code: String) {
        let lang = TranslationCatalog.language(forCode: code)
        updateSettings { s in
            s.activeTranslationLanguageCode = lang.code
            if !s.translationTargetLanguages.contains(lang.code) {
                s.translationTargetLanguages.append(lang.code)
            }
        }
        if var ctx = activeContext, ctx.effectiveMode == .translation {
            ctx.translationTargetLanguage = lang
            activeContext = ctx
        }
    }

    func addTranslationTargetLanguage(_ code: String) {
        updateSettings { s in
            guard !s.translationTargetLanguages.contains(code) else { return }
            s.translationTargetLanguages.append(code)
        }
    }

    func removeTranslationTargetLanguage(_ code: String) {
        updateSettings { s in
            guard s.translationTargetLanguages.count > 1 else { return }
            s.translationTargetLanguages.removeAll { $0 == code }
            if !s.translationTargetLanguages.contains(s.activeTranslationLanguageCode),
               let first = s.translationTargetLanguages.first {
                s.activeTranslationLanguageCode = first
            }
        }
    }

    func moveTranslationTargetLanguage(code: String, delta: Int) {
        updateSettings { s in
            guard let idx = s.translationTargetLanguages.firstIndex(of: code) else { return }
            let target = idx + delta
            guard target >= 0, target < s.translationTargetLanguages.count else { return }
            s.translationTargetLanguages.swapAt(idx, target)
        }
    }

    func addIMEExcludedApp(bundleID: String) {
        let clean = bundleID.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty else { return }
        updateSettings { s in
            guard !s.imeExcludedBundleIDs.contains(clean) else { return }
            s.imeExcludedBundleIDs.append(clean)
        }
    }

    func removeIMEExcludedApp(bundleID: String) {
        updateSettings { s in
            s.imeExcludedBundleIDs.removeAll { $0 == bundleID }
        }
    }

    func updateSettings(_ mutate: (inout AppSettings) -> Void) {
        let oldActivationMode = settings.hotkeyActivationMode
        let oldDictationShortcuts = settings.dictationShortcuts
        let oldTranslationShortcuts = settings.translationShortcuts
        let oldASR = settings.asrModelID
        let oldLLM = settings.llmModelID
        let oldASRBackend = settings.asrBackend
        let oldLLMBackend = settings.llmBackend
        let oldOMLXBaseURL = settings.omlxBaseURL
        let oldOMLXASR = settings.omlxASRModelID
        let oldOMLXLLM = settings.omlxLLMModelID
        let oldAppearance = settings.appearance
        let oldShowInDock = settings.showInDock
        let oldAudioConfig = currentAudioCaptureConfig
        let oldSounds = settings.enableInteractionSounds
        let oldRetention = settings.historyRetention
        let oldArchiveMaxMB = settings.audioArchiveMaxMB
        let oldLiveCursorDraft = settings.enableLiveCursorDraft

        mutate(&settings)
        settings.save()

        if !oldLiveCursorDraft && settings.enableLiveCursorDraft {
            imeStatus = InputSourceSwitcher.status()
            InputSourceSwitcher.warmUpIMEIfInstalled()
        }

        if settings.historyRetention != oldRetention {
            applyHistoryRetentionPolicy()
        }
        if settings.audioArchiveMaxMB != oldArchiveMaxMB {
            enforceAudioArchiveBudgetNow()
        }

        if settings.hotkeyActivationMode != oldActivationMode
            || settings.dictationShortcuts != oldDictationShortcuts
            || settings.translationShortcuts != oldTranslationShortcuts {
            hotkeyMonitor?.updateConfiguration(
                activationMode: settings.hotkeyActivationMode,
                dictationShortcuts: settings.dictationShortcuts,
                translationShortcuts: settings.translationShortcuts
            )
        }
        let asrConfigChanged = settings.asrModelID != oldASR
            || settings.asrBackend != oldASRBackend
            || settings.omlxASRModelID != oldOMLXASR
            || (settings.asrBackend == .omlx && settings.omlxBaseURL != oldOMLXBaseURL)
        if asrConfigChanged {
            asrLoaded = false
            if settings.asrBackend == .localMLX && oldASRBackend == .localMLX {
                vadLoaded = false
                Task { await asrEngine.unload() }
            } else if settings.asrBackend == .omlx {
                // Switching to oMLX immediately frees any in-process MLX ASR weights while keeping 2 MB SileroVAD warm.
                Task {
                    try? await asrEngine.load(
                        modelID: settings.effectiveASRModelID,
                        backend: .omlx,
                        omlxBaseURL: settings.omlxBaseURL
                    )
                }
            } else {
                Task { await asrEngine.unload() }
            }
        }
        let llmConfigChanged = settings.llmModelID != oldLLM
            || settings.llmBackend != oldLLMBackend
            || settings.omlxLLMModelID != oldOMLXLLM
            || (settings.llmBackend == .omlx && settings.omlxBaseURL != oldOMLXBaseURL)
        if llmConfigChanged {
            llmLoaded = false
            Task { await llmEngine.unload() }
        }
        if settings.omlxBaseURL != oldOMLXBaseURL {
            refreshOMLXModels()
        }
        if settings.appearance != oldAppearance {
            DesktopPreferences.applyAppearance(settings.appearance)
        }
        if settings.showInDock != oldShowInDock {
            DesktopPreferences.applyDockPolicy(showInDock: settings.showInDock, isDashboardVisible: isDashboardVisible)
        }
        if isTestingMicrophone && currentAudioCaptureConfig != oldAudioConfig {
            stopMicrophoneTest()
            startMicrophoneTest()
        }
        if !oldSounds && settings.enableInteractionSounds {
            SoundFeedback.play(.recordingStart, enabled: true)
        }
    }

    // MARK: - Models & Cache Management

    func refreshOMLXModels() {
        guard !isCheckingOMLX else { return }
        isCheckingOMLX = true
        let baseURL = settings.omlxBaseURL
        let client = omlxClient
        Task { [weak self] in
            defer {
                Task { @MainActor in
                    self?.isCheckingOMLX = false
                }
            }
            do {
                let models = try await client.listModels(baseURL: baseURL)
                await MainActor.run {
                    self?.omlxAvailableModels = models
                    self?.omlxConnected = true
                }
            } catch {
                await MainActor.run {
                    self?.omlxAvailableModels = []
                    self?.omlxConnected = false
                }
            }
        }
    }

    func startPreloadModels() {
        guard !isLoadingModels else { return }
        modelLoadTask?.cancel()
        modelLoadTask = Task { [weak self] in
            await self?.preloadModels()
        }
    }

    func cancelModelLoading() {
        guard isLoadingModels else { return }
        modelLoadTask?.cancel()
        modelLoadTask = nil
    }

    func preloadModels() async {
        guard !isLoadingModels else { return }
        isLoadingModels = true
        lastError = nil
        llmDownloadProgress = 0
        defer {
            isLoadingModels = false
            modelLoadTask = nil
            refreshModelCache()
        }

        do {
            try Task.checkCancellation()
            if settings.enableStreamingVAD {
                modelStatusMessage = String(localized: "Loading Silero VAD…")
                if case .idle = phase {
                    phase = .loadingModels(modelStatusMessage)
                }
                try await asrEngine.loadVAD(modelID: settings.vadModelID)
                try Task.checkCancellation()
                vadLoaded = true
            }

            let activeASRID = settings.effectiveASRModelID
            let asrShortName = shortModelName(activeASRID)
            modelStatusMessage = settings.asrBackend == .omlx
                ? String(localized: "Connecting oMLX ASR (\(asrShortName))…")
                : String(localized: "Loading ASR (\(asrShortName))…")
            if case .idle = phase {
                phase = .loadingModels(modelStatusMessage)
            }
            try await asrEngine.load(
                modelID: activeASRID,
                backend: settings.asrBackend,
                omlxBaseURL: settings.omlxBaseURL,
                warmUpRemote: settings.asrBackend == .omlx
            )
            try Task.checkCancellation()
            asrLoaded = true
            if settings.asrBackend == .omlx {
                omlxConnected = true
            }

            if settings.enableLLMRewrite {
                let activeLLMID = settings.effectiveLLMModelID
                let llmShortName = shortModelName(activeLLMID)
                modelStatusMessage = settings.llmBackend == .omlx
                    ? String(localized: "Connecting oMLX LLM (\(llmShortName))…")
                    : String(localized: "Loading LLM (\(llmShortName))…")
                if case .loadingModels = phase {
                    phase = .loadingModels(modelStatusMessage)
                }
                try await llmEngine.load(
                    modelID: activeLLMID,
                    backend: settings.llmBackend,
                    omlxBaseURL: settings.omlxBaseURL
                ) { [weak self] progress in
                    Task { @MainActor in
                        self?.llmDownloadProgress = progress
                    }
                }
                try Task.checkCancellation()
                llmLoaded = true
                llmDownloadProgress = 1.0
                if settings.llmBackend == .omlx {
                    omlxConnected = true
                }

                // Pre-warm kernels and populate the static system-prompt KV-cache prefix
                // so the very first dictation avoids cold-start prefill latency.
                let warmContext = CapturedContext(
                    bundleID: "",
                    appName: "Notes",
                    windowTitle: "",
                    scene: .general,
                    customInstruction: "",
                    selectedText: ""
                )
                let warmPrompts = PromptBuilder.buildRewritePrompts(
                    rawTranscript: "",
                    context: warmContext,
                    dictionary: dictionaryEntries,
                    globalInstruction: settings.customGlobalInstruction,
                    personalStyleSummary: settings.enablePersonalStyleLearning ? styleProfile.styleSummary : ""
                )
                await llmEngine.warmUpPrefix(
                    systemPrompt: warmPrompts.system,
                    modelID: activeLLMID,
                    backend: settings.llmBackend,
                    omlxBaseURL: settings.omlxBaseURL
                )
            }

            var loadedModels = [asrShortName]
            if settings.enableLLMRewrite {
                loadedModels.append(shortModelName(settings.effectiveLLMModelID))
            }
            if vadLoaded {
                loadedModels.append("SileroVAD")
            }
            let modelSummary = loadedModels.joined(separator: " + ")
            modelStatusMessage = String(localized: "Ready · \(modelSummary)")
            if case .loadingModels = phase {
                phase = .idle
            }
        } catch is CancellationError {
            llmDownloadProgress = 0
            modelStatusMessage = String(localized: "Model loading cancelled")
            if case .loadingModels = phase {
                phase = .idle
            }
        } catch {
            lastError = error.localizedDescription
            modelStatusMessage = String(localized: "Load failed: \(error.localizedDescription)")
            if case .loadingModels = phase {
                phase = .error(String(localized: "Model load failed"))
                scheduleCapsuleDismiss(after: 2.6)
            }
        }
    }

    func unloadModels() async {
        await asrEngine.unload()
        await llmEngine.unload()
        asrLoaded = false
        vadLoaded = false
        llmLoaded = false
        llmDownloadProgress = 0
        modelStatusMessage = String(localized: "Models unloaded from memory")
    }

    func refreshModelCache() {
        guard !isScanningCache else { return }
        isScanningCache = true
        let activeIDs = configuredModelIDs
        Task.detached(priority: .utility) {
            let scanned = ModelCacheManager.scanCachedModels(configuredIDs: activeIDs)
            await MainActor.run { [weak self] in
                guard let self else { return }
                self.cachedModels = scanned
                self.isScanningCache = false
            }
        }
    }

    func deleteCachedModel(_ model: CachedModelInfo) async {
        guard !isModelCacheMutationBlocked else { return }
        if model.id == settings.asrModelID || model.id == settings.vadModelID {
            await asrEngine.unload()
            asrLoaded = false
            vadLoaded = false
        }
        if model.id == settings.llmModelID {
            await llmEngine.unload()
            llmLoaded = false
        }
        do {
            try await Task.detached(priority: .utility) {
                try ModelCacheManager.deleteCachedModel(model)
            }.value
            lastError = nil
        } catch {
            lastError = error.localizedDescription
        }
        refreshModelCache()
    }

    func clearUnusedModelCache() async {
        guard !isModelCacheMutationBlocked else { return }
        let snapshot = cachedModels
        let active = configuredModelIDs
        do {
            try await Task.detached(priority: .utility) {
                _ = try ModelCacheManager.deleteUnusedModels(
                    from: snapshot,
                    keeping: active,
                    onlyVoiceMoreManaged: true
                )
            }.value
            lastError = nil
        } catch {
            lastError = error.localizedDescription
        }
        refreshModelCache()
    }

    // MARK: - Dictation, Translation & Multi-Turn Selection Edit Flow

    private func handleHotkeyEvent(_ event: HotkeyEvent) {
        switch event {
        case .startRecording(let mode, let locked):
            beginRecording(mode: mode, locked: locked)
        case .switchMode(let mode, let locked):
            upgradeActiveRecording(to: mode, locked: locked)
        case .lockRecording(let mode):
            if case .recording = phase {
                phase = .recording(locked: true)
                SoundFeedback.play(.recordingLocked, enabled: settings.enableInteractionSounds)
            } else {
                beginRecording(mode: mode, locked: true)
            }
        case .stopAndCommit:
            commitRecording()
        case .cancelRecording:
            cancelRecording()
        case .escapePressed:
            if case .selectionPreview = phase {
                cancelSelectionEditSession()
            }
        }
    }

    func commitRecordingFromUI() {
        hotkeyMonitor?.notifyRecordingEndedExternally()
        commitRecording()
    }

    func cancelRecordingFromUI() {
        hotkeyMonitor?.notifyRecordingEndedExternally()
        cancelRecording()
    }

    func startSelectionFollowUpRecording() {
        guard case .selectionPreview = phase, selectionEditSession != nil else { return }
        beginRecording(mode: .dictation, locked: true)
        if case .recording = phase {
            hotkeyMonitor?.notifyRecordingStartedExternally(mode: .dictation)
        }
    }

    func undoSelectionEditRound() {
        guard var session = selectionEditSession, session.canUndo else { return }
        session.turns.removeLast()
        selectionEditSession = session
    }

    func applySelectionEditDraft() {
        guard let session = selectionEditSession else { return }
        let finalText = session.currentDraft
        selectionEditSession = nil

        let audioSamples = activeSelectionAudioSamples
        activeSelectionAudioSamples = []

        Task { @MainActor [weak self] in
            guard let self else { return }

            var deliveredByPaste = false
            if session.context.isFloatingOverlay {
                // Ephemeral overlays (Spotlight, Raycast, Alfred, popovers) auto-dismiss on blur.
                // Never call targetApp.activate() — paste only if the overlay still holds focus,
                // otherwise copy to clipboard to avoid pasting into an underlying document.
                if ContextCapture.isTargetStillFocused(for: session.context) {
                    TextInjector.inject(finalText)
                    deliveredByPaste = true
                }
            } else if session.targetPID > 0 {
                if let targetApp = NSRunningApplication(processIdentifier: session.targetPID),
                   !targetApp.isTerminated {
                    if NSWorkspace.shared.frontmostApplication?.processIdentifier != session.targetPID {
                        targetApp.activate()
                        let deadline = ProcessInfo.processInfo.systemUptime + 0.25
                        while NSWorkspace.shared.frontmostApplication?.processIdentifier != session.targetPID,
                              ProcessInfo.processInfo.systemUptime < deadline {
                            try? await Task.sleep(for: .milliseconds(20))
                        }
                        if NSWorkspace.shared.frontmostApplication?.processIdentifier == session.targetPID {
                            try? await Task.sleep(for: .milliseconds(30))
                        }
                    }
                    if ContextCapture.isTargetStillFocused(for: session.context) {
                        TextInjector.inject(finalText)
                        deliveredByPaste = true
                    }
                }
            } else {
                TextInjector.inject(finalText)
                deliveredByPaste = true
            }

            if !deliveredByPaste {
                let pb = NSPasteboard.general
                pb.clearContents()
                pb.setString(finalText, forType: .string)
            }

            SoundFeedback.play(.recordingCommit, enabled: self.settings.enableInteractionSounds)

            self.persistHistoryRecord(
                appName: session.context.appName,
                bundleID: session.context.bundleID,
                mode: .selectionEdit,
                rawTranscript: session.combinedInstructions,
                finalText: finalText,
                selectedText: session.originalSelection,
                asrMs: session.totalAsrMs,
                llmMs: session.totalLlmMs,
                audioDuration: session.totalAudioDuration,
                samples: audioSamples
            )

            self.activeContext = nil
            self.liveSegmentCount = 0
            self.livePreviewText = ""
            self.isLiveCursorDraftActive = false
            self.phase = .completed(
                deliveredByPaste
                    ? "\(session.totalLlmMs) ms"
                    : String(localized: "Copied to clipboard")
            )
            self.capsuleController.show()
            self.scheduleCapsuleDismiss(after: deliveredByPaste ? 1.0 : 2.0)
        }
    }

    func copySelectionEditDraft() {
        guard let session = selectionEditSession else { return }
        let finalText = session.currentDraft
        selectionEditSession = nil

        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(finalText, forType: .string)
        SoundFeedback.play(.recordingCommit, enabled: settings.enableInteractionSounds)

        let audioSamples = activeSelectionAudioSamples
        activeSelectionAudioSamples = []
        persistHistoryRecord(
            appName: session.context.appName,
            bundleID: session.context.bundleID,
            mode: .selectionEdit,
            rawTranscript: session.combinedInstructions,
            finalText: finalText,
            selectedText: session.originalSelection,
            asrMs: session.totalAsrMs,
            llmMs: session.totalLlmMs,
            audioDuration: session.totalAudioDuration,
            samples: audioSamples
        )

        activeContext = nil
        phase = .completed(String(localized: "Copied"))
        capsuleController.show()
        scheduleCapsuleDismiss(after: 1.0)
    }

    func cancelSelectionEditSession() {
        selectionEditSession = nil
        activeSelectionAudioSamples = []
        SoundFeedback.play(.recordingCancel, enabled: settings.enableInteractionSounds)
        resetIdleUI()
    }

    private func upgradeActiveRecording(to mode: HotkeyMode, locked: Bool) {
        guard case .recording = phase, var ctx = activeContext else { return }
        if mode == .translation {
            ctx = CapturedContext(
                bundleID: ctx.bundleID,
                appName: ctx.appName,
                windowTitle: ctx.windowTitle,
                scene: ctx.scene,
                customInstruction: ctx.customInstruction,
                selectedText: "",
                targetPID: ctx.targetPID,
                focusedPID: ctx.focusedPID,
                isFloatingOverlay: ctx.isFloatingOverlay,
                requestedMode: .translation,
                translationTargetLanguage: settings.activeTranslationLanguage
            )
            activeContext = ctx
            selectionEditSession = nil
            if let draft = liveDraftSession {
                liveDraftSession = nil
                isLiveCursorDraftActive = false
                Task { await draft.cancel() }
            }
        }
        if locked {
            phase = .recording(locked: true)
            SoundFeedback.play(.recordingLocked, enabled: settings.enableInteractionSounds)
        }
        capsuleController.show()
    }

    func beginRecording(mode: HotkeyMode = .dictation, locked: Bool) {
        switch phase {
        case .recording, .transcribing, .rewriting:
            if case .recording = phase {
                return
            }
            hotkeyMonitor?.notifyRecordingEndedExternally()
            return
        default:
            break
        }

        stopMicrophoneTest()
        editObserver.cancel()
        audioPlayback.stop()
        dismissTask?.cancel()
        permissions = PermissionManager.currentStatus()
        guard permissions.microphone else {
            hotkeyMonitor?.notifyRecordingEndedExternally()
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Microphone permission required"))
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.4)
            return
        }
        guard permissions.accessibility else {
            hotkeyMonitor?.notifyRecordingEndedExternally()
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Accessibility permission required"))
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.6)
            return
        }

        let captured: CapturedContext
        if case .selectionPreview = phase,
           mode == .dictation,
           let existing = selectionEditSession {
            // Follow-up voice instruction round on the active Selection Edit draft.
            captured = existing.context
        } else {
            selectionEditSession = nil
            let requested: DictationMode? = (mode == .translation) ? .translation : nil
            let targetLang: TranslationLanguage? = (mode == .translation) ? settings.activeTranslationLanguage : nil
            captured = ContextCapture.capture(
                overrides: appStyleRules,
                readSelection: settings.enableSelectionEdit,
                requestedMode: requested,
                translationTargetLanguage: targetLang
            )
        }
        activeContext = captured
        waveformLevels = Array(repeating: 0.08, count: 16)
        liveSegmentCount = 0
        livePreviewText = ""

        do {
            try audioRecorder.start(config: currentAudioCaptureConfig) { [weak self] level in
                Task { @MainActor in
                    self?.pushWaveformLevel(level)
                }
            }
            recordingStartedAt = ProcessInfo.processInfo.systemUptime
            phase = .recording(locked: locked)
            SoundFeedback.play(locked ? .recordingLocked : .recordingStart, enabled: settings.enableInteractionSounds)
            capsuleController.show()

            if settings.enableLiveCursorDraft,
               let session = LiveDraftSession(
                   context: captured,
                   excludedBundleIDs: settings.imeExcludedBundleIDs
               ),
               session.isIMEAvailable {
                liveDraftSession = session
            } else {
                liveDraftSession = nil
            }
            isLiveCursorDraftActive = (liveDraftSession != nil)

            // Start live SileroVAD chunked + interim transcription if models are warm in memory.
            if settings.enableStreamingVAD && asrLoaded && vadLoaded {
                usingStreamingForCurrentRecording = true
                startStreamingLoop(captured: captured)
            } else {
                usingStreamingForCurrentRecording = false
            }
        } catch {
            hotkeyMonitor?.notifyRecordingEndedExternally()
            lastError = error.localizedDescription
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Audio capture failed"))
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.2)
        }
    }

    private func startStreamingLoop(captured: CapturedContext) {
        streamingTask?.cancel()
        activeStreamingSessionID = nil
        streamingLoopRunning = true

        let modelID = settings.effectiveASRModelID
        let asrBackend = settings.asrBackend
        let omlxURL = settings.omlxBaseURL
        let vadID = settings.vadModelID
        let forcedLang = settings.forcedLanguage
        let vadConfig: StreamingVADChunker.Config = settings.enableWhisperMode ? .whisper : .standard
        let asrContext = PromptBuilder.buildASRContext(
            dictionary: dictionaryEntries,
            context: captured
        )

        streamingTask = Task { [weak self] in
            guard let self else { return }
            do {
                let sessionID = try await self.asrEngine.beginStreamingSession(
                    modelID: modelID,
                    vadModelID: vadID,
                    baseContext: asrContext,
                    forcedLanguage: forcedLang,
                    enableInterimASR: true,
                    vadConfig: vadConfig,
                    backend: asrBackend,
                    omlxBaseURL: omlxURL
                )
                guard !Task.isCancelled, self.streamingLoopRunning else {
                    if let sessionID {
                        await self.asrEngine.cancelStreamingSession(id: sessionID)
                    }
                    return
                }
                self.activeStreamingSessionID = sessionID

                while !Task.isCancelled && self.streamingLoopRunning {
                    let chunk = self.audioRecorder.drainNewSamples()
                    if chunk.isEmpty {
                        try? await Task.sleep(for: .milliseconds(35))
                        continue
                    }
                    guard !Task.isCancelled && self.streamingLoopRunning else { break }

                    if let update = try await self.asrEngine.processStreamingSamples(chunk) {
                        self.liveSegmentCount = update.completedSegmentCount
                        if update.transcriptChanged && !update.fullLiveTranscript.isEmpty {
                            self.livePreviewText = update.fullLiveTranscript
                            if let draft = self.liveDraftSession, self.streamingLoopRunning {
                                let applied = await draft.apply(targetText: update.fullLiveTranscript)
                                if !applied && !draft.isIMEAvailable {
                                    self.isLiveCursorDraftActive = false
                                }
                            }
                        }
                    }

                    // Only sleep when fewer than one VAD frame (32 ms) has accumulated during inference.
                    if !Task.isCancelled && self.streamingLoopRunning {
                        try? await Task.sleep(for: .milliseconds(25))
                    }
                }
            } catch {
                self.usingStreamingForCurrentRecording = false
            }
        }
    }

    func cancelRecording() {
        let wasDeliberateCancel: Bool
        if case .recording(let locked) = phase {
            let heldDuration = ProcessInfo.processInfo.systemUptime - recordingStartedAt
            wasDeliberateCancel = locked || heldDuration >= 0.28
        } else {
            wasDeliberateCancel = false
        }

        streamingLoopRunning = false
        streamingTask?.cancel()
        streamingTask = nil
        let sessionIDToCancel = activeStreamingSessionID
        activeStreamingSessionID = nil
        usingStreamingForCurrentRecording = false

        let draft = liveDraftSession
        liveDraftSession = nil

        if sessionIDToCancel != nil {
            asrEngine.markReleasePending()
        }
        audioRecorder.stopAndDiscard()
        liveSegmentCount = 0
        livePreviewText = ""
        isLiveCursorDraftActive = false
        waveformLevels = Array(repeating: 0.08, count: 16)

        if selectionEditSession != nil {
            // Cancelling a follow-up round returns cleanly to the existing selection draft card.
            phase = .selectionPreview
            capsuleController.show()
        } else {
            activeContext = nil
            phase = .idle
            capsuleController.hide()
        }

        if wasDeliberateCancel {
            SoundFeedback.play(.recordingCancel, enabled: settings.enableInteractionSounds)
        }

        Task {
            await draft?.cancel()
            if let sessionIDToCancel {
                await asrEngine.cancelStreamingSession(id: sessionIDToCancel)
            }
        }
    }

    func commitRecording() {
        guard case .recording = phase else { return }

        let useStreaming = usingStreamingForCurrentRecording
        let activeStreamingTask = streamingTask
        let sessionIDToCancel = activeStreamingSessionID
        let activeDraft = liveDraftSession
        streamingLoopRunning = false
        streamingTask = nil
        activeStreamingSessionID = nil
        usingStreamingForCurrentRecording = false
        liveDraftSession = nil

        let captured = activeContext ?? CapturedContext(
            bundleID: "",
            appName: "Unknown",
            windowTitle: "",
            scene: .general,
            customInstruction: "",
            selectedText: ""
        )

        let dictionarySnapshot = dictionaryEntries
        let settingsSnapshot = settings

        if useStreaming {
            // Suppress any queued throwaway interim ASR pass so release jumps straight to the final tail pass.
            asrEngine.markReleasePending()
            let (remainingSamples, allSamples, totalDuration) = audioRecorder.stopAndDrainRemaining()
            guard totalDuration >= 0.25 else {
                Task {
                    await activeDraft?.cancel()
                    if let sessionIDToCancel {
                        await asrEngine.cancelStreamingSession(id: sessionIDToCancel)
                    }
                }
                if selectionEditSession != nil {
                    phase = .selectionPreview
                    capsuleController.show()
                } else {
                    resetIdleUI()
                }
                return
            }

            SoundFeedback.play(.recordingCommit, enabled: settingsSnapshot.enableInteractionSounds)
            phase = .transcribing
            capsuleController.show()
            pendingRewriteDraftSession = activeDraft
            activeDraft?.armRewriteGuard()

            Task { [weak self] in
                guard let self else { return }
                await activeStreamingTask?.value

                do {
                    let asr = try await self.asrEngine.finishStreamingSession(remainingSamples: remainingSamples)
                    await self.finishAfterASR(
                        asr: asr,
                        audioDuration: max(asr.speechDurationSeconds, totalDuration),
                        recordedSamples: allSamples,
                        captured: captured,
                        dictionarySnapshot: dictionarySnapshot,
                        settingsSnapshot: settingsSnapshot,
                        draftSession: activeDraft
                    )
                } catch {
                    if self.pendingRewriteDraftSession === activeDraft {
                        self.pendingRewriteDraftSession = nil
                    }
                    await activeDraft?.cancel()
                    self.handlePipelineError(error)
                }
            }
        } else {
            let recorded = audioRecorder.stop()
            guard recorded.durationSeconds >= 0.25, !recorded.samples.isEmpty else {
                Task { await activeDraft?.cancel() }
                if selectionEditSession != nil {
                    phase = .selectionPreview
                    capsuleController.show()
                } else {
                    resetIdleUI()
                }
                return
            }

            SoundFeedback.play(.recordingCommit, enabled: settingsSnapshot.enableInteractionSounds)
            phase = .transcribing
            capsuleController.show()
            pendingRewriteDraftSession = activeDraft
            activeDraft?.armRewriteGuard()

            Task { [weak self] in
                guard let self else { return }
                do {
                    let asrContext = PromptBuilder.buildASRContext(
                        dictionary: dictionarySnapshot,
                        context: captured
                    )
                    let asr = try await self.asrEngine.transcribe(
                        samples: recorded.samples,
                        modelID: settingsSnapshot.effectiveASRModelID,
                        context: asrContext,
                        forcedLanguage: settingsSnapshot.forcedLanguage,
                        backend: settingsSnapshot.asrBackend,
                        omlxBaseURL: settingsSnapshot.omlxBaseURL
                    )
                    self.asrLoaded = true
                    await self.finishAfterASR(
                        asr: asr,
                        audioDuration: recorded.durationSeconds,
                        recordedSamples: recorded.samples,
                        captured: captured,
                        dictionarySnapshot: dictionarySnapshot,
                        settingsSnapshot: settingsSnapshot,
                        draftSession: activeDraft
                    )
                } catch {
                    if self.pendingRewriteDraftSession === activeDraft {
                        self.pendingRewriteDraftSession = nil
                    }
                    await activeDraft?.cancel()
                    self.handlePipelineError(error)
                }
            }
        }
    }

    private func finishAfterASR(
        asr: ASRResult,
        audioDuration: Double,
        recordedSamples: [Float],
        captured: CapturedContext,
        dictionarySnapshot: [DictionaryEntry],
        settingsSnapshot: AppSettings,
        draftSession: LiveDraftSession?
    ) async {
        pendingRewriteDraftSession = draftSession
        defer {
            if pendingRewriteDraftSession === draftSession {
                pendingRewriteDraftSession = nil
            }
        }

        guard !asr.text.isEmpty else {
            await draftSession?.cancel()
            if selectionEditSession != nil {
                phase = .selectionPreview
                capsuleController.show()
            } else {
                resetIdleUI()
            }
            return
        }

        do {
            // Re-sync the latest selected translation target language in case the user switched it on the Voice Bar mid-speech.
            var effectiveContext = captured
            if effectiveContext.effectiveMode == .translation {
                effectiveContext.translationTargetLanguage = activeContext?.translationTargetLanguage ?? settings.activeTranslationLanguage
            }

            // Immediately show the complete raw transcript at the cursor before LLM polishing begins.
            livePreviewText = asr.text
            if let draftSession, draftSession.insertedText != asr.text {
                let applied = await draftSession.apply(targetText: asr.text)
                if !applied && !draftSession.isIMEAvailable {
                    isLiveCursorDraftActive = false
                }
            }

            var finalText = asr.text
            var llmMs = 0

            let shouldRunLLM = settingsSnapshot.enableLLMRewrite
                || effectiveContext.effectiveMode == .translation
                || effectiveContext.effectiveMode == .selectionEdit

            if shouldRunLLM {
                phase = .rewriting
                let priorTurns = (effectiveContext.effectiveMode == .selectionEdit)
                    ? (selectionEditSession?.turns ?? [])
                    : []
                let personalSummary = settingsSnapshot.enablePersonalStyleLearning
                    ? styleProfile.styleSummary
                    : ""
                let prompts = PromptBuilder.buildRewritePrompts(
                    rawTranscript: asr.text,
                    context: effectiveContext,
                    dictionary: dictionarySnapshot,
                    globalInstruction: settingsSnapshot.customGlobalInstruction,
                    selectionPriorTurns: priorTurns,
                    personalStyleSummary: personalSummary
                )
                let llm = try await llmEngine.rewrite(
                    prompts: prompts,
                    modelID: settingsSnapshot.effectiveLLMModelID,
                    backend: settingsSnapshot.llmBackend,
                    omlxBaseURL: settingsSnapshot.omlxBaseURL
                ) { [weak self] progress in
                    Task { @MainActor in
                        self?.llmDownloadProgress = progress
                    }
                }
                llmLoaded = true
                llmMs = llm.elapsedMs
                if !llm.text.isEmpty {
                    finalText = llm.text
                }
            }

            // Multi-turn Selection Voice Edit: present interactive preview card so the user can iterate or confirm replace.
            if effectiveContext.effectiveMode == .selectionEdit {
                activeSelectionAudioSamples = recordedSamples
                let turn = SelectionEditTurn(
                    instruction: asr.text,
                    result: finalText,
                    asrMs: asr.tailElapsedMs,
                    llmMs: llmMs,
                    audioDurationSeconds: audioDuration
                )
                if var existing = selectionEditSession {
                    existing.turns.append(turn)
                    selectionEditSession = existing
                } else {
                    selectionEditSession = SelectionEditSession(
                        targetPID: effectiveContext.targetPID,
                        context: effectiveContext,
                        originalSelection: effectiveContext.selectedText,
                        turns: [turn]
                    )
                }
                liveSegmentCount = 0
                livePreviewText = ""
                isLiveCursorDraftActive = false
                phase = .selectionPreview
                capsuleController.show()
                return
            }

            var rewriteSkippedByUser = false
            var didDeliverFinalText = false
            var copiedInsteadOfInjected = false

            if let draftSession {
                let committedInPlace = await draftSession.commit(finalText: finalText)
                let outcome = LiveDraftSession.resolveCommitOutcome(
                    committedInPlace: committedInPlace,
                    hasUserIntervened: draftSession.hasUserIntervened,
                    hadInsertedDraft: !draftSession.insertedText.isEmpty,
                    isTargetFrontmost: ContextCapture.isTargetStillFocused(for: effectiveContext)
                )
                switch outcome {
                case .committedInPlace:
                    didDeliverFinalText = true
                case .skippedByUser:
                    rewriteSkippedByUser = true
                case .fallbackToPaste:
                    TextInjector.inject(finalText)
                    didDeliverFinalText = true
                case .fallbackToClipboard:
                    let pb = NSPasteboard.general
                    pb.clearContents()
                    pb.setString(finalText, forType: .string)
                    copiedInsteadOfInjected = true
                }
            } else {
                if ContextCapture.isTargetStillFocused(for: effectiveContext) {
                    TextInjector.inject(finalText)
                    didDeliverFinalText = true
                } else {
                    let pb = NSPasteboard.general
                    pb.clearContents()
                    pb.setString(finalText, forType: .string)
                    copiedInsteadOfInjected = true
                }
            }

            persistHistoryRecord(
                appName: effectiveContext.appName,
                bundleID: effectiveContext.bundleID,
                mode: effectiveContext.effectiveMode,
                rawTranscript: asr.text,
                finalText: finalText,
                selectedText: effectiveContext.selectedText,
                asrMs: asr.tailElapsedMs,
                llmMs: llmMs,
                audioDuration: audioDuration,
                samples: recordedSamples
            )

            // Schedule 12-second Accessibility diff check only when finalText was actually delivered
            // into a regular app (skips ephemeral floating overlays and aborted deliveries).
            if didDeliverFinalText,
               effectiveContext.effectiveMode == .dictation,
               !effectiveContext.isFloatingOverlay,
               settingsSnapshot.enableAutoDictionaryLearning,
               !rewriteSkippedByUser {
                editObserver.scheduleObservation(
                    targetPID: effectiveContext.targetPID,
                    bundleID: effectiveContext.bundleID,
                    insertedText: finalText
                ) { [weak self] corrections in
                    self?.recordAutoLearnedCorrections(corrections)
                }
            }

            if rewriteSkippedByUser || (!didDeliverFinalText && !copiedInsteadOfInjected) {
                resetIdleUI()
            } else {
                let perceivedMs = asr.tailElapsedMs + llmMs
                phase = .completed(
                    copiedInsteadOfInjected
                        ? String(localized: "Copied to clipboard")
                        : "\(perceivedMs) ms"
                )
                activeContext = nil
                liveSegmentCount = 0
                livePreviewText = ""
                isLiveCursorDraftActive = false
                scheduleCapsuleDismiss(after: copiedInsteadOfInjected ? 2.0 : 1.0)
            }
        } catch {
            draftSession?.finish()
            handlePipelineError(error)
        }
    }

    private func handlePipelineError(_ error: Error) {
        lastError = error.localizedDescription
        SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
        phase = .error(String(localized: "Failed: \(error.localizedDescription)"))
        activeContext = nil
        liveSegmentCount = 0
        livePreviewText = ""
        isLiveCursorDraftActive = false
        scheduleCapsuleDismiss(after: 2.8)
    }

    private func resetIdleUI() {
        phase = .idle
        activeContext = nil
        liveSegmentCount = 0
        livePreviewText = ""
        isLiveCursorDraftActive = false
        capsuleController.hide()
    }

    private func pushWaveformLevel(_ level: Float) {
        guard case .recording = phase else { return }
        waveformLevels.removeFirst()
        waveformLevels.append(max(0.08, level))
    }

    private func scheduleCapsuleDismiss(after seconds: Double) {
        dismissTask?.cancel()
        dismissTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(seconds))
            guard !Task.isCancelled, let self else { return }
            if !self.phase.isBusy {
                self.phase = .idle
                self.capsuleController.hide()
            }
        }
    }

    // MARK: - Database, History Archive & Personalization Operations

    func reloadDatabase() {
        guard let database else { return }
        dictionaryEntries = (try? database.listDictionaryEntries()) ?? []
        appStyleRules = (try? database.listAppStyleRules()) ?? []
        historyRecords = (try? database.listHistory()) ?? []
    }

    func refreshAudioArchiveSize() {
        guard let audioArchive else {
            audioArchiveBytes = 0
            return
        }
        Task.detached(priority: .utility) {
            let bytes = audioArchive.totalDiskBytes()
            await MainActor.run { [weak self] in
                self?.audioArchiveBytes = bytes
            }
        }
    }

    func audioURL(for record: DictationRecord) -> URL? {
        guard !record.audioFile.isEmpty else { return nil }
        return audioArchive?.fileURL(for: record.audioFile)
    }

    private func persistHistoryRecord(
        appName: String,
        bundleID: String,
        mode: DictationMode,
        rawTranscript: String,
        finalText: String,
        selectedText: String,
        asrMs: Int,
        llmMs: Int,
        audioDuration: Double,
        samples: [Float]
    ) {
        guard settings.shouldSaveHistory, let database else { return }

        // Periodically enforce history retention for long-running menu-bar sessions (hourly).
        let nowUptime = ProcessInfo.processInfo.systemUptime
        if settings.historyRetention.cutoffDate() != nil, (nowUptime - lastRetentionPruneAt) >= 3_600 {
            applyHistoryRetentionPolicy()
        }

        var savedAudioFilename = ""
        var evictedAudioFilenames: [String] = []
        if !samples.isEmpty, let audioArchive {
            let maxBytes = Int64(max(50, settings.audioArchiveMaxMB)) * 1024 * 1024
            if let saved = try? audioArchive.saveAndEnforceBudget(samples: samples, maxDiskBytes: maxBytes) {
                savedAudioFilename = saved.filename
                evictedAudioFilenames = saved.evictedFilenames
            }
            refreshAudioArchiveSize()
        }

        if !evictedAudioFilenames.isEmpty {
            try? database.clearAudioFileReferences(evictedAudioFilenames)
            let evictedSet = Set(evictedAudioFilenames)
            for idx in historyRecords.indices where evictedSet.contains(historyRecords[idx].audioFile) {
                historyRecords[idx].audioFile = ""
            }
        }

        if let record = try? database.appendHistory(
            appName: appName,
            bundleID: bundleID,
            mode: mode,
            rawTranscript: rawTranscript,
            finalText: finalText,
            selectedText: selectedText,
            asrMs: asrMs,
            llmMs: llmMs,
            audioDurationSeconds: audioDuration,
            audioFile: savedAudioFilename
        ) {
            historyRecords.insert(record, at: 0)
            refreshAnalytics()
            refreshStyleBaseline()

            let dictationCount = historyRecords.filter { $0.mode == .dictation }.count
            if settings.enablePersonalStyleLearning,
               llmLoaded,
               !isDistillingStyle,
               StyleLearner.shouldTriggerAutoDistillation(
                totalDictations: dictationCount,
                lastAnalyzedCount: lastStyleDistillCount
               ) {
                Task { [weak self] in
                    await self?.distillPersonalStyle()
                }
            }
        } else if !savedAudioFilename.isEmpty {
            audioArchive?.delete(filename: savedAudioFilename)
            refreshAudioArchiveSize()
        }
    }

    func applyHistoryRetentionPolicy() {
        guard let database else { return }
        lastRetentionPruneAt = ProcessInfo.processInfo.systemUptime
        if let cutoff = settings.historyRetention.cutoffDate() {
            if let removedAudio = try? database.pruneHistory(olderThan: cutoff), !removedAudio.isEmpty {
                audioArchive?.delete(filenames: removedAudio)
            }
            historyRecords = (try? database.listHistory()) ?? historyRecords
            refreshAnalytics()
            refreshAudioArchiveSize()
        }
    }

    private func enforceAudioArchiveBudgetNow() {
        guard let audioArchive else { return }
        let maxBytes = Int64(max(50, settings.audioArchiveMaxMB)) * 1024 * 1024
        Task.detached(priority: .utility) {
            let evicted = audioArchive.enforceDiskBudget(maxBytes: maxBytes)
            let bytes = audioArchive.totalDiskBytes()
            await MainActor.run { [weak self] in
                guard let self else { return }
                self.audioArchiveBytes = bytes
                if !evicted.isEmpty {
                    try? self.database?.clearAudioFileReferences(evicted)
                    let evictedSet = Set(evicted)
                    for idx in self.historyRecords.indices where evictedSet.contains(self.historyRecords[idx].audioFile) {
                        self.historyRecords[idx].audioFile = ""
                    }
                }
            }
        }
    }

    func retryHistoryRecord(_ record: DictationRecord, reTranscribeAudio: Bool) async {
        guard retryingHistoryID == nil, !phase.isBusy else { return }
        retryingHistoryID = record.id
        defer { retryingHistoryID = nil }

        do {
            let classified = SceneClassifier.classify(
                bundleID: record.bundleID,
                windowTitle: "",
                overrides: appStyleRules
            )
            let context = CapturedContext(
                bundleID: record.bundleID,
                appName: record.appName,
                windowTitle: "",
                scene: classified.scene,
                customInstruction: classified.customInstruction,
                selectedText: record.selectedText,
                requestedMode: record.mode == .translation ? .translation : nil,
                translationTargetLanguage: record.mode == .translation ? settings.activeTranslationLanguage : nil
            )

            var rawText = record.rawTranscript
            var asrMs = record.asrMs

            if reTranscribeAudio, let audioArchive, !record.audioFile.isEmpty {
                let samples = try audioArchive.loadSamples16kMono(filename: record.audioFile)
                let asrContext = PromptBuilder.buildASRContext(dictionary: dictionaryEntries, context: context)
                let asrResult = try await asrEngine.transcribe(
                    samples: samples,
                    modelID: settings.effectiveASRModelID,
                    context: asrContext,
                    forcedLanguage: settings.forcedLanguage,
                    backend: settings.asrBackend,
                    omlxBaseURL: settings.omlxBaseURL
                )
                asrLoaded = true
                if !asrResult.text.isEmpty {
                    rawText = asrResult.text
                    asrMs = asrResult.elapsedMs
                }
            }

            var finalText = rawText
            var llmMs = 0
            if settings.enableLLMRewrite || record.mode != .dictation {
                let prompts = PromptBuilder.buildRewritePrompts(
                    rawTranscript: rawText,
                    context: context,
                    dictionary: dictionaryEntries,
                    globalInstruction: settings.customGlobalInstruction,
                    personalStyleSummary: settings.enablePersonalStyleLearning ? styleProfile.styleSummary : ""
                )
                let llm = try await llmEngine.rewrite(
                    prompts: prompts,
                    modelID: settings.effectiveLLMModelID,
                    backend: settings.llmBackend,
                    omlxBaseURL: settings.omlxBaseURL
                )
                llmLoaded = true
                llmMs = llm.elapsedMs
                if !llm.text.isEmpty {
                    finalText = llm.text
                }
            }

            try database?.updateHistoryResult(
                id: record.id,
                rawTranscript: rawText,
                finalText: finalText,
                asrMs: asrMs,
                llmMs: llmMs
            )

            if let idx = historyRecords.firstIndex(where: { $0.id == record.id }) {
                historyRecords[idx].rawTranscript = rawText
                historyRecords[idx].finalText = finalText
                historyRecords[idx].asrMs = asrMs
                historyRecords[idx].llmMs = llmMs
            }
            lastError = nil
        } catch {
            lastError = error.localizedDescription
        }
    }

    func addDictionaryEntry(
        spokenForm: String,
        writtenForm: String,
        notes: String,
        source: DictionaryEntrySource = .manual,
        category: String = ""
    ) {
        guard let database, !writtenForm.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        if let added = try? database.addDictionaryEntry(
            spokenForm: spokenForm,
            writtenForm: writtenForm,
            notes: notes,
            source: source,
            category: category
        ) {
            dictionaryEntries.insert(added, at: 0)
        }
    }

    func updateDictionaryEntry(_ entry: DictionaryEntry) {
        guard let database, !entry.writtenForm.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        try? database.updateDictionaryEntry(entry)
        if let idx = dictionaryEntries.firstIndex(where: { $0.id == entry.id }) {
            dictionaryEntries[idx] = entry
        }
    }

    func deleteDictionaryEntry(id: Int64) {
        guard let database else { return }
        try? database.deleteDictionaryEntry(id: id)
        dictionaryEntries.removeAll { $0.id == id }
    }

    @discardableResult
    func importDictionaryCSV(_ csvText: String) -> Int {
        guard let database else { return 0 }
        let items = DictionaryCSV.parse(csvText)
        guard !items.isEmpty else { return 0 }

        var existingKeys = Set(dictionaryEntries.map {
            "\($0.spokenForm.lowercased())|\($0.writtenForm.lowercased())"
        })
        var imported = 0
        for item in items {
            let key = "\(item.spokenForm.lowercased())|\(item.writtenForm.lowercased())"
            guard existingKeys.insert(key).inserted else { continue }
            if let added = try? database.addDictionaryEntry(
                spokenForm: item.spokenForm,
                writtenForm: item.writtenForm,
                notes: item.notes,
                source: .manual,
                category: item.category
            ) {
                dictionaryEntries.insert(added, at: 0)
                imported += 1
            }
        }
        return imported
    }

    func exportDictionaryCSV() -> String {
        DictionaryCSV.export(entries: dictionaryEntries)
    }

    func recordAutoLearnedCorrections(_ corrections: [LearnedCorrection]) {
        guard settings.enableAutoDictionaryLearning, let database else { return }
        var existingKeys = Set(dictionaryEntries.map {
            "\($0.spokenForm.lowercased())|\($0.writtenForm.lowercased())"
        })
        for c in corrections {
            let key = "\(c.spokenForm.lowercased())|\(c.writtenForm.lowercased())"
            guard existingKeys.insert(key).inserted else { continue }
            if let added = try? database.addDictionaryEntry(
                spokenForm: c.spokenForm,
                writtenForm: c.writtenForm,
                notes: "",
                source: .autoLearned,
                category: "Auto-added"
            ) {
                dictionaryEntries.insert(added, at: 0)
            }
        }
    }

    func refreshStyleBaseline() {
        let updated = StyleLearner.analyzeBaseline(
            records: historyRecords,
            existing: styleProfile,
            overrides: appStyleRules
        )
        styleProfile = updated
        updated.save()
    }

    func distillPersonalStyle() async {
        guard !isDistillingStyle, !phase.isBusy else { return }
        let totalDictations = historyRecords.filter { $0.mode == .dictation }.count
        let samples = historyRecords
            .filter { $0.mode == .dictation && $0.finalText.count >= 8 }
            .prefix(24)
            .map(\.finalText)
        guard samples.count >= 3 else {
            lastStyleDistillCount = totalDictations
            styleProfile.lastDistilledRecordCount = totalDictations
            refreshStyleBaseline()
            return
        }

        let startGen = styleProfileGeneration
        isDistillingStyle = true
        defer { isDistillingStyle = false }

        do {
            let prompts = StyleLearner.buildDistillationPrompts(samples: Array(samples))
            let result = try await llmEngine.rewrite(
                prompts: prompts,
                modelID: settings.effectiveLLMModelID,
                backend: settings.llmBackend,
                omlxBaseURL: settings.omlxBaseURL
            )
            llmLoaded = true
            // Do not overwrite if the user clicked "Reset Profile" or "Clear All" while distillation was in flight.
            guard styleProfileGeneration == startGen else { return }

            let base = StyleLearner.analyzeBaseline(
                records: historyRecords,
                existing: styleProfile,
                overrides: appStyleRules
            )
            if var distilled = StyleLearner.parseDistilledJSON(result.text, into: base) {
                distilled.lastDistilledRecordCount = totalDictations
                styleProfile = distilled
                distilled.save()
            } else {
                var updated = base
                updated.lastDistilledRecordCount = totalDictations
                styleProfile = updated
                updated.save()
            }
            lastStyleDistillCount = totalDictations
        } catch {
            lastError = error.localizedDescription
        }
    }

    func resetStyleProfile() {
        styleProfileGeneration &+= 1
        PersonalStyleProfile.clear()
        styleProfile = PersonalStyleProfile()
        lastStyleDistillCount = 0
        refreshStyleBaseline()
    }

    func saveAppStyleRule(_ rule: AppStyleRule) {
        guard let database, !rule.bundleID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        try? database.upsertAppStyleRule(rule)
        appStyleRules = (try? database.listAppStyleRules()) ?? appStyleRules
    }

    func deleteAppStyleRule(bundleID: String) {
        guard let database else { return }
        try? database.deleteAppStyleRule(bundleID: bundleID)
        appStyleRules.removeAll { $0.bundleID == bundleID }
    }

    func deleteHistory(id: Int64) {
        guard let database else { return }
        if audioPlayback.playingRecordID == id {
            audioPlayback.stop()
        }
        if let audioFile = historyRecords.first(where: { $0.id == id })?.audioFile, !audioFile.isEmpty {
            audioArchive?.delete(filename: audioFile)
            refreshAudioArchiveSize()
        }
        try? database.deleteHistory(id: id)
        historyRecords.removeAll { $0.id == id }
        refreshAnalytics()
        refreshStyleBaseline()
    }

    func clearHistory() {
        guard let database else { return }
        audioPlayback.stop()
        audioArchive?.deleteAll()
        audioArchiveBytes = 0
        try? database.clearHistory()
        historyRecords.removeAll()
        styleProfileGeneration &+= 1
        PersonalStyleProfile.clear()
        styleProfile = PersonalStyleProfile()
        lastStyleDistillCount = 0
        refreshAnalytics()
        refreshStyleBaseline()
    }

    private func shortModelName(_ id: String) -> String {
        let afterSlash = id.split(separator: "/").last.map(String.init) ?? id
        if let sep = afterSlash.range(of: "--") {
            let suffix = String(afterSlash[sep.upperBound...])
            if !suffix.isEmpty { return suffix }
        }
        return afterSlash
    }
}
