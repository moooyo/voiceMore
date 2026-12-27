import AppKit
import SwiftUI
import UniformTypeIdentifiers

enum DashboardTab: String, CaseIterable, Identifiable {
    case overview = "Overview"
    case history = "History"
    case dictionary = "Dictionary"
    case appStyles = "App Styles"
    case general = "General & Privacy"
    case audio = "Audio & Feedback"
    case hotkeys = "Hotkeys & Translation"
    case input = "Input & Injection"
    case models = "AI Models"

    static let workspaceTabs: [DashboardTab] = [.overview, .history, .dictionary, .appStyles]
    static let settingsTabs: [DashboardTab] = [.general, .audio, .hotkeys, .input, .models]

    var id: String { rawValue }

    var title: String {
        switch self {
        case .overview: String(localized: "Overview")
        case .history: String(localized: "History")
        case .dictionary: String(localized: "Dictionary")
        case .appStyles: String(localized: "App Styles")
        case .general: String(localized: "General & Privacy")
        case .audio: String(localized: "Audio & Feedback")
        case .hotkeys: String(localized: "Hotkeys & Translation")
        case .input: String(localized: "Input & Injection")
        case .models: String(localized: "AI Models")
        }
    }

    var symbol: String {
        switch self {
        case .overview: "waveform.circle"
        case .history: "clock.arrow.circlepath"
        case .dictionary: "character.book.closed"
        case .appStyles: "app.badge"
        case .general: "gearshape"
        case .audio: "mic"
        case .hotkeys: "keyboard"
        case .input: "text.cursor"
        case .models: "cpu"
        }
    }
}

struct MainWindowView: View {
    let appState: AppState
    @State private var selectedTab: DashboardTab = .overview

    var body: some View {
        NavigationSplitView {
            List(selection: $selectedTab) {
                ForEach(DashboardTab.workspaceTabs) { tab in
                    Label(tab.title, systemImage: tab.symbol)
                        .tag(tab)
                }

                Section("Settings") {
                    ForEach(DashboardTab.settingsTabs) { tab in
                        Label(tab.title, systemImage: tab.symbol)
                            .tag(tab)
                    }
                }
            }
            .navigationSplitViewColumnWidth(min: 185, ideal: 205)
        } detail: {
            switch selectedTab {
            case .overview:
                OverviewTabView(appState: appState)
            case .history:
                HistoryTabView(appState: appState)
            case .dictionary:
                DictionaryTabView(appState: appState)
            case .appStyles:
                AppStylesTabView(appState: appState)
            case .general:
                GeneralSettingsTabView(appState: appState)
            case .audio:
                AudioSettingsTabView(appState: appState)
            case .hotkeys:
                HotkeysSettingsTabView(appState: appState)
            case .input:
                InputSettingsTabView(appState: appState)
            case .models:
                ModelsSettingsTabView(appState: appState)
            }
        }
        .frame(minWidth: 780, minHeight: 540)
        .onAppear {
            appState.refreshPermissions()
        }
        .sheet(isPresented: Binding(
            get: { appState.showOnboardingWizard },
            set: { appState.showOnboardingWizard = $0 }
        )) {
            OnboardingWizardView(appState: appState)
        }
    }
}

// MARK: - Overview

private struct OverviewTabView: View {
    let appState: AppState
    @State private var showStyleReport = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 18) {
                headerCard
                productivityStatsGrid
                personalStyleCard
                permissionsCard
                modelsCard
                usageGuideCard
            }
            .padding(24)
        }
        .navigationTitle("Voice More")
        .sheet(isPresented: $showStyleReport) {
            PersonalStyleReportSheet(appState: appState)
        }
    }

    private var productivityStatsGrid: some View {
        let stats = appState.usageStats
        return LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 12), count: 4), spacing: 12) {
            OverviewStatTile(
                title: "Words Dictated",
                value: "\(stats.totalWords)",
                subtitle: String(localized: "Today: \(stats.todayWords)"),
                symbol: "text.word.spacing",
                tint: .blue
            )
            OverviewStatTile(
                title: "Average Speed",
                value: stats.averageWPM > 0 ? String(localized: "\(stats.averageWPM) WPM") : "—",
                subtitle: String(localized: "vs ~45 WPM typing"),
                symbol: "gauge.with.needle",
                tint: .green
            )
            OverviewStatTile(
                title: "Time Saved",
                value: stats.formattedTimeSaved,
                subtitle: String(localized: "\(stats.totalDictations) dictations"),
                symbol: "clock.badge.checkmark",
                tint: .purple
            )
            OverviewStatTile(
                title: "Active Streak",
                value: String(localized: "\(stats.currentStreakDays) days"),
                subtitle: topAppSubtitle(stats),
                symbol: "flame.fill",
                tint: .orange
            )
        }
    }

    private func topAppSubtitle(_ stats: UsageStatistics) -> String {
        if let top = stats.topApps.first {
            return String(localized: "Top: \(top.appName)")
        }
        return String(localized: "Start speaking today")
    }

    private var personalStyleCard: some View {
        GroupBox("Personal Style & Tone") {
            VStack(alignment: .leading, spacing: 10) {
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        HStack(spacing: 8) {
                            Text("Style Match: \(appState.styleProfile.matchPercentage)%")
                                .font(.subheadline.weight(.semibold))
                            if !appState.settings.enablePersonalStyleLearning {
                                Text("Paused")
                                    .font(.caption2.weight(.semibold))
                                    .padding(.horizontal, 6)
                                    .padding(.vertical, 2)
                                    .background(.orange.opacity(0.16), in: Capsule())
                                    .foregroundStyle(.orange)
                            }
                        }
                        Text("Learns abstract formality and phrasing patterns locally without retaining personal content.")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("View Report") {
                        showStyleReport = true
                    }
                    .controlSize(.small)
                }

                ProgressView(value: appState.styleProfile.matchProgress)
                    .tint(.blue)

                if !appState.styleProfile.traits.isEmpty {
                    HStack(spacing: 6) {
                        ForEach(appState.styleProfile.traits.prefix(4), id: \.self) { trait in
                            Text(StyleLearner.localizedTrait(trait))
                                .font(.caption2.weight(.medium))
                                .padding(.horizontal, 8)
                                .padding(.vertical, 3)
                                .background(.blue.opacity(0.10), in: Capsule())
                        }
                    }
                }
            }
            .padding(6)
        }
    }

    private var headerCard: some View {
        HStack(spacing: 16) {
            Image(systemName: "waveform.badge.mic")
                .font(.system(size: 34))
                .foregroundStyle(.blue)
                .frame(width: 56, height: 56)
                .background(.blue.opacity(0.12), in: RoundedRectangle(cornerRadius: 14))

            VStack(alignment: .leading, spacing: 4) {
                Text("Voice More · 100% Local Offline Dictation")
                    .font(.title3.weight(.semibold))
                Text("Hold \(appState.settings.primaryDictationShortcutDisplay) to speak, release to insert polished text. Double-tap to lock hands-free.")
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
            }
            Spacer()
            Button("Setup Guide") {
                appState.showOnboardingWizard = true
            }
            .controlSize(.small)
        }
        .padding(18)
        .background(.quaternary.opacity(0.35), in: RoundedRectangle(cornerRadius: 14))
    }

    private var permissionsCard: some View {
        GroupBox("macOS Permissions") {
            VStack(spacing: 10) {
                PermissionRow(
                    title: "Microphone",
                    subtitle: "Captures local 16 kHz audio during push-to-talk.",
                    granted: appState.permissions.microphone,
                    actionTitle: "Request"
                ) {
                    Task {
                        _ = await PermissionManager.requestMicrophone()
                        appState.refreshPermissions()
                    }
                }
                Divider()
                PermissionRow(
                    title: "Accessibility",
                    subtitle: "Reads selected text & active window title, and inserts text via Cmd+V.",
                    granted: appState.permissions.accessibility,
                    actionTitle: "Open Settings"
                ) {
                    PermissionManager.requestAccessibility()
                }
                Divider()
                PermissionRow(
                    title: "Input Monitoring",
                    subtitle: "Detects global Left Fn (Globe) press/release across all apps.",
                    granted: appState.permissions.inputMonitoring,
                    actionTitle: "Open Settings"
                ) {
                    PermissionManager.requestInputMonitoring()
                }
                Divider()
                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Tip for Left Fn (Globe) Key")
                            .font(.subheadline.weight(.medium))
                        HStack(spacing: 4) {
                            Image(systemName: "globe")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                            Text("In System Settings → Keyboard, set \"Press Globe key to\" → \"Do Nothing\" so macOS Emoji picker won't interrupt.")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                    }
                    Spacer()
                    Button {
                        PermissionManager.openKeyboardGlobeSettings()
                    } label: {
                        Text("Keyboard Settings")
                            .frame(minWidth: 92)
                    }
                    .controlSize(.small)
                }
            }
            .padding(6)
        }
    }

    private var modelsCard: some View {
        GroupBox("Models & Inference (Apple Silicon)") {
            VStack(alignment: .leading, spacing: 12) {
                HStack {
                    VStack(alignment: .leading, spacing: 4) {
                        Text(String(localized: "ASR (\(appState.settings.asrBackend.shortBadge)): \(appState.settings.effectiveASRModelID)"))
                            .font(.subheadline.weight(.medium))
                        Text(llmModelLine)
                            .font(.subheadline.weight(.medium))
                        Text(vadModelLine)
                            .font(.subheadline.weight(.medium))
                        Text(appState.modelStatusMessage)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        if appState.totalCachedModelBytes > 0 {
                            let cacheSize = ByteCountFormatter.string(
                                fromByteCount: appState.totalCachedModelBytes,
                                countStyle: .file
                            )
                            Text("Cached on disk: \(cacheSize)")
                                .font(.caption2)
                                .foregroundStyle(.secondary)
                        }
                    }
                    Spacer()
                    HStack(spacing: 8) {
                        if appState.isLoadingModels {
                            Button("Cancel") {
                                appState.cancelModelLoading()
                            }
                        } else {
                            if appState.asrLoaded || appState.llmLoaded {
                                Button("Unload") {
                                    Task { await appState.unloadModels() }
                                }
                            }
                            Button(appState.asrLoaded ? String(localized: "Reload") : String(localized: "Connect & Load")) {
                                appState.startPreloadModels()
                            }
                            .buttonStyle(.borderedProminent)
                        }
                    }
                }

                if appState.isLoadingModels {
                    ProgressView(value: appState.llmDownloadProgress > 0 ? appState.llmDownloadProgress : nil)
                }

                if let err = appState.lastError {
                    Text(err)
                        .font(.caption)
                        .foregroundStyle(.red)
                }
            }
            .padding(6)
        }
    }

    private var llmModelLine: String {
        let badge = appState.settings.llmBackend.shortBadge
        let id = appState.settings.effectiveLLMModelID
        if appState.settings.enableLLMRewrite {
            return String(localized: "LLM (\(badge)): \(id)")
        }
        return String(localized: "LLM (\(badge)): \(id) (Paused)")
    }

    private var vadModelLine: String {
        if appState.settings.enableStreamingVAD {
            return String(localized: "VAD: \(appState.settings.vadModelID) (Live Streaming)")
        }
        return String(localized: "VAD: \(appState.settings.vadModelID) (Off)")
    }

    private var usageGuideCard: some View {
        GroupBox("Controls") {
            VStack(alignment: .leading, spacing: 6) {
                Text("• Hold \(appState.settings.primaryDictationShortcutDisplay) → Speak → Release to polish & paste at cursor.")
                Text("• Double-tap \(appState.settings.primaryDictationShortcutDisplay) → Hands-free continuous recording; tap again to finish.")
                Text("• Press \(appState.settings.primaryTranslationShortcutDisplay) → Live Translation mode (switch target language right on the Voice Bar).")
                Text("• Select text first + \(appState.settings.primaryDictationShortcutDisplay) → Speak an edit instruction, iterate in the preview card, then Replace.")
                Text("• Press Esc while recording or previewing to cancel. Combo keys like Fn + Delete cancel automatically.")
            }
            .font(.callout)
            .foregroundStyle(.secondary)
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(6)
        }
    }
}

