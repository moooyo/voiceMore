import AppKit
import SwiftUI

/// Configures the standalone Onboarding NSWindow so only Close is enabled (matching the design spec).
private struct OnboardingWindowConfigurator: NSViewRepresentable {
    let onClose: () -> Void

    func makeCoordinator() -> Coordinator {
        Coordinator(onClose: onClose)
    }

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        let coordinator = context.coordinator
        DispatchQueue.main.async { [weak view, weak coordinator] in
            guard let window = view?.window, let coordinator else { return }
            Self.configure(window: window, coordinator: coordinator)
        }
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        context.coordinator.onClose = onClose
        if let window = nsView.window {
            Self.configure(window: window, coordinator: context.coordinator)
        }
    }

    static func dismantleNSView(_ nsView: NSView, coordinator: Coordinator) {
        coordinator.invalidate()
    }

    @MainActor
    private static func configure(window: NSWindow, coordinator: Coordinator) {
        guard !coordinator.isInvalidated, !coordinator.isObserving(window) else { return }
        window.styleMask.insert(.fullSizeContentView)
        window.standardWindowButton(.miniaturizeButton)?.isEnabled = false
        window.standardWindowButton(.zoomButton)?.isEnabled = false
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.titlebarSeparatorStyle = .none
        window.toolbar = nil
        window.isMovableByWindowBackground = true
        coordinator.observeClose(of: window)
    }

    @MainActor
    final class Coordinator {
        var onClose: () -> Void
        private(set) var isInvalidated = false
        private weak var observedWindow: NSWindow?
        nonisolated(unsafe) private var closeObserver: NSObjectProtocol?

        init(onClose: @escaping () -> Void) {
            self.onClose = onClose
        }

        func isObserving(_ window: NSWindow) -> Bool {
            observedWindow === window && closeObserver != nil
        }

        func observeClose(of window: NSWindow) {
            if observedWindow === window && closeObserver != nil {
                return
            }
            detachObserver()
            observedWindow = window
            closeObserver = NotificationCenter.default.addObserver(
                forName: NSWindow.willCloseNotification,
                object: window,
                queue: .main
            ) { [weak self] _ in
                MainActor.assumeIsolated {
                    self?.onClose()
                }
            }
        }

        func invalidate() {
            isInvalidated = true
            detachObserver()
        }

        private func detachObserver() {
            if let observer = closeObserver {
                NotificationCenter.default.removeObserver(observer)
                closeObserver = nil
            }
            observedWindow = nil
        }

        deinit {
            if let observer = closeObserver {
                NotificationCenter.default.removeObserver(observer)
            }
        }
    }
}

private struct OnboardingMicTestSample: Equatable {
    let tick: UInt64
    let level: Float
}

/// Isolated microphone test bar meter so high-frequency audio callbacks only re-render the bars.
private struct OnboardingMicMeterView: View {
    let appState: AppState
    let hasMicrophonePermission: Bool

    @State private var meterLevels: [Float] = Array(repeating: 0.10, count: 27)

    var body: some View {
        let sample = OnboardingMicTestSample(
            tick: appState.micTestTick,
            level: appState.micTestLevel
        )

        HStack(spacing: 7) {
            ForEach(Array(meterLevels.enumerated()), id: \.offset) { _, lvl in
                let h: CGFloat = hasMicrophonePermission ? max(8, CGFloat(lvl) * 86) : 8
                Capsule()
                    .fill(hasMicrophonePermission ? Color.accentColor : Color.secondary.opacity(0.35))
                    .frame(width: 7, height: h)
                    .animation(.easeOut(duration: 0.08), value: h)
            }
        }
        .frame(height: 92)
        .accessibilityHidden(true)
        .onChange(of: sample, initial: true) { _, newSample in
            guard appState.isTestingMicrophone else { return }
            pushMeterLevel(newSample.level)
        }
        .onChange(of: appState.isTestingMicrophone) { _, testing in
            if !testing {
                meterLevels = Array(repeating: 0.10, count: 27)
            }
        }
    }

    private func pushMeterLevel(_ level: Float) {
        let clamped = max(0, min(1, level))
        if meterLevels.count >= 27 {
            meterLevels.removeFirst(meterLevels.count - 26)
        }
        meterLevels.append(max(0.10, clamped))
    }
}

