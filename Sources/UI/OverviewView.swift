import AppKit
import Charts
import SwiftUI

private enum OverviewRange: Int, CaseIterable, Identifiable {
    case sevenDays = 7
    case thirtyDays = 30

    var id: Int { rawValue }

    var label: String {
        switch self {
        case .sevenDays: String(localized: "7 Days")
        case .thirtyDays: String(localized: "30 Days")
        }
    }
}

struct OverviewView: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let appState: AppState

    @State private var range: OverviewRange = .thirtyDays
    @State private var hoveredIndex: Int?
    @State private var hoveredRecentID: Int64?

    private var visibleDays: [DailyWordCount] {
        let all = appState.usageStats.dailyWords30
        if all.count >= range.rawValue {
            return Array(all.suffix(range.rawValue))
        }
        return UsageAnalytics.dailyWords(fromRows: [], days: range.rawValue)
    }

    private var rangeTotalWords: Int {
        visibleDays.reduce(0) { $0 + $1.words }
    }

    private var rangeTimeSavedSeconds: Double {
        UsageAnalytics.estimatedTimeSavedSeconds(
            words: rangeTotalWords,
            averageWPM: appState.usageStats.averageWPM
        )
    }

    private enum ActiveNotice {
        case permission(title: String, detail: String, action: () -> Void)
        case omlxOffline
        case globeKeyConflict
        case imeNotInstalled
    }

    private var activeNotice: ActiveNotice? {
        if !appState.permissions.accessibility {
            return .permission(
                title: String(localized: "Accessibility permission required"),
                detail: String(localized: "Voice More needs this to type at your cursor."),
                action: { PermissionManager.requestAccessibility() }
            )
        }
        if !appState.permissions.microphone {
            return .permission(
                title: String(localized: "Microphone permission required"),
                detail: String(localized: "Records what you say"),
                action: {
                    Task {
                        _ = await PermissionManager.requestMicrophone()
                        appState.refreshPermissions()
                    }
                }
            )
        }
        if !appState.permissions.inputMonitoring {
            return .permission(
                title: String(localized: "Input Monitoring"),
                detail: String(localized: "Lets shortcuts work in any app"),
                action: { PermissionManager.requestInputMonitoring() }
            )
        }
        if !appState.omlxConnected && appState.hasCompletedInitialOMLXCheck {
            return .omlxOffline
        }
        if appState.hasGlobeKeyConflict && !appState.settings.hideGlobeKeyNotice {
            return .globeKeyConflict
        }
        if appState.settings.enableLiveCursorDraft
            && appState.imeStatus == .notInstalled
            && !appState.settings.hideIMENotice {
            return .imeNotInstalled
        }
        return nil
    }

    private var chartHeight: CGFloat {
        activeNotice == nil ? 172 : 118
    }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 24) {
                if let notice = activeNotice {
                    noticeBanner(notice)
                }

                heroAndChartSection

                bottomSplitSection
            }
            .padding(.horizontal, 24)
            .padding(.vertical, 16)
        }
        .scrollEdgeEffectStyle(.soft, for: .top)
        .navigationTitle(DashboardTab.overview.title)
        .toolbar {
            ToolbarItem(placement: .primaryAction) {
                Picker("Range", selection: $range) {
                    ForEach(OverviewRange.allCases) { option in
                        Text(option.label).tag(option)
                    }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
            }
        }
        .onChange(of: range) { _, _ in
            hoveredIndex = nil
        }
    }

    // MARK: - Top Notice Banner

    @ViewBuilder
    private func noticeBanner(_ notice: ActiveNotice) -> some View {
        GroupedCard {
            HStack(spacing: 12) {
                switch notice {
                case .permission(let title, let detail, let action):
                    Image(systemName: "exclamationmark.triangle")
                        .font(.system(size: 16, weight: .medium))
                        .foregroundStyle(Color("StatusOrangeText"))
                    VStack(alignment: .leading, spacing: 2) {
                        Text(title)
                            .font(.body.weight(.semibold))
                        Text(detail)
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Open System Settings", action: action)
                        .buttonStyle(.borderedProminent)
                        .controlSize(.regular)

                case .omlxOffline:
                    Image(systemName: "exclamationmark.triangle")
                        .font(.system(size: 16, weight: .medium))
                        .foregroundStyle(Color("StatusOrangeText"))
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Can’t reach oMLX")
                            .font(.body.weight(.semibold))
                        Text("Dictation and polishing require oMLX. Check that it’s running, then reconnect.")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Open Settings…") {
                        appState.navigate(to: .models)
                    }
                    Button(appState.isCheckingOMLX ? String(localized: "Connecting…") : String(localized: "Reconnect")) {
                        appState.refreshOMLXModels(force: true) {
                            appState.showToast(String(localized: "Connected"))
                        }
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(appState.isCheckingOMLX)

                case .globeKeyConflict:
                    Image(systemName: "exclamationmark.triangle")
                        .font(.system(size: 16, weight: .medium))
                        .foregroundStyle(Color("StatusOrangeText"))
                    VStack(alignment: .leading, spacing: 2) {
                        Text(String(localized: "Globe (Fn) key is set to “\(appState.globeKeyUsage.displayName)”"))
                            .font(.body.weight(.semibold))
                        Text("Short-pressing or double-tapping Fn may switch input sources. Set “Press 🌐 key to” → “Do Nothing” in Keyboard Settings.")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Keyboard Settings…") {
                        PermissionManager.openKeyboardGlobeSettings()
                    }
                    .buttonStyle(.borderedProminent)
                    Button {
                        appState.updateSettings { $0.hideGlobeKeyNotice = true }
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 11.5, weight: .semibold))
                            .foregroundStyle(.secondary)
                            .frame(width: 24, height: 24)
                    }
                    .buttonStyle(.borderless)
                    .accessibilityLabel(String(localized: "Don’t show again"))
                    .help(String(localized: "Don’t show again"))

                case .imeNotInstalled:
                    Image(systemName: "character.cursor.ibeam")
                        .font(.system(size: 16, weight: .medium))
                        .foregroundStyle(Color.accentColor)
                    VStack(alignment: .leading, spacing: 2) {
                        Text("Install the Voice More Input Method")
                            .font(.body.weight(.semibold))
                        Text("See your draft at the cursor as you speak. For now it appears in the voice bar.")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                    }
                    Spacer()
                    Button("Install…") {
                        appState.navigate(to: .input)
                    }
                    Button {
                        appState.updateSettings { $0.hideIMENotice = true }
                    } label: {
                        Image(systemName: "xmark")
                            .font(.system(size: 11.5, weight: .semibold))
                            .foregroundStyle(.secondary)
                            .frame(width: 24, height: 24)
                    }
                    .buttonStyle(.borderless)
                    .accessibilityLabel(String(localized: "Don’t show again"))
                    .help(String(localized: "Don’t show again"))
                }
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 12)
        }
    }

    // MARK: - Hero Metrics & Symmetric Waveform Chart

    private var heroLabel: String {
        if let idx = hoveredIndex, idx >= 0, idx < visibleDays.count {
            return formatFullDayAndWeekday(visibleDays[idx].date)
        }
        return String(localized: "Last \(range.rawValue) days")
    }

    private var heroValue: Int {
        if let idx = hoveredIndex, idx >= 0, idx < visibleDays.count {
            return visibleDays[idx].words
        }
        return rangeTotalWords
    }

    private var heroAndChartSection: some View {
        let stats = appState.usageStats
        return VStack(alignment: .leading, spacing: 18) {
            HStack(alignment: .bottom, spacing: 28) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(heroLabel)
                        .font(.body)
                        .foregroundStyle(.secondary)
                    HStack(alignment: .firstTextBaseline, spacing: 6) {
                        Text(heroValue.formatted(.number))
                            .font(.system(size: 44, weight: .semibold))
                            .monospacedDigit()
                            .tracking(-0.8)
                        Text("words")
                            .font(.system(size: 15))
                            .foregroundStyle(.secondary)
                    }
                }

                Spacer()

                HStack(alignment: .bottom, spacing: 28) {
                    statColumn(
                        label: String(localized: "Average Speed"),
                        value: stats.averageWPM > 0
                            ? String(localized: "overview.wpm", defaultValue: "\(stats.averageWPM) wpm")
                            : "—"
                    )
                    statColumn(
                        label: String(localized: "Time Saved"),
                        value: UsageStatistics.formatTimeSaved(rangeTimeSavedSeconds)
                    )
                    statColumn(
                        label: String(localized: "Streak"),
                        value: String(localized: "\(stats.currentStreakDays) days")
                    )
                }
                .padding(.bottom, 6)
            }

            waveformChart
        }
    }

    private func statColumn(label: String, value: String) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(label)
                .font(.callout)
                .foregroundStyle(.secondary)
            Text(value)
                .font(.title3.weight(.semibold))
                .monospacedDigit()
        }
    }

    private var waveformChart: some View {
        let days = visibleDays
        let count = max(days.count, 1)
        let maxWords = max(days.map(\.words).max() ?? 1, 1)
        let halfLimit = Double(maxWords) * 0.52

        return VStack(spacing: 8) {
            GeometryReader { outerGeo in
                let gap: CGFloat = range == .sevenDays ? 14 : 7
                let computedWidth = (outerGeo.size.width - gap * CGFloat(max(count - 1, 0))) / CGFloat(count)
                let barWidth = max(6, min(range == .sevenDays ? 26 : 16, computedWidth))
                // Ensure zero-word bars render as clean circles (pixel height == barWidth), never squashed horizontal ovals.
                let minDataSpan = Double(maxWords) * Double(barWidth) / Double(max(chartHeight, 1))

                Chart {
                    ForEach(Array(days.enumerated()), id: \.offset) { idx, item in
                        let displayVal = max(Double(item.words), minDataSpan)
                        let half = displayVal / 2.0
                        let isHighlighted = hoveredIndex == nil ? (idx == days.count - 1) : (hoveredIndex == idx)

                        BarMark(
                            x: .value("Day", idx),
                            yStart: .value("Low", -half),
                            yEnd: .value("High", half),
                            width: .fixed(barWidth)
                        )
                        .clipShape(Capsule())
                        .foregroundStyle(isHighlighted ? Color("ChartBarActive") : Color("ChartBar"))
                        .accessibilityLabel(formatShortMonthDay(item.date))
                        .accessibilityValue(String(localized: "\(item.words) words"))
                    }
                }
                .chartXScale(domain: -0.5...(Double(count) - 0.5))
                .chartYScale(domain: -halfLimit...halfLimit)
                .chartXAxis(.hidden)
                .chartYAxis(.hidden)
                .chartLegend(.hidden)
                .chartOverlay { proxy in
                    GeometryReader { geo in
                        Rectangle()
                            .fill(.clear)
                            .contentShape(Rectangle())
                            .onContinuousHover { phase in
                                switch phase {
                                case .active(let location):
                                    if let plotFrame = proxy.plotFrame {
                                        let origin = geo[plotFrame].origin
                                        let xInPlot = location.x - origin.x
                                        if let value: Double = proxy.value(atX: xInPlot) {
                                            let idx = Int(value.rounded())
                                            if idx >= 0 && idx < days.count {
                                                if hoveredIndex != idx {
                                                    hoveredIndex = idx
                                                }
                                            }
                                        }
                                    }
                                case .ended:
                                    if hoveredIndex != nil {
                                        hoveredIndex = nil
                                    }
                                }
                            }
                    }
                }
            }
            .frame(height: chartHeight)
            .animation(reduceMotion ? nil : .easeOut(duration: 0.25), value: range)
            .animation(reduceMotion ? nil : .easeOut(duration: 0.25), value: chartHeight)

            chartAxisLabels(days: days)
        }
    }

    @ViewBuilder
    private func chartAxisLabels(days: [DailyWordCount]) -> some View {
        let finalBarLabel: (Date) -> String = { date in
            Calendar.current.isDateInToday(date)
                ? String(localized: "Today")
                : formatShortMonthDay(date)
        }

        if range == .sevenDays {
            HStack(spacing: 0) {
                ForEach(Array(days.enumerated()), id: \.offset) { idx, item in
                    Text(idx == days.count - 1 ? finalBarLabel(item.date) : formatWeekday(item.date))
                        .font(.callout)
                        .foregroundStyle(.secondary)
                        .frame(maxWidth: .infinity)
                }
            }
        } else if let first = days.first?.date,
                  let middle = days[safe: days.count / 2]?.date,
                  let last = days.last?.date {
            HStack {
                Text(formatShortMonthDay(first))
                Spacer()
                Text(formatShortMonthDay(middle))
                Spacer()
                Text(finalBarLabel(last))
            }
            .font(.callout)
            .foregroundStyle(.secondary)
        }
    }

    // MARK: - Recent & Top Apps Split

    private var bottomSplitSection: some View {
        let recentItems = Array(appState.visibleHistoryRecords.prefix(4))
        let topApps = Array(appState.usageStats.topApps.prefix(4))
        let maxAppCount = max(topApps.first?.count ?? 1, 1)

        return HStack(alignment: .top, spacing: 20) {
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text("Recent")
                        .font(.headline)
                    Spacer()
                    if !recentItems.isEmpty {
                        Button {
                            appState.navigate(to: .history)
                        } label: {
                            Text("All")
                                .font(.body)
                                .foregroundStyle(Color.accentColor)
                                .underline(false)
                        }
                        .buttonStyle(.plain)
                    }
                }
                .padding(.horizontal, 4)

                if recentItems.isEmpty {
                    GroupedCard {
                        Text(emptyRecentHint)
                            .font(.body)
                            .foregroundStyle(.secondary)
                            .multilineTextAlignment(.center)
                            .padding(24)
                            .frame(maxWidth: .infinity, minHeight: 192)
                    }
                } else {
                    GroupedCard {
                        VStack(spacing: 0) {
                            ForEach(recentItems) { record in
                                recentRow(record)
                            }
                        }
                    }
                }
            }
            .frame(maxWidth: .infinity)

            VStack(alignment: .leading, spacing: 8) {
                Text("Top Apps")
                    .font(.headline)
                    .padding(.horizontal, 4)

                GroupedCard {
                    if topApps.isEmpty {
                        Text("No history yet")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .frame(maxWidth: .infinity, minHeight: 192)
                    } else {
                        VStack(spacing: 0) {
                            ForEach(topApps) { app in
                                topAppRow(app, maxCount: maxAppCount)
                            }
                        }
                    }
                }
            }
            .frame(width: 248)
        }
    }

    private var emptyRecentHint: String {
        if appState.settings.incognitoMode {
            return String(localized: "Incognito is on. New dictations won’t be saved")
        }
        let key = appState.settings.dictationShortcuts.first?.compactDisplayName ?? "fn"
        return String(localized: "Hold \(key) and speak. Every dictation shows up here")
    }

    private func recentRow(_ record: DictationRecord) -> some View {
        let isHovered = hoveredRecentID == record.id
        let previewText: String = record.isUnrecognized
            ? String(localized: "Not transcribed yet. Recording kept")
            : record.finalText.replacingOccurrences(of: "\n", with: " ")

        return HStack(spacing: 12) {
            Button {
                appState.openHistory(selecting: record.id)
            } label: {
                HStack(spacing: 12) {
                    AppIconBadge(bundleID: record.bundleID, appName: record.appName, size: 28)
                    Text(previewText)
                        .font(.body)
                        .foregroundStyle(record.isUnrecognized ? .secondary : .primary)
                        .lineLimit(1)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .help(String(localized: "Open in History"))

            ZStack(alignment: .trailing) {
                Text(formatTime(record.createdAt))
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .monospacedDigit()
                    .opacity(isHovered && !record.isUnrecognized ? 0 : 1)

                if isHovered && !record.isUnrecognized {
                    Button {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(record.finalText, forType: .string)
                        appState.showToast(String(localized: "Copied"))
                    } label: {
                        Image(systemName: "doc.on.doc")
                            .font(.system(size: 13))
                            .foregroundStyle(.secondary)
                            .frame(width: 26, height: 26)
                            .background(Color.primary.opacity(0.07), in: Circle())
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(String(localized: "Copy"))
                    .help(String(localized: "Copy"))
                }
            }
            .frame(minWidth: 42, alignment: .trailing)
        }
        .padding(.horizontal, 14)
        .frame(minHeight: 48)
        .contentShape(Rectangle())
        .onHover { hovering in
            hoveredRecentID = hovering ? record.id : (hoveredRecentID == record.id ? nil : hoveredRecentID)
        }
    }

    private func topAppRow(_ app: AppUsageSummary, maxCount: Int) -> some View {
        let ratio = CGFloat(app.count) / CGFloat(max(maxCount, 1))
        return Button {
            appState.openHistory(searching: app.appName)
        } label: {
            HStack(spacing: 12) {
                AppIconBadge(bundleID: app.bundleID, appName: app.appName, size: 28)
                VStack(alignment: .leading, spacing: 5) {
                    HStack {
                        Text(app.appName)
                            .font(.body)
                            .foregroundStyle(.primary)
                            .lineLimit(1)
                        Spacer(minLength: 6)
                        Text(String(localized: "\(app.count) times"))
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .monospacedDigit()
                    }
                    GeometryReader { geo in
                        ZStack(alignment: .leading) {
                            Capsule()
                                .fill(Color.primary.opacity(0.08))
                            Capsule()
                                .fill(Color("ChartBar"))
                                .frame(width: max(4, geo.size.width * ratio))
                        }
                    }
                    .frame(height: 4)
                }
            }
            .padding(.horizontal, 14)
            .frame(minHeight: 48)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(String(localized: "Show history for this app"))
    }

    // MARK: - Formatting Helpers

    private func formatShortMonthDay(_ date: Date) -> String {
        date.formatted(.dateTime.month().day())
    }

    private func formatWeekday(_ date: Date) -> String {
        date.formatted(.dateTime.weekday(.abbreviated))
    }

    private func formatFullDayAndWeekday(_ date: Date) -> String {
        date.formatted(.dateTime.month().day().weekday(.abbreviated))
    }

    private func formatTime(_ date: Date) -> String {
        date.formatted(.dateTime.hour(.twoDigits(amPM: .omitted)).minute(.twoDigits))
    }
}

private extension Array {
    subscript(safe index: Int) -> Element? {
        indices.contains(index) ? self[index] : nil
    }
}