private struct PermissionRow: View {
    let title: LocalizedStringKey
    let subtitle: LocalizedStringKey
    let granted: Bool
    let actionTitle: LocalizedStringKey
    let action: () -> Void

    var body: some View {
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
}

// MARK: - History

private enum HistoryModeFilter: String, CaseIterable, Identifiable {
    case all
    case dictation
    case translation
    case selectionEdit

    var id: String { rawValue }

    var title: String {
        switch self {
        case .all: String(localized: "All")
        case .dictation: String(localized: "Dictate")
        case .translation: String(localized: "Translate")
        case .selectionEdit: String(localized: "Selection Edit")
        }
    }

    func matches(_ mode: DictationMode) -> Bool {
        switch self {
        case .all: true
        case .dictation: mode == .dictation
        case .translation: mode == .translation
        case .selectionEdit: mode == .selectionEdit
        }
    }
}

private struct HistoryTabView: View {
    let appState: AppState
    @State private var searchText = ""
    @State private var modeFilter: HistoryModeFilter = .all

    private var filtered: [DictationRecord] {
        let q = searchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return appState.historyRecords.filter { rec in
            guard modeFilter.matches(rec.mode) else { return false }
            guard !q.isEmpty else { return true }
            return rec.finalText.lowercased().contains(q)
                || rec.rawTranscript.lowercased().contains(q)
                || rec.selectedText.lowercased().contains(q)
                || rec.appName.lowercased().contains(q)
        }
    }

    var body: some View {
        VStack(spacing: 0) {
            VStack(spacing: 10) {
                HStack(spacing: 10) {
                    TextField("Search history…", text: $searchText)
                        .textFieldStyle(.roundedBorder)

                    Picker("Mode", selection: $modeFilter) {
                        ForEach(HistoryModeFilter.allCases) { f in
                            Text(f.title).tag(f)
                        }
                    }
                    .labelsHidden()
                    .frame(width: 130)

                    Toggle("Incognito", isOn: Binding(
                        get: { appState.settings.incognitoMode },
                        set: { val in appState.updateSettings { $0.incognitoMode = val } }
                    ))
                    .toggleStyle(.switch)
                    .controlSize(.small)

                    if !appState.historyRecords.isEmpty {
                        Button("Clear All", role: .destructive) {
                            appState.clearHistory()
                        }
                    }
                }

                if appState.settings.incognitoMode || appState.settings.historyRetention == .never {
                    HStack(spacing: 6) {
                        Image(systemName: "eye.slash.fill")
                            .foregroundStyle(.orange)
                        Text("History recording is paused. New dictations and audio will not be saved.")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Spacer()
                    }
                }
            }
            .padding()

            if filtered.isEmpty {
                ContentUnavailableView(
                    "No Dictations Yet",
                    systemImage: "waveform",
                    description: Text("Hold \(appState.settings.primaryDictationShortcutDisplay) anywhere to start dictating.")
                )
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                List {
                    ForEach(filtered) { record in
                        let audioURL = appState.audioURL(for: record)
                        let isPlaying = appState.audioPlayback.playingRecordID == record.id
                        let isRetrying = appState.retryingHistoryID == record.id

                        VStack(alignment: .leading, spacing: 6) {
                            HStack(spacing: 8) {
                                Text(record.appName == "Unknown" ? String(localized: "Unknown") : record.appName)
                                    .font(.caption.weight(.semibold))
                                    .padding(.horizontal, 7)
                                    .padding(.vertical, 2)
                                    .background(.blue.opacity(0.12), in: Capsule())

                                if record.mode == .selectionEdit {
                                    Text("Selection Edit")
                                        .font(.caption.weight(.semibold))
                                        .padding(.horizontal, 7)
                                        .padding(.vertical, 2)
                                        .background(.purple.opacity(0.15), in: Capsule())
                                } else if record.mode == .translation {
                                    Text("Translate")
                                        .font(.caption.weight(.semibold))
                                        .padding(.horizontal, 7)
                                        .padding(.vertical, 2)
                                        .background(.cyan.opacity(0.18), in: Capsule())
                                }

                                let duration = String(format: "%.1f", record.audioDurationSeconds)
                                Text("ASR \(record.asrMs)ms · LLM \(record.llmMs)ms · \(duration)s")
                                    .font(.caption2)
                                    .foregroundStyle(.secondary)

                                Spacer()

                                Text(record.createdAt, style: .time)
                                    .font(.caption2)
                                    .foregroundStyle(.secondary)

                                if let audioURL {
                                    Button {
                                        appState.audioPlayback.togglePlay(recordID: record.id, url: audioURL)
                                    } label: {
                                        Image(systemName: isPlaying ? "stop.circle.fill" : "play.circle")
                                            .foregroundStyle(isPlaying ? .blue : .secondary)
                                    }
                                    .buttonStyle(.borderless)
                                    .frame(width: 20)
                                    .help(isPlaying ? "Stop playback" : "Play original recording")
                                } else {
                                    Color.clear
                                        .frame(width: 20, height: 16)
                                }

                                if isRetrying {
                                    ProgressView()
                                        .controlSize(.small)
                                } else {
                                    Menu {
                                        Button("Re-polish with LLM") {
                                            Task { await appState.retryHistoryRecord(record, reTranscribeAudio: false) }
                                        }
                                        if audioURL != nil {
                                            Button("Re-transcribe Audio & Polish") {
                                                Task { await appState.retryHistoryRecord(record, reTranscribeAudio: true) }
                                            }
                                            Divider()
                                            Button("Export Audio (.m4a)…") {
                                                exportAudioFile(from: audioURL!)
                                            }
                                        }
                                    } label: {
                                        Image(systemName: "arrow.clockwise")
                                    }
                                    .menuStyle(.borderlessButton)
                                    .fixedSize()
                                    .disabled(appState.retryingHistoryID != nil || appState.phase.isBusy)
                                    .help("Retry processing")
                                }

                                Button {
                                    NSPasteboard.general.clearContents()
                                    NSPasteboard.general.setString(record.finalText, forType: .string)
                                } label: {
                                    Image(systemName: "doc.on.doc")
                                }
                                .buttonStyle(.borderless)
                                .help("Copy polished text")

                                Button(role: .destructive) {
                                    appState.deleteHistory(id: record.id)
                                } label: {
                                    Image(systemName: "trash")
                                }
                                .buttonStyle(.borderless)
                            }

                            Text(record.finalText)
                                .font(.body)
                                .textSelection(.enabled)

                            if !record.selectedText.isEmpty {
                                HStack(alignment: .firstTextBaseline, spacing: 6) {
                                    Text("Selected")
                                        .font(.caption2.weight(.semibold))
                                        .padding(.horizontal, 6)
                                        .padding(.vertical, 1)
                                        .background(.purple.opacity(0.18), in: Capsule())
                                        .foregroundStyle(.primary)
                                    Text(record.selectedText)
                                        .font(.caption)
                                        .foregroundStyle(.secondary)
                                        .lineLimit(2)
                                        .textSelection(.enabled)
                                }
                            }

                            if record.rawTranscript != record.finalText {
                                Text("Raw ASR: \(record.rawTranscript)")
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                                    .textSelection(.enabled)
                            }
                        }
                        .padding(.vertical, 4)
                    }
                }
            }
        }
        .navigationTitle("History")
        .onDisappear {
            appState.audioPlayback.stop()
        }
    }