struct OnboardingWizardView: View {
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openWindow) private var openWindow
    @Environment(\.colorScheme) private var colorScheme
    let appState: AppState

    @State private var step = 0
    @State private var sandboxText = ""
    @State private var didCompleteTryIt = false
    @State private var lastTryDiffPieces: [DiffPiece] = []
    @State private var showTryDiffHighlight = false
    @State private var tryDiffTask: Task<Void, Never>?
    @State private var baselineHistoryCount = 0
    @FocusState private var isTryFieldFocused: Bool

    private let totalSteps = 4

    private var primaryShortcutLabel: String {
        appState.settings.dictationShortcuts.first?.compactDisplayName ?? "fn"
    }

    private var isLocalMode: Bool {
        appState.isOMLXAddressLocal
    }

    var body: some View {
        VStack(spacing: 0) {
            // Content body centered in 640x540 window
            VStack(spacing: 22) {
                switch step {
                case 0: permissionsStep
                case 1: microphoneStep
                case 2: shortcutsStep
                default: tryItStep
                }
            }
            .padding(.horizontal, 60)
            .frame(maxWidth: .infinity, maxHeight: .infinity)

            Divider()

            // Persistent Footer Bar
            HStack(spacing: 12) {
                // Left: Model discovery / download status
                modelFooterStatus
                    .frame(maxWidth: .infinity, alignment: .leading)

                // Center: 4 step dots
                HStack(spacing: 7) {
                    ForEach(0..<totalSteps, id: \.self) { idx in
                        Circle()
                            .fill(idx == step ? Color.accentColor : Color.primary.opacity(0.18))
                            .frame(width: 7, height: 7)
                    }
                }
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("Step \(step + 1) of \(totalSteps)")

                // Right: Navigation buttons
                HStack(spacing: 8) {
                    if step == 0 {
                        Button("Skip") {
                            completeOnboarding(openMain: true)
                        }
                        .controlSize(.large)
                    } else {
                        Button("Back") {
                            step -= 1
                        }
                        .controlSize(.large)
                    }

                    if step < totalSteps - 1 {
                        if step == 0 && !appState.permissions.allGranted {
                            Button("Continue") {
                                step += 1
                            }
                            .controlSize(.large)
                        } else {
                            Button("Continue") {
                                step += 1
                            }
                            .buttonStyle(.borderedProminent)
                            .controlSize(.large)
                        }
                    } else {
                        Button("Get Started") {
                            completeOnboarding(openMain: true)
                        }
                        .buttonStyle(.borderedProminent)
                        .controlSize(.large)
                    }
                }
                .frame(maxWidth: .infinity, alignment: .trailing)
            }
            .padding(.horizontal, 20)
            .frame(height: 60)
        }
        .frame(width: 640, height: 540)
        .background(Color(nsColor: .windowBackgroundColor).ignoresSafeArea())
        .background(OnboardingWindowConfigurator {
            tryDiffTask?.cancel()
            tryDiffTask = nil
            appState.showOnboardingWizard = false
            appState.stopMicrophoneTest()
            if !appState.settings.hasCompletedOnboarding {
                appState.updateSettings { $0.hasCompletedOnboarding = true }
            }
        })
        .onAppear {
            appState.showOnboardingWizard = true
            appState.refreshPermissions()
            appState.refreshMicrophones()
            appState.prepareModelsForOnboarding()
            baselineHistoryCount = appState.historyRecords.count
        }
        .onChange(of: step) { _, newStep in
            if newStep == 1 {
                appState.refreshPermissions()
                if appState.permissions.microphone {
                    appState.startMicrophoneTest()
                }
            } else {
                appState.stopMicrophoneTest()
            }
            if newStep == 3 {
                baselineHistoryCount = appState.historyRecords.count
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.1) {
                    isTryFieldFocused = true
                }
            } else {
                tryDiffTask?.cancel()
                tryDiffTask = nil
                showTryDiffHighlight = false
            }
        }
        .onChange(of: appState.permissions.microphone) { _, granted in
            if step == 1 && granted && !appState.isTestingMicrophone {
                appState.startMicrophoneTest()
            }
        }
        .onChange(of: appState.historyRecords.count) { _, newCount in
            guard step == 3, newCount > baselineHistoryCount,
                  let newest = appState.historyRecords.first,
                  !newest.isUnrecognized else { return }
            baselineHistoryCount = newCount
            didCompleteTryIt = true
            let raw = newest.rawTranscript
            let final = newest.finalText
            tryDiffTask?.cancel()
            tryDiffTask = nil
            if !raw.isEmpty && raw != final {
                tryDiffTask = Task {
                    let diffTask = Task.detached(priority: .userInitiated) {
                        TranscriptDiff.compare(raw: raw, final: final)
                    }
                    let pieces = await withTaskCancellationHandler {
                        await diffTask.value
                    } onCancel: {
                        diffTask.cancel()
                    }
                    guard !Task.isCancelled else { return }
                    lastTryDiffPieces = pieces
                    showTryDiffHighlight = true
                    if sandboxText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                        sandboxText = final
                    }
                    try? await Task.sleep(for: .seconds(1.6))
                    guard !Task.isCancelled else { return }
                    showTryDiffHighlight = false
                    isTryFieldFocused = true
                    try? await Task.sleep(for: .milliseconds(50))
                    guard !Task.isCancelled, step == 3 else { return }
                    if !isTryFieldFocused {
                        isTryFieldFocused = true
                    }
                }
            } else if showTryDiffHighlight {
                showTryDiffHighlight = false
                isTryFieldFocused = true
            }
        }
        .onDisappear {
            tryDiffTask?.cancel()
            tryDiffTask = nil
            appState.showOnboardingWizard = false
            appState.stopMicrophoneTest()
        }
    }

    private func completeOnboarding(openMain: Bool) {
        appState.stopMicrophoneTest()
        appState.updateSettings { $0.hasCompletedOnboarding = true }
        appState.showOnboardingWizard = false
        dismiss()
        if openMain {
            appState.setDashboardVisible(true)
            openWindow(id: "dashboard")
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    @ViewBuilder
    private var modelFooterStatus: some View {
        switch appState.onboardingModelState {
        case .checking:
            HStack(spacing: 8) {
                Circle()
                    .fill(Color.secondary)
                    .frame(width: 7.5, height: 7.5)
                Text("Connecting to oMLX")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

        case .foundOMLX:
            HStack(spacing: 8) {
                Circle()
                    .fill(Color.green)
                    .frame(width: 7.5, height: 7.5)
                Text("Found oMLX. Nothing to download")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

        case .omlxOffline:
            HStack(spacing: 8) {
                Circle()
                    .fill(Color.orange)
                    .frame(width: 7.5, height: 7.5)
                Text("oMLX offline")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
                Button("Retry") {
                    appState.prepareModelsForOnboarding()
                }
                .controlSize(.small)
            }
        }
    }

    // MARK: - Step 1: Permissions & Optional IME

    private var permissionsStep: some View {
        VStack(spacing: 20) {
            VStack(spacing: 6) {
                AppGlyphIcon(size: 72)

                Text("Welcome to Voice More")
                    .font(.title.bold())
                    .padding(.top, 4)

                Text(
                    isLocalMode
                        ? String(localized: "Speak to type. Everything stays on this Mac")
                        : String(localized: "Speak to type")
                )
                .font(.system(size: 14))
                .foregroundStyle(.secondary)
            }
            .multilineTextAlignment(.center)

            GroupedCard {
                VStack(spacing: 0) {
                    permissionRow(
                        symbol: "mic",
                        title: String(localized: "Microphone"),
                        subtitle: String(localized: "Records what you say"),
                        granted: appState.permissions.microphone,
                        doneLabel: String(localized: "Granted"),
                        buttonLabel: String(localized: "Allow…"),
                        isOptional: false
                    ) {
                        Task {
                            _ = await PermissionManager.requestMicrophone()
                            appState.refreshPermissions()
                        }
                    }

                    Divider().padding(.horizontal, 14)

                    permissionRow(
                        symbol: "accessibility",
                        title: String(localized: "Accessibility"),
                        subtitle: String(localized: "Types at your cursor"),
                        granted: appState.permissions.accessibility,
                        doneLabel: String(localized: "Granted"),
                        buttonLabel: String(localized: "Allow…"),
                        isOptional: false
                    ) {
                        PermissionManager.requestAccessibility()
                    }

                    Divider().padding(.horizontal, 14)

                    permissionRow(
                        symbol: "keyboard",
                        title: String(localized: "Input Monitoring"),
                        subtitle: String(localized: "Lets shortcuts work in any app"),
                        granted: appState.permissions.inputMonitoring,
                        doneLabel: String(localized: "Granted"),
                        buttonLabel: String(localized: "Allow…"),
                        isOptional: false
                    ) {
                        PermissionManager.requestInputMonitoring()
                    }

                    Divider().padding(.horizontal, 14)

                    permissionRow(
                        symbol: "character.cursor.ibeam",
                        title: String(localized: "Voice More Input Method"),
                        subtitle: appState.imeStatus == .installedDisabled
                            ? String(localized: "Installed. Turn it on in Keyboard settings")
                            : String(localized: "Shows your draft at the cursor as you speak"),
                        granted: appState.imeStatus.isReady,
                        doneLabel: String(localized: "ime.status.on", defaultValue: "On"),
                        buttonLabel: appState.imeStatus == .installedDisabled
                            ? String(localized: "Turn On…")
                            : String(localized: "Install…"),
                        isOptional: appState.imeStatus == .notInstalled
                    ) {
                        appState.installAndEnableIME()
                    }
                }
            }
        }
    }

    private func permissionRow(
        symbol: String,
        title: String,
        subtitle: String,
        granted: Bool,
        doneLabel: String,
        buttonLabel: String,
        isOptional: Bool,
        action: @escaping () -> Void
    ) -> some View {
        HStack(spacing: 12) {
            Image(systemName: symbol)
                .font(.system(size: 18, weight: .regular))
                .foregroundStyle(Color.accentColor)
                .frame(width: 24)

            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.body.weight(.semibold))
                Text(subtitle)
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            Spacer()

            if isOptional {
                Text("Optional")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            if granted {
                HStack(spacing: 5) {
                    Image(systemName: "checkmark")
                        .font(.system(size: 12, weight: .bold))
                    Text(doneLabel)
                }
                .foregroundStyle(Color("StatusGreenText"))
            } else {
                Button(buttonLabel, action: action)
            }
        }
        .padding(.horizontal, 14)
        .frame(minHeight: 50)
    }

    // MARK: - Step 2: Microphone Test

    private var microphoneStep: some View {
        let hasMic = appState.permissions.microphone

        return VStack(spacing: 22) {
            VStack(spacing: 4) {
                Text(hasMic ? String(localized: "Say something") : String(localized: "Allow the microphone first"))
                    .font(.title.bold())
                Text(
                    hasMic
                        ? String(localized: "If the bars move, your microphone works")
                        : String(localized: "Then these bars will move with your voice")
                )
                .font(.system(size: 14))
                .foregroundStyle(.secondary)
            }
            .multilineTextAlignment(.center)

            OnboardingMicMeterView(appState: appState, hasMicrophonePermission: hasMic)

            GroupedCard {
                VStack(spacing: 0) {
                    if !hasMic {
                        HStack {
                            VStack(alignment: .leading, spacing: 2) {
                                Text("Microphone Permission")
                                    .font(.body.weight(.medium))
                                Text("Voice More can’t hear you without it")
                                    .font(.callout)
                                    .foregroundStyle(.secondary)
                            }
                            Spacer()
                            Button("Allow…") {
                                Task {
                                    _ = await PermissionManager.requestMicrophone()
                                    appState.refreshPermissions()
                                }
                            }
                            .buttonStyle(.borderedProminent)
                        }
                        .padding(.horizontal, 14)
                        .frame(minHeight: 48)
                        Divider().padding(.horizontal, 14)
                    }

                    HStack {
                        Text("Microphone")
                        Spacer()
                        Picker("Microphone", selection: Binding(
                            get: { appState.settings.selectedMicrophoneUID },
                            set: { uid in appState.updateSettings { $0.selectedMicrophoneUID = uid } }
                        )) {
                            Text(String(localized: "audio.mic.systemDefault", defaultValue: "System Default")).tag("")
                            ForEach(appState.availableMicrophones) { device in
                                Text(device.name).tag(device.uid)
                            }
                        }
                        .labelsHidden()
                        .fixedSize()
                    }
                    .padding(.horizontal, 14)
                    .frame(minHeight: 44)

                    Divider().padding(.horizontal, 14)

                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("Quiet Voice")
                            Text("Boosts soft speech in quiet places")
                                .font(.callout)
                                .foregroundStyle(.secondary)
                        }
                        Spacer()
                        Toggle("", isOn: Binding(
                            get: { appState.settings.enableWhisperMode },
                            set: { val in appState.updateSettings { $0.enableWhisperMode = val } }
                        ))
                        .labelsHidden()
                        .toggleStyle(.switch)
                    }
                    .padding(.horizontal, 14)
                    .frame(minHeight: 48)
                }
            }
        }
    }

    // MARK: - Step 3: Shortcuts Overview

    private var shortcutsStep: some View {
        let dictKeys = appState.settings.dictationShortcuts.first?.keycapParts ?? ["fn"]
        let transKeys = appState.settings.translationShortcuts.first?.keycapParts ?? ["fn", "⇧"]

        return VStack(spacing: 22) {
            VStack(spacing: 4) {
                Text("One key is all you need")
                    .font(.title.bold())
                Text("You can change it later in Settings")
                    .font(.system(size: 14))
                    .foregroundStyle(.secondary)
            }
            .multilineTextAlignment(.center)

            HStack(spacing: 12) {
                shortcutCard(
                    keys: dictKeys,
                    title: String(localized: "history.filter.dictation", defaultValue: "Dictation"),
                    detail: String(localized: "Hold and speak, release to insert")
                )
                shortcutCard(
                    keys: [dictKeys.first ?? "fn", dictKeys.first ?? "fn"],
                    title: String(localized: "Hands-Free"),
                    detail: String(localized: "Double-press to lock, press again to finish")
                )
                shortcutCard(
                    keys: transKeys,
                    title: String(localized: "history.filter.translation", defaultValue: "Translation"),
                    detail: String(localized: "Speak one language, write another")
                )
            }

            GroupedCard {
                HStack(spacing: 12) {
                    VStack(alignment: .leading, spacing: 3) {
                        HStack(spacing: 8) {
                            Text("Globe (Fn) Key")
                                .font(.body.weight(.medium))
                            if appState.hasGlobeKeyConflict {
                                Text(String(localized: "Currently: \(appState.globeKeyUsage.displayName)"))
                                    .font(.caption.weight(.medium))
                                    .foregroundStyle(Color("StatusOrangeText"))
                                    .padding(.horizontal, 7)
                                    .padding(.vertical, 2)
                                    .background(Color("StatusOrangeText").opacity(0.14), in: Capsule())
                            }
                        }
                        Text(
                            appState.hasGlobeKeyConflict
                                ? String(localized: "In System Settings → Keyboard, set “Press 🌐 key to” → “Do Nothing” so short presses won’t switch input sources or open Emoji.")
                                : String(localized: "Short presses and double-taps won’t switch input sources or open Emoji")
                        )
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    }
                    Spacer()
                    if appState.hasGlobeKeyConflict {
                        Button("Keyboard Settings…") {
                            PermissionManager.openKeyboardGlobeSettings()
                        }
                        .buttonStyle(.borderedProminent)
                    } else {
                        HStack(spacing: 5) {
                            Image(systemName: "checkmark")
                                .font(.system(size: 12, weight: .bold))
                            Text("Do Nothing")
                        }
                        .foregroundStyle(Color("StatusGreenText"))
                    }
                }
                .padding(.horizontal, 14)
                .padding(.vertical, 10)
                .frame(minHeight: 56)
            }
        }
    }

    private func shortcutCard(keys: [String], title: String, detail: String) -> some View {
        GroupedCard {
            VStack(spacing: 14) {
                HStack(spacing: 5) {
                    ForEach(Array(keys.enumerated()), id: \.offset) { _, key in
                        KeycapView(label: key, size: .large)
                    }
                }
                .frame(height: 42)

                VStack(spacing: 3) {
                    Text(title)
                        .font(.body.weight(.semibold))
                    Text(detail)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                }
            }
            .padding(.horizontal, 12)
            .padding(.vertical, 20)
            .frame(maxWidth: .infinity)
        }
    }

    // MARK: - Step 4: Try It

    private var tryItStep: some View {
        let canSpeak = appState.permissions.allGranted
        let isRecordingNow: Bool = {
            if case .recording = appState.phase { return true }
            return false
        }()

        return VStack(spacing: 22) {
            VStack(spacing: 4) {
                Text("Give it a try")
                    .font(.title.bold())
                Text("Fillers and second thoughts are fine")
                    .font(.system(size: 14))
                    .foregroundStyle(.secondary)
            }
            .multilineTextAlignment(.center)

            ZStack(alignment: .topLeading) {
                RoundedRectangle(cornerRadius: 14, style: .continuous)
                    .fill(colorScheme == .dark ? Color.black.opacity(0.30) : Color(nsColor: .textBackgroundColor))
                    .overlay(
                        RoundedRectangle(cornerRadius: 14, style: .continuous)
                            .strokeBorder(colorScheme == .dark ? Color.white.opacity(0.16) : Color.black.opacity(0.15), lineWidth: 0.75)
                    )

                if showTryDiffHighlight && !lastTryDiffPieces.isEmpty {
                    Text(buildOnboardingDiffAttributedString(lastTryDiffPieces))
                        .font(.title3)
                        .lineSpacing(6)
                        .padding(14)
                        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                } else {
                    if sandboxText.isEmpty {
                        Text(String(
                            localized: "onboarding.try.placeholder",
                            defaultValue: "Um, let’s move Wednesday’s—actually Thursday’s—sync to 3 PM"
                        ))
                        .font(.title3)
                        .foregroundStyle(.tertiary)
                        .lineSpacing(6)
                        .padding(.horizontal, 18)
                        .padding(.vertical, 14)
                        .allowsHitTesting(false)
                    }

                    TextField("", text: $sandboxText, axis: .vertical)
                        .font(.title3)
                        .lineSpacing(6)
                        .lineLimit(3...5)
                        .textFieldStyle(.plain)
                        .focused($isTryFieldFocused)
                        .padding(.horizontal, 18)
                        .padding(.vertical, 14)
                        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                }
            }
            .frame(height: 112)

            VStack(spacing: 10) {
                Text(primaryShortcutLabel)
                    .font(.system(size: 17, weight: .medium))
                    .foregroundStyle(canSpeak ? .primary : .secondary)
                    .frame(width: 132, height: 52)
                    .background(
                        RoundedRectangle(cornerRadius: 12, style: .continuous)
                            .fill(colorScheme == .dark ? Color.black.opacity(0.32) : Color(nsColor: .controlBackgroundColor))
                            .shadow(color: .black.opacity(colorScheme == .dark ? 0.40 : 0.15), radius: isRecordingNow ? 0.5 : 1.5, y: isRecordingNow ? 0.5 : 1.5)
                    )
                    .overlay(
                        RoundedRectangle(cornerRadius: 12, style: .continuous)
                            .strokeBorder(
                                isRecordingNow ? Color.accentColor : Color.primary.opacity(0.16),
                                lineWidth: isRecordingNow ? 1.5 : 0.75
                            )
                    )
                    .offset(y: isRecordingNow ? 2 : 0)
                    .opacity(canSpeak ? 1 : 0.55)
                    .animation(.easeOut(duration: 0.08), value: isRecordingNow)

                if !canSpeak {
                    HStack(spacing: 10) {
                        Text(String(localized: "Without permission, \(primaryShortcutLabel) won’t do anything"))
                            .foregroundStyle(.secondary)
                        Button("Review Permissions") {
                            step = 0
                        }
                    }
                } else {
                    Text(tryItStatusHint)
                        .foregroundStyle(.secondary)
                }
            }
        }
    }

    private var tryItStatusHint: String {
        switch appState.phase {
        case .recording:
            return String(localized: "Release when you’re done")
        case .transcribing:
            return String(localized: "Transcribing…")
        case .rewriting:
            return String(localized: "Polishing…")
        case .loadingModels:
            return String(localized: "Preparing models")
        default:
            if didCompleteTryIt {
                return String(localized: "That’s it. It works in any app")
            }
            return String(localized: "Hold to Talk")
        }
    }

    private func buildOnboardingDiffAttributedString(_ pieces: [DiffPiece]) -> AttributedString {
        var result = AttributedString()
        for piece in pieces {
            switch piece {
            case .same(let str):
                result.append(AttributedString(str))
            case .removed(let str):
                var part = AttributedString(str)
                part.foregroundColor = Color("DiffRemovedText")
                part.strikethroughStyle = .single
                result.append(part)
            case .added(let str):
                var part = AttributedString(str)
                part.foregroundColor = Color("DiffAddedText")
                result.append(part)
            }
        }
        return result
    }
}
