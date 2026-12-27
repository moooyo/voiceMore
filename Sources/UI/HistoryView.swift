import AppKit
import SwiftUI
import UniformTypeIdentifiers

private enum HistoryDetailViewMode: String, CaseIterable, Identifiable {
    case final
    case diff
    case raw

    var id: String { rawValue }

    var label: String {
        switch self {
        case .final: String(localized: "Final")
        case .diff: String(localized: "Compare")
        case .raw: String(localized: "history.view.spoken", defaultValue: "Spoken")
        }
    }
}

private struct HistoryDiffCacheKey: Hashable {
    let recordID: Int64
    let rawTranscript: String
    let finalText: String
}

private struct HistoryDetailTaskID: Equatable {
    let recordID: Int64
    let audioFile: String
    let rawTranscript: String
    let finalText: String
}

/// Isolated playback footer so 20 Hz `audioPlayback.progress` ticks only re-render this bar
/// instead of re-evaluating the entire `HistoryView`.
private struct HistoryPlaybackFooterView: View {
    let record: DictationRecord
    let audioURL: URL
    let waveformBars: [CGFloat]
    let audioPlayback: AudioPlaybackController

    var body: some View {
        let isPlaying = audioPlayback.playingRecordID == record.id
        let progress = isPlaying ? audioPlayback.progress : 0
        let durText = String(format: "%.1f", max(0.1, record.audioDurationSeconds))

        VStack(alignment: .leading, spacing: 8) {
            GroupedCard {
                HStack(spacing: 12) {
                    Button {
                        audioPlayback.togglePlay(recordID: record.id, url: audioURL)
                    } label: {
                        Image(systemName: isPlaying ? "stop.fill" : "play.fill")
                            .font(.system(size: 13, weight: .semibold))
                            .foregroundStyle(.white)
                            .frame(width: 34, height: 34)
                            .background(Color.accentColor, in: Circle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(isPlaying ? String(localized: "Stop") : String(localized: "Play recording"))
                    .help(isPlaying ? String(localized: "Stop") : String(localized: "Play recording"))

                    HStack(spacing: 3) {
                        ForEach(Array(waveformBars.enumerated()), id: \.offset) { idx, level in
                            let fraction = Double(idx) / Double(max(waveformBars.count, 1))
                            let isPlayed = isPlaying && fraction <= progress
                            Capsule()
                                .fill(isPlayed ? Color.accentColor : Color.primary.opacity(0.30))
                                .frame(maxWidth: .infinity)
                                .frame(height: max(4, level * 26))
                        }
                    }
                    .frame(height: 28)
                    .accessibilityHidden(true)

                    Text(String(localized: "\(durText) s"))
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .monospacedDigit()
                }
                .padding(.vertical, 10)
                .padding(.leading, 10)
                .padding(.trailing, 14)
            }

            if !record.isUnrecognized {
                HStack(spacing: 14) {
                    if record.asrMs > 0 {
                        let asrSec = String(format: "%.2f", Double(record.asrMs) / 1000.0)
                        Text(String(localized: "Transcribed in \(asrSec) s"))
                    }
                    if record.llmMs > 0 {
                        let llmSec = String(format: "%.2f", Double(record.llmMs) / 1000.0)
                        Text(String(localized: "Polished in \(llmSec) s"))
                    }
                }
                .font(.callout)
                .foregroundStyle(.secondary)
                .monospacedDigit()
                .padding(.horizontal, 4)
            }
        }
    }
}

struct HistoryView: View {
    @Environment(\.colorScheme) private var colorScheme
    @Bindable var appState: AppState

    @State private var detailViewMode: HistoryDetailViewMode = .final
    @State private var showClearAllAlert = false
    @State private var waveformCache: [Int64: [CGFloat]] = [:]
    @State private var diffCache: [HistoryDiffCacheKey: [DiffPiece]] = [:]
    @State private var resolvedAudioURLCache: [Int64: URL?] = [:]
    @FocusState private var isListFocused: Bool

    private func computeFilteredRecords() -> [DictationRecord] {
        let q = appState.historySearchText.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return appState.visibleHistoryRecords.filter { rec in
            switch appState.historyModeFilter {
            case .all: break
            case .dictation: if rec.mode != .dictation { return false }
            case .translation: if rec.mode != .translation { return false }
            case .selectionEdit: if rec.mode != .selectionEdit { return false }
            }
            guard !q.isEmpty else { return true }
            return rec.finalText.lowercased().contains(q)
                || rec.rawTranscript.lowercased().contains(q)
                || rec.appName.lowercased().contains(q)
        }
    }

    private func resolveSelectedRecord(in records: [DictationRecord]) -> DictationRecord? {
        if let id = appState.selectedHistoryID,
           let match = records.first(where: { $0.id == id }) {
            return match
        }
        return records.first
    }

    private func buildGroupedSections(
        from records: [DictationRecord]
    ) -> [(key: Date, title: String, records: [DictationRecord])] {
        let cal = Calendar.current
        let currentYear = cal.component(.year, from: Date())
        var groups: [(key: Date, title: String, records: [DictationRecord])] = []
        var indexByDay: [Date: Int] = [:]

        for rec in records {
            let day = cal.startOfDay(for: rec.createdAt)
            if let idx = indexByDay[day] {
                groups[idx].records.append(rec)
            } else {
                let title: String
                if cal.isDateInToday(day) {
                    title = String(localized: "Today")
                } else if cal.isDateInYesterday(day) {
                    title = String(localized: "Yesterday")
                } else if cal.component(.year, from: day) == currentYear {
                    title = day.formatted(.dateTime.month().day())
                } else {
                    title = day.formatted(.dateTime.year().month().day())
                }
                indexByDay[day] = groups.count
                groups.append((key: day, title: title, records: [rec]))
            }
        }
        return groups
    }

    private func cachedAudioURL(for rec: DictationRecord) -> URL? {
        guard !rec.audioFile.isEmpty else { return nil }
        if let cached = resolvedAudioURLCache[rec.id] {
            if let url = cached, url.lastPathComponent != rec.audioFile {
                return appState.audioURL(for: rec)
            }
            return cached
        }
        return appState.audioURL(for: rec)
    }

    var body: some View {
        let records = computeFilteredRecords()
        let currentSelection = resolveSelectedRecord(in: records)
        let sections = buildGroupedSections(from: records)
        let selectedAudioURL = currentSelection.flatMap { cachedAudioURL(for: $0) }
        let noText = currentSelection == nil || (currentSelection?.isUnrecognized == true)
        let isRetryBusy = appState.retryingHistoryID != nil || appState.phase.isBusy

        Group {
            if appState.visibleHistoryRecords.isEmpty {
                emptyHistoryView
            } else {
                HStack(spacing: 0) {
                    historyListColumn(
                        records: records,
                        sections: sections,
                        currentSelection: currentSelection
                    )
                    .frame(width: 288)

                    Divider()

                    historyDetailColumn(
                        record: currentSelection,
                        audioURL: selectedAudioURL
                    )
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }
        }
        .navigationTitle(DashboardTab.history.title)
        .searchable(text: $appState.historySearchText, placement: .toolbar, prompt: Text("Search"))
        .toolbar {
            ToolbarItem(id: "history.mode", placement: .principal) {
                Picker("Mode", selection: $appState.historyModeFilter) {
                    ForEach(HistoryModeFilter.allCases) { filter in
                        Text(filter.title).tag(filter)
                    }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .fixedSize()
            }

            ToolbarItem(id: "history.incognito", placement: .primaryAction) {
                Button {
                    appState.updateSettings { $0.incognitoMode.toggle() }
                } label: {
                    Image(systemName: "eye.slash")
                        .foregroundStyle(appState.settings.incognitoMode ? Color.accentColor : Color.primary)
                }
                .help(String(localized: "Incognito"))
                .accessibilityLabel(String(localized: "Incognito"))
            }

            ToolbarSpacer(.fixed, placement: .primaryAction)

            ToolbarItemGroup(placement: .primaryAction) {
                Button {
                    copyRecord(currentSelection)
                } label: {
                    Image(systemName: "doc.on.doc")
                }
                .disabled(noText)
                .help(String(localized: "Copy"))
                .accessibilityLabel(String(localized: "Copy"))

                Menu {
                    Button("Polish Again") {
                        if let rec = currentSelection {
                            Task {
                                await appState.retryHistoryRecord(rec, reTranscribeAudio: false)
                            }
                        }
                    }
                    .disabled(noText || isRetryBusy)

                    Button("Transcribe Again from Recording") {
                        if let rec = currentSelection {
                            Task {
                                await appState.retryHistoryRecord(rec, reTranscribeAudio: true)
                            }
                        }
                    }
                    .disabled(currentSelection == nil || selectedAudioURL == nil || isRetryBusy)
                } label: {
                    Image(systemName: "arrow.clockwise")
                }
                .menuIndicator(.hidden)
                .disabled(currentSelection == nil || (noText && selectedAudioURL == nil) || isRetryBusy)
                .help(String(localized: "Process Again"))
                .accessibilityLabel(String(localized: "Process Again"))

                Menu {
                    Button("Export Recording…") {
                        if let url = selectedAudioURL {
                            exportAudioFile(from: url)
                        }
                    }
                    .disabled(selectedAudioURL == nil)

                    Button("Delete", role: .destructive) {
                        if let rec = currentSelection {
                            deleteWithNextSelection(rec, in: records)
                        }
                    }
                    .disabled(currentSelection == nil)

                    Divider()

                    Button("Clear All…", role: .destructive) {
                        showClearAllAlert = true
                    }
                    .disabled(appState.visibleHistoryRecords.isEmpty)
                } label: {
                    Image(systemName: "ellipsis")
                }
                .menuIndicator(.hidden)
                .help(String(localized: "More"))
                .accessibilityLabel(String(localized: "More"))
            }
        }
        .alert("Clear all history?", isPresented: $showClearAllAlert) {
            Button("Cancel", role: .cancel) {}
            Button("Clear", role: .destructive) {
                resolvedAudioURLCache.removeAll()
                waveformCache.removeAll()
                diffCache.removeAll()
                appState.clearHistory()
            }
        } message: {
            Text("Text and recordings will be deleted, and your stats and writing habits reset. This can’t be undone.")
        }
        .onChange(of: appState.audioArchiveBytes) { _, _ in
            resolvedAudioURLCache.removeAll()
        }
        .onDisappear {
            appState.audioPlayback.stop()
        }
    }

    // MARK: - Empty State

    private var emptyHistoryView: some View {
        VStack(spacing: 8) {
            Image(systemName: "clock")
                .font(.system(size: 38, weight: .ultraLight))
                .foregroundStyle(.tertiary)
                .padding(.bottom, 4)

            Text("No history yet")
                .font(.system(size: 15, weight: .semibold))

            Text(emptyHint)
                .font(.body)
                .foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var emptyHint: String {
        if appState.settings.incognitoMode {
            return String(localized: "Incognito is on. New dictations won’t be saved")
        }
        let key = appState.settings.dictationShortcuts.first?.compactDisplayName ?? "fn"
        return String(localized: "Hold \(key) and speak. Every dictation shows up here")
    }

    // MARK: - Left List Column

    private func historyListColumn(
        records: [DictationRecord],
        sections: [(key: Date, title: String, records: [DictationRecord])],
        currentSelection: DictationRecord?
    ) -> some View {
        ScrollViewReader { proxy in
            ScrollView {
                LazyVStack(alignment: .leading, spacing: 2) {
                    if appState.settings.incognitoMode {
                        Text("Incognito is on. New dictations won’t be saved")
                            .font(.callout)
                            .foregroundStyle(Color("StatusOrangeText"))
                            .padding(.horizontal, 10)
                            .padding(.top, 6)
                            .padding(.bottom, 6)
                    }

                    if records.isEmpty {
                        Text("No matches")
                            .font(.body)
                            .foregroundStyle(.secondary)
                            .frame(maxWidth: .infinity)
                            .padding(.top, 64)
                    } else {
                        ForEach(sections, id: \.key) { section in
                            Text(section.title)
                                .font(.callout.weight(.semibold))
                                .foregroundStyle(.secondary)
                                .padding(.horizontal, 10)
                                .padding(.top, 10)
                                .padding(.bottom, 4)

                            ForEach(section.records) { rec in
                                historyRow(
                                    rec,
                                    isSelected: currentSelection?.id == rec.id,
                                    allRecords: records
                                )
                            }
                        }
                    }
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 8)
            }
            .scrollEdgeEffectStyle(.soft, for: .top)
            .focusable()
            .focusEffectDisabled()
            .focused($isListFocused)
            .onKeyPress(.upArrow) {
                moveSelection(delta: -1, in: records, currentSelection: currentSelection)
                return .handled
            }
            .onKeyPress(.downArrow) {
                moveSelection(delta: 1, in: records, currentSelection: currentSelection)
                return .handled
            }
            .onDeleteCommand {
                if let rec = currentSelection {
                    deleteWithNextSelection(rec, in: records)
                }
            }
            .onChange(of: appState.selectedHistoryID) { _, newID in
                if let newID {
                    proxy.scrollTo(newID)
                }
            }
        }
    }

    private func historyRow(
        _ rec: DictationRecord,
        isSelected: Bool,
        allRecords: [DictationRecord]
    ) -> some View {
        let previewText: String = rec.isUnrecognized
            ? String(localized: "Not transcribed yet. Recording kept")
            : rec.finalText.replacingOccurrences(of: "\n", with: " ")
        let hasRecording: Bool = !rec.audioFile.isEmpty && (resolvedAudioURLCache[rec.id].map { $0 != nil } ?? true)

        return Button {
            appState.audioPlayback.stop()
            appState.selectedHistoryID = rec.id
            isListFocused = true
        } label: {
            HStack(alignment: .top, spacing: 10) {
                AppIconBadge(bundleID: rec.bundleID, appName: rec.appName, size: 28)
                    .padding(.top, 2)

                VStack(alignment: .leading, spacing: 3) {
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text(rec.appName.isEmpty ? "Voice More" : rec.appName)
                            .font(.body.weight(.semibold))
                            .foregroundStyle(.primary)
                            .lineLimit(1)

                        Spacer(minLength: 4)

                        if let badge = modeShortBadge(for: rec) {
                            Text(badge)
                                .font(.callout)
                                .foregroundStyle(.secondary)
                        }

                        Text(formatTime(rec.createdAt))
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .monospacedDigit()
                    }

                    Text(previewText)
                        .font(.body)
                        .foregroundStyle(.secondary)
                        .lineLimit(2)
                        .multilineTextAlignment(.leading)
                }
            }
            .padding(.horizontal, 10)
            .padding(.vertical, 9)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(
                RoundedRectangle(cornerRadius: 10, style: .continuous)
                    .fill(isSelected ? selectionFillColor : Color.clear)
            )
            .contentShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        }
        .buttonStyle(.plain)
        .contextMenu {
            if !rec.isUnrecognized {
                Button("Copy") {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(rec.finalText, forType: .string)
                    appState.showToast(String(localized: "Copied"))
                }
                Button("Polish Again") {
                    Task { await appState.retryHistoryRecord(rec, reTranscribeAudio: false) }
                }
            }
            if hasRecording {
                Button("Transcribe Again from Recording") {
                    Task { await appState.retryHistoryRecord(rec, reTranscribeAudio: true) }
                }
                Button("Export Recording…") {
                    if let url = appState.audioURL(for: rec) {
                        resolvedAudioURLCache.updateValue(url, forKey: rec.id)
                        exportAudioFile(from: url)
                    } else {
                        resolvedAudioURLCache.updateValue(nil, forKey: rec.id)
                        appState.showToast(String(localized: "Couldn’t export recording"))
                    }
                }
            }
            Divider()
            Button("Delete", role: .destructive) {
                deleteWithNextSelection(rec, in: allRecords)
            }
        }
    }

    private var selectionFillColor: Color {
        colorScheme == .dark ? Color.white.opacity(0.12) : Color.black.opacity(0.085)
    }

    // MARK: - Right Detail Column

    @ViewBuilder
    private func historyDetailColumn(record rec: DictationRecord?, audioURL: URL?) -> some View {
        if let rec {
            let availableModes = availableViewModes(for: rec)
            let activeMode: HistoryDetailViewMode = availableModes.contains(detailViewMode) ? detailViewMode : .final

            VStack(spacing: 0) {
                ScrollView {
                    VStack(alignment: .leading, spacing: 18) {
                        detailHeader(
                            for: rec,
                            availableModes: availableModes,
                            activeMode: activeMode
                        )

                        if rec.isUnrecognized {
                            unrecognizedCard(for: rec)
                        } else if rec.mode == .selectionEdit {
                            selectionEditDetail(for: rec)
                        } else {
                            transcriptBody(for: rec, effectiveMode: activeMode)
                        }
                    }
                    .padding(.horizontal, 28)
                    .padding(.vertical, 20)
                }
                .scrollEdgeEffectStyle(.soft, for: .top)

                if let audioURL {
                    let bars = waveformCache[rec.id]
                        ?? AudioArchiveStore.fallbackWaveformBars(seed: Int(rec.id), barCount: 48)
                    HistoryPlaybackFooterView(
                        record: rec,
                        audioURL: audioURL,
                        waveformBars: bars,
                        audioPlayback: appState.audioPlayback
                    )
                    .padding(.horizontal, 20)
                    .padding(.bottom, 18)
                }
            }
            .task(id: HistoryDetailTaskID(
                recordID: rec.id,
                audioFile: rec.audioFile,
                rawTranscript: rec.rawTranscript,
                finalText: rec.finalText
            )) {
                let resolvedURL: URL?
                if !rec.audioFile.isEmpty {
                    let url = appState.audioURL(for: rec)
                    resolvedAudioURLCache.updateValue(url, forKey: rec.id)
                    resolvedURL = url
                } else {
                    resolvedAudioURLCache.updateValue(nil, forKey: rec.id)
                    resolvedURL = nil
                }

                let diffKey = HistoryDiffCacheKey(
                    recordID: rec.id,
                    rawTranscript: rec.rawTranscript,
                    finalText: rec.finalText
                )
                if diffCache[diffKey] == nil,
                   rec.mode == .dictation,
                   !rec.rawTranscript.isEmpty,
                   TranscriptDiff.canCompare(raw: rec.rawTranscript, final: rec.finalText) {
                    let raw = rec.rawTranscript
                    let final = rec.finalText
                    let diffTask = Task.detached(priority: .userInitiated) {
                        TranscriptDiff.compare(raw: raw, final: final)
                    }
                    let pieces = await withTaskCancellationHandler {
                        await diffTask.value
                    } onCancel: {
                        diffTask.cancel()
                    }
                    guard !Task.isCancelled else { return }
                    diffCache[diffKey] = pieces
                }

                guard !Task.isCancelled else { return }
                if let url = resolvedURL, waveformCache[rec.id] == nil {
                    let waveformTask = Task.detached(priority: .utility) {
                        AudioArchiveStore.waveformBars(for: url, barCount: 48)
                    }
                    let bars = await withTaskCancellationHandler {
                        await waveformTask.value
                    } onCancel: {
                        waveformTask.cancel()
                    }
                    guard !Task.isCancelled else { return }
                    waveformCache[rec.id] = bars
                }
            }
        } else {
            Spacer()
        }
    }

    private func detailHeader(
        for rec: DictationRecord,
        availableModes: [HistoryDetailViewMode],
        activeMode: HistoryDetailViewMode
    ) -> some View {
        HStack(spacing: 12) {
            AppIconBadge(bundleID: rec.bundleID, appName: rec.appName, size: 36)

            VStack(alignment: .leading, spacing: 2) {
                Text(rec.appName.isEmpty ? "Voice More" : rec.appName)
                    .font(.system(size: 15, weight: .semibold))
                Text(detailMetadataSubtitle(for: rec))
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
                    .lineLimit(1)
            }

            Spacer(minLength: 8)

            if availableModes.count > 1 {
                HStack(spacing: 1) {
                    ForEach(availableModes) { mode in
                        let isSelected = activeMode == mode
                        Button {
                            detailViewMode = mode
                        } label: {
                            Text(mode.label)
                                .font(.system(size: 12.5, weight: isSelected ? .semibold : .regular))
                                .foregroundStyle(.primary)
                                .padding(.horizontal, 10)
                                .frame(height: 26)
                                .background(
                                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                                        .fill(isSelected ? (colorScheme == .dark ? Color.white.opacity(0.16) : Color.black.opacity(0.09)) : Color.clear)
                                )
                        }
                        .buttonStyle(.plain)
                    }
                }
                .background(
                    RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .fill(colorScheme == .dark ? Color.white.opacity(0.07) : Color.black.opacity(0.05))
                )
                .fixedSize()
                .accessibilityElement(children: .contain)
                .accessibilityLabel(String(localized: "View"))
            }
        }
    }

    private func availableViewModes(for rec: DictationRecord) -> [HistoryDetailViewMode] {
        guard !rec.isUnrecognized, rec.mode != .selectionEdit else { return [] }
        if rec.mode == .dictation,
           !rec.rawTranscript.isEmpty,
           TranscriptDiff.canCompare(raw: rec.rawTranscript, final: rec.finalText) {
            return [.final, .diff, .raw]
        }
        if !rec.rawTranscript.isEmpty {
            return [.final, .raw]
        }
        return []
    }

    private func unrecognizedCard(for rec: DictationRecord) -> some View {
        let isRetrying = appState.retryingHistoryID == rec.id
        let isServerOffline = !appState.omlxConnected

        return GroupedCard {
            HStack(spacing: 12) {
                Image(systemName: "exclamationmark.triangle")
                    .font(.system(size: 16, weight: .medium))
                    .foregroundStyle(Color("StatusOrangeText"))

                VStack(alignment: .leading, spacing: 2) {
                    Text("Not transcribed yet")
                        .font(.body.weight(.semibold))
                    Text(
                        isServerOffline
                            ? String(localized: "oMLX wasn’t reachable at the time. Reconnect to transcribe it.")
                            : String(localized: "oMLX wasn’t reachable at the time. The recording is still here.")
                    )
                    .font(.callout)
                    .foregroundStyle(.secondary)
                }

                Spacer()

                Button(isRetrying ? String(localized: "Transcribing…") : String(localized: "Transcribe Now")) {
                    Task {
                        await appState.retryHistoryRecord(rec, reTranscribeAudio: true)
                    }
                }
                .buttonStyle(.borderedProminent)
                .disabled(isRetrying || isServerOffline || appState.retryingHistoryID != nil)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 12)
        }
    }

    private func selectionEditDetail(for rec: DictationRecord) -> some View {
        VStack(alignment: .leading, spacing: 18) {
            if !rec.selectedText.isEmpty {
                VStack(alignment: .leading, spacing: 5) {
                    Text("Selected text")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    Text(rec.selectedText)
                        .font(.system(size: 14))
                        .foregroundStyle(.secondary)
                        .lineSpacing(4)
                        .textSelection(.enabled)
                }
            }

            if !rec.rawTranscript.isEmpty {
                VStack(alignment: .leading, spacing: 5) {
                    Text("What you asked for")
                        .font(.callout)
                        .foregroundStyle(.secondary)
                    Text(rec.rawTranscript)
                        .font(.system(size: 14))
                        .foregroundStyle(.primary)
                        .lineSpacing(4)
                        .textSelection(.enabled)
                }
            }

            VStack(alignment: .leading, spacing: 6) {
                Text("Result")
                    .font(.callout)
                    .foregroundStyle(.secondary)
                Text(rec.finalText)
                    .font(.system(size: 17))
                    .lineSpacing(6)
                    .textSelection(.enabled)
            }
        }
    }

    @ViewBuilder
    private func transcriptBody(
        for rec: DictationRecord,
        effectiveMode: HistoryDetailViewMode
    ) -> some View {
        switch effectiveMode {
        case .final:
            Text(rec.finalText)
                .font(.title3)
                .lineSpacing(6)
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)

        case .raw:
            Text(rec.rawTranscript)
                .font(.title3)
                .lineSpacing(6)
                .textSelection(.enabled)
                .frame(maxWidth: .infinity, alignment: .leading)

        case .diff:
            let diffKey = HistoryDiffCacheKey(
                recordID: rec.id,
                rawTranscript: rec.rawTranscript,
                finalText: rec.finalText
            )
            if let pieces = diffCache[diffKey] {
                Text(buildDiffAttributedString(pieces: pieces))
                    .font(.title3)
                    .lineSpacing(6)
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
            } else {
                Text(rec.finalText)
                    .font(.title3)
                    .lineSpacing(6)
                    .textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
    }

    private func buildDiffAttributedString(pieces: [DiffPiece]) -> AttributedString {
        var result = AttributedString()

        for (idx, piece) in pieces.enumerated() {
            if idx > 0 {
                switch (pieces[idx - 1], piece) {
                case (.removed, .added), (.added, .removed):
                    result.append(AttributedString("\u{200A}"))
                default:
                    break
                }
            }
            switch piece {
            case .same(let str):
                result.append(AttributedString(str))
            case .removed(let str):
                var part = AttributedString(str)
                part.foregroundColor = Color("DiffRemovedText")
                part.backgroundColor = Color("DiffRemovedFill")
                part.strikethroughStyle = .single
                result.append(part)
            case .added(let str):
                var part = AttributedString(str)
                part.foregroundColor = Color("DiffAddedText")
                part.backgroundColor = Color("DiffAddedFill")
                result.append(part)
            }
        }
        return result
    }

    // MARK: - Actions & Formatting

    private func copyRecord(_ record: DictationRecord?) {
        guard let rec = record, !rec.isUnrecognized else { return }
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(rec.finalText, forType: .string)
        appState.showToast(String(localized: "Copied"))
    }

    private func deleteWithNextSelection(_ rec: DictationRecord, in list: [DictationRecord]) {
        if let idx = list.firstIndex(where: { $0.id == rec.id }) {
            let next = list[safe: idx + 1] ?? list[safe: idx - 1]
            appState.selectedHistoryID = next?.id
        }
        appState.softDeleteHistory(id: rec.id)
    }

    private func moveSelection(
        delta: Int,
        in list: [DictationRecord],
        currentSelection: DictationRecord?
    ) {
        guard !list.isEmpty else { return }
        appState.audioPlayback.stop()
        if let current = currentSelection, let idx = list.firstIndex(where: { $0.id == current.id }) {
            let target = min(max(idx + delta, 0), list.count - 1)
            appState.selectedHistoryID = list[target].id
        } else {
            appState.selectedHistoryID = list.first?.id
        }
    }

    private func modeShortBadge(for rec: DictationRecord) -> String? {
        switch rec.mode {
        case .dictation:
            return nil
        case .selectionEdit:
            return String(localized: "Edit")
        case .translation:
            if !rec.targetLanguage.isEmpty {
                let badge = TranslationCatalog.language(forCode: rec.targetLanguage).shortBadge
                return String(localized: "To \(badge)")
            }
            return String(localized: "history.filter.translation", defaultValue: "Translation")
        }
    }

    private func detailMetadataSubtitle(for rec: DictationRecord) -> String {
        let cal = Calendar.current
        let dayPart: String
        if cal.isDateInToday(rec.createdAt) {
            dayPart = String(localized: "Today")
        } else if cal.isDateInYesterday(rec.createdAt) {
            dayPart = String(localized: "Yesterday")
        } else if cal.component(.year, from: rec.createdAt) == cal.component(.year, from: Date()) {
            dayPart = rec.createdAt.formatted(.dateTime.month().day())
        } else {
            dayPart = rec.createdAt.formatted(.dateTime.year().month().day())
        }
        let timePart = formatTime(rec.createdAt)
        let modePart: String
        switch rec.mode {
        case .dictation:
            modePart = String(localized: "history.filter.dictation", defaultValue: "Dictation")
        case .selectionEdit:
            modePart = String(localized: "Selection Edit")
        case .translation:
            if !rec.targetLanguage.isEmpty {
                let langName = TranslationCatalog.language(forCode: rec.targetLanguage).displayName
                modePart = String(localized: "Translated to \(langName)")
            } else {
                modePart = String(localized: "history.filter.translation", defaultValue: "Translation")
            }
        }
        return "\(dayPart) \(timePart) · \(modePart)"
    }

    private func formatTime(_ date: Date) -> String {
        date.formatted(.dateTime.hour(.twoDigits(amPM: .omitted)).minute(.twoDigits))
    }

    private func exportAudioFile(from sourceURL: URL) {
        let panel = NSSavePanel()
        panel.nameFieldStringValue = sourceURL.lastPathComponent
        panel.allowedContentTypes = [.mpeg4Audio]
        guard panel.runModal() == .OK, let dest = panel.url else { return }

        if dest.standardizedFileURL == sourceURL.standardizedFileURL
            || dest.resolvingSymlinksInPath().standardizedFileURL == sourceURL.resolvingSymlinksInPath().standardizedFileURL {
            return
        }

        let fm = FileManager.default
        let tempURL = dest.deletingLastPathComponent()
            .appendingPathComponent(".\(dest.lastPathComponent).\(UUID().uuidString.prefix(8)).tmp")
        do {
            try fm.copyItem(at: sourceURL, to: tempURL)
            if fm.fileExists(atPath: dest.path) {
                _ = try fm.replaceItemAt(dest, withItemAt: tempURL)
            } else {
                try fm.moveItem(at: tempURL, to: dest)
            }
            appState.showToast(String(localized: "Recording exported"))
        } catch {
            try? fm.removeItem(at: tempURL)
            appState.showToast(String(localized: "Couldn’t export recording"))
        }
    }
}

private extension Array {
    subscript(safe index: Int) -> Element? {
        indices.contains(index) ? self[index] : nil
    }
}
