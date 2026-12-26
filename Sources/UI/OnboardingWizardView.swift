import SwiftUI

struct OnboardingWizardView: View {
    @Environment(\.dismiss) private var dismiss
    let appState: AppState

    @State private var step = 0
    @State private var sandboxText = ""

    private let totalSteps = 4

    var body: some View {
        VStack(spacing: 0) {
            // Header
            HStack {
                HStack(spacing: 10) {
                    Image(systemName: "waveform.badge.mic")
                        .font(.title2)
                        .foregroundStyle(.blue)
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Welcome to Voice More")
                            .font(.headline)
                        Text("Step \(step + 1) of \(totalSteps)")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                }
                Spacer()
                HStack(spacing: 6) {
                    ForEach(0..<totalSteps, id: \.self) { idx in
                        Capsule()
                            .fill(idx <= step ? Color.blue : Color.secondary.opacity(0.25))
                            .frame(width: idx == step ? 24 : 8, height: 6)
                            .animation(.easeOut(duration: 0.2), value: step)
                    }
                }
            }
            .padding(20)

            Divider()

            // Body
            ScrollView {
                Group {
                    switch step {
                    case 0: permissionsStep
                    case 1: audioStep
                    case 2: shortcutsStep
                    default: practiceStep
                    }
                }
                .padding(24)
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)

            Divider()

            // Footer
            HStack {
                Button("Skip Setup") {
                    finishOnboarding()
                }
                .buttonStyle(.borderless)
                .foregroundStyle(.secondary)
                .font(.callout)
                .padding(.horizontal, 6)
                .padding(.vertical, 3)
                .focusable(false)

                Spacer()

                if step > 0 {
                    Button("Back") {
                        step -= 1
                    }
                }

                if step < totalSteps - 1 {
                    Button("Continue") {
                        step += 1
                    }
                    .buttonStyle(.borderedProminent)
                } else {
                    Button("Finish Setup") {
                        finishOnboarding()
                    }
                    .buttonStyle(.borderedProminent)
                }
            }
            .padding(16)
        }
        .frame(width: 610, height: 520)
        .onAppear {
            appState.refreshPermissions()
            appState.refreshMicrophones()
        }
        .onDisappear {
            appState.stopMicrophoneTest()
        }
    }

    private func finishOnboarding() {
        appState.stopMicrophoneTest()
        appState.updateSettings { $0.hasCompletedOnboarding = true }
        dismiss()
    }

    // MARK: - Step 1: Permissions

    private var permissionsStep: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Grant macOS Permissions")
                .font(.title3.weight(.semibold))
            Text("Voice More runs 100% locally on Apple Silicon. Grant these three permissions so global shortcuts and instant text insertion work in every app.")
                .font(.callout)
                .foregroundStyle(.secondary)

            VStack(spacing: 12) {
                onboardingPermissionRow(
                    title: "Microphone",
                    subtitle: "Captures local audio for offline speech recognition.",
                    granted: appState.permissions.microphone,
                    actionTitle: "Request"
                ) {
                    Task {
                        _ = await PermissionManager.requestMicrophone()
                        appState.refreshPermissions()
                    }
                }
                Divider()
                onboardingPermissionRow(
                    title: "Accessibility",
                    subtitle: "Reads selected text for voice editing and inserts polished text at cursor.",
                    granted: appState.permissions.accessibility,
                    actionTitle: "Open Settings"
                ) {
                    PermissionManager.requestAccessibility()
                }
                Divider()
                onboardingPermissionRow(
                    title: "Input Monitoring",
                    subtitle: "Listens for your global dictation shortcut across all apps.",
                    granted: appState.permissions.inputMonitoring,
                    actionTitle: "Open Settings"
                ) {
                    PermissionManager.requestInputMonitoring()
                }
            }
            .padding(14)
            .background(.quaternary.opacity(0.35), in: RoundedRectangle(cornerRadius: 12))