    private func exportAudioFile(from sourceURL: URL) {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = sourceURL.lastPathComponent
        panel.allowedContentTypes = [.mpeg4Audio]
        if panel.runModal() == .OK, let dest = panel.url {
            try? FileManager.default.removeItem(at: dest)
            try? FileManager.default.copyItem(at: sourceURL, to: dest)
        }
    }
}

// MARK: - Dictionary

private enum DictionarySourceFilter: String, CaseIterable, Identifiable {
    case all
    case manual
    case autoLearned

    var id: String { rawValue }

    var title: String {
        switch self {
        case .all: String(localized: "All")
        case .manual: String(localized: "Manual")
        case .autoLearned: String(localized: "Auto-added")
        }
    }
}

private struct DictionaryTabView: View {
    let appState: AppState
    @State private var spokenForm = ""
    @State private var writtenForm = ""
    @State private var notes = ""
    @State private var category = ""
    @State private var searchText = ""
    @State private var sourceFilter: DictionarySourceFilter = .all
    @State private var editingEntry: DictionaryEntry?
    @State private var importFeedback: String?

    private var filteredEntries: [DictionaryEntry] {
        let q = searchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return appState.dictionaryEntries.filter { entry in
            switch sourceFilter {
            case .all: break
            case .manual: if entry.source != .manual { return false }
            case .autoLearned: if entry.source != .autoLearned { return false }
            }
            guard !q.isEmpty else { return true }
            return entry.writtenForm.lowercased().contains(q)
                || entry.spokenForm.lowercased().contains(q)
                || entry.notes.lowercased().contains(q)
                || entry.category.lowercased().contains(q)
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            GroupBox("Add Term or Correction Rule") {
                VStack(spacing: 8) {
                    HStack(spacing: 8) {
                        TextField("Spoken / Misheard (optional)", text: $spokenForm)
                            .textFieldStyle(.roundedBorder)
                            .frame(minWidth: 180)
                        Image(systemName: "arrow.right")
                            .foregroundStyle(.secondary)
                        TextField("Exact Spelling (required, e.g. VoiceMore)", text: $writtenForm)
                            .textFieldStyle(.roundedBorder)
                            .frame(minWidth: 220)
                    }
                    HStack(spacing: 8) {
                        TextField("Category (optional)", text: $category)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 160)
                        TextField("Notes (optional)", text: $notes)
                            .textFieldStyle(.roundedBorder)
                        Button("Add") {
                            appState.addDictionaryEntry(
                                spokenForm: spokenForm,
                                writtenForm: writtenForm,
                                notes: notes,
                                source: .manual,
                                category: category
                            )
                            spokenForm = ""
                            writtenForm = ""
                            notes = ""
                            category = ""
                        }
                        .buttonStyle(.borderedProminent)
                        .disabled(writtenForm.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }
                }
                .padding(6)
            }
            .padding([.horizontal, .top])

            HStack(spacing: 8) {
                TextField("Search dictionary…", text: $searchText)
                    .textFieldStyle(.roundedBorder)

                Picker("Source", selection: $sourceFilter) {
                    ForEach(DictionarySourceFilter.allCases) { f in
                        Text(f.title).tag(f)
                    }
                }
                .labelsHidden()
                .frame(width: 120)

                Button("Import CSV…") {
                    importCSV()
                }
                .controlSize(.small)

                Button("Export CSV…") {
                    exportCSV()
                }
                .controlSize(.small)
                .disabled(appState.dictionaryEntries.isEmpty)
            }
            .padding(.horizontal)

            if let importFeedback {
                Text(importFeedback)
                    .font(.caption)
                    .foregroundStyle(.green)
                    .padding(.horizontal)
            }

            if filteredEntries.isEmpty {
                ContentUnavailableView(
                    "Personal Dictionary is Empty",
                    systemImage: "character.book.closed",
                    description: Text("Add names, project acronyms, or phonetic replacements. Terms are injected into both ASR context and local LLM rewriting.")
                )
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                List {
                    ForEach(filteredEntries) { entry in
                        HStack(spacing: 8) {
                            if entry.isReplacementRule {
                                Text(entry.spokenForm)
                                    .foregroundStyle(.secondary)
                                Image(systemName: "arrow.right")
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                            Text(entry.writtenForm)
                                .fontWeight(.semibold)
                            if entry.source == .autoLearned {
                                Text("Auto-added")
                                    .font(.caption2.weight(.semibold))
                                    .padding(.horizontal, 6)
                                    .padding(.vertical, 1)
                                    .background(.green.opacity(0.15), in: Capsule())
                                    .foregroundStyle(.green)
                            }
                            if !entry.category.isEmpty && entry.category != "Auto-added" {
                                Text(entry.category)
                                    .font(.caption2)
                                    .padding(.horizontal, 6)
                                    .padding(.vertical, 1)
                                    .background(.quaternary, in: Capsule())
                            }
                            if !entry.notes.isEmpty {
                                Text(verbatim: "· \(entry.notes)")
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                            Spacer()
                            Button {
                                editingEntry = entry
                            } label: {
                                Image(systemName: "pencil")
                            }
                            .buttonStyle(.borderless)
                            .help("Edit entry")

                            Button(role: .destructive) {
                                appState.deleteDictionaryEntry(id: entry.id)
                            } label: {
                                Image(systemName: "trash")
                            }
                            .buttonStyle(.borderless)
                        }
                    }
                }
            }
        }
        .navigationTitle("Personal Dictionary")
        .sheet(item: $editingEntry) { entry in
            DictionaryEditSheet(entry: entry) { updated in
                appState.updateDictionaryEntry(updated)
            }
        }
    }

    private func importCSV() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.commaSeparatedText, .plainText]
        panel.allowsMultipleSelection = false
        if panel.runModal() == .OK, let url = panel.url,
           let text = try? String(contentsOf: url, encoding: .utf8) {
            let count = appState.importDictionaryCSV(text)
            importFeedback = String(localized: "Imported \(count) new dictionary entries.")
        }
    }

