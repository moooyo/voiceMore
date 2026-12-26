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
    var phase: PipelinePhase = .idle
    var isHotkeyActive: Bool = false

    var asrLoaded: Bool = false
    var llmLoaded: Bool = false
    var isLoadingModels: Bool = false
    var modelStatusMessage: String = "Models not loaded"
    var llmDownloadProgress: Double = 0

    var waveformLevels: [Float] = Array(repeating: 0.08, count: 16)
    var activeContext: CapturedContext?

    var dictionaryEntries: [DictionaryEntry] = []
    var appStyleRules: [AppStyleRule] = []
    var historyRecords: [DictationRecord] = []

    var lastError: String?

    private let database: DatabaseStore?
    private let audioRecorder = AudioRecorder()
    private let asrEngine = LocalASREngine()
    private let llmEngine = LocalLLMEngine()
    private var hotkeyMonitor: HotkeyMonitor?
    private let capsuleController = FloatingCapsuleController()
    private var dismissTask: Task<Void, Never>?
    private var permissionTimer: Timer?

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
            capsuleController.bind(appState: self)
            setupHotkeyMonitor()
            startPermissionPolling()

            if settings.enableAutoPreload {
                Task { [weak self] in
                    await self?.preloadModels()
                }
            }
        } else {
            self.database = nil
        }
    }

    // MARK: - Lifecycle & Permissions

    func refreshPermissions() {
        let updated = PermissionManager.currentStatus()
        let becameReady = !permissions.inputMonitoring && updated.inputMonitoring
        permissions = updated

        if !isHotkeyActive && (updated.inputMonitoring || updated.accessibility) {
            startHotkeyMonitor()
        } else if becameReady {
            startHotkeyMonitor()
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
        let monitor = HotkeyMonitor(triggerKey: settings.triggerKey) { [weak self] action in
            Task { @MainActor in
                self?.handleHotkeyAction(action)
            }
        }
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

        mutate(&settings)
        settings.save()

        if settings.triggerKey != oldKey {
            hotkeyMonitor?.updateTriggerKey(settings.triggerKey)
        }
        if settings.asrModelID != oldASR {
            asrLoaded = false
            Task { await asrEngine.unload() }
        }
        if settings.llmModelID != oldLLM {
            llmLoaded = false
            Task { await llmEngine.unload() }
        }
    }

    // MARK: - Models

    func preloadModels() async {
        guard !isLoadingModels else { return }
        isLoadingModels = true
        lastError = nil
        llmDownloadProgress = 0
        defer { isLoadingModels = false }

        do {
            modelStatusMessage = "Loading ASR (\(shortModelName(settings.asrModelID)))…"
            if case .idle = phase {
                phase = .loadingModels(modelStatusMessage)
            }
            try await asrEngine.load(modelID: settings.asrModelID)
            asrLoaded = true

            if settings.enableLLMRewrite {
                modelStatusMessage = "Loading LLM (\(shortModelName(settings.llmModelID)))…"
                if case .loadingModels = phase {
                    phase = .loadingModels(modelStatusMessage)
                }
                try await llmEngine.load(modelID: settings.llmModelID) { [weak self] progress in
                    Task { @MainActor in
                        self?.llmDownloadProgress = progress
                    }
                }
                llmLoaded = true
                llmDownloadProgress = 1.0
            }

            modelStatusMessage = "Ready · \(shortModelName(settings.asrModelID))"
                + (settings.enableLLMRewrite ? " + \(shortModelName(settings.llmModelID))" : "")
            if case .loadingModels = phase {
                phase = .idle
            }
        } catch {
            lastError = error.localizedDescription
            modelStatusMessage = "Load failed: \(error.localizedDescription)"
            if case .loadingModels = phase {
                phase = .error("Model load failed")
                scheduleCapsuleDismiss(after: 2.6)
            }
        }
    }

    func unloadModels() async {
        await asrEngine.unload()
        await llmEngine.unload()
        asrLoaded = false
        llmLoaded = false
        llmDownloadProgress = 0
        modelStatusMessage = "Models unloaded from memory"
    }

    // MARK: - Dictation Flow

    private func handleHotkeyAction(_ action: HotkeyAction) {
        switch action {
        case .startRecording:
            beginRecording(locked: false)
        case .lockRecording:
            if case .recording = phase {
                phase = .recording(locked: true)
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

        dismissTask?.cancel()
        permissions = PermissionManager.currentStatus()
        guard permissions.microphone else {
            phase = .error("Microphone permission required")
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.4)
            return
        }

        activeContext = ContextCapture.capture(
            overrides: appStyleRules,
            readSelection: settings.enableSelectionEdit
        )
        waveformLevels = Array(repeating: 0.08, count: 16)

        do {
            try audioRecorder.start { [weak self] level in
                Task { @MainActor in
                    self?.pushWaveformLevel(level)
                }
            }
            phase = .recording(locked: locked)
            capsuleController.show()
        } catch {
            lastError = error.localizedDescription
            phase = .error("Audio capture failed")
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.2)
        }
    }

    func cancelRecording() {
        audioRecorder.stopAndDiscard()
        activeContext = nil
        waveformLevels = Array(repeating: 0.08, count: 16)
        phase = .idle
        capsuleController.hide()
    }

    func commitRecording() {
        guard case .recording = phase else { return }

        let recorded = audioRecorder.stop()
        let captured = activeContext ?? CapturedContext(
            bundleID: "",
            appName: "Unknown",
            windowTitle: "",
            scene: .general,
            customInstruction: "",
            selectedText: ""
        )

        // Ignore ultra-short accidental taps / pure silence (< 0.25s speech)
        guard recorded.durationSeconds >= 0.25, !recorded.samples.isEmpty else {
            phase = .idle
            activeContext = nil
            capsuleController.hide()
            return
        }

        let dictionarySnapshot = dictionaryEntries
        let settingsSnapshot = settings

        phase = .transcribing
        capsuleController.show()

        Task { [weak self] in
            guard let self else { return }
            do {
                let asrContext = PromptBuilder.buildASRContext(
                    dictionary: dictionarySnapshot,
                    context: captured
                )
                let asr = try await asrEngine.transcribe(
                    samples: recorded.samples,
                    modelID: settingsSnapshot.asrModelID,
                    context: asrContext,
                    forcedLanguage: settingsSnapshot.forcedLanguage
                )
                self.asrLoaded = true

                guard !asr.text.isEmpty else {
                    self.phase = .idle
                    self.activeContext = nil
                    self.capsuleController.hide()
                    return
                }

                var finalText = asr.text
                var llmMs = 0

                if settingsSnapshot.enableLLMRewrite {
                    self.phase = .rewriting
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
                    self.llmLoaded = true
                    llmMs = llm.elapsedMs
                    if !llm.text.isEmpty {
                        finalText = llm.text
                    }
                }

                // Inject text into active app cursor / selection
                TextInjector.inject(finalText)

                // Persist local history
                if let record = try? self.database?.appendHistory(
                    appName: captured.appName,
                    bundleID: captured.bundleID,
                    mode: captured.effectiveMode,
                    rawTranscript: asr.text,
                    finalText: finalText,
                    selectedText: captured.selectedText,
                    asrMs: asr.elapsedMs,
                    llmMs: llmMs,
                    audioDurationSeconds: recorded.durationSeconds
                ) {
                    self.historyRecords.insert(record, at: 0)
                }

                let totalMs = asr.elapsedMs + llmMs
                self.phase = .completed("\(totalMs) ms")
                self.activeContext = nil
                self.scheduleCapsuleDismiss(after: 1.0)
            } catch {
                self.lastError = error.localizedDescription
                self.phase = .error("Failed: \(error.localizedDescription)")
                self.activeContext = nil
                self.scheduleCapsuleDismiss(after: 2.8)
            }
        }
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
