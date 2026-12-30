import AppKit
import CoreAudio
import Foundation
import Observation
import os
import OSLog

private let appLogger = Logger(subsystem: "com.voicemore.app", category: "Pipeline")

enum DashboardTab: String, CaseIterable, Identifiable, Sendable {
    case overview = "Overview"
    case history = "History"
    case dictionary = "Dictionary"
    case appStyles = "Writing Style"
    case general = "General & Privacy"
    case audio = "Audio"
    case hotkeys = "Shortcuts & Translation"
    case input = "Input"
    case models = "AI Models"

    static let workspaceTabs: [DashboardTab] = [.overview, .history, .dictionary, .appStyles]
    static let settingsTabs: [DashboardTab] = [.general, .audio, .hotkeys, .input, .models]

    var id: String { rawValue }

    var title: String {
        switch self {
        case .overview: String(localized: "Overview")
        case .history: String(localized: "History")
        case .dictionary: String(localized: "Dictionary")
        case .appStyles: String(localized: "Writing Style")
        case .general: String(localized: "General & Privacy")
        case .audio: String(localized: "Audio")
        case .hotkeys: String(localized: "Shortcuts & Translation")
        case .input: String(localized: "Input")
        case .models: String(localized: "AI Models")
        }
    }

    var symbol: String {
        switch self {
        case .overview: "waveform"
        case .history: "clock"
        case .dictionary: "character.book.closed"
        case .appStyles: "pencil.line"
        case .general: "gearshape"
        case .audio: "mic"
        case .hotkeys: "keyboard"
        case .input: "character.cursor.ibeam"
        case .models: "cube"
        }
    }
}

enum HistoryModeFilter: String, CaseIterable, Identifiable, Sendable {
    case all
    case dictation
    case translation
    case selectionEdit

    var id: String { rawValue }

    var title: String {
        switch self {
        case .all: String(localized: "All")
        case .dictation: String(localized: "history.filter.dictation", defaultValue: "Dictation")
        case .translation: String(localized: "history.filter.translation", defaultValue: "Translation")
        case .selectionEdit: String(localized: "Edit")
        }
    }
}

enum PipelinePhase: Equatable, Sendable {
    case idle
    case loadingModels(String)
    case recording(locked: Bool)
    case transcribing
    case rewriting
    case selectionPreview
    case completed(String)
    case copied(String)
    case keptRaw(final: String)
    case error(String, fix: DashboardTab?)

    var isBusy: Bool {
        switch self {
        case .recording, .transcribing, .rewriting: true
        default: false
        }
    }
}

struct AppSystemStatus: Equatable, Sendable {
    enum Tone: Equatable, Sendable {
        case ready
        case warning
        case neutral
    }

    let tone: Tone
    let text: String
}

struct AppToast: Identifiable {
    let id = UUID()
    let text: String
    let undo: (() -> Void)?
}

struct InstalledSceneApp: Hashable, Sendable {
    let bundleID: String
    let appName: String
}

enum OnboardingModelState: Equatable, Sendable {
    case checking
    case foundOMLX
    case omlxOffline
}

@MainActor
@Observable
final class AppState {
    var settings: AppSettings
    var permissions: PermissionStatus = PermissionManager.currentStatus()
    var imeStatus: IMEInstallStatus = InputSourceSwitcher.status()
    var phase: PipelinePhase = .idle {
        didSet {
            if phase != oldValue {
                updateIdleEscapeConsumption()
                announcePhaseChangeIfNeeded(phase)
            }
        }
    }
    var isHotkeyActive: Bool = false

    // Main window navigation & shared UI state
    var selectedTab: DashboardTab = .overview
    var historyModeFilter: HistoryModeFilter = .all
    var historySearchText: String = ""
    var selectedHistoryID: Int64?
    var toast: AppToast?
    var showOnboardingWizard: Bool = false {
        didSet {
            if showOnboardingWizard != oldValue {
                updatePermissionPollingState()
            }
        }
    }
    var onboardingModelState: OnboardingModelState = .checking
    var openDashboardWindow: (() -> Void)?
    var openOnboardingWindow: (() -> Void)?

    var asrLoaded: Bool = false
    var vadLoaded: Bool = false
    var llmLoaded: Bool = false
    var isLoadingModels: Bool = false
    var modelStatusMessage: String = String(localized: "Models not loaded")

    var waveformLevels: [Float] = Array(repeating: 0.08, count: 17)
    var activeContext: CapturedContext?
    var selectionEditSession: SelectionEditSession?
    var liveSegmentCount: Int = 0
    var livePreviewText: String = ""
    var isLiveCursorDraftActive: Bool = false
    var isVoiceBarHovered: Bool = false

    var configuredTranslationLanguages: [TranslationLanguage] {
        TranslationCatalog.languages(forCodes: settings.translationTargetLanguages)
    }

    var activeTranslationLanguage: TranslationLanguage {
        settings.activeTranslationLanguage
    }

    var availableMicrophones: [AudioInputDevice] = []
    var isTestingMicrophone: Bool = false
    var micTestLevel: Float = 0
    var micTestTick: UInt64 = 0

    var launchAtLoginStatus: LaunchAtLoginStatus = .disabled
    var isCursorInputIndicatorHidden: Bool = false
    var globeKeyUsage: GlobeKeyUsage = .doNothing

    var usesFnShortcut: Bool {
        settings.dictationShortcuts.contains(where: \.usesFnKey)
            || settings.translationShortcuts.contains(where: \.usesFnKey)
    }

    var hasGlobeKeyConflict: Bool {
        usesFnShortcut && globeKeyUsage.isConflictWithFnShortcut
    }

    var omlxAvailableModels: [OMLXModelInfo] = []
    var omlxConnected: Bool = false
    var isCheckingOMLX: Bool = false
    var hasCompletedInitialOMLXCheck: Bool = false
    var hasLoadedOMLXModelList: Bool = false
    var installedSceneApps: [WritingScene: [InstalledSceneApp]] = [:]
    private var hasLoadedInstalledSceneApps: Bool = false

    var styleProfile: PersonalStyleProfile = PersonalStyleProfile.load()
    var isDistillingStyle: Bool = false
    var retryingHistoryID: Int64?
    var audioArchiveBytes: Int64 = 0
    var usageStats: UsageStatistics = .empty
    let audioPlayback = AudioPlaybackController()

    var dictionaryEntries: [DictionaryEntry] = []
    var appStyleRules: [AppStyleRule] = []
    var historyRecords: [DictationRecord] = []

    /// Pending soft-deleted IDs kept invisible until their 5-second undo window commits.
    var pendingDeletedHistoryIDs: Set<Int64> = []
    var pendingDeletedDictionaryIDs: Set<Int64> = []

    var lastError: String?

    var visibleHistoryRecords: [DictationRecord] {
        if pendingDeletedHistoryIDs.isEmpty { return historyRecords }
        return historyRecords.filter { !pendingDeletedHistoryIDs.contains($0.id) }
    }

    var visibleDictionaryEntries: [DictionaryEntry] {
        if pendingDeletedDictionaryIDs.isEmpty { return dictionaryEntries }
        return dictionaryEntries.filter { !pendingDeletedDictionaryIDs.contains($0.id) }
    }

    var isOMLXAddressLocal: Bool {
        OMLXClient.isLocal(settings.omlxBaseURL)
    }

    /// Single source of truth for the sidebar footer and menu bar panel status row.
    var appStatus: AppSystemStatus {
        if !permissions.allGranted {
            return AppSystemStatus(
                tone: .warning,
                text: String(localized: "Permission needed")
            )
        }
        if !omlxConnected && (isCheckingOMLX || !hasCompletedInitialOMLXCheck) {
            return AppSystemStatus(
                tone: .neutral,
                text: String(localized: "Connecting to oMLX")
            )
        }
        if !omlxConnected {
            return AppSystemStatus(
                tone: .warning,
                text: String(localized: "oMLX offline")
            )
        }
        return AppSystemStatus(
            tone: .ready,
            text: isOMLXAddressLocal
                ? String(localized: "Ready · On This Mac")
                : String(localized: "Ready")
        )
    }

    private let database: DatabaseStore?
    private let audioArchive: AudioArchiveStore?
    private let editObserver = PostDictationEditObserver()
    private let audioRecorder = AudioRecorder()
    private let micTestRecorder = AudioRecorder(enableIdleWarmup: false)
    private let asrEngine = LocalASREngine()
    private let llmEngine = LocalLLMEngine()
    private let omlxClient = OMLXClient()
    private var hotkeyMonitor: HotkeyMonitor?
    private var deviceObserver: AudioDeviceObserver?
    let capsuleController = VoiceBarController()
    private var dismissTask: Task<Void, Never>?
    private var pendingDismissSeconds: Double?
    private var toastTask: Task<Void, Never>?
    private var pendingCommitDeleteAction: (() -> Void)?
    private var modelLoadTask: Task<Void, Never>?
    private var prefixWarmupTask: Task<Void, Never>?
    private var onboardingModelTask: Task<Void, Never>?
    private var permissionTimer: Timer?
    private var appActiveObserver: NSObjectProtocol?
    private var workspaceActivateObserver: NSObjectProtocol?
    private var workspaceSleepObserver: NSObjectProtocol?
    private var workspaceResignActiveObserver: NSObjectProtocol?
    private let latestFrontmostPID = OSAllocatedUnfairLock<pid_t>(initialState: 0)
    private var streamingTask: Task<Void, Never>?
    private var pendingCommitTask: Task<Void, Never>?
    private var commitGeneration: UInt64 = 0
    private var activeStreamingSessionID: UUID?
    private var streamingLoopRunning: Bool = false
    private var usingStreamingForCurrentRecording: Bool = false
    private var streamingFailedForCurrentRecording: Bool = false
    private var asrConfigLoadTask: Task<Void, Never>?
    private var omlxRefreshTask: Task<Void, Never>?
    private var omlxRefreshGeneration: UInt64 = 0
    private var analyticsTask: Task<Void, Never>?
    private var analyticsGeneration: UInt64 = 0
    private var styleBaselineTask: Task<Void, Never>?
    private static let maxInMemoryHistoryRecords = 500
    private var liveDraftSession: LiveDraftSession? {
        didSet {
            updateUserKeyDownObservation()
        }
    }
    private var pendingRewriteDraftSession: LiveDraftSession? {
        didSet {
            updateUserKeyDownObservation()
        }
    }
    private var currentRecordingDraftUnavailableReason: IMELiveBridge.UnavailableReason?
    private var hintedStaleIMEAppPIDs: Set<pid_t> = []
    private var hintedSecureInputOwnerPIDs: Set<pid_t> = []