    private func exportCSV() {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "voicemore-dictionary.csv"
        panel.allowedContentTypes = [.commaSeparatedText]
        if panel.runModal() == .OK, let url = panel.url {
            let csv = appState.exportDictionaryCSV()
            try? csv.write(to: url, atomically: true, encoding: .utf8)
        }
    }
}

private struct DictionaryEditSheet: View {
    @Environment(\.dismiss) private var dismiss
    @State private var spokenForm: String
    @State private var writtenForm: String
    @State private var notes: String
    @State private var category: String
    private let original: DictionaryEntry
    private let onSave: (DictionaryEntry) -> Void

    init(entry: DictionaryEntry, onSave: @escaping (DictionaryEntry) -> Void) {
        self.original = entry
        self.onSave = onSave
        _spokenForm = State(initialValue: entry.spokenForm)
        _writtenForm = State(initialValue: entry.writtenForm)
        _notes = State(initialValue: entry.notes)
        _category = State(initialValue: entry.category)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Edit Dictionary Entry")
                .font(.headline)

            Form {
                TextField("Spoken / Misheard (optional)", text: $spokenForm)
                TextField("Exact Spelling", text: $writtenForm)
                TextField("Category", text: $category)
                TextField("Notes (optional)", text: $notes)
            }
            .formStyle(.grouped)

            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                Button("Save") {
                    var updated = original
                    updated.spokenForm = spokenForm.trimmingCharacters(in: .whitespacesAndNewlines)
                    updated.writtenForm = writtenForm.trimmingCharacters(in: .whitespacesAndNewlines)
                    updated.notes = notes.trimmingCharacters(in: .whitespacesAndNewlines)
                    updated.category = category.trimmingCharacters(in: .whitespacesAndNewlines)
                    onSave(updated)
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
                .disabled(writtenForm.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            }
        }
        .padding(20)
        .frame(width: 420)
    }
}

private struct PersonalStyleReportSheet: View {
    @Environment(\.dismiss) private var dismiss
    let appState: AppState

    var body: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text("Personal Writing Style Report")
                        .font(.title3.weight(.semibold))
                    Text("Analyzed \(appState.styleProfile.analyzedRecordCount) local dictations · Match \(appState.styleProfile.matchPercentage)%")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Toggle("Enable Learning", isOn: Binding(
                    get: { appState.settings.enablePersonalStyleLearning },
                    set: { val in appState.updateSettings { $0.enablePersonalStyleLearning = val } }
                ))
                .toggleStyle(.switch)
                .controlSize(.small)
            }

            GroupBox("Style Dimensions") {
                VStack(spacing: 12) {
                    StyleDimensionBar(
                        title: "Formality",
                        leftLabel: "Casual",
                        rightLabel: "Formal",
                        value: appState.styleProfile.formalityScore
                    )
                    StyleDimensionBar(
                        title: "Conciseness",
                        leftLabel: "Detailed",
                        rightLabel: "Concise",
                        value: appState.styleProfile.concisenessScore
                    )
                }
                .padding(6)
            }

            GroupBox("Learned Style Directive (Injected Locally)") {
                VStack(alignment: .leading, spacing: 8) {
                    if appState.styleProfile.styleSummary.isEmpty {
                        Text("Not distilled yet. Dictate at least 3 messages and click Refresh Profile to generate an abstract style directive with your local LLM.")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    } else {
                        Text(appState.styleProfile.styleSummary)
                            .font(.callout)
                    }
                    if !appState.styleProfile.traits.isEmpty {
                        HStack(spacing: 6) {
                            ForEach(appState.styleProfile.traits, id: \.self) { trait in
                                Text(StyleLearner.localizedTrait(trait))
                                    .font(.caption2.weight(.medium))
                                    .padding(.horizontal, 8)
                                    .padding(.vertical, 3)
                                    .background(.blue.opacity(0.12), in: Capsule())
                            }
                        }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(6)
            }

            HStack {
                Button("Reset Profile", role: .destructive) {
                    appState.resetStyleProfile()
                }
                .controlSize(.small)

                Button(appState.isDistillingStyle ? String(localized: "Analyzing…") : String(localized: "Refresh Profile")) {
                    Task { await appState.distillPersonalStyle() }
                }
                .controlSize(.small)
                .disabled(appState.isDistillingStyle || appState.phase.isBusy)

                Spacer()
                Button("Done") { dismiss() }
                    .buttonStyle(.borderedProminent)
            }
        }
        .padding(20)
        .frame(width: 480)
    }
}

private struct StyleDimensionBar: View {
    let title: LocalizedStringKey
    let leftLabel: LocalizedStringKey
    let rightLabel: LocalizedStringKey
    let value: Double

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(title).font(.subheadline.weight(.medium))
                Spacer()
                Text("\(Int((value * 100).rounded()))%")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
            ProgressView(value: min(max(value, 0), 1))
                .tint(.blue)
            HStack {
                Text(leftLabel).font(.caption2).foregroundStyle(.secondary)
                Spacer()
                Text(rightLabel).font(.caption2).foregroundStyle(.secondary)
            }
        }
    }
}

// MARK: - App Styles

private struct AppStylesTabView: View {
    let appState: AppState
    @State private var bundleID = ""
    @State private var appName = ""
    @State private var scene: WritingScene = .chat
    @State private var customInstruction = ""

    private var runningApps: [NSRunningApplication] {
        NSWorkspace.shared.runningApplications
            .filter { $0.activationPolicy == .regular && $0.bundleIdentifier != nil }
            .sorted { ($0.localizedName ?? "") < ($1.localizedName ?? "") }
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 18) {
                GroupBox("Built-in Writing Scenes") {
                    VStack(alignment: .leading, spacing: 8) {
                        ForEach(WritingScene.allCases) { item in
                            HStack(alignment: .top, spacing: 10) {
                                Image(systemName: item.symbolName)
                                    .frame(width: 20)
                                    .foregroundStyle(.blue)
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(item.displayName).font(.subheadline.weight(.semibold))
                                    Text(item.localizedDescription).font(.caption).foregroundStyle(.secondary)
                                }
                            }
                        }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(6)
                }

                GroupBox("Add / Override Per-App Rule") {
                    VStack(alignment: .leading, spacing: 10) {
                        HStack(spacing: 12) {
                            Menu("Pick from Running Apps") {
                                ForEach(runningApps, id: \.processIdentifier) { app in
                                    Button(app.localizedName ?? app.bundleIdentifier ?? String(localized: "App")) {
                                        bundleID = app.bundleIdentifier ?? ""
                                        appName = app.localizedName ?? bundleID
                                    }
                                }
                            }
                            .fixedSize()

                            Spacer()

                            Picker("Scene", selection: $scene) {
                                ForEach(WritingScene.allCases) { s in
                                    Text(s.displayName).tag(s)
                                }
                            }
                            .frame(minWidth: 210)
                        }
                        HStack(spacing: 8) {
                            TextField("Bundle ID (e.g. com.apple.mail)", text: $bundleID)
                                .textFieldStyle(.roundedBorder)
                            TextField("App Name", text: $appName)
                                .textFieldStyle(.roundedBorder)
                                .frame(width: 170)
                        }
                        HStack {
                            TextField("Custom style instruction (optional, e.g. Reply in concise English)", text: $customInstruction)
                                .textFieldStyle(.roundedBorder)
                            Button("Save Rule") {
                                let cleanID = bundleID.trimmingCharacters(in: .whitespacesAndNewlines)
                                let cleanName = appName.trimmingCharacters(in: .whitespacesAndNewlines)
                                appState.saveAppStyleRule(AppStyleRule(
                                    bundleID: cleanID,
                                    appName: cleanName.isEmpty ? cleanID : cleanName,
                                    scene: scene,
                                    customInstruction: customInstruction.trimmingCharacters(in: .whitespacesAndNewlines)
                                ))
                                bundleID = ""
                                appName = ""
                                customInstruction = ""
                            }
                            .buttonStyle(.borderedProminent)
                            .disabled(bundleID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                        }
                    }
                    .padding(6)
                }

                if !appState.appStyleRules.isEmpty {
                    GroupBox("Custom App Rules") {
                        VStack(spacing: 8) {
                            ForEach(appState.appStyleRules) { rule in
                                HStack {
                                    VStack(alignment: .leading, spacing: 2) {
                                        Text(verbatim: "\(rule.appName) (\(rule.bundleID))")
                                            .font(.subheadline.weight(.medium))
                                        Text(ruleSummary(for: rule))
                                            .font(.caption)
                                            .foregroundStyle(.secondary)
                                    }
                                    Spacer()
                                    Button(role: .destructive) {
                                        appState.deleteAppStyleRule(bundleID: rule.bundleID)
                                    } label: {
                                        Image(systemName: "trash")
                                    }
                                    .buttonStyle(.borderless)
                                }
                                if rule.id != appState.appStyleRules.last?.id {
                                    Divider()
                                }
                            }
                        }
                        .padding(6)
                    }
                }
            }
            .padding(24)
        }
        .navigationTitle("App Styles")
    }

    private func ruleSummary(for rule: AppStyleRule) -> String {
        if rule.customInstruction.isEmpty {
            return String(localized: "Scene: \(rule.scene.displayName)")
        }
        return String(localized: "Scene: \(rule.scene.displayName) · \(rule.customInstruction)")
    }
}

