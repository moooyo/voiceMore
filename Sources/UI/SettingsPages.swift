import AppKit
import SwiftUI

// MARK: - 1. General & Privacy

struct GeneralSettingsView: View {
    let appState: AppState

    var body: some View {
        Form {
            Section {
                Toggle("Open at Login", isOn: Binding(
                    get: { appState.launchAtLoginStatus.isRegisteredOrPending },
                    set: { enabled in appState.setLaunchAtLogin(enabled) }
                ))

                if appState.launchAtLoginStatus == .requiresApproval {
                    HStack {
                        Text("Approval required in System Settings → Login Items.")
                            .font(.callout)
                            .foregroundStyle(Color("StatusOrangeText"))
                        Spacer()
                        Button("Open Login Items") {
                            DesktopPreferences.openLoginItemsSettings()
                        }
                        .controlSize(.small)
                    }
                }

                Toggle("Show in Dock", isOn: Binding(
                    get: { appState.settings.showInDock },
                    set: { val in appState.updateSettings { $0.showInDock = val } }
                ))

                LabeledContent("Appearance") {
                    Picker("Appearance", selection: Binding(
                        get: { appState.settings.appearance },
                        set: { val in appState.updateSettings { $0.appearance = val } }
                    )) {
                        Text(String(localized: "appearance.auto", defaultValue: "Auto")).tag(AppAppearance.system)
                        Text("Light").tag(AppAppearance.light)
                        Text("Dark").tag(AppAppearance.dark)
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                    .fixedSize()
                }
            }

            Section(String(localized: "settings.section.history", defaultValue: "History")) {
                Toggle(isOn: Binding(
                    get: { appState.settings.incognitoMode },
                    set: { val in appState.updateSettings { $0.incognitoMode = val } }
                )) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Incognito")
                        Text("Don’t save new text or recordings")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }

                Picker("Keep History", selection: Binding(
                    get: { appState.settings.historyRetention },
                    set: { val in appState.updateSettings { $0.historyRetention = val } }
                )) {
                    Text("Forever").tag(HistoryRetentionPolicy.forever)
                    Text("1 Year").tag(HistoryRetentionPolicy.oneYear)
                    Text("1 Month").tag(HistoryRetentionPolicy.oneMonth)
                    Text("1 Week").tag(HistoryRetentionPolicy.oneWeek)
                    Text("24 Hours").tag(HistoryRetentionPolicy.oneDay)
                    Text(String(localized: "retention.never", defaultValue: "Never")).tag(HistoryRetentionPolicy.never)
                }

                LabeledContent {
                    Picker("Recording Storage Limit", selection: Binding(
                        get: { appState.settings.audioArchiveMaxMB },
                        set: { val in appState.updateSettings { $0.audioArchiveMaxMB = val } }
                    )) {
                        Text("100 MB").tag(100)
                        Text("250 MB").tag(250)
                        Text("500 MB").tag(500)
                        Text("1 GB").tag(1024)
                    }
                    .labelsHidden()
                    .fixedSize()
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Recording Storage Limit")
                        let usedAudio = ByteCountFormatter.string(
                            fromByteCount: appState.audioArchiveBytes,
                            countStyle: .file
                        )
                        Text(String(localized: "\(usedAudio) used"))
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .monospacedDigit()
                    }
                }
            }

            Section("Learning") {
                Toggle(isOn: Binding(
                    get: { appState.settings.enableAutoDictionaryLearning },
                    set: { val in appState.updateSettings { $0.enableAutoDictionaryLearning = val } }
                )) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Learn Words from Your Edits")
                        Text("Checks your spelling fixes 12 seconds after inserting. Skips password fields, terminals, and overlays")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }

                Toggle(isOn: Binding(
                    get: { appState.settings.enablePersonalStyleLearning },
                    set: { val in appState.updateSettings { $0.enablePersonalStyleLearning = val } }
                )) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Learn Writing Habits")
                        Text("Keeps style traits only, never your content")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
            }

            Section("Permissions") {
                permissionRow(
                    title: String(localized: "Microphone"),
                    subtitle: String(localized: "Records what you say"),
                    granted: appState.permissions.microphone
                ) {
                    Task {
                        _ = await PermissionManager.requestMicrophone()
                        appState.refreshPermissions()
                    }
                }

                permissionRow(
                    title: String(localized: "Accessibility"),
                    subtitle: String(localized: "Reads selected text and types at your cursor"),
                    granted: appState.permissions.accessibility
                ) {
                    PermissionManager.requestAccessibility()
                }

                permissionRow(
                    title: String(localized: "Input Monitoring"),
                    subtitle: String(localized: "Lets shortcuts work in any app"),
                    granted: appState.permissions.inputMonitoring
                ) {
                    PermissionManager.requestInputMonitoring()
                }

                LabeledContent {
                    Button("Keyboard Settings…") {
                        PermissionManager.openKeyboardGlobeSettings()
                    }
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Globe Key")
                        Text("Set it to “Do Nothing” in Keyboard settings so the emoji panel stays closed")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
            }
        }
        .formStyle(.grouped)
        .scrollEdgeEffectStyle(.soft, for: .top)
        .navigationTitle(DashboardTab.general.title)
        .onAppear {
            appState.refreshPermissions()
            appState.refreshAudioArchiveSize()
        }
    }

    private func permissionRow(
        title: String,
        subtitle: String,
        granted: Bool,
        action: @escaping () -> Void
    ) -> some View {
        LabeledContent {
            if granted {
                HStack(spacing: 5) {
                    Image(systemName: "checkmark")
                        .font(.system(size: 12, weight: .bold))
                    Text("Granted")
                }
                .foregroundStyle(Color("StatusGreenText"))
            } else {
                Button("Open System Settings…", action: action)
            }
        } label: {
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                Text(subtitle)
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
        }
    }
}

