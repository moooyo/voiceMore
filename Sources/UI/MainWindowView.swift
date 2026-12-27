import AppKit
import SwiftUI

struct MainWindowView: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let appState: AppState

    var body: some View {
        NavigationSplitView {
            List(selection: Binding(
                get: { appState.selectedTab },
                set: { newTab in
                    if let newTab {
                        appState.commitPendingDeletion()
                        appState.dismissToast()
                        appState.selectedTab = newTab
                    }
                }
            )) {
                ForEach(DashboardTab.workspaceTabs) { tab in
                    Label {
                        Text(tab.title)
                    } icon: {
                        Image(systemName: tab.symbol)
                            .foregroundStyle(Color.accentColor)
                    }
                    .tag(tab)
                }

                Section("Settings") {
                    ForEach(DashboardTab.settingsTabs) { tab in
                        Label {
                            Text(tab.title)
                        } icon: {
                            Image(systemName: tab.symbol)
                                .foregroundStyle(Color.accentColor)
                        }
                        .tag(tab)
                    }
                }
            }
            .listStyle(.sidebar)
            .safeAreaInset(edge: .bottom) {
                StatusRowView(status: appState.appStatus)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 18)
                    .padding(.vertical, 12)
            }
            .navigationSplitViewColumnWidth(min: 220, ideal: 220, max: 248)
        } detail: {
            detailContent
                .overlay(alignment: .bottom) {
                    FloatingToastOverlay(
                        toast: appState.toast,
                        bottomPadding: appState.selectedTab == .history ? 108 : 20,
                        leadingOffset: (appState.selectedTab == .history && !appState.visibleHistoryRecords.isEmpty) ? 288 : 0
                    )
                    .animation(reduceMotion ? nil : .spring(duration: 0.25, bounce: 0.15), value: appState.toast?.id)
                }
        }
        .frame(minWidth: 880, minHeight: 560)
        .onAppear {
            appState.refreshPermissions()
        }
    }

    @ViewBuilder
    private var detailContent: some View {
        switch appState.selectedTab {
        case .overview:
            OverviewView(appState: appState)
        case .history:
            HistoryView(appState: appState)
        case .dictionary:
            DictionaryView(appState: appState)
        case .appStyles:
            WritingStyleView(appState: appState)
        case .general:
            GeneralSettingsView(appState: appState)
        case .audio:
            AudioSettingsView(appState: appState)
        case .hotkeys:
            ShortcutsSettingsView(appState: appState)
        case .input:
            InputSettingsView(appState: appState)
        case .models:
            ModelsSettingsView(appState: appState)
        }
    }
}