// MARK: - Settings Pages

private struct SettingsErrorBannerSection: View {
    let appState: AppState

    var body: some View {
        if let error = appState.lastError, !error.isEmpty {
            Section {
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill")
                        .foregroundStyle(.orange)
                    Text(error)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button {
                        appState.lastError = nil
                    } label: {
                        Image(systemName: "xmark")
                            .font(.caption2)
                    }
                    .buttonStyle(.borderless)
                }
            }
        }
    }
}

private struct GeneralSettingsTabView: View {
    let appState: AppState

    var body: some View {
        Form {
            SettingsErrorBannerSection(appState: appState)

            Section("General") {
                Toggle("Launch at Login", isOn: Binding(
                    get: { appState.launchAtLoginStatus.isRegisteredOrPending },
                    set: { enabled in appState.setLaunchAtLogin(enabled) }
                ))

                if appState.launchAtLoginStatus == .requiresApproval {
                    HStack {
                        Text("Approval required in System Settings → Login Items.")
                            .font(.caption)
                            .foregroundStyle(.orange)
                        Spacer()
                        Button("Open Login Items") {
                            DesktopPreferences.openLoginItemsSettings()
                        }
                        .controlSize(.small)
                    }
                }

                Toggle("Show App in Dock", isOn: Binding(
                    get: { appState.settings.showInDock },
                    set: { val in appState.updateSettings { $0.showInDock = val } }
                ))

                Picker("Appearance", selection: Binding(
                    get: { appState.settings.appearance },
                    set: { val in appState.updateSettings { $0.appearance = val } }
                )) {
                    ForEach(AppAppearance.allCases) { item in
                        Text(item.displayName).tag(item)
                    }
                }
            }

            Section("History, Privacy & Personalization") {
                Toggle("Incognito Mode (Skip History & Audio)", isOn: Binding(
                    get: { appState.settings.incognitoMode },
                    set: { val in appState.updateSettings { $0.incognitoMode = val } }
                ))

                Picker("Keep History", selection: Binding(
                    get: { appState.settings.historyRetention },
                    set: { val in appState.updateSettings { $0.historyRetention = val } }
                )) {
                    ForEach(HistoryRetentionPolicy.allCases) { policy in
                        Text(policy.displayName).tag(policy)
                    }
                }

                HStack {
                    Picker("Audio Archive Limit", selection: Binding(
                        get: { appState.settings.audioArchiveMaxMB },
                        set: { val in appState.updateSettings { $0.audioArchiveMaxMB = val } }
                    )) {
                        Text("100 MB").tag(100)
                        Text("250 MB").tag(250)
                        Text("500 MB").tag(500)
                        Text("1 GB").tag(1024)
                    }
                    let usedAudio = ByteCountFormatter.string(
                        fromByteCount: appState.audioArchiveBytes,
                        countStyle: .file
                    )
                    Text("Used: \(usedAudio)")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                VStack(alignment: .leading, spacing: 4) {
                    Toggle("Auto-Learn Dictionary from Post-Dictation Edits", isOn: Binding(
                        get: { appState.settings.enableAutoDictionaryLearning },
                        set: { val in appState.updateSettings { $0.enableAutoDictionaryLearning = val } }
                    ))
                    Text("Checks the focused text box 12 seconds after dictation via Accessibility (skipping password fields & terminals) to learn manual spelling fixes.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                Toggle("Auto-Learn Personal Writing Style", isOn: Binding(
                    get: { appState.settings.enablePersonalStyleLearning },
                    set: { val in appState.updateSettings { $0.enablePersonalStyleLearning = val } }
                ))
            }
        }
        .formStyle(.grouped)
        .navigationTitle("General & Privacy")
    }
}

private struct AudioSettingsTabView: View {
    let appState: AppState

    private var selectedMicDisconnected: Bool {
        let uid = appState.settings.selectedMicrophoneUID
        guard !uid.isEmpty else { return false }
        return !appState.availableMicrophones.contains { $0.uid == uid }
    }

    var body: some View {
        Form {
            SettingsErrorBannerSection(appState: appState)

            Section("Microphone") {
                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Picker("Microphone", selection: Binding(
                            get: { appState.settings.selectedMicrophoneUID },
                            set: { uid in appState.updateSettings { $0.selectedMicrophoneUID = uid } }
                        )) {
                            Text("System Default (Auto-detect)").tag("")
                            ForEach(appState.availableMicrophones) { device in
                                Text(microphoneLabel(for: device)).tag(device.uid)
                            }
                            if selectedMicDisconnected {
                                Text("Disconnected Microphone").tag(appState.settings.selectedMicrophoneUID)
                            }
                        }

                        Button {
                            appState.refreshMicrophones()
                        } label: {
                            Image(systemName: "arrow.clockwise")
                        }
                        .buttonStyle(.borderless)
                        .help("Refresh microphones")
                    }

                    HStack(spacing: 12) {
                        Button(appState.isTestingMicrophone ? String(localized: "Stop Test") : String(localized: "Test Microphone")) {
                            appState.toggleMicrophoneTest()
                        }
                        .controlSize(.small)

                        MicLevelMeterBar(level: appState.isTestingMicrophone ? appState.micTestLevel : 0)
                            .frame(height: 10)
                    }
                }
            }

            Section("Audio Processing & Feedback") {
                VStack(alignment: .leading, spacing: 4) {
                    Picker("Background Audio", selection: Binding(
                        get: { appState.settings.backgroundAudioMode },
                        set: { mode in appState.updateSettings { $0.backgroundAudioMode = mode } }
                    )) {
                        ForEach(BackgroundAudioProcessingMode.allCases) { mode in
                            Text(mode.displayName).tag(mode)
                        }
                    }
                    Text(appState.settings.backgroundAudioMode.shortDescription)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                VStack(alignment: .leading, spacing: 4) {
                    Toggle("Whisper Mode (Quiet Speech)", isOn: Binding(
                        get: { appState.settings.enableWhisperMode },
                        set: { val in appState.updateSettings { $0.enableWhisperMode = val } }
                    ))
                    Text("Boosts soft voice input and lowers VAD threshold for quiet office environments.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                Toggle("Interaction Sounds", isOn: Binding(
                    get: { appState.settings.enableInteractionSounds },
                    set: { val in appState.updateSettings { $0.enableInteractionSounds = val } }
                ))
            }
        }
        .formStyle(.grouped)
        .navigationTitle("Audio & Feedback")
        .onAppear {
            appState.refreshMicrophones()
        }
        .onDisappear {
            appState.stopMicrophoneTest()
        }
    }

    private func microphoneLabel(for device: AudioInputDevice) -> String {
        if device.isDefault {
            return String(localized: "\(device.name) (Default)")
        }
        return device.name
    }
}

private struct HotkeysSettingsTabView: View {
    let appState: AppState

