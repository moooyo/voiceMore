import AppKit
import ApplicationServices
import SwiftUI

/// Interactive macOS shortcut capture button supporting:
/// - Single modifier key tap-and-release (e.g. Left Fn, Right Option, Right Command)
/// - Modifier chords (e.g. Fn + Left Shift)
/// - Standard modifier + key combinations (e.g. ⌥ + T, ⌘ + ⇧ + L)
struct ShortcutRecorderButton: View {
    let id: String
    let title: LocalizedStringKey
    @Binding var activeRecorderID: String?
    var onBeginRecording: () -> Void = {}
    var onEndRecording: () -> Void = {}
    let onCaptured: (ShortcutBinding) -> Void

    @State private var isRecording = false
    @State private var monitor: Any?
    @State private var resignActiveObserver: NSObjectProtocol?
    @State private var peakModifierMask: CGEventFlags = []
    @State private var peakKeyCode: Int64?

    var body: some View {
        Group {
            if isRecording {
                Button {
                    stopRecording()
                } label: {
                    Text("Press shortcut…")
                }
                .buttonStyle(.borderedProminent)
            } else {
                Button {
                    startRecording()
                } label: {
                    Text(title)
                }
                .buttonStyle(.bordered)
            }
        }
        .onChange(of: activeRecorderID) { _, newID in
            if isRecording && newID != id {
                stopRecording(notifyEnd: false)
            }
        }
        .onDisappear {
            if isRecording {
                stopRecording()
            }
        }
    }

    private func startRecording() {
        tearDownMonitors()
        isRecording = true
        peakModifierMask = []
        peakKeyCode = nil
        activeRecorderID = id
        onBeginRecording()

        monitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .flagsChanged]) { event in
            guard activeRecorderID == id else {
                stopRecording(notifyEnd: false)
                return event
            }
            handleEvent(event)
            return nil
        }

        resignActiveObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didResignActiveNotification,
            object: nil,
            queue: .main
        ) { _ in
            MainActor.assumeIsolated {
                if isRecording {
                    stopRecording()
                }
            }
        }
    }

    private func stopRecording(notifyEnd: Bool = true) {
        tearDownMonitors()
        isRecording = false
        peakModifierMask = []
        peakKeyCode = nil
        if activeRecorderID == id {
            activeRecorderID = nil
        }
        if notifyEnd && activeRecorderID == nil {
            onEndRecording()
        }
    }

    private func tearDownMonitors() {
        if let monitor {
            NSEvent.removeMonitor(monitor)
            self.monitor = nil
        }
        if let resignActiveObserver {
            NotificationCenter.default.removeObserver(resignActiveObserver)
            self.resignActiveObserver = nil
        }
    }

    private func handleEvent(_ event: NSEvent) {
        let keyCode = Int64(event.keyCode)
        let cgFlags = cgEventFlags(from: event.modifierFlags)

        if event.type == .keyDown {
            // Escape cancels capture
            if keyCode == 53 && cgFlags.isEmpty {
                stopRecording()
                return
            }
            // Require at least one modifier or an F-key for standard key shortcuts so plain typing isn't bound accidentally.
            let isFunctionKey = (keyCode >= 96 && keyCode <= 122)
            guard !cgFlags.isEmpty || isFunctionKey else {
                return
            }
            let binding = ShortcutBinding(
                keyCode: keyCode,
                modifierMask: cgFlags.rawValue,
                isModifierOnly: false
            )
            stopRecording()
            onCaptured(binding)
            return
        }

        if event.type == .flagsChanged {
            if !cgFlags.isEmpty {
                if countModifiers(cgFlags) >= countModifiers(peakModifierMask) {
                    peakModifierMask = cgFlags
                    peakKeyCode = keyCode
                }
            } else if !peakModifierMask.isEmpty, let capturedKey = peakKeyCode {
                let binding = ShortcutBinding(
                    keyCode: capturedKey,
                    modifierMask: peakModifierMask.rawValue,
                    isModifierOnly: true
                )
                stopRecording()
                onCaptured(binding)
            }
        }
    }

    private func cgEventFlags(from flags: NSEvent.ModifierFlags) -> CGEventFlags {
        var result: CGEventFlags = []
        if flags.contains(.function) { result.insert(.maskSecondaryFn) }
        if flags.contains(.control) { result.insert(.maskControl) }
        if flags.contains(.option) { result.insert(.maskAlternate) }
        if flags.contains(.shift) { result.insert(.maskShift) }
        if flags.contains(.command) { result.insert(.maskCommand) }
        return result
    }

    private func countModifiers(_ flags: CGEventFlags) -> Int {
        var c = 0
        if flags.contains(.maskSecondaryFn) { c += 1 }
        if flags.contains(.maskControl) { c += 1 }
        if flags.contains(.maskAlternate) { c += 1 }
        if flags.contains(.maskShift) { c += 1 }
        if flags.contains(.maskCommand) { c += 1 }
        return c
    }
}
