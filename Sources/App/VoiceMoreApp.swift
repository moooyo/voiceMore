import AppKit
import SwiftUI

final class AppDelegate: NSObject, NSApplicationDelegate {
    var onReopen: (() -> Void)?

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag {
            onReopen?()
        }
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        InputSourceSwitcher.restoreIfNeededSynchronously()
    }
}

struct VoiceMoreApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @Environment(\.openWindow) private var openWindow
    @State private var appState = AppState()
    @State private var didConfigureLaunch = false

    var body: some Scene {
        MenuBarExtra {
            MenuBarView(appState: appState)
        } label: {
            Image(systemName: menuBarSymbol)
                .onAppear {
                    configureLaunchBehavior()
                }
        }
        .menuBarExtraStyle(.window)

        Window("Voice More", id: "dashboard") {
            MainWindowView(appState: appState)
                .onAppear {
                    appState.setDashboardVisible(true)
                    NSApp.activate(ignoringOtherApps: true)
                }
                .onDisappear {
                    appState.setDashboardVisible(false)
                }
        }
        .defaultSize(width: 860, height: 600)
    }

    private func configureLaunchBehavior() {
        guard !didConfigureLaunch else { return }
        didConfigureLaunch = true

        DesktopPreferences.applyAppearance(appState.settings.appearance)
        DesktopPreferences.applyDockPolicy(
            showInDock: appState.settings.showInDock,
            isDashboardVisible: false
        )

        appDelegate.onReopen = { [openWindow, appState] in
            appState.setDashboardVisible(true)
            openWindow(id: "dashboard")
            NSApp.activate(ignoringOtherApps: true)
        }

        let isRunningTests = ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
        guard !isRunningTests else { return }

        if !appState.permissions.allGranted || !appState.settings.hasCompletedOnboarding {
            if !appState.settings.hasCompletedOnboarding {
                appState.showOnboardingWizard = true
            }
            appState.setDashboardVisible(true)
            openWindow(id: "dashboard")
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    private var menuBarSymbol: String {
        switch appState.phase {
        case .recording:
            "waveform.circle.fill"
        case .transcribing, .rewriting:
            "ellipsis.circle.fill"
        default:
            "waveform"
        }
    }
}