    var body: some View {
        Form {
            SettingsErrorBannerSection(appState: appState)

            Section("Hotkeys") {
                VStack(alignment: .leading, spacing: 4) {
                    Picker("Activation Mode", selection: Binding(
                        get: { appState.settings.hotkeyActivationMode },
                        set: { mode in appState.updateSettings { $0.hotkeyActivationMode = mode } }
                    )) {
                        ForEach(HotkeyActivationMode.allCases) { mode in
                            Text(mode.displayName).tag(mode)
                        }
                    }
                    Text(appState.settings.hotkeyActivationMode.shortDescription)
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }

                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Text("Dictation Shortcuts (Supports External Keyboards)")
                            .font(.subheadline.weight(.medium))
                        Spacer()
                        ShortcutRecorderButton(
                            title: "Add Shortcut",
                            onBeginRecording: { appState.setHotkeysSuspended(true) },
                            onEndRecording: { appState.setHotkeysSuspended(false) },
                            onCaptured: { binding in appState.addShortcut(binding, for: .dictation) }
                        )
                    }
                    FlowShortcutChips(
                        bindings: appState.settings.dictationShortcuts,
                        canDeleteLast: false
                    ) { id in
                        appState.removeShortcut(id: id, for: .dictation)
                    }
                }
                .padding(.vertical, 4)

                VStack(alignment: .leading, spacing: 8) {
                    HStack {
                        Text("Translation Mode Shortcuts")
                            .font(.subheadline.weight(.medium))
                        Spacer()
                        ShortcutRecorderButton(
                            title: "Add Shortcut",
                            onBeginRecording: { appState.setHotkeysSuspended(true) },
                            onEndRecording: { appState.setHotkeysSuspended(false) },
                            onCaptured: { binding in appState.addShortcut(binding, for: .translation) }
                        )
                    }
                    FlowShortcutChips(
                        bindings: appState.settings.translationShortcuts,
                        canDeleteLast: true
                    ) { id in
                        appState.removeShortcut(id: id, for: .translation)
                    }
                }
                .padding(.vertical, 4)

                HStack {
                    Spacer()
                    Button("Reset Shortcuts to Defaults") {
                        appState.resetShortcutsToDefaults()
                    }
                    .controlSize(.small)
                }
            }

            Section("Live Translation Targets") {
                Picker("Active Target Language", selection: Binding(
                    get: { appState.activeTranslationLanguage.code },
                    set: { code in appState.selectTranslationLanguage(code) }
                )) {
                    ForEach(appState.configuredTranslationLanguages) { lang in
                        Text(lang.displayName).tag(lang.code)
                    }
                }

                VStack(alignment: .leading, spacing: 6) {
                    let configured = appState.configuredTranslationLanguages
                    ForEach(Array(configured.enumerated()), id: \.element.id) { idx, lang in
                        HStack(spacing: 8) {
                            Text(lang.shortBadge)
                                .font(.caption2.weight(.bold))
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background(.cyan.opacity(0.18), in: Capsule())
                            Text(lang.displayName)
                                .font(.subheadline)
                            Spacer()
                            Button {
                                appState.moveTranslationTargetLanguage(code: lang.code, delta: -1)
                            } label: {
                                Image(systemName: "arrow.up")
                            }
                            .buttonStyle(.borderless)
                            .disabled(idx == 0)

                            Button {
                                appState.moveTranslationTargetLanguage(code: lang.code, delta: 1)
                            } label: {
                                Image(systemName: "arrow.down")
                            }
                            .buttonStyle(.borderless)
                            .disabled(idx == configured.count - 1)

                            Button(role: .destructive) {
                                appState.removeTranslationTargetLanguage(lang.code)
                            } label: {
                                Image(systemName: "trash")
                            }
                            .buttonStyle(.borderless)
                            .disabled(configured.count <= 1)
                        }
                    }

                    let availableToAdd = TranslationCatalog.allLanguages.filter {
                        !appState.settings.translationTargetLanguages.contains($0.code)
                    }
                    if !availableToAdd.isEmpty {
                        FormDropdownMenuButton(
                            title: String(localized: "Add Target Language…"),
                            items: availableToAdd.map { lang in
                                FormDropdownMenuItem(title: lang.displayName) {
                                    appState.addTranslationTargetLanguage(lang.code)
                                }
                            }
                        )
                        .controlSize(.small)
                        .padding(.top, 4)
                    }
                }
            }
        }
        .formStyle(.grouped)
        .navigationTitle("Hotkeys & Translation")
    }
}

private struct InputSettingsTabView: View {
    let appState: AppState
    @State private var newIMEExcludedBundleID = ""

    private var runningAppsForIMEExclusion: [NSRunningApplication] {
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
            SettingsErrorBannerSection(appState: appState)

            Section("Live Cursor Draft & VoiceMoreIME") {
                Toggle("Live Type Draft & Polish in Place", isOn: Binding(
                    get: { appState.settings.enableLiveCursorDraft },
                    set: { val in appState.updateSettings { $0.enableLiveCursorDraft = val } }
                ))

                HStack {
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Companion Input Method (VoiceMoreIME)")
                            .font(.body)
                        Text(imeStatusDescription)
                            .font(.caption)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    if appState.imeStatus.isReady {
                        Text("Enabled")
                            .font(.caption.weight(.semibold))
                            .foregroundStyle(.green)
                    } else {
                        Button(appState.imeStatus == .notInstalled ? String(localized: "Install & Enable") : String(localized: "Enable in Settings")) {
                            appState.installAndEnableIME()
                        }
                        .controlSize(.small)
                    }
                }
            }

            Section("Skip IME Live Draft in Apps") {
                VStack(alignment: .leading, spacing: 10) {
                    Text("Use clipboard paste (⌘V) directly instead of switching to VoiceMoreIME. Terminals, launchers, and floating overlays are already skipped automatically.")
                        .font(.caption)
                        .foregroundStyle(.secondary)

                    HStack(alignment: .center, spacing: 8) {
                        FormDropdownMenuButton(
                            title: String(localized: "Pick from Running Apps"),
                            items: runningAppsForIMEExclusion.compactMap { app in
                                guard let bid = app.bundleIdentifier else { return nil }
                                return FormDropdownMenuItem(
                                    title: app.localizedName ?? bid,
                                    icon: app.icon
                                ) {
                                    appState.addIMEExcludedApp(bundleID: bid)
                                }
                            }
                        )

                        TextField(
                            "",
                            text: $newIMEExcludedBundleID,
                            prompt: Text("Bundle ID or prefix (e.g. com.jetbrains.*)")
                        )
                        .labelsHidden()
                        .textFieldStyle(.roundedBorder)
                        .onSubmit {
                            addCustomIMEExcludedBundleID()
                        }

                        Button("Add") {
                            addCustomIMEExcludedBundleID()
                        }
                        .disabled(newIMEExcludedBundleID.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    }

                    if !appState.settings.imeExcludedBundleIDs.isEmpty {
                        VStack(spacing: 4) {
                            ForEach(appState.settings.imeExcludedBundleIDs, id: \.self) { bundleID in
                                HStack(spacing: 8) {
                                    if let icon = appIconForBundleID(bundleID) {
                                        Image(nsImage: icon)
                                            .resizable()
                                            .interpolation(.high)
                                            .scaledToFit()
                                            .frame(width: 20, height: 20)
                                    } else {
                                        Image(systemName: bundleID.hasSuffix("*") ? "square.stack.3d.up" : "app.dashed")
                                            .font(.system(size: 14, weight: .medium))
                                            .foregroundStyle(.secondary)
                                            .frame(width: 20, height: 20)
                                    }

                                    VStack(alignment: .leading, spacing: 1) {
                                        if let appName = displayNameForBundleID(bundleID), appName != bundleID {
                                            Text(verbatim: appName)
                                                .font(.caption.weight(.medium))
                                            Text(verbatim: bundleID)
                                                .font(.caption2)
                                                .foregroundStyle(.secondary)
                                        } else {
                                            Text(verbatim: bundleID)
                                                .font(.caption.weight(.medium))
                                        }
                                    }
                                    Spacer()
                                    Button(role: .destructive) {
                                        appState.removeIMEExcludedApp(bundleID: bundleID)
                                    } label: {
                                        Image(systemName: "trash")
                                    }
                                    .buttonStyle(.borderless)
                                }
                                .padding(.vertical, 5)
                                .padding(.horizontal, 8)
                                .background(.quaternary.opacity(0.4), in: RoundedRectangle(cornerRadius: 6))
                            }
                        }
                    }
                }
            }

            Section("Dictation Behavior") {
                Toggle("Live Streaming via SileroVAD (Long Speech)", isOn: Binding(
                    get: { appState.settings.enableStreamingVAD },
                    set: { val in appState.updateSettings { $0.enableStreamingVAD = val } }
                ))
                Toggle("Enable Selection Voice Edit", isOn: Binding(
                    get: { appState.settings.enableSelectionEdit },
                    set: { val in appState.updateSettings { $0.enableSelectionEdit = val } }
                ))
            }
        }
        .formStyle(.grouped)
        .navigationTitle("Input & Injection")
    }

