import AppKit
import SwiftUI

final class AppDelegate: NSObject, NSApplicationDelegate {
    var onReopen: (() -> Void)?
    var onWillTerminate: (() -> Void)?

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag {
            onReopen?()
        }
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        onWillTerminate?()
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
        .defaultSize(width: 980, height: 640)
        .commands {
            CommandGroup(replacing: .appSettings) {
                Button("Settings…") {
                    appState.navigate(to: .general)
                }
                .keyboardShortcut(",", modifiers: .command)
            }
        }

        Window("Welcome to Voice More", id: "onboarding") {
            OnboardingWizardView(appState: appState)
                .onAppear {
                    NSApp.activate(ignoringOtherApps: true)
                }
        }
        .windowStyle(.hiddenTitleBar)
        .windowResizability(.contentSize)
        .defaultPosition(.center)
    }

    private func configureLaunchBehavior() {
        guard !didConfigureLaunch else { return }
        didConfigureLaunch = true

        DesktopPreferences.applyAppearance(appState.settings.appearance)
        DesktopPreferences.applyDockPolicy(
            showInDock: appState.settings.showInDock,
            isDashboardVisible: false
        )

        appState.openDashboardWindow = { [openWindow, appState] in
            appState.setDashboardVisible(true)
            openWindow(id: "dashboard")
            NSApp.activate(ignoringOtherApps: true)
        }

        appState.openOnboardingWindow = { [openWindow] in
            openWindow(id: "onboarding")
            NSApp.activate(ignoringOtherApps: true)
        }

        appDelegate.onReopen = { [openWindow, appState] in
            appState.setDashboardVisible(true)
            openWindow(id: "dashboard")
            NSApp.activate(ignoringOtherApps: true)
        }

        appDelegate.onWillTerminate = { [appState] in
            appState.commitPendingDeletion()
        }

        let isRunningTests = ProcessInfo.processInfo.environment["XCTestConfigurationFilePath"] != nil
        guard !isRunningTests else { return }

        if !appState.settings.hasCompletedOnboarding {
            appState.showOnboardingWizard = true
            openWindow(id: "onboarding")
            NSApp.activate(ignoringOtherApps: true)
        } else if !appState.permissions.allGranted {
            appState.setDashboardVisible(true)
            openWindow(id: "dashboard")
            NSApp.activate(ignoringOtherApps: true)
        }
    }

    private var menuBarSymbol: String {
        switch appState.phase {
        case .recording:
            "waveform.circle.fill"
        case .transcribing, .rewriting, .loadingModels:
            "ellipsis.circle.fill"
        case .error:
            "exclamationmark.triangle"
        case .idle, .selectionPreview, .completed, .copied, .keptRaw:
            "waveform"
        }
    }
}
