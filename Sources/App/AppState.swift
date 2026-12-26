import AppKit
import Foundation
import Observation

enum PipelinePhase: Equatable, Sendable {
    case idle
    case loadingModels(String)
    case recording(locked: Bool)
    case transcribing
    case rewriting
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
    var liveSegmentCount: Int = 0
    var livePreviewText: String = ""
    var isLiveCursorDraftActive: Bool = false

    var availableMicrophones: [AudioInputDevice] = []
    var isTestingMicrophone: Bool = false
    var micTestLevel: Float = 0

    var launchAtLoginStatus: LaunchAtLoginStatus = .disabled
    var cachedModels: [CachedModelInfo] = []
    var isScanningCache: Bool = false

    var dictionaryEntries: [DictionaryEntry] = []
    var appStyleRules: [AppStyleRule] = []
    var historyRecords: [DictationRecord] = []

    var lastError: String?

    private let database: DatabaseStore?
    private let audioRecorder = AudioRecorder()
    private let micTestRecorder = AudioRecorder()
    private let asrEngine = LocalASREngine()
    private let llmEngine = LocalLLMEngine()
    private var hotkeyMonitor: HotkeyMonitor?
    private var deviceObserver: AudioDeviceObserver?
    private let capsuleController = FloatingCapsuleController()
    private var dismissTask: Task<Void, Never>?
    private var modelLoadTask: Task<Void, Never>?
    private var permissionTimer: Timer?
    private var streamingTask: Task<Void, Never>?
    private var streamingLoopRunning: Bool = false
    private var usingStreamingForCurrentRecording: Bool = false
    private var liveDraftSession: LiveDraftSession?
    private var pendingRewriteDraftSession: LiveDraftSession?
    private var isDashboardVisible: Bool = false
    private var recordingStartedAt: TimeInterval = 0

    var currentAudioCaptureConfig: AudioCaptureConfig {
        AudioCaptureConfig(
            deviceUID: settings.selectedMicrophoneUID,
            backgroundAudioMode: settings.backgroundAudioMode,
            whisperMode: settings.enableWhisperMode
        )
    }

    var configuredModelIDs: Set<String> {
        [settings.asrModelID, settings.llmModelID, settings.vadModelID]
    }