    private func addCustomIMEExcludedBundleID() {
        let clean = newIMEExcludedBundleID.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !clean.isEmpty else { return }
        appState.addIMEExcludedApp(bundleID: clean)
        newIMEExcludedBundleID = ""
    }

    private func displayNameForBundleID(_ bundleID: String) -> String? {
        guard !bundleID.hasSuffix("*") else { return nil }
        if let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first,
           let name = running.localizedName, !name.isEmpty {
            return name
        }
        if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID) {
            return FileManager.default.displayName(atPath: url.path)
                .replacingOccurrences(of: ".app", with: "")
        }
        return nil
    }

    private func appIconForBundleID(_ bundleID: String) -> NSImage? {
        guard !bundleID.hasSuffix("*") else { return nil }
        if let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).first,
           let icon = running.icon {
            return icon
        }
        if let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundleID) {
            return NSWorkspace.shared.icon(forFile: url.path)
        }
        return nil
    }

    private var imeStatusDescription: String {
        switch appState.imeStatus {
        case .enabled:
            String(localized: "Auto-switches on trigger hold for underlined live draft, then restores your previous input source.")
        case .installedDisabled:
            String(localized: "Installed in ~/Library/Input Methods. Enable \"Voice More\" in System Settings → Keyboard → Input Sources.")
        case .notInstalled:
            String(localized: "Not installed yet. Install to enable zero-backspace underlined dictation.")
        }
    }
}

private struct ModelsSettingsTabView: View {
    let appState: AppState
    @State private var showClearUnusedAlert = false
    @State private var modelPendingDeletion: CachedModelInfo?

    private var unusedManagedModels: [CachedModelInfo] {
        let active = appState.configuredModelIDs
        return appState.cachedModels.filter { $0.isVoiceMoreManaged && !active.contains($0.id) }
    }

    private var unusedManagedBytes: Int64 {
        unusedManagedModels.reduce(0) { $0 + $1.sizeBytes }
    }

    private var omlxASRCandidates: [String] {
        var ids = appState.omlxAvailableModels.filter(\.isASR).map(\.id)
        let current = appState.settings.omlxASRModelID.trimmingCharacters(in: .whitespacesAndNewlines)
        if !current.isEmpty && !ids.contains(current) {
            ids.insert(current, at: 0)
        }
        return ids
    }

    private var omlxLLMCandidates: [String] {
        var ids = appState.omlxAvailableModels.filter(\.isChatLLM).map(\.id)
        let current = appState.settings.omlxLLMModelID.trimmingCharacters(in: .whitespacesAndNewlines)
        if !current.isEmpty && !ids.contains(current) {
            ids.insert(current, at: 0)
        }
        return ids
    }