// MARK: - 2. Audio

struct AudioSettingsView: View {
    let appState: AppState
    @State private var meterLevels: [Float] = Array(repeating: 0.08, count: 36)

    private var selectedMicDisconnected: Bool {
        let uid = appState.settings.selectedMicrophoneUID
        guard !uid.isEmpty else { return false }
        return !appState.availableMicrophones.contains { $0.uid == uid }
    }

    var body: some View {
        Form {
            Section {
                Picker("Microphone", selection: Binding(
                    get: { appState.settings.selectedMicrophoneUID },
                    set: { uid in appState.updateSettings { $0.selectedMicrophoneUID = uid } }
                )) {
                    Text(String(localized: "audio.mic.systemDefault", defaultValue: "System Default")).tag("")
                    ForEach(appState.availableMicrophones) { device in
                        Text(device.name).tag(device.uid)
                    }
                    if selectedMicDisconnected {
                        Text("Disconnected Microphone").tag(appState.settings.selectedMicrophoneUID)
                    }
                }

                HStack(spacing: 14) {
                    Text("Input Level")
                        .frame(width: 72, alignment: .leading)

                    GeometryReader { geo in
                        let count = meterLevels.count
                        let barWidth: CGFloat = 3.5
                        let totalBarW = barWidth * CGFloat(count)
                        let spacing = max(2, (geo.size.width - totalBarW) / CGFloat(max(count - 1, 1)))
                        HStack(spacing: spacing) {
                            ForEach(Array(meterLevels.enumerated()), id: \.offset) { _, lvl in
                                let active = appState.isTestingMicrophone
                                let h: CGFloat = active ? max(4, CGFloat(lvl) * 24) : 4
                                Capsule()
                                    .fill(active ? Color.accentColor : Color.secondary.opacity(0.58))
                                    .frame(width: barWidth, height: h)
                                    .animation(.easeOut(duration: 0.08), value: h)
                            }
                        }
                        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .center)
                    }
                    .frame(maxWidth: .infinity)
                    .frame(height: 26)

                    Button(appState.isTestingMicrophone ? String(localized: "Stop") : String(localized: "Test")) {
                        appState.toggleMicrophoneTest()
                    }
                }

                Toggle(isOn: Binding(
                    get: { appState.settings.enableWhisperMode },
                    set: { val in appState.updateSettings { $0.enableWhisperMode = val } }
                )) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Quiet Voice")
                        Text("Boosts soft speech in quiet places")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
            }

            Section {
                LabeledContent {
                    Picker("Background Sound", selection: Binding(
                        get: { appState.settings.backgroundAudioMode },
                        set: { mode in appState.updateSettings { $0.backgroundAudioMode = mode } }
                    )) {
                        Text("Leave As Is").tag(BackgroundAudioProcessingMode.raw)
                        Text("Remove Echo and Noise").tag(BackgroundAudioProcessingMode.voiceProcessing)
                    }
                    .labelsHidden()
                    .fixedSize()
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Background Sound")
                        Text(
                            appState.settings.backgroundAudioMode == .raw
                                ? String(localized: "Lowest latency. Best with wired headsets or audio interfaces")
                                : String(localized: "Reduces speaker and room noise without pausing music")
                        )
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    }
                }

                Toggle("Play Sounds at Start and End", isOn: Binding(
                    get: { appState.settings.enableInteractionSounds },
                    set: { val in appState.updateSettings { $0.enableInteractionSounds = val } }
                ))
            }
        }
        .formStyle(.grouped)
        .scrollEdgeEffectStyle(.soft, for: .top)
        .navigationTitle(DashboardTab.audio.title)
        .onChange(of: appState.micTestLevel) { _, newLevel in
            guard appState.isTestingMicrophone else { return }
            meterLevels.removeFirst()
            meterLevels.append(max(0.08, newLevel))
        }
        .onChange(of: appState.isTestingMicrophone) { _, testing in
            if !testing {
                meterLevels = Array(repeating: 0.08, count: 36)
            }
        }
        .onAppear {
            appState.refreshMicrophones()
        }
        .onDisappear {
            appState.stopMicrophoneTest()
        }
    }
}

// MARK: - 3. Shortcuts & Translation

struct ShortcutsSettingsView: View {
    let appState: AppState

    private var isUsingDefaultShortcuts: Bool {
        appState.settings.hotkeyActivationMode == .holdAndDoubleTapLock
            && appState.settings.dictationShortcuts.count == 1
            && appState.settings.dictationShortcuts[0].isEquivalent(to: .leftFn)
            && appState.settings.translationShortcuts.count == 1
            && appState.settings.translationShortcuts[0].isEquivalent(to: .fnLeftShift)
    }

