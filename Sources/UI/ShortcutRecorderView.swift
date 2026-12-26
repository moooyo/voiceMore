import AppKit
import ApplicationServices
import SwiftUI

/// Interactive macOS shortcut capture button supporting:
/// - Single modifier key tap-and-release (e.g. Left Fn, Right Option, Right Command)
/// - Modifier chords (e.g. Fn + Left Shift)
/// - Standard modifier + key combinations (e.g. ⌥ + T, ⌘ + ⇧ + L)
struct ShortcutRecorderButton: View {
    let title: LocalizedStringKey
    let onBeginRecording: () -> Void
    let onEndRecording: () -> Void
    let onCaptured: (ShortcutBinding) -> Void

    @State private var isRecording = false
    @State private var monitor: Any?
    @State private var peakModifierMask: CGEventFlags = []
    @State private var peakKeyCode: Int64?

    var body: some View {
        Button {
            if isRecording {
                stopRecording()
            } else {
                startRecording()
            }
        } label: {
            if isRecording {
                HStack(spacing: 6) {
                    Circle()
                        .fill(.red)
                        .frame(width: 7, height: 7)
                    Text("Press shortcut… (Esc to cancel)")
                }
            } else {
                Text(title)
            }
        }
        .controlSize(.small)
        .buttonStyle(.bordered)
        .tint(isRecording ? .red : nil)
        .onDisappear {
            if isRecording {
                stopRecording()
            }
        }
    }

    private func startRecording() {
        isRecording = true
        peakModifierMask = []
        peakKeyCode = nil
        onBeginRecording()

        monitor = NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .flagsChanged]) { event in
            handleEvent(event)
            return nil
        }
    }

    private func stopRecording() {
        if let monitor {
            NSEvent.removeMonitor(monitor)
            self.monitor = nil
        }
        isRecording = false
        peakModifierMask = []
        peakKeyCode = nil
        onEndRecording()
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
                // Track the peak modifier chord held down before release.
                if countModifiers(cgFlags) >= countModifiers(peakModifierMask) {
                    peakModifierMask = cgFlags
                    peakKeyCode = keyCode
                }
            } else if !peakModifierMask.isEmpty, let capturedKey = peakKeyCode {
                // All modifiers released: commit the single modifier or modifier chord.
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
