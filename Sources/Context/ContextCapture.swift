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
    var focusedPID: pid_t = 0
    var isFloatingOverlay: Bool = false
    var preexistingMarkedRange: NSRange? = nil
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
        "dev.baocode.desktop", // BaoCode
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

    static func builtInBundleIDs(for scene: WritingScene) -> [String] {
        switch scene {
        case .general: []
        case .chat: Array(chatBundles).sorted()
        case .email: Array(emailBundles).sorted()
        case .code: Array(codeBundles).sorted()
        case .document: Array(documentBundles).sorted()
        }
    }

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
    nonisolated static let launcherBundles: Set<String> = [
        "com.apple.Spotlight",
        "com.apple.campo", // macOS 27+ Spotlight / Siri AI overlay host
        "com.raycast.macos",
        "com.runningwithcrayons.Alfred",
        "com.runningwithcrayons.Alfred-3",
        "at.obdev.LaunchBar",
        "com.blacktree.Quicksilver"
    ]

    private nonisolated static let floatingWindowSubroles: Set<String> = [
        kAXFloatingWindowSubrole as String,
        kAXSystemFloatingWindowSubrole as String,
        kAXSystemDialogSubrole as String
    ]

    private nonisolated static let axMessagingTimeoutSeconds: Float = 0.15
    private static var manualAccessibilityEnabledPIDs: Set<pid_t> = []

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

    nonisolated static func isLauncherBundle(_ bundleID: String) -> Bool {
        if launcherBundles.contains(bundleID) {
            return true
        }
        return bundleID.hasPrefix("com.runningwithcrayons.Alfred")
    }

    /// Identifies helper processes owned by the frontmost app (XPC services or nested helper `.app`
    /// bundles such as Electron/Chromium/Qt/QQNT renderer helpers) so their focused controls are
    /// treated as part of the frontmost app rather than an external non-activating overlay.
    nonisolated static func isEmbeddedHelperBundle(
        focusedBundleURL: URL?,
        frontmostBundleURL: URL?
    ) -> Bool {
        guard let focusedBundleURL else { return false }
        if focusedBundleURL.pathExtension == "xpc" {
            return true
        }
        guard let frontmostBundleURL else { return false }
        let frontPath = frontmostBundleURL.standardizedFileURL.path
        let focusedPath = focusedBundleURL.standardizedFileURL.path
        return !frontPath.isEmpty && focusedPath.hasPrefix(frontPath + "/")
    }

    /// Classifies whether the focused input belongs to an ephemeral floating overlay
    /// (Spotlight, Raycast, Alfred, menu-bar popovers, or floating panels) where IME
    /// activation nudges or re-activation after blur would dismiss the overlay or paste
    /// into the wrong background window.
    nonisolated static func classifyFloatingOverlay(
        frontmostPID: pid_t,
        focusedPID: pid_t,
        focusedBundleID: String,
        isFocusedProcessXPC: Bool = false,
        windowRole: String? = nil,
        windowSubrole: String? = nil,
        hasPopoverAncestor: Bool = false
    ) -> Bool {
        if isLauncherBundle(focusedBundleID) {
            return true
        }
        if focusedPID > 0, frontmostPID > 0, focusedPID != frontmostPID, !isFocusedProcessXPC {
            return true
        }
        if hasPopoverAncestor || windowRole == (kAXPopoverRole as String) {
            return true
        }
        if let windowSubrole, floatingWindowSubroles.contains(windowSubrole) {
            return true
        }
        return false
    }

    /// Pure focus-match policy verifying that the captured target still owns keyboard focus
    /// before pasting via TextInjector.
    nonisolated static func evaluateTargetStillFocused(
        targetPID: pid_t,
        focusedPID: pid_t,
        isFloatingOverlay: Bool,
        isLauncher: Bool = false,
        currentFrontPID: pid_t,
        currentFocusedPID: pid_t?,
        currentFocusIsOverlay: Bool = false
    ) -> Bool {
        if targetPID == 0 && focusedPID == 0 {
            return true
        }
        // Non-activating overlay (e.g. Spotlight / menu-bar popover over another frontmost app):
        // require the overlay's own PID to still hold system focus so dismissing it never pastes
        // into the underlying frontmost app.
        if focusedPID > 0, targetPID > 0, focusedPID != targetPID {
            return currentFocusedPID == focusedPID
        }
        guard targetPID == 0 || currentFrontPID == targetPID else {
            return false
        }
        // Abort if a different process took system focus as a non-activating overlay (e.g. Spotlight
        // opened mid-polish over the original app).
        if let currentFocusedPID, currentFocusedPID > 0, focusedPID > 0, currentFocusedPID != focusedPID {
            return false
        }
        // For in-app popovers / floating panels (same PID as host app, not a standalone launcher),
        // require focus to remain inside an overlay so closing the popover never pastes into the main document.
        if isFloatingOverlay && !isLauncher {
            return currentFocusIsOverlay
        }
        return true
    }

    static func isTargetStillFocused(for context: CapturedContext) -> Bool {
        let currentFrontApp = NSWorkspace.shared.frontmostApplication
        let currentFrontPID = currentFrontApp?.processIdentifier ?? 0
        var currentFocusedPID: pid_t?
        var currentFocusedIsHelper = false
        var currentFocusIsOverlay = false

        if AXIsProcessTrusted(), let focusedElement = copySystemFocusedElement() {
            AXUIElementSetMessagingTimeout(focusedElement, axMessagingTimeoutSeconds)
            var pid: pid_t = 0
            if AXUIElementGetPid(focusedElement, &pid) == .success, pid > 0 {
                currentFocusedPID = pid
                if pid != currentFrontPID, let focusedApp = NSRunningApplication(processIdentifier: pid) {
                    currentFocusedIsHelper = isEmbeddedHelperBundle(
                        focusedBundleURL: focusedApp.bundleURL,
                        frontmostBundleURL: currentFrontApp?.bundleURL
                    )
                }
            }
            if context.isFloatingOverlay {
                let win = copyWindow(of: focusedElement)
                if let win {
                    AXUIElementSetMessagingTimeout(win, axMessagingTimeoutSeconds)
                }
                let winRole = win.flatMap { copyStringAttribute($0, kAXRoleAttribute as CFString) }
                let winSubrole = win.flatMap { copyStringAttribute($0, kAXSubroleAttribute as CFString) }
                let focusedBundle = (currentFocusedPID.flatMap { NSRunningApplication(processIdentifier: $0)?.bundleIdentifier })
                    ?? (currentFrontApp?.bundleIdentifier ?? "")
                let directOverlay = classifyFloatingOverlay(
                    frontmostPID: currentFrontPID,
                    focusedPID: currentFocusedPID ?? 0,
                    focusedBundleID: focusedBundle,
                    isFocusedProcessXPC: currentFocusedIsHelper,
                    windowRole: winRole,
                    windowSubrole: winSubrole,
                    hasPopoverAncestor: false
                )
                currentFocusIsOverlay = directOverlay || elementHasPopoverAncestor(focusedElement)
            }
        }

        return evaluateTargetStillFocused(
            targetPID: context.targetPID,
            focusedPID: context.focusedPID,
            isFloatingOverlay: context.isFloatingOverlay,
            isLauncher: isLauncherBundle(context.bundleID),
            currentFrontPID: currentFrontPID,
            currentFocusedPID: currentFocusedIsHelper ? currentFrontPID : currentFocusedPID,
            currentFocusIsOverlay: currentFocusIsOverlay
        )
    }

    static func capture(
        overrides: [AppStyleRule],
        readSelection: Bool,
        requestedMode: DictationMode? = nil,
        translationTargetLanguage: TranslationLanguage? = nil
    ) -> CapturedContext {
        guard let frontApp = NSWorkspace.shared.frontmostApplication else {
            return CapturedContext(
                bundleID: "",
                appName: "Unknown",
                windowTitle: "",
                scene: .general,
                customInstruction: "",
                selectedText: "",
                targetPID: 0,
                focusedPID: 0,
                isFloatingOverlay: false,
                requestedMode: requestedMode,
                translationTargetLanguage: translationTargetLanguage
            )
        }

        let frontBundleID = frontApp.bundleIdentifier ?? ""
        let frontAppName = frontApp.localizedName ?? frontBundleID
        let frontPID = frontApp.processIdentifier

        var effectiveBundleID = frontBundleID
        var effectiveAppName = frontAppName
        var focusedPID: pid_t = frontPID
        var isFocusedXPC = false
        var windowRole: String?
        var windowSubrole: String?
        var hasPopoverAncestor = false
        var windowTitle = ""
        var selectedText = ""
        var preexistingMarkedRange: NSRange? = nil

        if AXIsProcessTrusted() {
            let frontAppElement = AXUIElementCreateApplication(frontPID)
            AXUIElementSetMessagingTimeout(frontAppElement, axMessagingTimeoutSeconds)

            // Enable accessibility tree once per running Chromium/Electron PID so AXSelectedText
            // works without Cmd+C and without repeating cross-process IPC on every hotkey press.
            if chromiumOrElectronPrefixes.contains(where: { frontBundleID.hasPrefix($0) }),
               !manualAccessibilityEnabledPIDs.contains(frontPID) {
                if manualAccessibilityEnabledPIDs.count >= 64 {
                    manualAccessibilityEnabledPIDs.removeAll(keepingCapacity: true)
                }
                if AXUIElementSetAttributeValue(
                    frontAppElement,
                    "AXManualAccessibility" as CFString,
                    kCFBooleanTrue
                ) == .success {
                    manualAccessibilityEnabledPIDs.insert(frontPID)
                }
            }

            // Query system-wide focused element first so non-activating overlays (e.g. Spotlight,
            // menu-bar popovers) are inspected directly instead of reading stale selection from the
            // underlying frontmost app.
            let focusedElement = copySystemFocusedElement() ?? copyAppFocusedElement(frontAppElement)

            if let focusedElement {
                AXUIElementSetMessagingTimeout(focusedElement, axMessagingTimeoutSeconds)
                var pid: pid_t = 0
                if AXUIElementGetPid(focusedElement, &pid) == .success, pid > 0 {
                    focusedPID = pid
                    if pid != frontPID, let focusedApp = NSRunningApplication(processIdentifier: pid) {
                        isFocusedXPC = isEmbeddedHelperBundle(
                            focusedBundleURL: focusedApp.bundleURL,
                            frontmostBundleURL: frontApp.bundleURL
                        )
                        if !isFocusedXPC {
                            effectiveBundleID = focusedApp.bundleIdentifier ?? frontBundleID
                            effectiveAppName = focusedApp.localizedName ?? effectiveBundleID
                        }
                    }
                }

                let focusedWindow: AXUIElement?
                if let directWin = copyWindow(of: focusedElement) {
                    focusedWindow = directWin
                } else {
                    let pidAppElement = (focusedPID == frontPID) ? frontAppElement : {
                        let el = AXUIElementCreateApplication(focusedPID)
                        AXUIElementSetMessagingTimeout(el, axMessagingTimeoutSeconds)
                        return el
                    }()
                    focusedWindow = copyFocusedWindow(of: pidAppElement)
                }
                if let focusedWindow {
                    AXUIElementSetMessagingTimeout(focusedWindow, axMessagingTimeoutSeconds)
                    let meta = copyWindowMetadata(focusedWindow)
                    windowRole = meta.role
                    windowSubrole = meta.subrole
                    windowTitle = meta.title
                }

                // Skip walking the AX parent chain when bundle/PID/window metadata already classifies
                // this focus target as a floating overlay.
                let alreadyOverlay = classifyFloatingOverlay(
                    frontmostPID: frontPID,
                    focusedPID: focusedPID,
                    focusedBundleID: effectiveBundleID,
                    isFocusedProcessXPC: isFocusedXPC,
                    windowRole: windowRole,
                    windowSubrole: windowSubrole,
                    hasPopoverAncestor: false
                )
                if !alreadyOverlay {
                    hasPopoverAncestor = elementHasPopoverAncestor(focusedElement)
                }

                if readSelection && requestedMode != .translation {
                    selectedText = readSelectedText(from: focusedElement) ?? ""
                }
                if requestedMode != .translation && selectedText.isEmpty {
                    preexistingMarkedRange = readMarkedTextRange(from: focusedElement)
                }
            } else if let focusedWindow = copyFocusedWindow(of: frontAppElement) {
                AXUIElementSetMessagingTimeout(focusedWindow, axMessagingTimeoutSeconds)
                let meta = copyWindowMetadata(focusedWindow)
                windowRole = meta.role
                windowSubrole = meta.subrole
                windowTitle = meta.title
            }
        }

        let isFloatingOverlay = classifyFloatingOverlay(
            frontmostPID: frontPID,
            focusedPID: focusedPID,
            focusedBundleID: effectiveBundleID,
            isFocusedProcessXPC: isFocusedXPC,
            windowRole: windowRole,
            windowSubrole: windowSubrole,
            hasPopoverAncestor: hasPopoverAncestor
        )

        let classified = SceneClassifier.classify(
            bundleID: effectiveBundleID,
            windowTitle: windowTitle,
            overrides: overrides
        )

        return CapturedContext(
            bundleID: effectiveBundleID,
            appName: effectiveAppName,
            windowTitle: windowTitle,
            scene: classified.scene,
            customInstruction: classified.customInstruction,
            selectedText: selectedText,
            targetPID: frontPID,
            focusedPID: isFocusedXPC ? frontPID : focusedPID,
            isFloatingOverlay: isFloatingOverlay,
            preexistingMarkedRange: preexistingMarkedRange,
            requestedMode: requestedMode,
            translationTargetLanguage: translationTargetLanguage
        )
    }

    private static func asAXUIElement(_ value: CFTypeRef?) -> AXUIElement? {
        guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else {
            return nil
        }
        return (value as! AXUIElement)
    }

    /// Reads window role, subrole, and title in a single batched cross-process AX IPC call.
    private static func copyWindowMetadata(_ window: AXUIElement) -> (role: String?, subrole: String?, title: String) {
        let attrs = [
            kAXRoleAttribute as CFString,
            kAXSubroleAttribute as CFString,
            kAXTitleAttribute as CFString
        ] as CFArray
        var values: CFArray?
        if AXUIElementCopyMultipleAttributeValues(window, attrs, [], &values) == .success,
           let list = values as? [Any], list.count == 3 {
            let role = list[0] as? String
            let subrole = list[1] as? String
            let title = (list[2] as? String) ?? ""
            return (role, subrole, title)
        }
        return (
            copyStringAttribute(window, kAXRoleAttribute as CFString),
            copyStringAttribute(window, kAXSubroleAttribute as CFString),
            copyStringAttribute(window, kAXTitleAttribute as CFString) ?? ""
        )
    }

    private static func copySystemFocusedElement() -> AXUIElement? {
        let systemWide = AXUIElementCreateSystemWide()
        AXUIElementSetMessagingTimeout(systemWide, axMessagingTimeoutSeconds)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            systemWide,
            kAXFocusedUIElementAttribute as CFString,
            &value
        ) == .success else {
            return nil
        }
        return asAXUIElement(value)
    }

    private static func copyAppFocusedElement(_ appElement: AXUIElement) -> AXUIElement? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedUIElementAttribute as CFString,
            &value
        ) == .success else {
            return nil
        }
        return asAXUIElement(value)
    }

    private static func copyWindow(of element: AXUIElement) -> AXUIElement? {
        var value: CFTypeRef?
        if AXUIElementCopyAttributeValue(element, kAXWindowAttribute as CFString, &value) == .success,
           let win = asAXUIElement(value) {
            return win
        }
        let role = copyStringAttribute(element, kAXRoleAttribute as CFString)
        if role == (kAXWindowRole as String) || role == (kAXPopoverRole as String) {
            return element
        }
        return nil
    }

    private static func copyFocusedWindow(of appElement: AXUIElement) -> AXUIElement? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedWindowAttribute as CFString,
            &value
        ) == .success else {
            return nil
        }
        return asAXUIElement(value)
    }

    private static func copyStringAttribute(_ element: AXUIElement, _ attribute: CFString) -> String? {
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, attribute, &value) == .success else {
            return nil
        }
        return value as? String
    }

    private static func elementHasPopoverAncestor(_ element: AXUIElement) -> Bool {
        var current = element
        for _ in 0..<6 {
            AXUIElementSetMessagingTimeout(current, axMessagingTimeoutSeconds)
            let role = copyStringAttribute(current, kAXRoleAttribute as CFString)
            if role == (kAXPopoverRole as String) {
                return true
            }
            if role == (kAXWindowRole as String) || role == (kAXApplicationRole as String) {
                return false
            }
            var parentValue: CFTypeRef?
            guard AXUIElementCopyAttributeValue(
                current,
                kAXParentAttribute as CFString,
                &parentValue
            ) == .success, let parent = asAXUIElement(parentValue) else {
                return false
            }
            if CFEqual(parent, current) {
                return false
            }
            current = parent
        }
        return false
    }

    /// Reads `AXTextInputMarkedRange` on the focused control to detect uncommitted keyboard IME
    /// preedit (e.g. Chinese Pinyin, Japanese Kana, dead keys) active when dictation starts.
    private static func readMarkedTextRange(from targetElement: AXUIElement) -> NSRange? {
        var rawValue: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            targetElement,
            "AXTextInputMarkedRange" as CFString,
            &rawValue
        ) == .success,
        let rawValue,
        CFGetTypeID(rawValue) == AXValueGetTypeID() else {
            return nil
        }
        var cfRange = CFRange(location: 0, length: 0)
        guard AXValueGetValue(rawValue as! AXValue, .cfRange, &cfRange) else {
            return nil
        }
        let range = NSRange(location: cfRange.location, length: cfRange.length)
        return IMEBridge.hasLiveMarkedRange(range) ? range : nil
    }

    private static func readSelectedText(from targetElement: AXUIElement) -> String? {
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