    var body: some View {
        Form {
            Section("Shortcuts") {
                LabeledContent {
                    Picker("Activation", selection: Binding(
                        get: { appState.settings.hotkeyActivationMode },
                        set: { mode in appState.updateSettings { $0.hotkeyActivationMode = mode } }
                    )) {
                        Text("Hold to Talk").tag(HotkeyActivationMode.holdAndDoubleTapLock)
                        Text("Press to Toggle").tag(HotkeyActivationMode.singleTapToggle)
                    }
                    .pickerStyle(.segmented)
                    .labelsHidden()
                    .fixedSize()
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Activation")
                        Text(
                            appState.settings.hotkeyActivationMode == .holdAndDoubleTapLock
                                ? String(localized: "Release to insert. Double-press to lock")
                                : String(localized: "Press once to start, again to finish")
                        )
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    }
                }

                LabeledContent(String(localized: "history.filter.dictation", defaultValue: "Dictation")) {
                    HStack(spacing: 8) {
                        ForEach(appState.settings.dictationShortcuts) { binding in
                            KeycapView(
                                label: binding.compactDisplayName,
                                size: .regular,
                                onRemove: appState.settings.dictationShortcuts.count > 1 ? {
                                    appState.removeShortcut(id: binding.id, for: .dictation)
                                } : nil
                            )
                        }
                        ShortcutRecorderButton(
                            title: "Add",
                            onBeginRecording: { appState.setHotkeysSuspended(true) },
                            onEndRecording: { appState.setHotkeysSuspended(false) },
                            onCaptured: { binding in appState.addShortcut(binding, for: .dictation) }
                        )
                    }
                }

                LabeledContent(String(localized: "history.filter.translation", defaultValue: "Translation")) {
                    HStack(spacing: 8) {
                        ForEach(appState.settings.translationShortcuts) { binding in
                            KeycapView(
                                label: binding.compactDisplayName,
                                size: .regular,
                                onRemove: {
                                    appState.removeShortcut(id: binding.id, for: .translation)
                                }
                            )
                        }
                        ShortcutRecorderButton(
                            title: "Add",
                            onBeginRecording: { appState.setHotkeysSuspended(true) },
                            onEndRecording: { appState.setHotkeysSuspended(false) },
                            onCaptured: { binding in appState.addShortcut(binding, for: .translation) }
                        )
                    }
                }

                HStack {
                    Text("Add as many as you like, including keys on external keyboards")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button("Restore Defaults") {
                        appState.resetShortcutsToDefaults()
                    }
                    .disabled(isUsingDefaultShortcuts)
                }
            }

            Section {
                let configured = appState.configuredTranslationLanguages
                ForEach(Array(configured.enumerated()), id: \.element.id) { idx, lang in
                    let isDefault = lang.code == appState.activeTranslationLanguage.code
                    HStack(spacing: 10) {
                        Button {
                            appState.selectTranslationLanguage(lang.code)
                        } label: {
                            HStack(spacing: 10) {
                                radioIndicator(selected: isDefault)
                                Text(lang.displayName)
                                    .foregroundStyle(.primary)
                                Text(lang.shortBadge)
                                    .font(.callout)
                                    .foregroundStyle(.secondary)
                                Spacer()
                            }
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)

                        Menu {
                            Button("Make Default") {
                                appState.selectTranslationLanguage(lang.code)
                            }
                            .disabled(isDefault)

                            Button("Move Up") {
                                appState.moveTranslationTargetLanguage(code: lang.code, delta: -1)
                            }
                            .disabled(idx == 0)

                            Button("Move Down") {
                                appState.moveTranslationTargetLanguage(code: lang.code, delta: 1)
                            }
                            .disabled(idx == configured.count - 1)

                            Divider()

                            Button("Remove", role: .destructive) {
                                appState.removeTranslationTargetLanguage(lang.code)
                            }
                            .disabled(configured.count <= 1)
                        } label: {
                            Image(systemName: "ellipsis")
                                .foregroundStyle(.secondary)
                                .frame(width: 24, height: 24)
                        }
                        .menuStyle(.button)
                        .buttonStyle(.plain)
                        .menuIndicator(.hidden)
                        .fixedSize()
                        .help(String(localized: "More"))
                    }
                }

                let availableToAdd = TranslationCatalog.allLanguages.filter {
                    !appState.settings.translationTargetLanguages.contains($0.code)
                }
                if !availableToAdd.isEmpty {
                    Menu {
                        ForEach(availableToAdd) { lang in
                            Button(lang.displayName) {
                                appState.addTranslationTargetLanguage(lang.code)
                            }
                        }
                    } label: {
                        Text("Add Language…")
                            .foregroundStyle(Color.accentColor)
                    }
                    .menuStyle(.borderlessButton)
                    .menuIndicator(.hidden)
                    .fixedSize()
                }
            } header: {
                Text("Target Languages")
            } footer: {
                Text("The checked language is the default. You can switch on the voice bar while speaking.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .scrollEdgeEffectStyle(.soft, for: .top)
        .navigationTitle(DashboardTab.hotkeys.title)
    }

    private func radioIndicator(selected: Bool) -> some View {
        ZStack {
            Circle()
                .fill(selected ? Color.accentColor : Color.clear)
                .frame(width: 18, height: 18)
            if selected {
                Image(systemName: "checkmark")
                    .font(.system(size: 10, weight: .bold))
                    .foregroundStyle(.white)
            } else {
                Circle()
                    .strokeBorder(Color.secondary.opacity(0.45), lineWidth: 1.5)
                    .frame(width: 18, height: 18)
            }
        }
    }
}

// MARK: - 4. Input

struct InputSettingsView: View {
    let appState: AppState
    @State private var isAddingBundleID = false
    @State private var customBundleID = ""

    private var liveDraftSubtitle: String {
        if !appState.settings.enableLiveCursorDraft {
            return String(localized: "Your draft appears in the voice bar")
        }
        if appState.imeStatus.isReady {
            return String(localized: "Your draft appears at the cursor and is polished in place")
        }
        return String(localized: "Your draft stays in the voice bar until the input method is on")
    }

    private var imeStatusSubtitle: String {
        switch appState.imeStatus {
        case .enabled:
            String(localized: "Active only while you speak, then switches back")
        case .installedDisabled:
            String(localized: "Installed. Turn it on in Keyboard settings")
        case .notInstalled:
            String(localized: "Needed to type as you speak")
        }
    }

    private var runningAppsForExclusion: [NSRunningApplication] {
        let existing = Set(appState.settings.imeExcludedBundleIDs)
        var seen = Set<String>()
        return NSWorkspace.shared.runningApplications
            .filter { app in
                guard app.activationPolicy == .regular,
                      let bid = app.bundleIdentifier,
                      bid != IMEBridge.hostBundleID,
                      !existing.contains(bid),
                      seen.insert(bid).inserted else {
                    return false
                }
                return true
            }
            .sorted { ($0.localizedName ?? "") < ($1.localizedName ?? "") }
    }

    var body: some View {
        Form {
            Section {
                Toggle(isOn: Binding(
                    get: { appState.settings.enableLiveCursorDraft },
                    set: { val in appState.updateSettings { $0.enableLiveCursorDraft = val } }
                )) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Type As You Speak")
                        Text(liveDraftSubtitle)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }

                LabeledContent {
                    if appState.imeStatus.isReady {
                        HStack(spacing: 5) {
                            Image(systemName: "checkmark")
                                .font(.system(size: 12, weight: .bold))
                            Text(String(localized: "ime.status.on", defaultValue: "On"))
                        }
                        .foregroundStyle(Color("StatusGreenText"))
                    } else if appState.imeStatus == .notInstalled {
                        if appState.settings.enableLiveCursorDraft {
                            Button("Install…") {
                                appState.installAndEnableIME()
                            }
                            .buttonStyle(.borderedProminent)
                        } else {
                            Button("Install…") {
                                appState.installAndEnableIME()
                            }
                        }
                    } else {
                        if appState.settings.enableLiveCursorDraft {
                            Button("Open Keyboard Settings…") {
                                InputSourceSwitcher.openInputSourcesSettings()
                            }
                            .buttonStyle(.borderedProminent)
                        } else {
                            Button("Open Keyboard Settings…") {
                                InputSourceSwitcher.openInputSourcesSettings()
                            }
                        }
                    }
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Voice More Input Method")
                        Text(imeStatusSubtitle)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
            }

            Section {
                ForEach(appState.settings.imeExcludedBundleIDs, id: \.self) { bundleID in
                    HStack(spacing: 12) {
                        let resolvedName = AppIconResolver.displayName(forBundleID: bundleID)
                        AppIconBadge(bundleID: bundleID, appName: resolvedName ?? bundleID, size: 28)

                        VStack(alignment: .leading, spacing: 1) {
                            if let resolvedName, resolvedName != bundleID {
                                Text(verbatim: resolvedName)
                                Text(verbatim: bundleID)
                                    .font(.callout)
                                    .foregroundStyle(.secondary)
                            } else {
                                Text(verbatim: bundleID)
                                if bundleID.hasSuffix("*") {
                                    Text("All apps in this family")
                                        .font(.callout)
                                        .foregroundStyle(.secondary)
                                }
                            }
                        }

                        Spacer()

                        Button {
                            appState.removeIMEExcludedApp(bundleID: bundleID)
                        } label: {
                            Image(systemName: "xmark")
                                .font(.system(size: 11.5, weight: .semibold))
                                .foregroundStyle(.secondary)
                                .frame(width: 24, height: 24)
                        }
                        .buttonStyle(.borderless)
                        .accessibilityLabel(String(localized: "Remove"))
                        .help(String(localized: "Remove"))
                    }
                }

                if isAddingBundleID {
                    HStack(spacing: 8) {
                        TextField("", text: $customBundleID, prompt: Text("e.g. com.jetbrains.* matches the whole family"))
                            .textFieldStyle(.roundedBorder)
                            .labelsHidden()
                            .onSubmit {
                                commitCustomBundleID()
                            }
                        Button("Cancel") {
                            customBundleID = ""
                            isAddingBundleID = false
                        }
                        Button("Add") {
                            commitCustomBundleID()
                        }
                        .buttonStyle(.borderedProminent)
                        .disabled(customBundleID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                } else {
                    Menu {
                        ForEach(runningAppsForExclusion, id: \.processIdentifier) { app in
                            if let bid = app.bundleIdentifier {
                                Button(app.localizedName ?? bid) {
                                    appState.addIMEExcludedApp(bundleID: bid)
                                }
                            }
                        }
                        if !runningAppsForExclusion.isEmpty {
                            Divider()
                        }
                        Button("Enter Bundle ID…") {
                            isAddingBundleID = true
                        }
                    } label: {
                        Text("Add App…")
                            .foregroundStyle(Color.accentColor)
                    }
                    .menuStyle(.borderlessButton)
                    .menuIndicator(.hidden)
                    .fixedSize()
                }
            } header: {
                Text("Exceptions")
            } footer: {
                Text(
                    appState.settings.enableLiveCursorDraft
                        ? String(localized: "In these apps your draft stays in the voice bar and is pasted when you finish. Terminals, launchers, and overlays are skipped automatically.")
                        : String(localized: "Type As You Speak is off, so this list isn’t used.")
                )
                .font(.callout)
                .foregroundStyle(.secondary)
            }

            Section {
                Toggle(isOn: Binding(
                    get: { appState.settings.enableStreamingVAD },
                    set: { val in appState.updateSettings { $0.enableStreamingVAD = val } }
                )) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Transcribe Long Speech in Parts")
                        Text("Transcribes finished parts while you pause")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }

                Toggle(isOn: Binding(
                    get: { appState.settings.enableSelectionEdit },
                    set: { val in appState.updateSettings { $0.enableSelectionEdit = val } }
                )) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Selection Edit")
                        Text("Select text, then say how to change it")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                }
            }
        }
        .formStyle(.grouped)
        .scrollEdgeEffectStyle(.soft, for: .top)
        .navigationTitle(DashboardTab.input.title)
        .onAppear {
            appState.refreshPermissions()
        }
    }

    private func commitCustomBundleID() {
        let clean = customBundleID.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty else { return }
        appState.addIMEExcludedApp(bundleID: clean)
        customBundleID = ""
        isAddingBundleID = false
    }
}

// MARK: - 5. AI Models

struct ModelsSettingsView: View {
    let appState: AppState

    @State private var draftServerURL = ""
    @FocusState private var isURLFocused: Bool
    @State private var showCustomASRID = false
    @State private var showCustomLLMID = false
    @State private var showCleanUnusedAlert = false
    @State private var modelPendingDeletion: (id: String, name: String, sizeLabel: String)?

    private var cachedByID: [String: CachedModelInfo] {
        Dictionary(uniqueKeysWithValues: appState.cachedModels.map { ($0.id, $0) })
    }

    private var unusedManagedModels: [CachedModelInfo] {
        let active = appState.configuredModelIDs
        return appState.cachedModels.filter { $0.isVoiceMoreManaged && !active.contains($0.id) }
    }

    private var managedTotalBytes: Int64 {
        appState.cachedModels.filter(\.isVoiceMoreManaged).reduce(0) { $0 + $1.sizeBytes }
    }

    private var unusedManagedBytes: Int64 {
        unusedManagedModels.reduce(0) { $0 + $1.sizeBytes }
    }

    private var omlxASRCandidates: [String] {
        appState.omlxAvailableModels.filter(\.isASR).map(\.id)
    }

    private var omlxLLMCandidates: [String] {
        appState.omlxAvailableModels.filter(\.isChatLLM).map(\.id)
    }

    var body: some View {
        Form {
            omlxServerSection
            transcriptionSection
            polishingSection
            loadingAndStorageSection
        }
        .formStyle(.grouped)
        .scrollEdgeEffectStyle(.soft, for: .top)
        .navigationTitle(DashboardTab.models.title)
        .onAppear {
            draftServerURL = appState.settings.omlxBaseURL
            appState.refreshModelCache()
            appState.refreshOMLXModels()
        }
        .onChange(of: appState.settings.omlxBaseURL) { _, newURL in
            if !isURLFocused {
                draftServerURL = newURL
            }
        }
        .onChange(of: isURLFocused) { _, focused in
            if !focused {
                commitServerURL()
            }
        }
        .alert("Clean up unused models?", isPresented: $showCleanUnusedAlert) {
            Button("Cancel", role: .cancel) {}
            Button("Clean Up", role: .destructive) {
                Task { await appState.clearUnusedModelCache() }
            }
        } message: {
            let sizeText = ByteCountFormatter.string(fromByteCount: unusedManagedBytes, countStyle: .file)
            Text("Deletes \(sizeText) of Voice More models. Other Hugging Face files aren’t touched.")
        }
        .alert(
            modelPendingDeletion.map { String(localized: "Delete \($0.name)?") } ?? "",
            isPresented: Binding(
                get: { modelPendingDeletion != nil },
                set: { if !$0 { modelPendingDeletion = nil } }
            ),
            presenting: modelPendingDeletion
        ) { target in
            Button("Cancel", role: .cancel) {
                modelPendingDeletion = nil
            }
            Button("Delete", role: .destructive) {
                if let cached = cachedByID[target.id] {
                    Task { await appState.deleteCachedModel(cached) }
                }
                modelPendingDeletion = nil
            }
        } message: { target in
            Text("Frees \(target.sizeLabel). You can download it again later.")
        }
    }

    // MARK: - oMLX Server Section

    private var omlxServerSection: some View {
        let usesOMLX = appState.usesOMLX
        let statusColor: Color = if !usesOMLX || appState.isCheckingOMLX {
            .secondary
        } else if appState.omlxConnected {
            .green
        } else {
            .orange
        }
        let statusLabel: String = if !usesOMLX {
            String(localized: "Not in use")
        } else if appState.isCheckingOMLX {
            String(localized: "Connecting…")
        } else if appState.omlxConnected {
            String(localized: "Connected")
        } else {
            String(localized: "Offline")
        }

        return Section("oMLX Server") {
            HStack(spacing: 10) {
                Text("Server Address")
                    .frame(width: 96, alignment: .leading)

                TextField("", text: $draftServerURL, prompt: Text("http://127.0.0.1:8000"))
                    .textFieldStyle(.roundedBorder)
                    .labelsHidden()
                    .focused($isURLFocused)
                    .onSubmit {
                        commitServerURL()
                    }

                HStack(spacing: 6) {
                    Circle()
                        .fill(statusColor)
                        .frame(width: 7.5, height: 7.5)
                    Text(statusLabel)
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                }
                .frame(minWidth: 82, alignment: .leading)

                Button("Reconnect") {
                    commitServerURL(forceReconnect: true)
                }
                .disabled(!usesOMLX || appState.isCheckingOMLX)
            }

            if usesOMLX && !appState.omlxConnected && !appState.isCheckingOMLX {
                HStack(spacing: 10) {
                    Image(systemName: "exclamationmark.triangle")
                        .foregroundStyle(Color("StatusOrangeText"))
                    Text("oMLX wasn’t found. Check that it’s running, or switch the engines below to Built-in.")
                        .font(.callout)
                        .foregroundStyle(.primary)
                    Spacer()
                    Button("Use Built-in for Both") {
                        appState.switchBothEnginesToBuiltIn()
                    }
                }
            }

            if usesOMLX && appState.omlxConnected && !OMLXClient.isLocal(appState.settings.omlxBaseURL) {
                HStack(spacing: 10) {
                    Image(systemName: "exclamationmark.triangle")
                        .foregroundStyle(Color("StatusOrangeText"))
                    Text("This address isn’t on this Mac. Recordings and text will be sent to that computer.")
                        .font(.callout)
                        .foregroundStyle(.primary)
                }
            }
        }
    }

    private func commitServerURL(forceReconnect: Bool = false) {
        let trimmed = draftServerURL.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmed.isEmpty && trimmed != appState.settings.omlxBaseURL {
            appState.updateSettings { $0.omlxBaseURL = trimmed }
        } else if forceReconnect {
            appState.refreshOMLXModels()
        }
    }

    // MARK: - Transcription Section

    private var transcriptionSection: some View {
        let isOMLX = appState.settings.asrBackend == .omlx
        let currentOMLXID = appState.settings.omlxASRModelID
        let omlxMissing = isOMLX && appState.omlxConnected && !currentOMLXID.isEmpty && !omlxASRCandidates.contains(currentOMLXID)
        let isCustomBuiltIn = !isOMLX && !ModelCatalog.asrPresets.contains(where: { $0.id == appState.settings.asrModelID })

        return Section("Transcription") {
            LabeledContent {
                Picker("Engine", selection: Binding(
                    get: { appState.settings.asrBackend },
                    set: { backend in appState.updateSettings { $0.asrBackend = backend } }
                )) {
                    Text("oMLX").tag(InferenceBackend.omlx)
                    Text("Built-in").tag(InferenceBackend.localMLX)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .fixedSize()
            } label: {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Engine")
                    Text(
                        isOMLX
                            ? String(localized: "Uses models already in oMLX, with no extra download")
                            : String(localized: "Downloaded and run by Voice More")
                    )
                    .font(.callout)
                    .foregroundStyle(.secondary)
                }
            }

            if isOMLX {
                let customTag = "__custom_omlx_asr__"
                let allOptions: [String] = {
                    var list = omlxASRCandidates
                    if !currentOMLXID.isEmpty && !list.contains(currentOMLXID) {
                        list.insert(currentOMLXID, at: 0)
                    }
                    return list
                }()
                LabeledContent {
                    Picker("Model", selection: Binding(
                        get: { showCustomASRID ? customTag : currentOMLXID },
                        set: { value in
                            if value == customTag {
                                showCustomASRID = true
                            } else {
                                showCustomASRID = false
                                appState.updateSettings { $0.omlxASRModelID = value }
                            }
                        }
                    )) {
                        ForEach(allOptions, id: \.self) { modelID in
                            Text(verbatim: shortDisplayName(modelID)).tag(modelID)
                        }
                        Divider()
                        Text("Enter Model ID…").tag(customTag)
                    }
                    .labelsHidden()
                    .fixedSize()
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Model")
                        if omlxMissing {
                            Text("This model isn’t on oMLX")
                                .font(.callout)
                                .foregroundStyle(Color("StatusOrangeText"))
                        }
                    }
                }

                if showCustomASRID || omlxMissing {
                    HStack(spacing: 10) {
                        Text("Model ID")
                            .frame(width: 96, alignment: .leading)
                        TextField("", text: Binding(
                            get: { appState.settings.omlxASRModelID },
                            set: { id in appState.updateSettings { $0.omlxASRModelID = id } }
                        ))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                    }
                }
            } else {
                ForEach(ModelCatalog.asrPresets) { preset in
                    builtInModelRow(
                        preset: preset,
                        isSelected: appState.settings.asrModelID == preset.id,
                        isASR: true
                    ) {
                        showCustomASRID = false
                        appState.updateSettings { $0.asrModelID = preset.id }
                    }
                }

                if showCustomASRID || isCustomBuiltIn {
                    HStack(spacing: 10) {
                        Text("Model ID")
                            .frame(width: 96, alignment: .leading)
                        TextField("", text: Binding(
                            get: { appState.settings.asrModelID },
                            set: { id in appState.updateSettings { $0.asrModelID = id } }
                        ), prompt: Text("Hugging Face model ID"))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                    }
                } else {
                    Button {
                        showCustomASRID = true
                    } label: {
                        Text("Other Model…")
                            .foregroundStyle(.tint)
                    }
                    .buttonStyle(.plain)
                }
            }

            Picker("Spoken Language", selection: Binding(
                get: { appState.settings.forcedLanguage },
                set: { lang in appState.updateSettings { $0.forcedLanguage = lang } }
            )) {
                Text("Automatic (Chinese / English)").tag("")
                Text("Chinese (Simplified)").tag("Chinese")
                Text("English").tag("English")
                Text("Japanese").tag("Japanese")
                Text("Cantonese").tag("Cantonese")
            }
        }
    }

    // MARK: - Polishing Section

    private var polishingSection: some View {
        let isOMLX = appState.settings.llmBackend == .omlx
        let currentOMLXID = appState.settings.omlxLLMModelID
        let omlxMissing = isOMLX && appState.omlxConnected && !currentOMLXID.isEmpty && !omlxLLMCandidates.contains(currentOMLXID)
        let isCustomBuiltIn = !isOMLX && !ModelCatalog.llmPresets.contains(where: { $0.id == appState.settings.llmModelID })
        let showEngineCaption = appState.settings.llmBackend != appState.settings.asrBackend

        return Section("Polishing") {
            Toggle(isOn: Binding(
                get: { appState.settings.enableLLMRewrite },
                set: { val in appState.updateSettings { $0.enableLLMRewrite = val } }
            )) {
                VStack(alignment: .leading, spacing: 2) {
                    Text("AI Polish")
                    Text(
                        appState.settings.enableLLMRewrite
                            ? String(localized: "Removes fillers and restarts, adds punctuation and paragraphs")
                            : String(localized: "Off. Translation and selection edits still use the model")
                    )
                    .font(.callout)
                    .foregroundStyle(.secondary)
                }
            }

            LabeledContent {
                Picker("Engine", selection: Binding(
                    get: { appState.settings.llmBackend },
                    set: { backend in appState.updateSettings { $0.llmBackend = backend } }
                )) {
                    Text("oMLX").tag(InferenceBackend.omlx)
                    Text("Built-in").tag(InferenceBackend.localMLX)
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .fixedSize()
            } label: {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Engine")
                    if showEngineCaption {
                        Text(
                            isOMLX
                                ? String(localized: "Uses models already in oMLX, with no extra download")
                                : String(localized: "Downloaded and run by Voice More")
                        )
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    }
                }
            }

            if isOMLX {
                let customTag = "__custom_omlx_llm__"
                let allOptions: [String] = {
                    var list = omlxLLMCandidates
                    if !currentOMLXID.isEmpty && !list.contains(currentOMLXID) {
                        list.insert(currentOMLXID, at: 0)
                    }
                    return list
                }()
                LabeledContent {
                    Picker("Model", selection: Binding(
                        get: { showCustomLLMID ? customTag : currentOMLXID },
                        set: { value in
                            if value == customTag {
                                showCustomLLMID = true
                            } else {
                                showCustomLLMID = false
                                appState.updateSettings { $0.omlxLLMModelID = value }
                            }
                        }
                    )) {
                        ForEach(allOptions, id: \.self) { modelID in
                            Text(verbatim: shortDisplayName(modelID)).tag(modelID)
                        }
                        Divider()
                        Text("Enter Model ID…").tag(customTag)
                    }
                    .labelsHidden()
                    .fixedSize()
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Model")
                        if omlxMissing {
                            Text("This model isn’t on oMLX")
                                .font(.callout)
                                .foregroundStyle(Color("StatusOrangeText"))
                        }
                    }
                }

                if showCustomLLMID || omlxMissing {
                    HStack(spacing: 10) {
                        Text("Model ID")
                            .frame(width: 96, alignment: .leading)
                        TextField("", text: Binding(
                            get: { appState.settings.omlxLLMModelID },
                            set: { id in appState.updateSettings { $0.omlxLLMModelID = id } }
                        ))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                    }
                }
            } else {
                ForEach(ModelCatalog.llmPresets) { preset in
                    builtInModelRow(
                        preset: preset,
                        isSelected: appState.settings.llmModelID == preset.id,
                        isASR: false
                    ) {
                        showCustomLLMID = false
                        appState.updateSettings { $0.llmModelID = preset.id }
                    }
                }

                if showCustomLLMID || isCustomBuiltIn {
                    HStack(spacing: 10) {
                        Text("Model ID")
                            .frame(width: 96, alignment: .leading)
                        TextField("", text: Binding(
                            get: { appState.settings.llmModelID },
                            set: { id in appState.updateSettings { $0.llmModelID = id } }
                        ), prompt: Text("Hugging Face model ID"))
                        .textFieldStyle(.roundedBorder)
                        .labelsHidden()
                    }
                } else {
                    Button {
                        showCustomLLMID = true
                    } label: {
                        Text("Other Model…")
                            .foregroundStyle(.tint)
                    }
                    .buttonStyle(.plain)
                }
            }

            HStack(spacing: 10) {
                Text("Instructions")
                    .frame(width: 96, alignment: .leading)
                TextField("", text: Binding(
                    get: { appState.settings.customGlobalInstruction },
                    set: { txt in appState.updateSettings { $0.customGlobalInstruction = txt } }
                ), prompt: Text("e.g. Short and direct"))
                .textFieldStyle(.roundedBorder)
                .labelsHidden()
            }
        }
    }

