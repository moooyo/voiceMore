import AppKit
import SwiftUI

private enum WritingStyleSubtab: String, CaseIterable, Identifiable {
    case byApp
    case myHabits

    var id: String { rawValue }

    var title: String {
        switch self {
        case .byApp: String(localized: "By App")
        case .myHabits: String(localized: "My Habits")
        }
    }
}

private struct ResolvedSceneApp: Identifiable {
    let bundleID: String
    let appName: String
    let scene: WritingScene
    let customInstruction: String

    var id: String { bundleID }
}

private struct InstalledSceneApp: Sendable {
    let bundleID: String
    let appName: String
}

struct WritingStyleView: View {
    @Environment(\.colorScheme) private var colorScheme
    let appState: AppState

    @State private var subtab: WritingStyleSubtab = .byApp
    @State private var selectedScene: WritingScene = .chat
    @State private var showResetAlert = false
    @State private var draftInstructions: [String: String] = [:]
    @State private var installedBuiltInByScene: [WritingScene: [InstalledSceneApp]] = [:]
    @State private var pendingSaveTasks: [String: Task<Void, Never>] = [:]
    @State private var pendingRules: [String: AppStyleRule] = [:]

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 20) {
                switch subtab {
                case .byApp:
                    byAppContent
                case .myHabits:
                    myHabitsContent
                }
            }
            .padding(.horizontal, 24)
            .padding(.vertical, 16)
        }
        .scrollEdgeEffectStyle(.soft, for: .top)
        .navigationTitle(DashboardTab.appStyles.title)
        .toolbar {
            ToolbarItem(id: "style.subtab", placement: .principal) {
                Picker("Style Source", selection: $subtab) {
                    ForEach(WritingStyleSubtab.allCases) { tab in
                        Text(tab.title).tag(tab)
                    }
                }
                .pickerStyle(.segmented)
                .labelsHidden()
                .fixedSize()
            }
        }
        .alert("Reset writing habits?", isPresented: $showResetAlert) {
            Button("Cancel", role: .cancel) {}
            Button("Reset", role: .destructive) {
                appState.resetStyleProfile()
            }
        } message: {
            Text("What Voice More has learned will be cleared and rebuilt over time.")
        }
        .task {
            if installedBuiltInByScene.isEmpty {
                installedBuiltInByScene = await loadInstalledBuiltInApps()
            }
        }
        .onDisappear {
            flushPendingRuleSaves()
        }
    }

    private func loadInstalledBuiltInApps() async -> [WritingScene: [InstalledSceneApp]] {
        let runningNames: [String: String] = Dictionary(
            NSWorkspace.shared.runningApplications.compactMap { app in
                guard let bid = app.bundleIdentifier, let name = app.localizedName, !name.isEmpty else {
                    return nil
                }
                return (bid, name)
            },
            uniquingKeysWith: { first, _ in first }
        )

        return await Task.detached(priority: .utility) {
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
            return map
        }.value
    }

    private func scheduleDebouncedSave(_ rule: AppStyleRule) {
        pendingSaveTasks[rule.bundleID]?.cancel()
        pendingRules[rule.bundleID] = rule
        pendingSaveTasks[rule.bundleID] = Task {
            try? await Task.sleep(for: .milliseconds(350))
            guard !Task.isCancelled else { return }
            if let latest = pendingRules.removeValue(forKey: rule.bundleID) {
                appState.saveAppStyleRule(latest)
            }
            pendingSaveTasks.removeValue(forKey: rule.bundleID)
        }
    }

    private func flushPendingRuleSaves() {
        for task in pendingSaveTasks.values {
            task.cancel()
        }
        pendingSaveTasks.removeAll()
        let pending = pendingRules
        pendingRules.removeAll()
        for rule in pending.values {
            appState.saveAppStyleRule(rule)
        }
    }

    // MARK: - By App

    private var byAppContent: some View {
        VStack(alignment: .leading, spacing: 20) {
            // 5 Scene Tiles
            HStack(spacing: 8) {
                ForEach(WritingScene.allCases) { scene in
                    let isSelected = selectedScene == scene
                    Button {
                        selectedScene = scene
                    } label: {
                        VStack(spacing: 6) {
                            Image(systemName: scene.symbolName)
                                .font(.system(size: 21, weight: .regular))
                                .foregroundStyle(Color.accentColor)
                                .frame(height: 26)
                            Text(scene.shortName)
                                .font(.body.weight(isSelected ? .semibold : .regular))
                                .foregroundStyle(.primary)
                                .lineLimit(1)
                        }
                        .frame(maxWidth: .infinity)
                        .padding(.vertical, 12)
                        .background(
                            RoundedRectangle(cornerRadius: 12, style: .continuous)
                                .fill(isSelected ? selectedTileFill : Color.clear)
                        )
                        .contentShape(RoundedRectangle(cornerRadius: 12, style: .continuous))
                    }
                    .buttonStyle(.plain)
                }
            }

            // Live Example Comparison Card
            GroupedCard {
                Grid(alignment: .topLeading, horizontalSpacing: 14, verticalSpacing: 12) {
                    GridRow {
                        Text(String(localized: "style.example.spoken.label", defaultValue: "Spoken"))
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .padding(.top, 2)
                            .frame(minWidth: 44, alignment: .leading)
                        Text(WritingScene.exampleSpokenText)
                            .font(.body)
                            .foregroundStyle(.secondary)
                            .lineSpacing(4)
                    }

                    GridRow {
                        Text("Written")
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .padding(.top, 3)
                        Text(selectedScene.exampleWrittenText)
                            .font(.system(size: 15))
                            .foregroundStyle(.primary)
                            .lineSpacing(5)
                    }
                }
                .padding(.horizontal, 16)
                .padding(.vertical, 14)
                .frame(maxWidth: .infinity, alignment: .leading)
            }

            // Apps using this scene
            VStack(alignment: .leading, spacing: 8) {
                Text(String(localized: "Apps using “\(selectedScene.shortName)”"))
                    .font(.headline)
                    .padding(.horizontal, 4)

                GroupedCard {
                    VStack(spacing: 0) {
                        let apps = resolvedApps(for: selectedScene)
                        ForEach(Array(apps.enumerated()), id: \.element.id) { idx, app in
                            if idx > 0 {
                                Divider().padding(.horizontal, 14)
                            }
                            sceneAppRow(app)
                        }

                        if selectedScene == .general {
                            if !apps.isEmpty {
                                Divider().padding(.horizontal, 14)
                            }
                            HStack {
                                Text("All other apps")
                                    .foregroundStyle(.secondary)
                                Spacer()
                            }
                            .padding(.horizontal, 14)
                            .frame(minHeight: 44)
                        }

                        if !apps.isEmpty || selectedScene == .general {
                            Divider().padding(.horizontal, 14)
                        }

                        addAppRow
                    }
                }
            }
        }
    }

    private var selectedTileFill: Color {
        colorScheme == .dark ? Color.white.opacity(0.12) : Color.black.opacity(0.085)
    }

    private func resolvedApps(for scene: WritingScene) -> [ResolvedSceneApp] {
        let overridesByID = Dictionary(uniqueKeysWithValues: appState.appStyleRules.map { ($0.bundleID, $0) })
        var results: [ResolvedSceneApp] = []
        var seen = Set<String>()

        // 1. Explicit user rules assigned to this scene.
        for rule in appState.appStyleRules where rule.scene == scene {
            seen.insert(rule.bundleID)
            results.append(ResolvedSceneApp(
                bundleID: rule.bundleID,
                appName: rule.appName,
                scene: rule.scene,
                customInstruction: rule.customInstruction
            ))
        }

        // 2. Cached installed built-in apps for this scene that aren't overridden elsewhere.
        for installed in installedBuiltInByScene[scene] ?? [] {
            guard !seen.contains(installed.bundleID), overridesByID[installed.bundleID] == nil else { continue }
            seen.insert(installed.bundleID)
            results.append(ResolvedSceneApp(
                bundleID: installed.bundleID,
                appName: installed.appName,
                scene: scene,
                customInstruction: ""
            ))
        }

        return results.sorted { $0.appName.localizedCaseInsensitiveCompare($1.appName) == .orderedAscending }
    }

    private func sceneAppRow(_ app: ResolvedSceneApp) -> some View {
        let noteBinding = Binding<String>(
            get: { draftInstructions[app.bundleID] ?? app.customInstruction },
            set: { newValue in
                draftInstructions[app.bundleID] = newValue
                scheduleDebouncedSave(AppStyleRule(
                    bundleID: app.bundleID,
                    appName: app.appName,
                    scene: app.scene,
                    customInstruction: newValue
                ))
            }
        )

        let sceneBinding = Binding<WritingScene>(
            get: { app.scene },
            set: { newScene in
                pendingSaveTasks[app.bundleID]?.cancel()
                pendingSaveTasks.removeValue(forKey: app.bundleID)
                pendingRules.removeValue(forKey: app.bundleID)
                let instruction = draftInstructions[app.bundleID] ?? app.customInstruction
                appState.saveAppStyleRule(AppStyleRule(
                    bundleID: app.bundleID,
                    appName: app.appName,
                    scene: newScene,
                    customInstruction: instruction
                ))
            }
        )

        return HStack(spacing: 12) {
            AppIconBadge(bundleID: app.bundleID, appName: app.appName, size: 28)

            Text(app.appName)
                .font(.body)
                .lineLimit(1)
                .frame(width: 100, alignment: .leading)

            TextField("", text: noteBinding, prompt: Text("Extra instructions"))
                .textFieldStyle(.roundedBorder)
                .labelsHidden()

            Picker("Change scene", selection: sceneBinding) {
                ForEach(WritingScene.allCases) { item in
                    Text(item.shortName).tag(item)
                }
            }
            .labelsHidden()
            .frame(width: 112)
        }
        .padding(.horizontal, 14)
        .frame(minHeight: 48)
    }

    private var candidateRunningApps: [NSRunningApplication] {
        let assignedInScene = Set(resolvedApps(for: selectedScene).map(\.bundleID))
        var seen = Set<String>()
        return NSWorkspace.shared.runningApplications
            .filter { app in
                guard app.activationPolicy == .regular,
                      let bid = app.bundleIdentifier,
                      bid != IMEBridge.hostBundleID,
                      !assignedInScene.contains(bid),
                      seen.insert(bid).inserted else {
                    return false
                }
                return true
            }
            .sorted { ($0.localizedName ?? "") < ($1.localizedName ?? "") }
    }

    private var addAppRow: some View {
        HStack {
            Menu {
                if candidateRunningApps.isEmpty {
                    Text("No running apps available")
                } else {
                    ForEach(candidateRunningApps, id: \.processIdentifier) { app in
                        if let bid = app.bundleIdentifier {
                            Button(app.localizedName ?? bid) {
                                appState.saveAppStyleRule(AppStyleRule(
                                    bundleID: bid,
                                    appName: app.localizedName ?? bid,
                                    scene: selectedScene,
                                    customInstruction: ""
                                ))
                            }
                        }
                    }
                }
            } label: {
                Text("Add App…")
                    .foregroundStyle(Color.accentColor)
            }
            .menuStyle(.borderlessButton)
            .menuIndicator(.hidden)
            .fixedSize()

            Spacer()
        }
        .padding(.horizontal, 14)
        .frame(minHeight: 42)
    }

    // MARK: - My Habits

    private var myHabitsContent: some View {
        let profile = appState.styleProfile
        let isLearning = appState.settings.enablePersonalStyleLearning

        return VStack(alignment: .leading, spacing: 20) {
            HStack(alignment: .bottom) {
                VStack(alignment: .leading, spacing: 2) {
                    let note: String = isLearning
                        ? String(localized: "\(profile.analyzedRecordCount) dictations analyzed")
                        : String(localized: "Learning paused")
                    Text("\(String(localized: "Style Match")) · \(note)")
                        .font(.body)
                        .foregroundStyle(.secondary)

                    Text("\(profile.matchPercentage)%")
                        .font(.system(size: 44, weight: .semibold))
                        .monospacedDigit()
                        .tracking(-0.8)
                }

                Spacer()

                Toggle(isOn: Binding(
                    get: { appState.settings.enablePersonalStyleLearning },
                    set: { val in appState.updateSettings { $0.enablePersonalStyleLearning = val } }
                )) {
                    Text("Auto-Learn")
                }
                .toggleStyle(.switch)
                .padding(.bottom, 8)
            }

            // Read-only habit scales
            GroupedCard {
                VStack(spacing: 0) {
                    habitScaleRow(
                        title: String(localized: "Formality"),
                        verdict: formalityConclusion(profile.formalityScore),
                        leftLabel: String(localized: "Casual"),
                        rightLabel: String(localized: "Formal"),
                        value: profile.formalityScore
                    )
                    Divider().padding(.horizontal, 14)
                    habitScaleRow(
                        title: String(localized: "Brevity"),
                        verdict: brevityConclusion(profile.concisenessScore),
                        leftLabel: String(localized: "Detailed"),
                        rightLabel: String(localized: "Concise"),
                        value: profile.concisenessScore
                    )
                }
            }

            // Applied when polishing
            VStack(alignment: .leading, spacing: 8) {
                Text("Applied when polishing")
                    .font(.headline)
                    .padding(.horizontal, 4)

                GroupedCard {
                    VStack(alignment: .leading, spacing: 12) {
                        if !profile.localizedSummary.isEmpty {
                            Text(profile.localizedSummary)
                                .font(.system(size: 15))
                                .lineSpacing(4)
                        }

                        if !profile.traits.isEmpty {
                            HStack(spacing: 6) {
                                ForEach(profile.traits, id: \.self) { trait in
                                    Text(StyleLearner.localizedTrait(trait))
                                        .font(.callout)
                                        .padding(.horizontal, 9)
                                        .padding(.vertical, 3)
                                        .background(Color.primary.opacity(0.07), in: Capsule())
                                }
                            }
                        } else if profile.localizedSummary.isEmpty {
                            Text("Not enough dictations analyzed yet.")
                                .font(.callout)
                                .foregroundStyle(.secondary)
                        }
                    }
                    .padding(.horizontal, 16)
                    .padding(.vertical, 14)
                    .frame(maxWidth: .infinity, alignment: .leading)
                }
            }

            // Bottom action buttons
            HStack(spacing: 8) {
                Button(appState.isDistillingStyle ? String(localized: "Analyzing…") : String(localized: "Analyze Again")) {
                    Task {
                        await appState.distillPersonalStyle()
                    }
                }
                .disabled(appState.isDistillingStyle || appState.phase.isBusy)

                Button(role: .destructive) {
                    showResetAlert = true
                } label: {
                    Text("Reset…")
                        .foregroundStyle(.red)
                }
                .disabled(appState.isDistillingStyle)
            }
        }
    }

    private func habitScaleRow(
        title: String,
        verdict: String,
        leftLabel: String,
        rightLabel: String,
        value: Double
    ) -> some View {
        let clamped = min(max(value, 0), 1)
        return HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.body.weight(.semibold))
                    .lineLimit(1)
                Text(verdict)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }
            .frame(width: 128, alignment: .leading)

            Text(leftLabel)
                .font(.callout)
                .foregroundStyle(.secondary)
                .frame(minWidth: 46, alignment: .trailing)

            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    Capsule()
                        .fill(Color.primary.opacity(0.10))
                        .frame(height: 4)
                    Circle()
                        .fill(Color.secondary)
                        .frame(width: 10, height: 10)
                        .offset(x: max(0, min(geo.size.width - 10, geo.size.width * clamped - 5)))
                }
                .frame(maxHeight: .infinity, alignment: .center)
            }
            .frame(height: 20)
            .accessibilityLabel("\(title) \(Int((clamped * 100).rounded()))%")

            Text(rightLabel)
                .font(.callout)
                .foregroundStyle(.secondary)
                .frame(minWidth: 46, alignment: .leading)
        }
        .padding(.horizontal, 14)
        .frame(minHeight: 58)
    }

    private func formalityConclusion(_ score: Double) -> String {
        if score <= 0.30 { return String(localized: "style.formality.veryCasual", defaultValue: "Very casual") }
        if score <= 0.45 { return String(localized: "style.formality.somewhatCasual", defaultValue: "Somewhat casual") }
        if score < 0.60 { return String(localized: "style.formality.balanced", defaultValue: "Balanced") }
        if score < 0.78 { return String(localized: "style.formality.somewhatFormal", defaultValue: "Somewhat formal") }
        return String(localized: "style.formality.formal", defaultValue: "Very formal")
    }

    private func brevityConclusion(_ score: Double) -> String {
        if score <= 0.30 { return String(localized: "style.brevity.detailed", defaultValue: "Detailed") }
        if score <= 0.45 { return String(localized: "style.brevity.somewhatDetailed", defaultValue: "Somewhat detailed") }
        if score < 0.60 { return String(localized: "style.brevity.balanced", defaultValue: "Balanced") }
        if score < 0.75 { return String(localized: "style.brevity.concise", defaultValue: "Concise") }
        return String(localized: "style.brevity.veryConcise", defaultValue: "Very concise")
    }
}