    private func updateUserKeyDownObservation() {
        let frontPID = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0
        latestFrontmostPID.withLock { $0 = frontPID }
        let observing = liveDraftSession != nil || pendingRewriteDraftSession != nil
        let armedSession: LiveDraftSession? = if pendingRewriteDraftSession?.hasActiveMarkedDraft == true {
            pendingRewriteDraftSession
        } else if liveDraftSession?.hasActiveMarkedDraft == true {
            liveDraftSession
        } else {
            nil
        }
        hotkeyMonitor?.setObserveUserKeyDown(observing)
        hotkeyMonitor?.setMarkedDraftKeyGateArmed(
            armedSession != nil,
            targetPID: armedSession?.targetPID ?? 0
        )
    }

    enum IdleEscapeAction: Equatable, Sendable {
        case ignore
        case cancelSelectionPreview
        case commitExistingDraft
        case cancelPendingCommit
    }

    nonisolated static func shouldConsumeIdleEscape(for phase: PipelinePhase) -> Bool {
        switch phase {
        case .transcribing, .rewriting, .selectionPreview:
            true
        default:
            false
        }
    }

    nonisolated static func resolveIdleEscapeAction(
        phase: PipelinePhase,
        hasPendingDraftWithText: Bool
    ) -> IdleEscapeAction {
        switch phase {
        case .selectionPreview:
            .cancelSelectionPreview
        case .transcribing, .rewriting:
            hasPendingDraftWithText ? .commitExistingDraft : .cancelPendingCommit
        default:
            .ignore
        }
    }

    private func updateIdleEscapeConsumption() {
        hotkeyMonitor?.setConsumeIdleEscape(Self.shouldConsumeIdleEscape(for: phase))
    }

    private func handleUserTypedDuringDraft(
        bufferedGeneration: UInt64? = nil,
        bufferedTargetPID: pid_t = 0
    ) {
        let pending = pendingRewriteDraftSession
        let active = liveDraftSession
        let targetPID = bufferedTargetPID > 0
            ? bufferedTargetPID
            : ((pending ?? active)?.targetPID ?? 0)

        if let pending, !pending.isCommittingFinal {
            pending.beginUserIntervention()
        }
        if let active, active !== pending, !active.isCommittingFinal {
            active.beginUserIntervention()
        }
        if let active, active.hasUserIntervened {
            isLiveCursorDraftActive = false
        }

        Task { @MainActor [weak self] in
            defer {
                if let bufferedGeneration {
                    let shouldReplay: Bool
                    if targetPID > 0 {
                        shouldReplay = NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID
                    } else {
                        shouldReplay = true
                    }
                    self?.hotkeyMonitor?.flushBufferedKeyEvents(
                        replay: shouldReplay,
                        expectedGeneration: bufferedGeneration
                    )
                }
                self?.updateUserKeyDownObservation()
            }

            if let pending {
                await pending.finishUserIntervention()
            }
            if let active, active !== pending {
                await active.finishUserIntervention()
            }
        }
    }
    private var isDashboardVisible: Bool = false
    private var recordingStartedAt: TimeInterval = 0
    private var lastStyleDistillCount: Int = 0
    private var styleProfileGeneration: UInt64 = 0
    private var lastRetentionPruneAt: TimeInterval = 0
    private var historyPersistenceTask: Task<Void, Never>?
    private var historyClearGeneration: UInt64 = 0
    private var activeSelectionAudioSamples: [Float] = []
    private var lastWarmupInputDeviceID: AudioDeviceID?