    // MARK: - Loading & Storage Section

    private var loadingAndStorageSection: some View {
        let totalText = ByteCountFormatter.string(fromByteCount: managedTotalBytes, countStyle: .file)
        let unusedText = ByteCountFormatter.string(fromByteCount: unusedManagedBytes, countStyle: .file)

        return Section("Loading & Storage") {
            Toggle("Load Models at Launch", isOn: Binding(
                get: { appState.settings.enableAutoPreload },
                set: { val in appState.updateSettings { $0.enableAutoPreload = val } }
            ))

            LabeledContent {
                Button("Clean Up…") {
                    showCleanUnusedAlert = true
                }
                .disabled(unusedManagedModels.isEmpty || appState.isModelCacheMutationBlocked)
            } label: {
                VStack(alignment: .leading, spacing: 2) {
                    Text(String(localized: "Built-in models use \(totalText)"))
                    Text(
                        unusedManagedModels.isEmpty
                            ? String(localized: "Nothing to clean up")
                            : String(localized: "\(unusedText) not in use")
                    )
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
                }
            }
        }
    }

    // MARK: - Built-in Model Row

    private func builtInModelRow(
        preset: ModelPreset,
        isSelected: Bool,
        isASR: Bool,
        onSelect: @escaping () -> Void
    ) -> some View {
        let cached = cachedByID[preset.id]
        let isDownloaded = cached != nil
        let downloadProgress = appState.modelDownloadProgress[preset.id]
        let sizeText = cached?.formattedSize ?? preset.sizeLabel

        return HStack(spacing: 12) {
            Button {
                if isDownloaded || isSelected {
                    onSelect()
                }
            } label: {
                HStack(spacing: 11) {
                    ZStack {
                        Circle()
                            .fill(isSelected ? Color.accentColor : Color.clear)
                            .frame(width: 18, height: 18)
                        if isSelected {
                            Image(systemName: "checkmark")
                                .font(.system(size: 10, weight: .bold))
                                .foregroundStyle(.white)
                        } else {
                            Circle()
                                .strokeBorder(Color.secondary.opacity(0.50), lineWidth: 1.5)
                                .frame(width: 18, height: 18)
                        }
                    }

                    VStack(alignment: .leading, spacing: 2) {
                        Text(preset.displayName)
                            .foregroundStyle(.primary)
                        Text(preset.subtitle)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)

            if let downloadProgress {
                ProgressView(value: downloadProgress)
                    .progressViewStyle(.linear)
                    .frame(width: 84)
            } else if !isDownloaded {
                Button("Download") {
                    appState.downloadBuiltInModel(id: preset.id, isASR: isASR)
                }
                .controlSize(.small)
            } else if !isSelected {
                Button(role: .destructive) {
                    modelPendingDeletion = (preset.id, preset.displayName, sizeText)
                } label: {
                    Image(systemName: "trash")
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.borderless)
                .disabled(appState.isModelCacheMutationBlocked)
                .help(String(localized: "Delete"))
                .accessibilityLabel(String(localized: "Delete"))
            }

            Text(sizeText)
                .font(.callout)
                .foregroundStyle(.secondary)
                .monospacedDigit()
                .frame(width: 56, alignment: .trailing)
        }
    }

    private func shortDisplayName(_ id: String) -> String {
        let afterSlash = id.split(separator: "/").last.map(String.init) ?? id
        if let sep = afterSlash.range(of: "--") {
            let suffix = String(afterSlash[sep.upperBound...])
            if !suffix.isEmpty { return suffix }
        }
        return afterSlash
    }
}