    var totalCachedModelBytes: Int64 {
        cachedModels.reduce(0) { $0 + $1.sizeBytes }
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
            reloadDatabase()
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
            setupHotkeyMonitor()
            startPermissionPolling()

            if settings.enableAutoPreload {
                startPreloadModels()
            }
        } else {
            self.database = nil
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
            triggerKey: settings.triggerKey,
            onAction: { [weak self] action in
                Task { @MainActor in
                    self?.handleHotkeyAction(action)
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

    func startHotkeyMonitor() {
        guard let hotkeyMonitor else { return }
        isHotkeyActive = hotkeyMonitor.start()
    }

    func updateSettings(_ mutate: (inout AppSettings) -> Void) {
        let oldKey = settings.triggerKey
        let oldASR = settings.asrModelID
        let oldLLM = settings.llmModelID
        let oldAppearance = settings.appearance
        let oldShowInDock = settings.showInDock
        let oldAudioConfig = currentAudioCaptureConfig
        let oldSounds = settings.enableInteractionSounds

        mutate(&settings)
        settings.save()

        if settings.triggerKey != oldKey {
            hotkeyMonitor?.updateTriggerKey(settings.triggerKey)
        }
        if settings.asrModelID != oldASR {
            asrLoaded = false
            vadLoaded = false
            Task { await asrEngine.unload() }
        }
        if settings.llmModelID != oldLLM {
            llmLoaded = false
            Task { await llmEngine.unload() }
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

            let asrShortName = shortModelName(settings.asrModelID)
            modelStatusMessage = String(localized: "Loading ASR (\(asrShortName))…")
            if case .idle = phase {
                phase = .loadingModels(modelStatusMessage)
            }
            try await asrEngine.load(modelID: settings.asrModelID)
            try Task.checkCancellation()
            asrLoaded = true

            if settings.enableLLMRewrite {
                let llmShortName = shortModelName(settings.llmModelID)
                modelStatusMessage = String(localized: "Loading LLM (\(llmShortName))…")
                if case .loadingModels = phase {
                    phase = .loadingModels(modelStatusMessage)
                }
                try await llmEngine.load(modelID: settings.llmModelID) { [weak self] progress in
                    Task { @MainActor in
                        self?.llmDownloadProgress = progress
                    }
                }
                try Task.checkCancellation()
                llmLoaded = true
                llmDownloadProgress = 1.0
            }

            var loadedModels = [asrShortName]
            if settings.enableLLMRewrite {
                loadedModels.append(shortModelName(settings.llmModelID))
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
        Task.detached(priority: .utility) {
            let scanned = ModelCacheManager.scanCachedModels()
            await MainActor.run { [weak self] in
                guard let self else { return }
                self.cachedModels = scanned
                self.isScanningCache = false
            }
        }
    }

    func deleteCachedModel(_ model: CachedModelInfo) async {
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
        let snapshot = cachedModels
        let active = configuredModelIDs
        do {
            try await Task.detached(priority: .utility) {
                _ = try ModelCacheManager.deleteUnusedModels(from: snapshot, keeping: active)
            }.value
            lastError = nil
        } catch {
            lastError = error.localizedDescription
        }
        refreshModelCache()
    }

    // MARK: - Dictation Flow

    private func handleHotkeyAction(_ action: HotkeyAction) {
        switch action {
        case .startRecording:
            beginRecording(locked: false)
        case .lockRecording:
            if case .recording = phase {
                phase = .recording(locked: true)
                SoundFeedback.play(.recordingLocked, enabled: settings.enableInteractionSounds)
            } else {
                beginRecording(locked: true)
            }
        case .stopAndCommit:
            commitRecording()
        case .cancelRecording:
            cancelRecording()
        }
    }

    func beginRecording(locked: Bool) {
        switch phase {
        case .transcribing, .rewriting:
            return
        default:
            break
        }

        stopMicrophoneTest()
        dismissTask?.cancel()
        permissions = PermissionManager.currentStatus()
        guard permissions.microphone else {
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Microphone permission required"))
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.4)
            return
        }
        guard permissions.accessibility else {
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Accessibility permission required"))
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.6)
            return
        }

        let captured = ContextCapture.capture(
            overrides: appStyleRules,
            readSelection: settings.enableSelectionEdit
        )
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

            if settings.enableLiveCursorDraft {
                liveDraftSession = LiveDraftSession(
                    context: captured,
                    preferIME: settings.enableIMEMarkedDraft
                )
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
            lastError = error.localizedDescription
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Audio capture failed"))
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.2)
        }
    }

    private func startStreamingLoop(captured: CapturedContext) {
        streamingTask?.cancel()
        streamingLoopRunning = true

        let modelID = settings.asrModelID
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
                try await self.asrEngine.beginStreamingSession(
                    modelID: modelID,
                    vadModelID: vadID,
                    baseContext: asrContext,
                    forcedLanguage: forcedLang,
                    enableInterimASR: true,
                    vadConfig: vadConfig
                )

                while !Task.isCancelled && self.streamingLoopRunning {
                    try? await Task.sleep(for: .milliseconds(80))
                    guard !Task.isCancelled && self.streamingLoopRunning else { break }

                    let chunk = self.audioRecorder.drainNewSamples()
                    if !chunk.isEmpty {
                        if let update = try await self.asrEngine.processStreamingSamples(chunk) {
                            self.liveSegmentCount = update.completedSegmentCount
                            if update.transcriptChanged && !update.fullLiveTranscript.isEmpty {
                                self.livePreviewText = update.fullLiveTranscript
                                if let draft = self.liveDraftSession, self.streamingLoopRunning {
                                    await draft.apply(
                                        targetText: update.fullLiveTranscript,
                                        allowLargeRewrite: update.didCommitSegment
                                    )
                                }
                            }
                        }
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
        usingStreamingForCurrentRecording = false

        let draft = liveDraftSession
        liveDraftSession = nil

        audioRecorder.stopAndDiscard()
        activeContext = nil
        liveSegmentCount = 0
        livePreviewText = ""
        isLiveCursorDraftActive = false
        waveformLevels = Array(repeating: 0.08, count: 16)
        phase = .idle
        capsuleController.hide()

        if wasDeliberateCancel {
            SoundFeedback.play(.recordingCancel, enabled: settings.enableInteractionSounds)
        }

        Task {
            await draft?.cancel()
            await asrEngine.cancelStreamingSession()
        }
    }

    func commitRecording() {
        guard case .recording = phase else { return }

        let useStreaming = usingStreamingForCurrentRecording
        let activeStreamingTask = streamingTask
        let activeDraft = liveDraftSession
        streamingLoopRunning = false
        streamingTask = nil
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
            let (remainingSamples, totalDuration) = audioRecorder.stopAndDrainRemaining()
            guard totalDuration >= 0.25 else {
                Task {
                    await activeDraft?.cancel()
                    await asrEngine.cancelStreamingSession()
                }
                resetIdleUI()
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
                resetIdleUI()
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
                        modelID: settingsSnapshot.asrModelID,
                        context: asrContext,
                        forcedLanguage: settingsSnapshot.forcedLanguage
                    )
                    self.asrLoaded = true
                    await self.finishAfterASR(
                        asr: asr,
                        audioDuration: recorded.durationSeconds,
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
            resetIdleUI()
            return
        }

        do {
            // Immediately show the complete raw transcript at the cursor before LLM polishing begins.
            livePreviewText = asr.text
            if let draftSession {
                await draftSession.apply(targetText: asr.text, allowLargeRewrite: true)
            }

            var finalText = asr.text
            var llmMs = 0

            if settingsSnapshot.enableLLMRewrite {
                phase = .rewriting
                let prompts = PromptBuilder.buildRewritePrompts(
                    rawTranscript: asr.text,
                    context: captured,
                    dictionary: dictionarySnapshot,
                    globalInstruction: settingsSnapshot.customGlobalInstruction
                )
                let llm = try await llmEngine.rewrite(
                    prompts: prompts,
                    modelID: settingsSnapshot.llmModelID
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

            var rewriteSkippedByUser = false
            if let draftSession {
                let committedInPlace = await draftSession.commit(finalText: finalText)
                rewriteSkippedByUser = draftSession.hasUserIntervened
                if !committedInPlace && draftSession.insertedText.isEmpty && !draftSession.hasUserIntervened {
                    TextInjector.inject(finalText)
                }
            } else {
                TextInjector.inject(finalText)
            }

            if let record = try? database?.appendHistory(
                appName: captured.appName,
                bundleID: captured.bundleID,
                mode: captured.effectiveMode,
                rawTranscript: asr.text,
                finalText: finalText,
                selectedText: captured.selectedText,
                asrMs: asr.tailElapsedMs,
                llmMs: llmMs,
                audioDurationSeconds: audioDuration
            ) {
                historyRecords.insert(record, at: 0)
            }

            if rewriteSkippedByUser {
                resetIdleUI()
            } else {
                let perceivedMs = asr.tailElapsedMs + llmMs
                phase = .completed("\(perceivedMs) ms")
                activeContext = nil
                liveSegmentCount = 0
                livePreviewText = ""
                isLiveCursorDraftActive = false
                scheduleCapsuleDismiss(after: 1.0)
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

    // MARK: - Database Operations

    func reloadDatabase() {
        guard let database else { return }
        dictionaryEntries = (try? database.listDictionaryEntries()) ?? []
        appStyleRules = (try? database.listAppStyleRules()) ?? []
        historyRecords = (try? database.listHistory()) ?? []
    }

    func addDictionaryEntry(spokenForm: String, writtenForm: String, notes: String) {
        guard let database, !writtenForm.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        if let added = try? database.addDictionaryEntry(
            spokenForm: spokenForm,
            writtenForm: writtenForm,
            notes: notes
        ) {
            dictionaryEntries.insert(added, at: 0)
        }
    }

    func deleteDictionaryEntry(id: Int64) {
        guard let database else { return }
        try? database.deleteDictionaryEntry(id: id)
        dictionaryEntries.removeAll { $0.id == id }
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
        try? database.deleteHistory(id: id)
        historyRecords.removeAll { $0.id == id }
    }

    func clearHistory() {
        guard let database else { return }
        try? database.clearHistory()
        historyRecords.removeAll()
    }

    private func shortModelName(_ id: String) -> String {
        id.split(separator: "/").last.map(String.init) ?? id
    }
}
