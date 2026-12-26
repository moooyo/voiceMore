import AppKit
import ApplicationServices
import Foundation

struct CapturedContext: Equatable, Sendable {
    let bundleID: String
    let appName: String
    let windowTitle: String
    let scene: WritingScene
    let customInstruction: String
    let selectedText: String
    var targetPID: pid_t = 0
    var requestedMode: DictationMode? = nil
    var translationTargetLanguage: TranslationLanguage? = nil

    var effectiveMode: DictationMode {
        if requestedMode == .translation {
            return .translation
        }
        return selectedText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
            ? .dictation
            : .selectionEdit
    }
}

enum SceneClassifier {
    private static let chatBundles: Set<String> = [
        "com.tencent.xinWeChat",
        "com.tinyspeck.slackmacgap",
        "com.hnc.Discord",
        "ru.keepcoder.Telegram",
        "com.apple.MobileSMS",
        "com.electron.lark",
        "com.bytedance.feishu",
        "com.alibaba.DingTalkMac",
        "net.whatsapp.WhatsApp",
        "com.tencent.qq",
        "org.whispersystems.signal-desktop"
    ]

    private static let emailBundles: Set<String> = [
        "com.apple.mail",
        "com.microsoft.Outlook",
        "com.readdle.smartemail-Mac",
        "com.mimestream.Mimestream",
        "com.superhuman.Electron",
        "org.mozilla.thunderbird"
    ]

    private static let codeBundles: Set<String> = [
        "com.apple.dt.Xcode",
        "com.todesktop.230313mzl4w4u92", // Cursor
        "com.microsoft.VSCode",
        "com.microsoft.VSCodeInsiders",
        "dev.zed.Zed",
        "com.apple.Terminal",
        "com.googlecode.iterm2",
        "com.mitchellh.ghostty",
        "dev.warp.Warp-Stable",
        "net.kovidgoyal.kitty",
        "org.alacritty"
    ]

    private static let documentBundles: Set<String> = [
        "notion.id",
        "md.obsidian",
        "com.apple.Notes",
        "com.apple.iWork.Pages",
        "com.microsoft.Word",
        "net.shinyfrog.bear",
        "abnerworks.Typora",
        "com.ulyssesapp.mac",
        "com.linear"
    ]

    static func classify(
        bundleID: String,
        windowTitle: String,
        overrides: [AppStyleRule]
    ) -> (scene: WritingScene, customInstruction: String) {
        if let rule = overrides.first(where: { $0.bundleID == bundleID }) {
            return (rule.scene, rule.customInstruction)
        }

        if chatBundles.contains(bundleID) {
            return (.chat, "")
        }
        if emailBundles.contains(bundleID) {
            return (.email, "")
        }
        if codeBundles.contains(bundleID) || bundleID.hasPrefix("com.jetbrains.") {
            return (.code, "")
        }
        if documentBundles.contains(bundleID) {
            return (.document, "")
        }

        // Browser tab title heuristic for web apps
        let lowerTitle = windowTitle.lowercased()
        if lowerTitle.contains("gmail") || lowerTitle.contains("outlook") || lowerTitle.contains("mail") {
            return (.email, "")
        }
        if lowerTitle.contains("slack") || lowerTitle.contains("discord") || lowerTitle.contains("wechat") || lowerTitle.contains("whatsapp") {
            return (.chat, "")
        }
        if lowerTitle.contains("github") || lowerTitle.contains("gitlab") || lowerTitle.contains("pull request") {
            return (.code, "")
        }
        if lowerTitle.contains("notion") || lowerTitle.contains("google docs") || lowerTitle.contains("feishu") || lowerTitle.contains("confluence") {
            return (.document, "")
        }

        return (.general, "")
    }
}

@MainActor
enum ContextCapture {
    private static let chromiumOrElectronPrefixes = [
        "com.google.Chrome",
        "com.microsoft.edgemac",
        "company.thebrowser.Browser",
        "com.brave.Browser",
        "com.microsoft.VSCode",
        "com.todesktop.230313mzl4w4u92",
        "com.tinyspeck.slackmacgap",
        "notion.id",
        "md.obsidian",
        "com.hnc.Discord"
    ]

    static func capture(
        overrides: [AppStyleRule],
        readSelection: Bool,
        requestedMode: DictationMode? = nil,
        translationTargetLanguage: TranslationLanguage? = nil
    ) -> CapturedContext {
        guard let app = NSWorkspace.shared.frontmostApplication else {
            return CapturedContext(
                bundleID: "",
                appName: "Unknown",
                windowTitle: "",
                scene: .general,
                customInstruction: "",
                selectedText: "",
                targetPID: 0,
                requestedMode: requestedMode,
                translationTargetLanguage: translationTargetLanguage
            )
        }

        let bundleID = app.bundleIdentifier ?? ""
        let appName = app.localizedName ?? bundleID
        let pid = app.processIdentifier

        var windowTitle = ""
        var selectedText = ""

        if AXIsProcessTrusted() {
            let appElement = AXUIElementCreateApplication(pid)

            // Enable accessibility tree for Chromium/Electron apps so AXSelectedText works without Cmd+C.
            if chromiumOrElectronPrefixes.contains(where: { bundleID.hasPrefix($0) }) {
                AXUIElementSetAttributeValue(
                    appElement,
                    "AXManualAccessibility" as CFString,
                    kCFBooleanTrue
                )
            }

            windowTitle = readFocusedWindowTitle(appElement: appElement) ?? ""
            if readSelection && requestedMode != .translation {
                selectedText = readSelectedText(appElement: appElement) ?? ""
            }
        }

        let classified = SceneClassifier.classify(
            bundleID: bundleID,
            windowTitle: windowTitle,
            overrides: overrides
        )

        return CapturedContext(
            bundleID: bundleID,
            appName: appName,
            windowTitle: windowTitle,
            scene: classified.scene,
            customInstruction: classified.customInstruction,
            selectedText: selectedText,
            targetPID: pid,
            requestedMode: requestedMode,
            translationTargetLanguage: translationTargetLanguage
        )
    }

    private static func readFocusedWindowTitle(appElement: AXUIElement) -> String? {
        var windowValue: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedWindowAttribute as CFString,
            &windowValue
        ) == .success, let windowValue else {
            return nil
        }
        let windowElement = windowValue as! AXUIElement
        var titleValue: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            windowElement,
            kAXTitleAttribute as CFString,
            &titleValue
        ) == .success else {
            return nil
        }
        return titleValue as? String
    }

    private static func readSelectedText(appElement: AXUIElement) -> String? {
        var focusedValue: CFTypeRef?
        let status = AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedUIElementAttribute as CFString,
            &focusedValue
        )
        let targetElement: AXUIElement
        if status == .success, let focusedValue {
            targetElement = focusedValue as! AXUIElement
        } else {
            let systemWide = AXUIElementCreateSystemWide()
            var sysFocused: CFTypeRef?
            guard AXUIElementCopyAttributeValue(
                systemWide,
                kAXFocusedUIElementAttribute as CFString,
                &sysFocused
            ) == .success, let sysFocused else {
                return nil
            }
            targetElement = sysFocused as! AXUIElement
        }

        var selectedValue: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            targetElement,
            kAXSelectedTextAttribute as CFString,
            &selectedValue
        ) == .success, let text = selectedValue as? String else {
            return nil
        }

        let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return nil }
        // Guard against accidentally huge selections stalling local LLM latency.
        return String(text.prefix(4000))
    }
}