    var currentAudioCaptureConfig: AudioCaptureConfig {
        AudioCaptureConfig(
            deviceUID: settings.selectedMicrophoneUID,
            backgroundAudioMode: settings.backgroundAudioMode,
            whisperMode: settings.enableWhisperMode
        )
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
            isCursorInputIndicatorHidden = DesktopPreferences.isCursorInputIndicatorHidden()
            globeKeyUsage = DesktopPreferences.globeKeyUsage()
            DesktopPreferences.applyAppearance(settings.appearance)
            refreshMicrophones(forceWarmup: true)
            audioRecorder.preloadAECModel()
            deviceObserver = AudioDeviceManager.observeDeviceChanges { [weak self] in
                Task { @MainActor in
                    self?.refreshMicrophones()
                }
            }
            capsuleController.bind(appState: self)
            if settings.enableLiveCursorDraft {
                imeStatus = InputSourceSwitcher.status()
                InputSourceSwitcher.warmUpIMEIfInstalled()
            }
            latestFrontmostPID.withLock {
                $0 = NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0
            }
            workspaceActivateObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didActivateApplicationNotification,
                object: nil,
                queue: .main
            ) { [frontPIDLock = latestFrontmostPID] note in
                if let app = note.userInfo?[NSWorkspace.applicationUserInfoKey] as? NSRunningApplication {
                    frontPIDLock.withLock { $0 = app.processIdentifier }
                }
            }
            workspaceSleepObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.willSleepNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor in
                    self?.handleSystemSleepOrLock()
                }
            }
            workspaceResignActiveObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.sessionDidResignActiveNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor in
                    self?.handleSystemSleepOrLock()
                }
            }
            setupHotkeyMonitor()
            appActiveObserver = NotificationCenter.default.addObserver(
                forName: NSApplication.didBecomeActiveNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor in
                    self?.refreshPermissions()
                }
            }
            updatePermissionPollingState()

            refreshOMLXModels()
            ensureInstalledSceneAppsLoaded()
            if settings.enableAutoPreload && settings.hasCompletedOnboarding {
                startPreloadModels()
            }
        } else {
            self.database = nil
            self.audioArchive = nil
        }
    }

    // MARK: - Navigation, Toast & Deferred Deletion

    func navigate(to tab: DashboardTab) {
        commitPendingDeletion()
        dismissToast()
        selectedTab = tab
        openDashboardWindow?()
    }

    func openHistory(selecting id: Int64) {
        commitPendingDeletion()
        dismissToast()
        historyModeFilter = .all
        historySearchText = ""
        selectedHistoryID = id
        selectedTab = .history
        openDashboardWindow?()
    }

    func openHistory(searching query: String) {
        commitPendingDeletion()
        dismissToast()
        historyModeFilter = .all
        historySearchText = query
        selectedHistoryID = nil
        selectedTab = .history
        openDashboardWindow?()
    }

    func openSettingsFromVoiceBar(tab: DashboardTab) {
        dismissTask?.cancel()
        pendingDismissSeconds = nil
        isVoiceBarHovered = false
        if !phase.isBusy {
            phase = .idle
            capsuleController.hide()
        }
        navigate(to: tab)
    }

    func showToast(_ text: String, undo: (() -> Void)? = nil) {
        // Commit any previous undoable soft-delete before overwriting its toast so items are never orphaned.
        if toast?.undo != nil {
            commitPendingDeletion()
        }
        toastTask?.cancel()
        let currentToast = AppToast(text: text, undo: undo)
        let currentID = currentToast.id
        toast = currentToast
        let delay: Double = undo == nil ? 1.5 : 5.0
        toastTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(delay))
            guard !Task.isCancelled, let self else { return }
            if self.toast?.id == currentID {
                self.toast = nil
                if undo != nil {
                    self.commitPendingDeletion()
                }
            }
        }
    }

    func dismissToast() {
        toastTask?.cancel()
        toast = nil
    }

    func commitPendingDeletion() {
        let action = pendingCommitDeleteAction
        pendingCommitDeleteAction = nil
        action?()
    }

    func softDeleteHistory(id: Int64) {
        commitPendingDeletion()
        if audioPlayback.playingRecordID == id {
            audioPlayback.stop()
        }
        pendingDeletedHistoryIDs.insert(id)
        pendingCommitDeleteAction = { [weak self] in
            guard let self else { return }
            self.pendingDeletedHistoryIDs.remove(id)
            self.deleteHistory(id: id)
        }
        showToast(String(localized: "Deleted")) { [weak self] in
            guard let self else { return }
            self.pendingCommitDeleteAction = nil
            self.pendingDeletedHistoryIDs.remove(id)
            self.selectedHistoryID = id
            self.dismissToast()
        }
    }

    func softDeleteDictionaryEntry(id: Int64) {
        commitPendingDeletion()
        pendingDeletedDictionaryIDs.insert(id)
        pendingCommitDeleteAction = { [weak self] in
            guard let self else { return }
            self.pendingDeletedDictionaryIDs.remove(id)
            self.deleteDictionaryEntry(id: id)
        }
        showToast(String(localized: "Deleted")) { [weak self] in
            guard let self else { return }
            self.pendingCommitDeleteAction = nil
            self.pendingDeletedDictionaryIDs.remove(id)
            self.dismissToast()
        }
    }

    // MARK: - Onboarding Model Discovery

    func prepareModelsForOnboarding() {
        onboardingModelTask?.cancel()
        onboardingModelState = .checking
        let baseURL = settings.omlxBaseURL
        let client = omlxClient

        onboardingModelTask = Task { [weak self] in
            guard let self else { return }
            let healthy = await client.checkHealth(baseURL: baseURL)
            guard !Task.isCancelled else { return }

            if healthy {
                self.omlxConnected = true
                self.onboardingModelState = .foundOMLX
                self.refreshOMLXModels()
            } else {
                self.omlxConnected = false
                self.onboardingModelState = .omlxOffline
            }
        }
    }

    // MARK: - Lifecycle, Permissions & Desktop Preferences

    /// Pure policy deciding whether background 2-second permission polling is needed.
    /// Stops all periodic polling once permissions and hotkeys are active and no setup UI needs live updates,
    /// allowing idle background CPU usage to drop to 0%.
    nonisolated static func shouldPollPermissions(
        permissionsGranted: Bool,
        isHotkeyActive: Bool,
        imeNeedsMonitoring: Bool,
        globeKeyNeedsMonitoring: Bool = false,
        isDashboardVisible: Bool,
        isOnboardingVisible: Bool
    ) -> Bool {
        if !permissionsGranted || !isHotkeyActive {
            return true
        }
        if isOnboardingVisible {
            return true
        }
        if isDashboardVisible && (imeNeedsMonitoring || globeKeyNeedsMonitoring) {
            return true
        }
        return false
    }

    func refreshPermissions() {
        let updated = PermissionManager.currentStatus()
        let becameReady = !permissions.inputMonitoring && updated.inputMonitoring
        let micBecameReady = !permissions.microphone && updated.microphone
        permissions = updated
        imeStatus = InputSourceSwitcher.status()
        launchAtLoginStatus = DesktopPreferences.launchAtLoginStatus()
        isCursorInputIndicatorHidden = DesktopPreferences.isCursorInputIndicatorHidden()
        globeKeyUsage = DesktopPreferences.globeKeyUsage()

        if micBecameReady && !phase.isBusy && !isTestingMicrophone {
            audioRecorder.warmUpIfAppropriate(config: currentAudioCaptureConfig)
        }
        if !isHotkeyActive && (updated.inputMonitoring || updated.accessibility) {
            startHotkeyMonitor()
        } else if becameReady {
            startHotkeyMonitor()
        }
        updatePermissionPollingState()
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

    func setCursorInputIndicatorHidden(_ hidden: Bool) {
        isCursorInputIndicatorHidden = DesktopPreferences.setCursorInputIndicatorHidden(hidden)
        showToast(String(localized: "Reopen apps for change to take effect"))
    }

    func setDashboardVisible(_ visible: Bool) {
        isDashboardVisible = visible
        DesktopPreferences.applyDockPolicy(showInDock: settings.showInDock, isDashboardVisible: visible)
        if visible {
            refreshPermissions()
        } else {
            stopMicrophoneTest()
            commitPendingDeletion()
            updatePermissionPollingState()
        }
    }

    func refreshMicrophones(forceWarmup: Bool = false, updateDeviceListOnly: Bool = false) {
        let updated = AudioDeviceManager.listInputDevices()
        availableMicrophones = updated
        guard !updateDeviceListOnly else { return }

        // Only invalidate/re-warm the idle audio engine when the resolved active input device
        // actually changed, so unrelated Continuity iPhone mic churn never recreates VPIO HAL
        // aggregate devices or causes a hiccup in playing videos.
        let resolvedInputID = AudioDeviceManager.deviceID(forUID: settings.selectedMicrophoneUID)
            ?? AudioDeviceManager.defaultInputDeviceID()
        let activeInputChanged = (resolvedInputID != lastWarmupInputDeviceID)
        guard activeInputChanged || forceWarmup else { return }

        lastWarmupInputDeviceID = resolvedInputID
        audioRecorder.invalidateIdleEngine()
        if permissions.microphone && !phase.isBusy && !isTestingMicrophone {
            audioRecorder.warmUpIfAppropriate(config: currentAudioCaptureConfig)
        }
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
        refreshPermissions()
        guard permissions.microphone else {
            lastError = String(localized: "Microphone permission required")
            return
        }
        audioRecorder.invalidateIdleEngine()
        var testConfig = currentAudioCaptureConfig
        testConfig.backgroundAudioMode = .raw
        do {
            try micTestRecorder.start(config: testConfig) { [weak self] level in
                Task { @MainActor in
                    guard let self, self.isTestingMicrophone else { return }
                    self.micTestLevel = level
                    self.micTestTick &+= 1
                }
            }
            isTestingMicrophone = true
            lastError = nil
        } catch {
            isTestingMicrophone = false
            micTestLevel = 0
            micTestTick &+= 1
            lastError = error.localizedDescription
        }
    }

    func stopMicrophoneTest(rewarmIdleEngine: Bool = true) {
        guard isTestingMicrophone else { return }
        micTestRecorder.stopAndDiscard()
        isTestingMicrophone = false
        micTestLevel = 0
        micTestTick &+= 1
        if rewarmIdleEngine && permissions.microphone && !phase.isBusy {
            audioRecorder.warmUpIfAppropriate(config: currentAudioCaptureConfig)
        }
    }

    func requestSystemAudioReferenceAccess() {
        let preStatus = PermissionManager.systemAudioCaptureStatus()
        if preStatus == .granted {
            refreshPermissions()
            showToast(String(localized: "System audio reference is ready"))
            return
        }
        if preStatus == .denied {
            showToast(String(localized: "Enable “System Audio Recording Only” for Voice More in System Settings"))
        }
        PermissionManager.requestSystemAudioCapture { [weak self] granted in
            Task { @MainActor in
                guard let self else { return }
                self.refreshPermissions()
                if granted {
                    self.showToast(String(localized: "System audio reference is ready"))
                } else if preStatus != .denied {
                    self.showToast(String(localized: "Enable “System Audio Recording Only” for Voice More in System Settings"))
                }
            }
        }
    }

    func installAndEnableIME() {
        imeStatus = InputSourceSwitcher.installAndEnableBundledIME()
        if !imeStatus.isReady {
            InputSourceSwitcher.openInputSourcesSettings()
        }
        updatePermissionPollingState()
    }

    private func updatePermissionPollingState() {
        let imeNeedsMonitoring = settings.enableLiveCursorDraft && !imeStatus.isReady
        let needsPolling = Self.shouldPollPermissions(
            permissionsGranted: permissions.allGranted,
            isHotkeyActive: isHotkeyActive,
            imeNeedsMonitoring: imeNeedsMonitoring,
            globeKeyNeedsMonitoring: hasGlobeKeyConflict,
            isDashboardVisible: isDashboardVisible,
            isOnboardingVisible: showOnboardingWizard
        )
        if needsPolling {
            guard permissionTimer == nil else { return }
            permissionTimer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
                Task { @MainActor in
                    self?.refreshPermissions()
                }
            }
        } else {
            permissionTimer?.invalidate()
            permissionTimer = nil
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
                    self?.handleUserTypedDuringDraft()
                }
            },
            onMarkedDraftKeyBuffered: { [weak self] generation, bufferedTargetPID in
                Task { @MainActor in
                    self?.handleUserTypedDuringDraft(
                        bufferedGeneration: generation,
                        bufferedTargetPID: bufferedTargetPID
                    )
                }
            },
            isTargetFrontmost: { [frontPIDLock = latestFrontmostPID] expectedPID in
                guard expectedPID > 0 else { return true }
                return frontPIDLock.withLock { $0 == expectedPID }
            }
        )
        self.hotkeyMonitor = monitor
        startHotkeyMonitor()
    }

    func refreshAnalytics() {
        analyticsTask?.cancel()
        analyticsGeneration &+= 1
        let gen = analyticsGeneration

        guard let database else {
            usageStats = UsageAnalytics.compute(from: historyRecords)
            return
        }
        analyticsTask = Task.detached(priority: .utility) { [weak self] in
            guard !Task.isCancelled else { return }
            let rows = (try? database.listHistoryForAnalytics()) ?? []
            guard !Task.isCancelled else { return }
            let computed = UsageAnalytics.compute(fromRows: rows)
            guard !Task.isCancelled else { return }
            await MainActor.run { [weak self] in
                guard let self, self.analyticsGeneration == gen else { return }
                self.usageStats = computed
            }
        }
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
            updatePermissionPollingState()
        }
        let asrConfigChanged = settings.omlxASRModelID != oldOMLXASR
            || settings.omlxBaseURL != oldOMLXBaseURL
        if asrConfigChanged {
            asrLoaded = false
            asrConfigLoadTask?.cancel()
            let newModelID = settings.omlxASRModelID
            let newBaseURL = settings.omlxBaseURL
            if !newModelID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                asrConfigLoadTask = Task { [weak self] in
                    do {
                        try await self?.asrEngine.load(
                            modelID: newModelID,
                            omlxBaseURL: newBaseURL
                        )
                        guard !Task.isCancelled else { return }
                        await MainActor.run {
                            guard let self,
                                  self.settings.omlxASRModelID == newModelID,
                                  self.settings.omlxBaseURL == newBaseURL else {
                                return
                            }
                            self.asrLoaded = true
                            self.omlxConnected = true
                        }
                    } catch {}
                }
            } else {
                asrConfigLoadTask = nil
            }
        }
        let llmConfigChanged = settings.omlxLLMModelID != oldOMLXLLM
            || settings.omlxBaseURL != oldOMLXBaseURL
        if llmConfigChanged {
            llmLoaded = false
            prefixWarmupTask?.cancel()
            prefixWarmupTask = nil
            Task { await llmEngine.unload() }
        }
        if settings.omlxBaseURL != oldOMLXBaseURL {
            hasLoadedOMLXModelList = false
            refreshOMLXModels(force: true)
        }
        if settings.appearance != oldAppearance {
            DesktopPreferences.applyAppearance(settings.appearance)
        }
        if settings.showInDock != oldShowInDock {
            DesktopPreferences.applyDockPolicy(showInDock: settings.showInDock, isDashboardVisible: isDashboardVisible)
        }
        if currentAudioCaptureConfig != oldAudioConfig {
            lastWarmupInputDeviceID = AudioDeviceManager.deviceID(forUID: settings.selectedMicrophoneUID)
                ?? AudioDeviceManager.defaultInputDeviceID()
            audioRecorder.invalidateIdleEngine()
            if permissions.microphone && !phase.isBusy && !isTestingMicrophone {
                audioRecorder.warmUpIfAppropriate(config: currentAudioCaptureConfig)
            }
        }
        if isTestingMicrophone && currentAudioCaptureConfig != oldAudioConfig {
            stopMicrophoneTest(rewarmIdleEngine: false)
            startMicrophoneTest()
        }
        if !oldSounds && settings.enableInteractionSounds {
            SoundFeedback.play(.recordingStart, enabled: true)
        }
    }

    // MARK: - Models & Cache Management

    func refreshOMLXModels(force: Bool = false, onConnected: (() -> Void)? = nil) {
        if !force && isCheckingOMLX { return }
        omlxRefreshTask?.cancel()
        omlxRefreshGeneration &+= 1
        let gen = omlxRefreshGeneration
        isCheckingOMLX = true
        let baseURL = settings.omlxBaseURL
        let client = omlxClient
        omlxRefreshTask = Task { [weak self] in
            do {
                let models = try await client.listModels(baseURL: baseURL)
                guard !Task.isCancelled else { return }
                await MainActor.run {
                    guard let self, self.omlxRefreshGeneration == gen else { return }
                    self.omlxAvailableModels = models
                    self.omlxConnected = true
                    self.hasLoadedOMLXModelList = true
                    self.hasCompletedInitialOMLXCheck = true
                    self.isCheckingOMLX = false
                    onConnected?()
                }
            } catch {
                guard !Task.isCancelled else { return }
                await MainActor.run {
                    guard let self, self.omlxRefreshGeneration == gen else { return }
                    self.omlxAvailableModels = []
                    self.omlxConnected = false
                    self.hasLoadedOMLXModelList = false
                    self.hasCompletedInitialOMLXCheck = true
                    self.isCheckingOMLX = false
                }
            }
        }
    }

    func ensureInstalledSceneAppsLoaded() {
        guard !hasLoadedInstalledSceneApps else { return }
        hasLoadedInstalledSceneApps = true

        let runningNames: [String: String] = Dictionary(
            NSWorkspace.shared.runningApplications.compactMap { app in
                guard let bid = app.bundleIdentifier, let name = app.localizedName, !name.isEmpty else {
                    return nil
                }
                return (bid, name)
            },
            uniquingKeysWith: { first, _ in first }
        )

        Task.detached(priority: .utility) { [weak self] in
            var map: [WritingScene: [InstalledSceneApp]] = [:]
            let workspace = NSWorkspace.shared
            let fm = FileManager.default
            for scene in WritingScene.allCases {
                var list: [InstalledSceneApp] = []
                for bundleID in SceneClassifier.builtInBundleIDs(for: scene) {
                    if let name = runningNames[bundleID] {
                        list.append(InstalledSceneApp(bundleID: bundleID, appName: name))
                    } else if let url = workspace.urlForApplication(withBundleIdentifier: bundleID) {
                        let name = fm.displayName(atPath: url.path)
                            .replacingOccurrences(of: ".app", with: "")
                        list.append(InstalledSceneApp(bundleID: bundleID, appName: name.isEmpty ? bundleID : name))
                    }
                }
                map[scene] = list
            }
            let finalized = map
            await MainActor.run { [weak self] in
                self?.installedSceneApps = finalized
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
        prefixWarmupTask?.cancel()
        prefixWarmupTask = nil
        guard isLoadingModels else { return }
        modelLoadTask?.cancel()
        modelLoadTask = nil
    }

    func preloadModels() async {
        guard !isLoadingModels else { return }
        isLoadingModels = true
        lastError = nil
        defer {
            isLoadingModels = false
            modelLoadTask = nil
        }

        do {
            try Task.checkCancellation()
            if settings.enableStreamingVAD {
                modelStatusMessage = String(localized: "Loading Silero VAD…")
                if case .idle = phase {
                    phase = .loadingModels(String(localized: "Preparing models"))
                }
                try await asrEngine.loadVAD()
                try Task.checkCancellation()
                vadLoaded = true
            }

            let activeASRID = settings.omlxASRModelID
            let asrShortName = shortModelName(activeASRID)
            modelStatusMessage = String(localized: "Connecting oMLX ASR (\(asrShortName))…")
            if case .idle = phase {
                phase = .loadingModels(String(localized: "Preparing models"))
            }
            try await asrEngine.load(
                modelID: activeASRID,
                omlxBaseURL: settings.omlxBaseURL,
                warmUpRemote: true
            )
            try Task.checkCancellation()
            asrLoaded = true
            omlxConnected = true

            if settings.enableLLMRewrite {
                let activeLLMID = settings.omlxLLMModelID
                let llmShortName = shortModelName(activeLLMID)
                modelStatusMessage = String(localized: "Connecting oMLX LLM (\(llmShortName))…")
                if case .loadingModels = phase {
                    phase = .loadingModels(String(localized: "Preparing models"))
                }
                try await llmEngine.load(
                    modelID: activeLLMID,
                    omlxBaseURL: settings.omlxBaseURL
                )
                try Task.checkCancellation()
                llmLoaded = true
                omlxConnected = true
            }

            var loadedModels = [asrShortName]
            if settings.enableLLMRewrite {
                loadedModels.append(shortModelName(settings.omlxLLMModelID))
            }
            if vadLoaded {
                loadedModels.append("SileroVAD")
            }
            let modelSummary = loadedModels.joined(separator: " + ")
            modelStatusMessage = String(localized: "Ready · \(modelSummary)")
            if case .loadingModels = phase {
                phase = .idle
            }

            // Warm up invariant system prefixes in the background after reporting Ready so startup
            // stays snappy while first dictation, selection edit, and translation hit KV cache immediately.
            if settings.enableLLMRewrite {
                scheduleBackgroundPrefixWarmup()
            }
        } catch is CancellationError {
            modelStatusMessage = String(localized: "Model loading cancelled")
            if case .loadingModels = phase {
                phase = .idle
            }
        } catch {
            if case OMLXError.serverUnreachable = error {
                omlxConnected = false
            }
            lastError = error.localizedDescription
            modelStatusMessage = String(localized: "Load failed: \(error.localizedDescription)")
            if case .loadingModels = phase {
                let (msg, fix) = shortError(for: error, stage: .asr, savedAudio: false)
                phase = .error(msg, fix: fix)
                scheduleCapsuleDismiss(after: 4.2)
            }
        }
    }

    private func scheduleBackgroundPrefixWarmup() {
        prefixWarmupTask?.cancel()
        let modelID = settings.omlxLLMModelID
        let baseURL = settings.omlxBaseURL
        let dictSnapshot = dictionaryEntries
        let globalInstruction = settings.customGlobalInstruction
        let personalStyle = settings.enablePersonalStyleLearning ? styleProfile.styleSummary : ""
        let includeSelectionEdit = settings.enableSelectionEdit
        let includeTranslation = !settings.translationShortcuts.isEmpty
        let translationLang = settings.activeTranslationLanguage

        var systemPrompts: [String] = []
        let dictationContext = CapturedContext(
            bundleID: "", appName: "", windowTitle: "",
            scene: .general, customInstruction: "", selectedText: ""
        )
        systemPrompts.append(
            PromptBuilder.buildRewritePrompts(
                rawTranscript: "",
                context: dictationContext,
                dictionary: dictSnapshot,
                globalInstruction: globalInstruction,
                personalStyleSummary: personalStyle
            ).system
        )
        if includeSelectionEdit {
            let editContext = CapturedContext(
                bundleID: "", appName: "", windowTitle: "",
                scene: .general, customInstruction: "", selectedText: "x"
            )
            systemPrompts.append(
                PromptBuilder.buildRewritePrompts(
                    rawTranscript: "",
                    context: editContext,
                    dictionary: dictSnapshot,
                    globalInstruction: globalInstruction,
                    personalStyleSummary: personalStyle
                ).system
            )
        }
        if includeTranslation {
            let translationContext = CapturedContext(
                bundleID: "", appName: "", windowTitle: "",
                scene: .general, customInstruction: "", selectedText: "",
                requestedMode: .translation,
                translationTargetLanguage: translationLang
            )
            systemPrompts.append(
                PromptBuilder.buildRewritePrompts(
                    rawTranscript: "",
                    context: translationContext,
                    dictionary: dictSnapshot,
                    globalInstruction: globalInstruction,
                    personalStyleSummary: personalStyle
                ).system
            )
        }

        let engine = llmEngine
        prefixWarmupTask = Task.detached(priority: .utility) {
            for systemPrompt in systemPrompts {
                guard !Task.isCancelled else { return }
                await engine.warmUpPrefix(
                    systemPrompt: systemPrompt,
                    modelID: modelID,
                    omlxBaseURL: baseURL
                )
            }
        }
    }

    func unloadModels() async {
        prefixWarmupTask?.cancel()
        prefixWarmupTask = nil
        await asrEngine.unload()
        await llmEngine.unload()
        asrLoaded = false
        llmLoaded = false
        modelStatusMessage = String(localized: "Models unloaded from memory")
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
            let hasPendingDraftWithText = (pendingRewriteDraftSession?.hasActiveMarkedDraft == true)
                || !(pendingRewriteDraftSession?.insertedText.isEmpty ?? true)
            switch Self.resolveIdleEscapeAction(
                phase: phase,
                hasPendingDraftWithText: hasPendingDraftWithText
            ) {
            case .cancelSelectionPreview:
                cancelSelectionEditSession()
            case .commitExistingDraft:
                handleUserTypedDuringDraft()
            case .cancelPendingCommit:
                cancelPendingCommit(playSound: true)
            case .ignore:
                break
            }
        }
    }

    func cancelPendingCommit(playSound: Bool = true) {
        let draft = pendingRewriteDraftSession
        cancelSupersededCommitTask()
        audioRecorder.stopAndDiscard()

        if selectionEditSession != nil {
            phase = .selectionPreview
            capsuleController.show()
        } else {
            resetIdleUI()
        }

        if playSound {
            SoundFeedback.play(.recordingCancel, enabled: settings.enableInteractionSounds)
        }

        if let draft {
            Task { await draft.cancel() }
        }
    }

    /// Safely aborts or settles any in-flight dictation when the Mac enters sleep or the user
    /// locks the screen (`Ctrl+Cmd+Q` / lid close) so microphone capture and the VoiceMoreIME
    /// palette are never left dangling across wake.
    func handleSystemSleepOrLock() {
        hotkeyMonitor?.flushBufferedKeyEvents(replay: false)
        switch phase {
        case .recording:
            hotkeyMonitor?.notifyRecordingEndedExternally()
            cancelRecording()
        case .transcribing, .rewriting:
            let hasPendingDraftWithText = (pendingRewriteDraftSession?.hasActiveMarkedDraft == true)
                || !(pendingRewriteDraftSession?.insertedText.isEmpty ?? true)
            if hasPendingDraftWithText {
                handleUserTypedDuringDraft()
            } else {
                cancelPendingCommit(playSound: false)
            }
        default:
            break
        }
    }

    /// Flushes pending deletions and synchronously commits or clears any live underlined IME draft
    /// before `applicationWillTerminate` deselects the palette, preventing stranded marked text.
    func prepareForTermination() {
        commitPendingDeletion()

        var postedIMECommand = false
        if let pending = pendingRewriteDraftSession, pending.hasActiveMarkedDraft {
            postedIMECommand = pending.postSynchronousTerminationCommand(commitCurrent: true)
        } else if let active = liveDraftSession, active.hasActiveMarkedDraft {
            postedIMECommand = active.postSynchronousTerminationCommand(commitCurrent: false)
        }

        if postedIMECommand {
            RunLoop.current.run(until: Date(timeIntervalSinceNow: 0.045))
        }

        streamingLoopRunning = false
        streamingTask?.cancel()
        streamingTask = nil
        pendingCommitTask?.cancel()
        pendingCommitTask = nil
        liveDraftSession = nil
        pendingRewriteDraftSession = nil
        audioRecorder.stopAndDiscard()
        hotkeyMonitor?.stop()
    }

    func commitRecordingFromUI() {
        hotkeyMonitor?.notifyRecordingEndedExternally()
        commitRecording()
    }

    func cancelRecordingFromUI() {
        hotkeyMonitor?.notifyRecordingEndedExternally()
        cancelRecording()
    }

    func copyKeptRawFinalText(_ text: String) {
        let pb = NSPasteboard.general
        pb.clearContents()
        pb.setString(text, forType: .string)
        phase = .copied(String(localized: "Copied. Press ⌘V to paste"))
        capsuleController.show()
        scheduleCapsuleDismiss(after: 2.4)
    }

    func setVoiceBarHovered(_ hovered: Bool) {
        isVoiceBarHovered = hovered
        if hovered {
            switch phase {
            case .keptRaw, .error:
                dismissTask?.cancel()
            default:
                break
            }
        } else if let seconds = pendingDismissSeconds {
            switch phase {
            case .keptRaw, .error:
                scheduleCapsuleDismiss(after: seconds)
            default:
                break
            }
        }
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
                targetLanguage: "",
                samples: audioSamples
            )

            self.activeContext = nil
            self.liveSegmentCount = 0
            self.livePreviewText = ""
            self.isLiveCursorDraftActive = false
            if deliveredByPaste {
                self.phase = .completed(String(localized: "Replaced"))
                self.capsuleController.show()
                self.scheduleCapsuleDismiss(after: 1.2)
            } else {
                self.phase = .copied(String(localized: "Copied. Press ⌘V to paste"))
                self.capsuleController.show()
                self.scheduleCapsuleDismiss(after: 2.4)
            }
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
            targetLanguage: "",
            samples: audioSamples
        )

        activeContext = nil
        phase = .copied(String(localized: "Copied"))
        capsuleController.show()
        scheduleCapsuleDismiss(after: 1.2)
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

    /// Pure policy deciding whether pressing the dictation hotkey can start a new recording
    /// immediately. Once the user already intervened in a post-release rewrite (e.g. pressed Enter
    /// early to send the draft), starting the next dictation supersedes the abandoned rewrite
    /// instead of blocking until the unused LLM response finishes.
    nonisolated static func canInterruptPhaseForNewRecording(
        _ phase: PipelinePhase,
        hasUserIntervenedOnPendingDraft: Bool
    ) -> Bool {
        switch phase {
        case .recording:
            false
        case .transcribing, .rewriting:
            hasUserIntervenedOnPendingDraft
        default:
            true
        }
    }

    private func cancelSupersededCommitTask() {
        commitGeneration &+= 1
        pendingCommitTask?.cancel()
        pendingCommitTask = nil
        pendingRewriteDraftSession = nil
        if let leftoverStreamingID = activeStreamingSessionID {
            activeStreamingSessionID = nil
            Task { await asrEngine.cancelStreamingSession(id: leftoverStreamingID) }
        }
    }

    func beginRecording(mode: HotkeyMode = .dictation, locked: Bool) {
        let userIntervened = pendingRewriteDraftSession?.hasUserIntervened == true
        guard Self.canInterruptPhaseForNewRecording(
            phase,
            hasUserIntervenedOnPendingDraft: userIntervened
        ) else {
            if case .recording = phase {
                return
            }
            hotkeyMonitor?.notifyRecordingEndedExternally()
            return
        }
        if case .transcribing = phase {
            cancelSupersededCommitTask()
        } else if case .rewriting = phase {
            cancelSupersededCommitTask()
        }

        stopMicrophoneTest(rewarmIdleEngine: false)
        editObserver.cancel()
        audioPlayback.stop()
        dismissTask?.cancel()
        pendingDismissSeconds = nil
        permissions = PermissionManager.currentStatus()
        guard permissions.microphone else {
            hotkeyMonitor?.notifyRecordingEndedExternally()
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Microphone permission required"), fix: .general)
            capsuleController.show()
            scheduleCapsuleDismiss(after: 4.2)
            return
        }
        guard permissions.accessibility else {
            hotkeyMonitor?.notifyRecordingEndedExternally()
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Accessibility permission required"), fix: .general)
            capsuleController.show()
            scheduleCapsuleDismiss(after: 4.2)
            return
        }

        waveformLevels = Array(repeating: 0.08, count: 17)
        liveSegmentCount = 0
        livePreviewText = ""

        do {
            // Start microphone capture BEFORE cross-process Accessibility queries so the user's
            // opening syllable is already buffered even when a target app responds slowly to AX IPC.
            try audioRecorder.start(config: currentAudioCaptureConfig) { [weak self] level in
                Task { @MainActor in
                    self?.pushWaveformLevel(level)
                }
            }
            recordingStartedAt = ProcessInfo.processInfo.systemUptime

            let captured: CapturedContext
            if case .selectionPreview = phase,
               mode == .dictation,
               let existing = selectionEditSession {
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

            phase = .recording(locked: locked)
            SoundFeedback.play(locked ? .recordingLocked : .recordingStart, enabled: settings.enableInteractionSounds)
            capsuleController.show()

            currentRecordingDraftUnavailableReason = nil
            if settings.enableLiveCursorDraft,
               let session = LiveDraftSession(
                   context: captured,
                   excludedBundleIDs: settings.imeExcludedBundleIDs
               ) {
                if session.isIMEAvailable {
                    session.onMarkedDraftStateChanged = { [weak self] in
                        self?.updateUserKeyDownObservation()
                    }
                    liveDraftSession = session
                    hintedSecureInputOwnerPIDs.removeAll()
                } else {
                    currentRecordingDraftUnavailableReason = session.unavailableReason
                    session.finish()
                    liveDraftSession = nil
                }
            } else {
                liveDraftSession = nil
            }
            isLiveCursorDraftActive = (liveDraftSession != nil)

            if settings.enableStreamingVAD && asrLoaded && vadLoaded {
                usingStreamingForCurrentRecording = true
                startStreamingLoop()
            } else {
                usingStreamingForCurrentRecording = false
            }
        } catch {
            hotkeyMonitor?.notifyRecordingEndedExternally()
            lastError = error.localizedDescription
            appLogger.error("Recording failed to start: \(error.localizedDescription, privacy: .public)")
            SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
            phase = .error(String(localized: "Couldn’t start recording"), fix: .audio)
            capsuleController.show()
            scheduleCapsuleDismiss(after: 4.2)
        }
    }

    private func startStreamingLoop() {
        streamingTask?.cancel()
        activeStreamingSessionID = nil
        streamingFailedForCurrentRecording = false
        streamingLoopRunning = true

        let modelID = settings.omlxASRModelID
        let omlxURL = settings.omlxBaseURL
        let forcedLang = settings.forcedLanguage
        let normalizeAudio = !settings.enableWhisperMode
        let vadConfig: StreamingVADChunker.Config = settings.enableWhisperMode ? .whisper : .standard
        let asrContext = PromptBuilder.buildASRContext(dictionary: dictionaryEntries)

        streamingTask = Task { [weak self] in
            guard let self else { return }
            do {
                let sessionID = try await self.asrEngine.beginStreamingSession(
                    modelID: modelID,
                    baseContext: asrContext,
                    forcedLanguage: forcedLang,
                    enableInterimASR: true,
                    vadConfig: vadConfig,
                    omlxBaseURL: omlxURL,
                    normalizeAudio: normalizeAudio
                )
                // Only cancel the newly created session on deliberate cancellation (cancelRecording).
                // If commitRecording already set streamingLoopRunning = false, preserve the session
                // so finishStreamingSession can transcribe all drained samples cleanly.
                if Task.isCancelled {
                    if let sessionID {
                        await self.asrEngine.cancelStreamingSession(id: sessionID)
                    }
                    return
                }
                self.activeStreamingSessionID = sessionID
                guard self.streamingLoopRunning else { return }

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
                                if applied {
                                    self.isLiveCursorDraftActive = true
                                } else if !draft.isIMEAvailable {
                                    self.isLiveCursorDraftActive = false
                                }
                            }
                        }
                    }

                    if !Task.isCancelled && self.streamingLoopRunning {
                        try? await Task.sleep(for: .milliseconds(25))
                    }
                }
            } catch {
                guard !Task.isCancelled else { return }
                self.streamingFailedForCurrentRecording = true
                self.usingStreamingForCurrentRecording = false
                if let sid = self.activeStreamingSessionID {
                    self.activeStreamingSessionID = nil
                    await self.asrEngine.cancelStreamingSession(id: sid)
                }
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
        currentRecordingDraftUnavailableReason = nil

        if sessionIDToCancel != nil {
            asrEngine.markReleasePending()
        }
        audioRecorder.stopAndDiscard()
        liveSegmentCount = 0
        livePreviewText = ""
        isLiveCursorDraftActive = false
        waveformLevels = Array(repeating: 0.08, count: 17)

        if selectionEditSession != nil {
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
        let earlyUnavailableReason = currentRecordingDraftUnavailableReason
        streamingLoopRunning = false
        streamingTask = nil
        activeStreamingSessionID = nil
        usingStreamingForCurrentRecording = false
        liveDraftSession = nil
        currentRecordingDraftUnavailableReason = nil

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
        commitGeneration &+= 1
        let generation = commitGeneration
        pendingCommitTask?.cancel()

        if useStreaming {
            asrEngine.markReleasePending()
            SoundFeedback.play(.recordingCommit, enabled: settingsSnapshot.enableInteractionSounds)
            phase = .transcribing
            capsuleController.show()
            pendingRewriteDraftSession = activeDraft
            activeDraft?.armRewriteGuard()

            pendingCommitTask = Task { [weak self] in
                guard let self else { return }
                await self.audioRecorder.waitForTailDrain()
                guard !Task.isCancelled, self.commitGeneration == generation else { return }
                let (remainingSamples, allSamples, totalDuration) = self.audioRecorder.stopAndDrainRemaining()
                await activeStreamingTask?.value
                guard !Task.isCancelled, self.commitGeneration == generation else { return }

                guard totalDuration >= 0.25 else {
                    if self.pendingRewriteDraftSession === activeDraft {
                        self.pendingRewriteDraftSession = nil
                    }
                    if self.commitGeneration == generation {
                        self.pendingCommitTask = nil
                    }
                    await activeDraft?.cancel()
                    let sidToCancel = self.activeStreamingSessionID ?? sessionIDToCancel
                    self.activeStreamingSessionID = nil
                    if let sidToCancel {
                        await self.asrEngine.cancelStreamingSession(id: sidToCancel)
                    }
                    guard !Task.isCancelled, self.commitGeneration == generation else { return }
                    if self.selectionEditSession != nil {
                        self.phase = .selectionPreview
                        self.capsuleController.show()
                    } else {
                        self.resetIdleUI()
                    }
                    return
                }

                do {
                    let hasSession = await self.asrEngine.hasActiveStreamingSession
                    guard !Task.isCancelled, self.commitGeneration == generation else { return }
                    let asr: ASRResult
                    if !self.streamingFailedForCurrentRecording && hasSession {
                        asr = try await self.asrEngine.finishStreamingSession(
                            remainingSamples: remainingSamples,
                            fullRecordingSamples: allSamples
                        )
                    } else {
                        // Streaming setup or a mid-recording segment failed; fall back to offline
                        // transcription over the complete retained buffer so zero speech is lost.
                        let threshold: Float = settingsSnapshot.enableWhisperMode ? 0.003 : 0.008
                        let trimmed = AudioProcessing.trimSilence(samples: allSamples, threshold: threshold)
                        let fallbackSamples = trimmed.isEmpty ? allSamples : trimmed
                        let asrContext = PromptBuilder.buildASRContext(dictionary: dictionarySnapshot)
                        asr = try await self.asrEngine.transcribe(
                            samples: fallbackSamples,
                            modelID: settingsSnapshot.omlxASRModelID,
                            context: asrContext,
                            forcedLanguage: settingsSnapshot.forcedLanguage,
                            omlxBaseURL: settingsSnapshot.omlxBaseURL,
                            normalizeAudio: !settingsSnapshot.enableWhisperMode
                        )
                    }
                    guard !Task.isCancelled, self.commitGeneration == generation else { return }
                    self.activeStreamingSessionID = nil
                    await self.finishAfterASR(
                        asr: asr,
                        audioDuration: max(asr.speechDurationSeconds, totalDuration),
                        recordedSamples: allSamples,
                        captured: captured,
                        dictionarySnapshot: dictionarySnapshot,
                        settingsSnapshot: settingsSnapshot,
                        draftSession: activeDraft,
                        earlyDraftUnavailableReason: earlyUnavailableReason,
                        generation: generation
                    )
                } catch {
                    if Task.isCancelled || self.commitGeneration != generation {
                        return
                    }
                    if self.pendingRewriteDraftSession === activeDraft {
                        self.pendingRewriteDraftSession = nil
                    }
                    self.pendingCommitTask = nil
                    await activeDraft?.cancel()
                    self.handleASRFailure(
                        error: error,
                        samples: allSamples,
                        audioDuration: totalDuration,
                        captured: captured,
                        settingsSnapshot: settingsSnapshot
                    )
                }
            }
        } else {
            SoundFeedback.play(.recordingCommit, enabled: settingsSnapshot.enableInteractionSounds)
            phase = .transcribing
            capsuleController.show()
            pendingRewriteDraftSession = activeDraft
            activeDraft?.armRewriteGuard()

            pendingCommitTask = Task { [weak self] in
                guard let self else { return }
                await self.audioRecorder.waitForTailDrain()
                guard !Task.isCancelled, self.commitGeneration == generation else { return }
                let recorded = self.audioRecorder.stop()
                guard recorded.durationSeconds >= 0.25, !recorded.samples.isEmpty else {
                    if self.pendingRewriteDraftSession === activeDraft {
                        self.pendingRewriteDraftSession = nil
                    }
                    if self.commitGeneration == generation {
                        self.pendingCommitTask = nil
                    }
                    await activeDraft?.cancel()
                    guard !Task.isCancelled, self.commitGeneration == generation else { return }
                    if self.selectionEditSession != nil {
                        self.phase = .selectionPreview
                        self.capsuleController.show()
                    } else {
                        self.resetIdleUI()
                    }
                    return
                }

                do {
                    let asrContext = PromptBuilder.buildASRContext(dictionary: dictionarySnapshot)
                    let asr = try await self.asrEngine.transcribe(
                        samples: recorded.samples,
                        modelID: settingsSnapshot.omlxASRModelID,
                        context: asrContext,
                        forcedLanguage: settingsSnapshot.forcedLanguage,
                        omlxBaseURL: settingsSnapshot.omlxBaseURL,
                        normalizeAudio: !settingsSnapshot.enableWhisperMode
                    )
                    guard !Task.isCancelled, self.commitGeneration == generation else { return }
                    self.asrLoaded = true
                    await self.finishAfterASR(
                        asr: asr,
                        audioDuration: recorded.durationSeconds,
                        recordedSamples: recorded.samples,
                        captured: captured,
                        dictionarySnapshot: dictionarySnapshot,
                        settingsSnapshot: settingsSnapshot,
                        draftSession: activeDraft,
                        earlyDraftUnavailableReason: earlyUnavailableReason,
                        generation: generation
                    )
                } catch {
                    if Task.isCancelled || self.commitGeneration != generation {
                        return
                    }
                    if self.pendingRewriteDraftSession === activeDraft {
                        self.pendingRewriteDraftSession = nil
                    }
                    self.pendingCommitTask = nil
                    await activeDraft?.cancel()
                    self.handleASRFailure(
                        error: error,
                        samples: recorded.samples,
                        audioDuration: recorded.durationSeconds,
                        captured: captured,
                        settingsSnapshot: settingsSnapshot
                    )
                }
            }
        }
    }

    private func handleASRFailure(
        error: Error,
        samples: [Float],
        audioDuration: Double,
        captured: CapturedContext,
        settingsSnapshot: AppSettings
    ) {
        if case OMLXError.serverUnreachable = error {
            omlxConnected = false
        }
        var keptRecording = false
        if captured.effectiveMode != .selectionEdit,
           settingsSnapshot.shouldSaveHistory,
           !samples.isEmpty {
            let saved = persistHistoryRecord(
                appName: captured.appName,
                bundleID: captured.bundleID,
                mode: captured.effectiveMode,
                rawTranscript: "",
                finalText: "",
                selectedText: captured.selectedText,
                asrMs: 0,
                llmMs: 0,
                audioDuration: audioDuration,
                targetLanguage: captured.translationTargetLanguage?.code ?? "",
                samples: samples
            )
            keptRecording = saved
        }
        let (msg, fix) = shortError(for: error, stage: .asr, savedAudio: keptRecording)
        handlePipelineError(error, shortMessage: msg, fix: fix)
    }

    private func finishAfterASR(
        asr: ASRResult,
        audioDuration: Double,
        recordedSamples: [Float],
        captured: CapturedContext,
        dictionarySnapshot: [DictionaryEntry],
        settingsSnapshot: AppSettings,
        draftSession: LiveDraftSession?,
        earlyDraftUnavailableReason: IMELiveBridge.UnavailableReason? = nil,
        generation: UInt64
    ) async {
        guard !Task.isCancelled, commitGeneration == generation else { return }
        pendingRewriteDraftSession = draftSession
        defer {
            if pendingRewriteDraftSession === draftSession {
                pendingRewriteDraftSession = nil
            }
            if commitGeneration == generation {
                pendingCommitTask = nil
            }
        }

        guard !asr.text.isEmpty else {
            await draftSession?.cancel()
            guard !Task.isCancelled, commitGeneration == generation else { return }
            if selectionEditSession != nil {
                phase = .selectionPreview
                capsuleController.show()
            } else {
                resetIdleUI()
            }
            return
        }

        var effectiveContext = captured
        if effectiveContext.effectiveMode == .translation {
            effectiveContext.translationTargetLanguage = activeContext?.translationTargetLanguage ?? settings.activeTranslationLanguage
        }
        let targetLangCode = effectiveContext.effectiveMode == .translation
            ? (effectiveContext.translationTargetLanguage?.code ?? "")
            : ""

        let shouldRunLLM = settingsSnapshot.enableLLMRewrite
            || effectiveContext.effectiveMode == .translation
            || effectiveContext.effectiveMode == .selectionEdit

        livePreviewText = asr.text
        if shouldRunLLM, let draftSession, draftSession.insertedText != asr.text {
            let applied = await draftSession.apply(targetText: asr.text)
            guard !Task.isCancelled, commitGeneration == generation else { return }
            if applied {
                isLiveCursorDraftActive = true
            } else if !draftSession.isIMEAvailable {
                isLiveCursorDraftActive = false
            }
        }

        var finalText = asr.text
        var llmMs = 0
        var polishError: Error?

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
            do {
                let llm = try await llmEngine.rewrite(
                    prompts: prompts,
                    modelID: settingsSnapshot.omlxLLMModelID,
                    omlxBaseURL: settingsSnapshot.omlxBaseURL
                )
                if Task.isCancelled || commitGeneration != generation {
                    if effectiveContext.effectiveMode == .dictation {
                        persistHistoryRecord(
                            appName: effectiveContext.appName,
                            bundleID: effectiveContext.bundleID,
                            mode: .dictation,
                            rawTranscript: asr.text,
                            finalText: asr.text,
                            selectedText: effectiveContext.selectedText,
                            asrMs: asr.tailElapsedMs,
                            llmMs: 0,
                            audioDuration: audioDuration,
                            targetLanguage: targetLangCode,
                            samples: recordedSamples
                        )
                    }
                    return
                }
                llmLoaded = true
                llmMs = llm.elapsedMs
                if llm.wasTruncated {
                    if effectiveContext.effectiveMode == .selectionEdit {
                        let truncationError = OMLXError.invalidResponse(
                            String(localized: "Selected text is too long to rewrite without truncation.")
                        )
                        handlePipelineError(
                            truncationError,
                            shortMessage: String(localized: "Selection too long to rewrite"),
                            fix: nil
                        )
                        return
                    }
                    if effectiveContext.effectiveMode == .dictation,
                       (llm.text.isEmpty || llm.text.count < asr.text.count / 2) {
                        finalText = asr.text
                        showToast(String(localized: "Output hit length limit; kept full transcript"))
                    } else if !llm.text.isEmpty {
                        finalText = llm.text
                        showToast(String(localized: "Output reached length limit and may be truncated"))
                    }
                } else if !llm.text.isEmpty {
                    finalText = llm.text
                }
            } catch {
                if Task.isCancelled || commitGeneration != generation {
                    if effectiveContext.effectiveMode == .dictation {
                        persistHistoryRecord(
                            appName: effectiveContext.appName,
                            bundleID: effectiveContext.bundleID,
                            mode: .dictation,
                            rawTranscript: asr.text,
                            finalText: asr.text,
                            selectedText: effectiveContext.selectedText,
                            asrMs: asr.tailElapsedMs,
                            llmMs: 0,
                            audioDuration: audioDuration,
                            targetLanguage: targetLangCode,
                            samples: recordedSamples
                        )
                    }
                    return
                }
                if case OMLXError.serverUnreachable = error {
                    omlxConnected = false
                }
                polishError = error
                lastError = error.localizedDescription
                appLogger.error("LLM polish failed: \(error.localizedDescription, privacy: .public)")

                if effectiveContext.effectiveMode == .selectionEdit {
                    let (msg, fix) = shortError(for: error, stage: .polishOther, savedAudio: false)
                    handlePipelineError(error, shortMessage: msg, fix: fix)
                    return
                }
                if effectiveContext.effectiveMode == .translation {
                    await draftSession?.cancel()
                    persistHistoryRecord(
                        appName: effectiveContext.appName,
                        bundleID: effectiveContext.bundleID,
                        mode: .translation,
                        rawTranscript: asr.text,
                        finalText: asr.text,
                        selectedText: effectiveContext.selectedText,
                        asrMs: asr.tailElapsedMs,
                        llmMs: 0,
                        audioDuration: audioDuration,
                        targetLanguage: targetLangCode,
                        samples: recordedSamples
                    )
                    let (msg, fix) = shortError(for: error, stage: .polishOther, savedAudio: false)
                    handlePipelineError(error, shortMessage: msg, fix: fix)
                    return
                }
                // Dictation fallback: continue with raw transcript as finalText.
                finalText = asr.text
            }
        }

        guard !Task.isCancelled, commitGeneration == generation else { return }

        // Multi-turn Selection Voice Edit preview card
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
        var committedViaIME = false
        var copiedInsteadOfInjected = false

        if let draftSession {
            let committedInPlace = await draftSession.commit(finalText: finalText)
            if Task.isCancelled || commitGeneration != generation {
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
                    targetLanguage: targetLangCode,
                    samples: recordedSamples
                )
                return
            }
            let outcome = LiveDraftSession.resolveCommitOutcome(
                committedInPlace: committedInPlace,
                hasUserIntervened: draftSession.hasUserIntervened,
                hadInsertedDraft: !draftSession.insertedText.isEmpty,
                isTargetFrontmost: ContextCapture.isTargetStillFocused(for: effectiveContext)
            )
            switch outcome {
            case .committedInPlace:
                didDeliverFinalText = true
                committedViaIME = true
            case .skippedByUser:
                rewriteSkippedByUser = true
            case .fallbackToPaste:
                TextInjector.inject(finalText)
                didDeliverFinalText = true
            case .fallbackToClipboard:
                if polishError == nil {
                    let pb = NSPasteboard.general
                    pb.clearContents()
                    pb.setString(finalText, forType: .string)
                    copiedInsteadOfInjected = true
                }
            }
        } else {
            if ContextCapture.isTargetStillFocused(for: effectiveContext) {
                TextInjector.inject(finalText)
                didDeliverFinalText = true
            } else if polishError == nil {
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
            targetLanguage: targetLangCode,
            samples: recordedSamples
        )

        if didDeliverFinalText,
           polishError == nil,
           effectiveContext.effectiveMode == .dictation,
           !effectiveContext.isFloatingOverlay,
           !settingsSnapshot.incognitoMode,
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

        activeContext = nil
        liveSegmentCount = 0
        livePreviewText = ""
        isLiveCursorDraftActive = false

        if let polishError {
            let stage: ErrorStage = didDeliverFinalText ? .polishDictation : .polishOther
            let (msg, fix) = shortError(for: polishError, stage: stage, savedAudio: false)
            handlePipelineError(polishError, shortMessage: msg, fix: fix)
            return
        }

        if rewriteSkippedByUser {
            phase = .keptRaw(final: finalText)
            capsuleController.show()
            scheduleCapsuleDismiss(after: 3.2)
        } else if copiedInsteadOfInjected {
            phase = .copied(String(localized: "Copied. Press ⌘V to paste"))
            capsuleController.show()
            scheduleCapsuleDismiss(after: 2.4)
        } else if didDeliverFinalText {
            let fallbackReason = draftSession?.unavailableReason ?? earlyDraftUnavailableReason
            if !committedViaIME,
               effectiveContext.effectiveMode == .dictation,
               let hint = resolveLiveDraftFallbackHint(reason: fallbackReason, context: effectiveContext) {
                phase = .completed(hint)
                capsuleController.show()
                scheduleCapsuleDismiss(after: 2.6)
            } else {
                let perceivedMs = asr.tailElapsedMs + llmMs
                let seconds = String(format: "%.1f", max(0.1, Double(perceivedMs) / 1000.0))
                phase = .completed(String(localized: "\(seconds) s"))
                capsuleController.show()
                scheduleCapsuleDismiss(after: 1.0)
            }
        } else {
            resetIdleUI()
        }
    }

    private func resolveLiveDraftFallbackHint(
        reason: IMELiveBridge.UnavailableReason?,
        context: CapturedContext
    ) -> String? {
        guard let reason else { return nil }
        switch reason {
        case .clientTimeout(let targetPredatesPalette) where targetPredatesPalette:
            guard context.targetPID > 0,
                  !context.appName.isEmpty,
                  hintedStaleIMEAppPIDs.insert(context.targetPID).inserted else {
                return nil
            }
            return String(localized: "Reopen \(context.appName) for live draft")
        case .secureInput(let owner):
            guard let owner,
                  owner.pid != context.targetPID,
                  !owner.appName.isEmpty,
                  hintedSecureInputOwnerPIDs.insert(owner.pid).inserted else {
                return nil
            }
            return String(localized: "Live draft paused by \(owner.appName)")
        default:
            return nil
        }
    }

    private enum ErrorStage {
        case asr
        case polishDictation
        case polishOther
    }

    private func shortError(for error: Error, stage: ErrorStage, savedAudio: Bool) -> (String, DashboardTab?) {
        if let omlxError = error as? OMLXError {
            switch omlxError {
            case .serverUnreachable, .invalidBaseURL:
                switch stage {
                case .asr:
                    return (
                        savedAudio
                            ? String(localized: "Can’t reach oMLX. Recording kept")
                            : String(localized: "Can’t reach oMLX"),
                        .models
                    )
                case .polishDictation:
                    return (String(localized: "Can’t reach oMLX. Inserted as spoken"), .models)
                case .polishOther:
                    return (String(localized: "Can’t reach oMLX"), .models)
                }
            case .modelNotFound:
                return (String(localized: "This model isn’t on oMLX"), .models)
            case .httpError, .invalidResponse:
                break
            }
        }
        switch stage {
        case .asr:
            return (String(localized: "Transcription failed"), .models)
        case .polishDictation, .polishOther:
            return (String(localized: "Polishing failed"), .models)
        }
    }

    private func handlePipelineError(_ error: Error, shortMessage: String, fix: DashboardTab?) {
        lastError = error.localizedDescription
        appLogger.error("Pipeline error: \(error.localizedDescription, privacy: .public)")
        SoundFeedback.play(.error, enabled: settings.enableInteractionSounds)
        phase = .error(shortMessage, fix: fix)
        activeContext = nil
        liveSegmentCount = 0
        livePreviewText = ""
        isLiveCursorDraftActive = false
        capsuleController.show()
        scheduleCapsuleDismiss(after: 4.2)
    }

    private func resetIdleUI() {
        dismissTask?.cancel()
        pendingDismissSeconds = nil
        isVoiceBarHovered = false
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
        pendingDismissSeconds = seconds
        dismissTask?.cancel()
        if isVoiceBarHovered {
            switch phase {
            case .keptRaw, .error:
                return
            default:
                break
            }
        }
        dismissTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(seconds))
            guard !Task.isCancelled, let self else { return }
            if !self.phase.isBusy {
                self.pendingDismissSeconds = nil
                self.phase = .idle
                self.capsuleController.hide()
            }
        }
    }

    private func announcePhaseChangeIfNeeded(_ phase: PipelinePhase) {
        let message: String? = switch phase {
        case .recording(let locked):
            locked ? String(localized: "Locked") : String(localized: "Recording")
        case .transcribing:
            String(localized: "Transcribing…")
        case .rewriting:
            activeContext?.effectiveMode == .translation
                ? String(localized: "Translating…")
                : (activeContext?.effectiveMode == .selectionEdit
                    ? String(localized: "Rewriting…")
                    : String(localized: "Polishing…"))
        case .completed(let detail):
            detail
        case .copied(let detail):
            detail
        case .keptRaw:
            String(localized: "Kept your words")
        case .error(let msg, _):
            msg
        case .idle, .loadingModels, .selectionPreview:
            nil
        }
        if let message {
            AccessibilityNotification.Announcement(message).post()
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

    @discardableResult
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
        targetLanguage: String,
        samples: [Float]
    ) -> Bool {
        guard settings.shouldSaveHistory, let database else { return false }

        let nowUptime = ProcessInfo.processInfo.systemUptime
        if settings.historyRetention.cutoffDate() != nil, (nowUptime - lastRetentionPruneAt) >= 3_600 {
            applyHistoryRetentionPolicy()
        }

        let maxBytes = Int64(max(50, settings.audioArchiveMaxMB)) * 1024 * 1024
        let clearGen = historyClearGeneration
        let expectedDBEpoch = database.currentHistoryClearEpoch()
        let lastDistilledID = styleProfile.lastDistilledHistoryID
        let hasDistilledBefore = lastDistilledID > 0 || !styleProfile.styleSummary.isEmpty
        let audioArchive = self.audioArchive
        let previousTask = historyPersistenceTask

        // Run AAC encoding, disk-budget pruning, and SQLite writes off the main actor on a serialized
        // background chain so completion feedback and the next hotkey press are never stalled by I/O.
        let task = Task.detached(priority: .utility) { [weak self] in
            _ = await previousTask?.value

            var savedAudioFilename = ""
            var evictedAudioFilenames: [String] = []
            if !samples.isEmpty, let audioArchive {
                if let saved = try? audioArchive.saveAndEnforceBudget(samples: samples, maxDiskBytes: maxBytes) {
                    savedAudioFilename = saved.filename
                    evictedAudioFilenames = saved.evictedFilenames
                }
            }

            if !evictedAudioFilenames.isEmpty {
                try? database.clearAudioFileReferences(evictedAudioFilenames)
            }

            let wasCleared = await MainActor.run { [weak self] in
                guard let self else { return true }
                return self.historyClearGeneration != clearGen
            }
            if wasCleared {
                if !savedAudioFilename.isEmpty {
                    audioArchive?.delete(filename: savedAudioFilename)
                }
                return
            }

            // Atomically check historyClearEpoch on DatabaseStore's serial queue so concurrent clearHistory()
            // can never leave a resurrected ghost row in SQLite.
            guard let record = (try? database.appendHistoryIfCurrent(
                appName: appName,
                bundleID: bundleID,
                mode: mode,
                rawTranscript: rawTranscript,
                finalText: finalText,
                selectedText: selectedText,
                asrMs: asrMs,
                llmMs: llmMs,
                audioDurationSeconds: audioDuration,
                audioFile: savedAudioFilename,
                targetLanguage: targetLanguage,
                expectedClearEpoch: expectedDBEpoch
            )) ?? nil else {
                if !savedAudioFilename.isEmpty {
                    audioArchive?.delete(filename: savedAudioFilename)
                }
                await MainActor.run { [weak self] in
                    self?.refreshAudioArchiveSize()
                }
                return
            }

            let updatedArchiveBytes = audioArchive?.totalDiskBytes()
            let newDictationsSinceDistill = (try? database.countValidDictations(afterID: lastDistilledID)) ?? 0
            let totalAvailableDictations = (try? database.countValidDictations(afterID: 0)) ?? 0

            await MainActor.run { [weak self] in
                guard let self, self.historyClearGeneration == clearGen else { return }
                if let updatedArchiveBytes {
                    self.audioArchiveBytes = updatedArchiveBytes
                }
                if !evictedAudioFilenames.isEmpty {
                    let evictedSet = Set(evictedAudioFilenames)
                    for idx in self.historyRecords.indices where evictedSet.contains(self.historyRecords[idx].audioFile) {
                        self.historyRecords[idx].audioFile = ""
                    }
                    self.historyRecords.removeAll { $0.rawTranscript.isEmpty && $0.finalText.isEmpty && $0.audioFile.isEmpty }
                }
                self.historyRecords.insert(record, at: 0)
                if self.historyRecords.count > Self.maxInMemoryHistoryRecords {
                    self.historyRecords.removeLast(self.historyRecords.count - Self.maxInMemoryHistoryRecords)
                }
                self.refreshAnalytics()
                self.refreshStyleBaseline()

                if self.settings.enablePersonalStyleLearning,
                   self.llmLoaded,
                   !self.isDistillingStyle,
                   StyleLearner.shouldTriggerAutoDistillation(
                    newDictationsSinceLastDistill: newDictationsSinceDistill,
                    totalAvailableDictations: totalAvailableDictations,
                    hasDistilledBefore: hasDistilledBefore
                   ) {
                    Task { [weak self] in
                        await self?.distillPersonalStyle()
                    }
                }
            }
        }
        historyPersistenceTask = task
        return !samples.isEmpty ? (audioArchive != nil) : true
    }

    func applyHistoryRetentionPolicy() {
        guard let database else { return }
        lastRetentionPruneAt = ProcessInfo.processInfo.systemUptime
        guard let cutoff = settings.historyRetention.cutoffDate() else { return }

        let clearGen = historyClearGeneration
        let audioArchive = self.audioArchive
        let previousTask = historyPersistenceTask
        historyPersistenceTask = Task.detached(priority: .utility) { [weak self] in
            _ = await previousTask?.value
            let removedAudio = (try? database.pruneHistory(olderThan: cutoff)) ?? []
            if !removedAudio.isEmpty {
                audioArchive?.delete(filenames: removedAudio)
            }
            let freshHistory = try? database.listHistory()
            let updatedBytes = audioArchive?.totalDiskBytes()
            await MainActor.run { [weak self] in
                guard let self, self.historyClearGeneration == clearGen else { return }
                if let freshHistory {
                    self.historyRecords = freshHistory
                }
                if let updatedBytes {
                    self.audioArchiveBytes = updatedBytes
                }
                self.refreshAnalytics()
            }
        }
    }

    private func enforceAudioArchiveBudgetNow() {
        guard let audioArchive else { return }
        let maxBytes = Int64(max(50, settings.audioArchiveMaxMB)) * 1024 * 1024
        let database = self.database
        let clearGen = historyClearGeneration
        let previousTask = historyPersistenceTask

        // Serialize budget eviction with history persistence and run indexed DB reference cleanup off MainActor.
        historyPersistenceTask = Task.detached(priority: .utility) { [weak self] in
            _ = await previousTask?.value
            let evicted = audioArchive.enforceDiskBudget(maxBytes: maxBytes)
            if !evicted.isEmpty {
                try? database?.clearAudioFileReferences(evicted)
            }
            let bytes = audioArchive.totalDiskBytes()
            await MainActor.run { [weak self] in
                guard let self, self.historyClearGeneration == clearGen else { return }
                self.audioArchiveBytes = bytes
                if !evicted.isEmpty {
                    let evictedSet = Set(evicted)
                    for idx in self.historyRecords.indices where evictedSet.contains(self.historyRecords[idx].audioFile) {
                        self.historyRecords[idx].audioFile = ""
                    }
                    self.historyRecords.removeAll { $0.rawTranscript.isEmpty && $0.finalText.isEmpty && $0.audioFile.isEmpty }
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
            let resolvedLang = !record.targetLanguage.isEmpty
                ? TranslationCatalog.language(forCode: record.targetLanguage)
                : settings.activeTranslationLanguage
            let context = CapturedContext(
                bundleID: record.bundleID,
                appName: record.appName,
                windowTitle: "",
                scene: classified.scene,
                customInstruction: classified.customInstruction,
                selectedText: record.selectedText,
                requestedMode: record.mode == .translation ? .translation : nil,
                translationTargetLanguage: record.mode == .translation ? resolvedLang : nil
            )

            var rawText = record.rawTranscript
            var asrMs = record.asrMs

            if reTranscribeAudio, let audioArchive, !record.audioFile.isEmpty {
                let audioFilename = record.audioFile
                let samples = try await Task.detached(priority: .userInitiated) {
                    try audioArchive.loadSamples16kMono(filename: audioFilename)
                }.value
                let asrContext = PromptBuilder.buildASRContext(dictionary: dictionaryEntries)
                let asrResult = try await asrEngine.transcribe(
                    samples: samples,
                    modelID: settings.omlxASRModelID,
                    context: asrContext,
                    forcedLanguage: settings.forcedLanguage,
                    omlxBaseURL: settings.omlxBaseURL,
                    normalizeAudio: !settings.enableWhisperMode
                )
                asrLoaded = true
                if !asrResult.text.isEmpty {
                    rawText = asrResult.text
                    asrMs = asrResult.elapsedMs
                    // Persist raw transcript immediately so a subsequent polish failure never loses the transcription.
                    try database?.updateHistoryResult(
                        id: record.id,
                        rawTranscript: rawText,
                        finalText: rawText,
                        asrMs: asrMs,
                        llmMs: 0
                    )
                    if let idx = historyRecords.firstIndex(where: { $0.id == record.id }) {
                        historyRecords[idx].rawTranscript = rawText
                        historyRecords[idx].finalText = rawText
                        historyRecords[idx].asrMs = asrMs
                        historyRecords[idx].llmMs = 0
                    }
                    refreshAnalytics()
                    refreshStyleBaseline()
                }
            }

            var finalText = rawText
            var llmMs = 0
            if !rawText.isEmpty && (settings.enableLLMRewrite || record.mode != .dictation) {
                let prompts = PromptBuilder.buildRewritePrompts(
                    rawTranscript: rawText,
                    context: context,
                    dictionary: dictionaryEntries,
                    globalInstruction: settings.customGlobalInstruction,
                    personalStyleSummary: settings.enablePersonalStyleLearning ? styleProfile.styleSummary : ""
                )
                let llm = try await llmEngine.rewrite(
                    prompts: prompts,
                    modelID: settings.omlxLLMModelID,
                    omlxBaseURL: settings.omlxBaseURL
                )
                llmLoaded = true
                llmMs = llm.elapsedMs
                if !llm.text.isEmpty {
                    finalText = llm.text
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
                refreshAnalytics()
                refreshStyleBaseline()
            }
            lastError = nil
        } catch {
            if case OMLXError.serverUnreachable = error {
                omlxConnected = false
            }
            lastError = error.localizedDescription
            let (msg, _) = shortError(for: error, stage: reTranscribeAudio ? .asr : .polishOther, savedAudio: false)
            showToast(msg)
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
        let toInsert = items.filter { item in
            let key = "\(item.spokenForm.lowercased())|\(item.writtenForm.lowercased())"
            return existingKeys.insert(key).inserted
        }
        guard !toInsert.isEmpty,
              let added = try? database.addDictionaryEntriesBatch(toInsert, source: .manual),
              !added.isEmpty else {
            return 0
        }
        dictionaryEntries.insert(contentsOf: added.reversed(), at: 0)
        return added.count
    }

    /// Parses and batch-inserts CSV dictionary entries off the main actor so large glossaries
    /// never block UI responsiveness or hotkeys.
    @discardableResult
    func importDictionaryCSVAsync(_ csvText: String) async -> Int {
        guard let database else { return 0 }
        let existingKeysSnapshot = Set(dictionaryEntries.map {
            "\($0.spokenForm.lowercased())|\($0.writtenForm.lowercased())"
        })
        let added: [DictionaryEntry] = await Task.detached(priority: .userInitiated) {
            let items = DictionaryCSV.parse(csvText)
            guard !items.isEmpty else { return [] }
            var seen = existingKeysSnapshot
            let toInsert = items.filter { item in
                let key = "\(item.spokenForm.lowercased())|\(item.writtenForm.lowercased())"
                return seen.insert(key).inserted
            }
            guard !toInsert.isEmpty else { return [] }
            return (try? database.addDictionaryEntriesBatch(toInsert, source: .manual)) ?? []
        }.value
        guard !added.isEmpty else { return 0 }
        dictionaryEntries.insert(contentsOf: added.reversed(), at: 0)
        return added.count
    }

    func exportDictionaryCSV() -> String {
        DictionaryCSV.export(entries: visibleDictionaryEntries)
    }

    func recordAutoLearnedCorrections(_ corrections: [LearnedCorrection]) {
        guard !settings.incognitoMode, settings.enableAutoDictionaryLearning, let database else { return }
        var existingKeys = Set(dictionaryEntries.map {
            "\($0.spokenForm.lowercased())|\($0.writtenForm.lowercased())"
        })
        let items: [DictionaryImportItem] = corrections.compactMap { c in
            let key = "\(c.spokenForm.lowercased())|\(c.writtenForm.lowercased())"
            guard existingKeys.insert(key).inserted else { return nil }
            return DictionaryImportItem(
                spokenForm: c.spokenForm,
                writtenForm: c.writtenForm,
                notes: "",
                category: "Auto-added"
            )
        }
        guard !items.isEmpty,
              let added = try? database.addDictionaryEntriesBatch(items, source: .autoLearned),
              !added.isEmpty else {
            return
        }
        dictionaryEntries.insert(contentsOf: added.reversed(), at: 0)
    }

    func refreshStyleBaseline() {
        styleBaselineTask?.cancel()
        let gen = styleProfileGeneration
        let recordsSnapshot = historyRecords
        let existingProfile = styleProfile
        let rulesSnapshot = appStyleRules
        styleBaselineTask = Task.detached(priority: .utility) { [weak self] in
            guard !Task.isCancelled else { return }
            let updated = StyleLearner.analyzeBaseline(
                records: recordsSnapshot,
                existing: existingProfile,
                overrides: rulesSnapshot
            )
            guard !Task.isCancelled else { return }
            await MainActor.run { [weak self] in
                guard let self, self.styleProfileGeneration == gen else { return }
                self.styleProfile = updated
                updated.save()
            }
        }
    }

    func distillPersonalStyle() async {
        guard !isDistillingStyle, !phase.isBusy else { return }
        let validDictations = historyRecords.filter { $0.mode == .dictation && !$0.isUnrecognized }
        let totalDictations = validDictations.count
        let maxDictationID = validDictations.map(\.id).max() ?? styleProfile.lastDistilledHistoryID
        let samples = validDictations
            .filter { $0.finalText.count >= 8 }
            .prefix(24)
            .map(\.finalText)
        guard samples.count >= 3 else {
            lastStyleDistillCount = totalDictations
            styleProfile.lastDistilledRecordCount = totalDictations
            styleProfile.lastDistilledHistoryID = max(styleProfile.lastDistilledHistoryID, maxDictationID)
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
                modelID: settings.omlxLLMModelID,
                omlxBaseURL: settings.omlxBaseURL
            )
            llmLoaded = true
            guard styleProfileGeneration == startGen else { return }

            let base = StyleLearner.analyzeBaseline(
                records: historyRecords,
                existing: styleProfile,
                overrides: appStyleRules
            )
            if var distilled = StyleLearner.parseDistilledJSON(result.text, into: base) {
                distilled.lastDistilledRecordCount = totalDictations
                distilled.lastDistilledHistoryID = max(distilled.lastDistilledHistoryID, maxDictationID)
                styleProfile = distilled
                distilled.save()
            } else {
                var updated = base
                updated.lastDistilledRecordCount = totalDictations
                updated.lastDistilledHistoryID = max(updated.lastDistilledHistoryID, maxDictationID)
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
        historyClearGeneration &+= 1
        pendingCommitDeleteAction = nil
        pendingDeletedHistoryIDs.removeAll()
        audioPlayback.stop()
        audioArchiveBytes = 0
        historyRecords.removeAll()
        selectedHistoryID = nil
        styleProfileGeneration &+= 1
        styleBaselineTask?.cancel()
        PersonalStyleProfile.clear()
        styleProfile = PersonalStyleProfile()
        lastStyleDistillCount = 0
        analyticsTask?.cancel()
        analyticsGeneration &+= 1
        usageStats = .empty

        // Serialize disk/SQLite purge behind any in-flight persistence task so cleared records can never resurrect,
        // while keeping file deletion, WAL checkpoint, and VACUUM off the main actor.
        let audioArchive = self.audioArchive
        let previousTask = historyPersistenceTask
        historyPersistenceTask = Task.detached(priority: .userInitiated) {
            _ = await previousTask?.value
            audioArchive?.deleteAll()
            try? database.clearHistory()
        }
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