    var body: some View {
        Form {
            SettingsErrorBannerSection(appState: appState)

            Section("Local oMLX Server") {
                HStack(spacing: 10) {
                    TextField("Server URL", text: Binding(
                        get: { appState.settings.omlxBaseURL },
                        set: { url in appState.updateSettings { $0.omlxBaseURL = url } }
                    ), prompt: Text("http://127.0.0.1:8000"))

                    Circle()
                        .fill(appState.omlxConnected ? Color.green : Color.orange)
                        .frame(width: 8, height: 8)
                    Text(appState.omlxConnected ? String(localized: "Connected") : String(localized: "Offline"))
                        .font(.caption)
                        .foregroundStyle(.secondary)

                    Button(String(localized: "Refresh")) {
                        appState.refreshOMLXModels()
                    }
                    .controlSize(.small)
                    .disabled(appState.isCheckingOMLX)
                }
            }

            Section("Speech Recognition (ASR)") {
                Picker("Backend", selection: Binding(
                    get: { appState.settings.asrBackend },
                    set: { backend in appState.updateSettings { $0.asrBackend = backend } }
                )) {
                    ForEach(InferenceBackend.allCases) { backend in
                        Text(backend.displayName).tag(backend)
                    }
                }
                .pickerStyle(.segmented)

                if appState.settings.asrBackend == .omlx {
                    let asrCandidates = omlxASRCandidates
                    if !asrCandidates.isEmpty {
                        Picker("oMLX Model", selection: Binding(
                            get: { appState.settings.omlxASRModelID },
                            set: { id in appState.updateSettings { $0.omlxASRModelID = id } }
                        )) {
                            ForEach(asrCandidates, id: \.self) { modelID in
                                Text(verbatim: modelID).tag(modelID)
                            }
                        }
                    }
                    TextField("oMLX Model ID", text: Binding(
                        get: { appState.settings.omlxASRModelID },
                        set: { id in appState.updateSettings { $0.omlxASRModelID = id } }
                    ))
                } else {
                    Picker("Preset", selection: Binding(
                        get: { appState.settings.asrModelID },
                        set: { id in appState.updateSettings { $0.asrModelID = id } }
                    )) {
                        ForEach(ModelCatalog.asrPresets) { preset in
                            Text(verbatim: "\(preset.displayName) — \(preset.subtitle)").tag(preset.id)
                        }
                    }
                    TextField("Hugging Face Model ID", text: Binding(
                        get: { appState.settings.asrModelID },
                        set: { id in appState.updateSettings { $0.asrModelID = id } }
                    ))
                }
                TextField("Force Language", text: Binding(
                    get: { appState.settings.forcedLanguage },
                    set: { lang in appState.updateSettings { $0.forcedLanguage = lang } }
                ), prompt: Text("Auto ZH/EN"))
            }

            Section("AI Polish LLM") {
                Toggle("Enable AI Polish & Rewrite", isOn: Binding(
                    get: { appState.settings.enableLLMRewrite },
                    set: { val in appState.updateSettings { $0.enableLLMRewrite = val } }
                ))
                Picker("Backend", selection: Binding(
                    get: { appState.settings.llmBackend },
                    set: { backend in appState.updateSettings { $0.llmBackend = backend } }
                )) {
                    ForEach(InferenceBackend.allCases) { backend in
                        Text(backend.displayName).tag(backend)
                    }
                }
                .pickerStyle(.segmented)

                if appState.settings.llmBackend == .omlx {
                    let llmCandidates = omlxLLMCandidates
                    if !llmCandidates.isEmpty {
                        Picker("oMLX Model", selection: Binding(
                            get: { appState.settings.omlxLLMModelID },
                            set: { id in appState.updateSettings { $0.omlxLLMModelID = id } }
                        )) {
                            ForEach(llmCandidates, id: \.self) { modelID in
                                Text(verbatim: modelID).tag(modelID)
                            }
                        }
                    }
                    TextField("oMLX Model ID", text: Binding(
                        get: { appState.settings.omlxLLMModelID },
                        set: { id in appState.updateSettings { $0.omlxLLMModelID = id } }
                    ))
                } else {
                    Picker("Preset", selection: Binding(
                        get: { appState.settings.llmModelID },
                        set: { id in appState.updateSettings { $0.llmModelID = id } }
                    )) {
                        ForEach(ModelCatalog.llmPresets) { preset in
                            Text(verbatim: "\(preset.displayName) — \(preset.subtitle)").tag(preset.id)
                        }
                    }
                    TextField("Hugging Face Model ID", text: Binding(
                        get: { appState.settings.llmModelID },
                        set: { id in appState.updateSettings { $0.llmModelID = id } }
                    ))
                }
                TextField("Global Style Preference", text: Binding(
                    get: { appState.settings.customGlobalInstruction },
                    set: { txt in appState.updateSettings { $0.customGlobalInstruction = txt } }
                ), prompt: Text("Optional (e.g. Concise & direct)"))
            }

            Section("Loading & Cache") {
                Toggle("Preload Models on Launch", isOn: Binding(
                    get: { appState.settings.enableAutoPreload },
                    set: { val in appState.updateSettings { $0.enableAutoPreload = val } }
                ))

                HStack {
                    let totalText = ByteCountFormatter.string(
                        fromByteCount: appState.totalCachedModelBytes,
                        countStyle: .file
                    )
                    Text("Total Cached Size: \(totalText)")
                        .font(.subheadline.weight(.medium))
                    Spacer()
                    Button("Refresh") {
                        appState.refreshModelCache()
                    }
                    .controlSize(.small)
                    .disabled(appState.isScanningCache)

                    Button("Clear Unused", role: .destructive) {
                        showClearUnusedAlert = true
                    }
                    .controlSize(.small)
                    .disabled(unusedManagedModels.isEmpty || appState.isModelCacheMutationBlocked)
                }

                if appState.cachedModels.isEmpty {
                    Text(appState.isScanningCache ? String(localized: "Scanning model cache…") : String(localized: "No cached MLX models found on disk."))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                } else {
                    ForEach(appState.cachedModels) { model in
                        HStack(spacing: 10) {
                            VStack(alignment: .leading, spacing: 2) {
                                HStack(spacing: 6) {
                                    Text(model.id)
                                        .font(.subheadline.weight(.medium))
                                        .lineLimit(1)
                                    if appState.configuredModelIDs.contains(model.id) {
                                        Text("In Use")
                                            .font(.caption2.weight(.semibold))
                                            .padding(.horizontal, 6)
                                            .padding(.vertical, 1)
                                            .background(.blue.opacity(0.14), in: Capsule())
                                            .foregroundStyle(.blue)
                                    } else if !model.isVoiceMoreManaged {
                                        Text("External HF Cache")
                                            .font(.caption2.weight(.medium))
                                            .padding(.horizontal, 6)
                                            .padding(.vertical, 1)
                                            .background(.secondary.opacity(0.14), in: Capsule())
                                            .foregroundStyle(.secondary)
                                    }
                                }
                                Text(model.formattedSize)
                                    .font(.caption)
                                    .foregroundStyle(.secondary)
                            }
                            Spacer()
                            Button(role: .destructive) {
                                modelPendingDeletion = model
                            } label: {
                                Image(systemName: "trash")
                            }
                            .buttonStyle(.borderless)
                            .disabled(appState.isModelCacheMutationBlocked)
                            .help("Delete cached model files")
                        }
                    }
                }

                Text("Clear Unused only removes unused Voice More models and never touches other Hugging Face caches.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .navigationTitle("AI Models")
        .alert("Clear Unused Voice More Models?", isPresented: $showClearUnusedAlert) {
            Button("Cancel", role: .cancel) {}
            Button("Clear Unused", role: .destructive) {
                Task { await appState.clearUnusedModelCache() }
            }
        } message: {
            let sizeText = ByteCountFormatter.string(fromByteCount: unusedManagedBytes, countStyle: .file)
            Text("Delete \(unusedManagedModels.count) unused Voice More model(s) (\(sizeText))? Other Hugging Face models on disk will not be affected.")
        }
        .alert(
            "Delete Cached Model?",
            isPresented: Binding(
                get: { modelPendingDeletion != nil },
                set: { if !$0 { modelPendingDeletion = nil } }
            ),
            presenting: modelPendingDeletion
        ) { model in
            Button("Cancel", role: .cancel) {
                modelPendingDeletion = nil
            }
            Button("Delete", role: .destructive) {
                modelPendingDeletion = nil
                Task { await appState.deleteCachedModel(model) }
            }
        } message: { model in
            Text("Permanently remove \(model.id) (\(model.formattedSize)) from local disk cache?")
        }
        .onAppear {
            appState.refreshModelCache()
            appState.refreshOMLXModels()
        }
    }
}

private struct FormDropdownMenuItem {
    let title: String
    var icon: NSImage? = nil
    let action: @MainActor () -> Void
}

/// Native bordered dropdown button that avoids macOS grouped-Form Menu indentation and style overrides.
private struct FormDropdownMenuButton: View {
    let title: String
    let items: [FormDropdownMenuItem]
    @State private var anchorView: NSView?

    var body: some View {
        Button {
            presentMenu()
        } label: {
            HStack(spacing: 4) {
                Text(title)
                Image(systemName: "chevron.down")
                    .font(.caption2.weight(.semibold))
                    .foregroundStyle(.secondary)
            }
        }
        .fixedSize()
        .disabled(items.isEmpty)
        .background(MenuAnchorRepresentable { view in
            anchorView = view
        })
    }

    private func presentMenu() {
        guard let anchorView, !items.isEmpty else { return }
        let menu = NSMenu()
        let coordinator = MenuActionCoordinator(actions: items.map(\.action))
        for (idx, item) in items.enumerated() {
            let menuItem = NSMenuItem(
                title: item.title,
                action: #selector(MenuActionCoordinator.invoke(_:)),
                keyEquivalent: ""
            )
            menuItem.tag = idx
            menuItem.target = coordinator
            if let icon = item.icon?.copy() as? NSImage {
                icon.size = NSSize(width: 16, height: 16)
                menuItem.image = icon
            }
            menu.addItem(menuItem)
        }
        let origin = NSPoint(x: 0, y: anchorView.isFlipped ? anchorView.bounds.height + 4 : -4)
        withExtendedLifetime(coordinator) {
            _ = menu.popUp(positioning: nil, at: origin, in: anchorView)
        }
    }
}

@MainActor
private final class MenuActionCoordinator: NSObject {
    private let actions: [@MainActor () -> Void]

    init(actions: [@MainActor () -> Void]) {
        self.actions = actions
    }

    @objc func invoke(_ sender: NSMenuItem) {
        guard sender.tag >= 0, sender.tag < actions.count else { return }
        actions[sender.tag]()
    }
}

private struct MenuAnchorRepresentable: NSViewRepresentable {
    let onResolve: (NSView) -> Void

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        DispatchQueue.main.async { onResolve(view) }
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        DispatchQueue.main.async { onResolve(nsView) }
    }
}

private struct MicLevelMeterBar: View {
    let level: Float

    var body: some View {
        GeometryReader { geo in
            let clamped = CGFloat(min(max(level, 0), 1))
            ZStack(alignment: .leading) {
                Capsule()
                    .fill(.quaternary)
                Capsule()
                    .fill(barColor(for: clamped))
                    .frame(width: max(clamped > 0.01 ? 6 : 0, geo.size.width * clamped))
                    .animation(.easeOut(duration: 0.07), value: level)
            }
        }
    }

    private func barColor(for level: CGFloat) -> Color {
        if level > 0.85 { return .orange }
        if level > 0.05 { return .blue }
        return .secondary
    }
}

private struct FlowShortcutChips: View {
    let bindings: [ShortcutBinding]
    let canDeleteLast: Bool
    let onDelete: (UUID) -> Void

    var body: some View {
        if bindings.isEmpty {
            Text("No shortcuts configured")
                .font(.caption)
                .foregroundStyle(.secondary)
        } else {
            HStack(spacing: 8) {
                ForEach(bindings) { binding in
                    HStack(spacing: 5) {
                        Text(binding.displayName)
                            .font(.caption.weight(.semibold))
                        if canDeleteLast || bindings.count > 1 {
                            Button {
                                onDelete(binding.id)
                            } label: {
                                Image(systemName: "xmark.circle.fill")
                                    .font(.caption2)
                                    .foregroundStyle(.secondary)
                            }
                            .buttonStyle(.plain)
                        }
                    }
                    .padding(.horizontal, 9)
                    .padding(.vertical, 4)
                    .background(.quaternary.opacity(0.6), in: Capsule())
                }
            }
        }
    }
}

private struct OverviewStatTile: View {
    let title: LocalizedStringKey
    let value: String
    let subtitle: String
    let symbol: String
    let tint: Color

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 6) {
                Image(systemName: symbol)
                    .font(.caption)
                    .foregroundStyle(tint)
                Text(title)
                    .font(.caption)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
            Text(value)
                .font(.title2.weight(.bold))
                .lineLimit(1)
            Text(subtitle)
                .font(.caption2)
                .foregroundStyle(.secondary)
                .lineLimit(1)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(12)
        .background(.quaternary.opacity(0.32), in: RoundedRectangle(cornerRadius: 12))
    }
}