            HStack {
                HStack(spacing: 4) {
                    Image(systemName: "globe")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Text("Recommended: In System Settings → Keyboard, set \"Press Globe key to\" → \"Do Nothing\".")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button("Keyboard Settings") {
                    PermissionManager.openKeyboardGlobeSettings()
                }
                .controlSize(.small)
            }
        }
    }

    private func onboardingPermissionRow(
        title: LocalizedStringKey,
        subtitle: LocalizedStringKey,
        granted: Bool,
        actionTitle: LocalizedStringKey,
        action: @escaping () -> Void
    ) -> some View {
        HStack {
            Image(systemName: granted ? "checkmark.circle.fill" : "exclamationmark.circle.fill")
                .foregroundStyle(granted ? .green : .orange)
                .font(.title3)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.subheadline.weight(.medium))
                Text(subtitle).font(.caption).foregroundStyle(.secondary)
            }
            Spacer()
            if granted {
                Text("Granted")
                    .font(.caption.weight(.semibold))
                    .foregroundStyle(.green)
                    .frame(minWidth: 104, alignment: .trailing)
            } else {
                Button(action: action) {
                    Text(actionTitle)
                        .frame(minWidth: 92)
                }
                .controlSize(.small)
            }
        }
    }

    // MARK: - Step 2: Microphone & Audio

    private var audioStep: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Choose Microphone & Audio Processing")
                .font(.title3.weight(.semibold))
            Text("Pick your preferred microphone and test input levels. Tip: if you wear Bluetooth headphones for music, select your Mac's built-in mic to keep audio quality crystal clear.")
                .font(.callout)
                .foregroundStyle(.secondary)

            VStack(alignment: .leading, spacing: 12) {
                Grid(alignment: .leading, horizontalSpacing: 14, verticalSpacing: 10) {
                    GridRow {
                        Text("Microphone")
                            .font(.subheadline.weight(.medium))
                            .gridColumnAlignment(.leading)
                        Picker("Microphone", selection: Binding(
                            get: { appState.settings.selectedMicrophoneUID },
                            set: { uid in appState.updateSettings { $0.selectedMicrophoneUID = uid } }
                        )) {
                            Text("System Default (Auto-detect)").tag("")
                            ForEach(appState.availableMicrophones) { device in
                                Text(device.name).tag(device.uid)
                            }
                        }
                        .labelsHidden()
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }

                    GridRow {
                        Text("Background Audio")
                            .font(.subheadline.weight(.medium))
                        Picker("Background Audio", selection: Binding(
                            get: { appState.settings.backgroundAudioMode },
                            set: { mode in appState.updateSettings { $0.backgroundAudioMode = mode } }
                        )) {
                            ForEach(BackgroundAudioProcessingMode.allCases) { mode in
                                Text(mode.displayName).tag(mode)
                            }
                        }
                        .labelsHidden()
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }
                }

                HStack(spacing: 12) {
                    Button(appState.isTestingMicrophone ? String(localized: "Stop Test") : String(localized: "Test Microphone")) {
                        appState.toggleMicrophoneTest()
                    }
                    .controlSize(.small)

                    GeometryReader { geo in
                        let clamped = CGFloat(min(max(appState.isTestingMicrophone ? appState.micTestLevel : 0, 0), 1))
                        ZStack(alignment: .leading) {
                            Capsule().fill(.quaternary)
                            Capsule()
                                .fill(clamped > 0.85 ? Color.orange : Color.blue)
                                .frame(width: max(clamped > 0.01 ? 6 : 0, geo.size.width * clamped))
                                .animation(.easeOut(duration: 0.07), value: clamped)
                        }
                    }
                    .frame(height: 10)
                }

                Divider()

                Toggle("Whisper Mode (Quiet Speech)", isOn: Binding(
                    get: { appState.settings.enableWhisperMode },
                    set: { val in appState.updateSettings { $0.enableWhisperMode = val } }
                ))

                Toggle("Interaction Sounds", isOn: Binding(
                    get: { appState.settings.enableInteractionSounds },
                    set: { val in appState.updateSettings { $0.enableInteractionSounds = val } }
                ))
            }
            .padding(14)
            .background(.quaternary.opacity(0.35), in: RoundedRectangle(cornerRadius: 12))
        }
    }

    // MARK: - Step 3: Shortcuts & Modes

    private var shortcutsStep: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Set Your Shortcuts & Trigger Style")
                .font(.title3.weight(.semibold))
            Text("Use Dictation anywhere you type, Live Translation to speak in your native language and output another, or select text and speak an edit command.")
                .font(.callout)
                .foregroundStyle(.secondary)

            VStack(alignment: .leading, spacing: 12) {
                Picker("Activation Mode", selection: Binding(
                    get: { appState.settings.hotkeyActivationMode },
                    set: { mode in appState.updateSettings { $0.hotkeyActivationMode = mode } }
                )) {
                    ForEach(HotkeyActivationMode.allCases) { mode in
                        Text(mode.displayName).tag(mode)
                    }
                }

                Divider()

                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Dictation")
                            .font(.subheadline.weight(.semibold))
                        Text(appState.settings.dictationShortcuts.map(\.displayName).joined(separator: "  ·  "))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    ShortcutRecorderButton(
                        title: "Add Shortcut",
                        onBeginRecording: { appState.setHotkeysSuspended(true) },
                        onEndRecording: { appState.setHotkeysSuspended(false) },
                        onCaptured: { binding in appState.addShortcut(binding, for: .dictation) }
                    )
                }

                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Live Translation")
                            .font(.subheadline.weight(.semibold))
                        Text(appState.settings.translationShortcuts.map(\.displayName).joined(separator: "  ·  "))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    ShortcutRecorderButton(
                        title: "Add Shortcut",
                        onBeginRecording: { appState.setHotkeysSuspended(true) },
                        onEndRecording: { appState.setHotkeysSuspended(false) },
                        onCaptured: { binding in appState.addShortcut(binding, for: .translation) }
                    )
                }
            }
            .padding(14)
            .background(.quaternary.opacity(0.35), in: RoundedRectangle(cornerRadius: 12))
        }
    }

    // MARK: - Step 4: Try It Live

    private var practiceStep: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Try Dictating Right Here")
                .font(.title3.weight(.semibold))
            Text("Click the box below, hold \(appState.settings.primaryDictationShortcutDisplay), and speak naturally—even with filler words or mid-sentence corrections.")
                .font(.callout)
                .foregroundStyle(.secondary)

            if !appState.asrLoaded {
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Local MLX models are not loaded yet")
                            .font(.subheadline.weight(.medium))
                        Text(appState.modelStatusMessage)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    if appState.isLoadingModels {
                        ProgressView()
                            .controlSize(.small)
                    } else {
                        Button("Download & Load") {
                            appState.startPreloadModels()
                        }
                        .buttonStyle(.borderedProminent)
                        .controlSize(.small)
                    }
                }
                .padding(12)
                .background(.blue.opacity(0.10), in: RoundedRectangle(cornerRadius: 10))
            }

            TextEditor(text: $sandboxText)
                .font(.body)
                .frame(height: appState.asrLoaded ? 160 : 120)
                .padding(8)
                .background(.background, in: RoundedRectangle(cornerRadius: 10))
                .overlay(
                    RoundedRectangle(cornerRadius: 10)
                        .strokeBorder(.quaternary, lineWidth: 1)
                )

            Text("Try saying: \"Um, let's move Wednesday's—actually Thursday's—sync to 3 PM.\"")
                .font(.caption)
                .foregroundStyle(.secondary)
        }
    }
}
