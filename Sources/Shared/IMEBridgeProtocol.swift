import Foundation

/// Shared IPC contract between Voice More (host app) and VoiceMoreIME
/// (non-keyboard palette InputMethodKit companion).
/// Uses DistributedNotificationCenter with immediate delivery for sub-5ms cross-process messaging.
enum IMEBridge {
    static let hostBundleID = "com.voicemore.app"
    static let imeBundleID = "com.voicemore.inputmethod.VoiceMore"
    static let imeInputSourceID = "com.voicemore.inputmethod.VoiceMore"
    static let connectionName = "com.voicemore.inputmethod.VoiceMore_Connection"
    static let imeAppName = "VoiceMoreIME.app"

    static var installedIMEURL: URL {
        FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Input Methods", isDirectory: true)
            .appendingPathComponent(imeAppName, isDirectory: true)
    }

    enum NotificationName {
        static let ping = Notification.Name("com.voicemore.ime.ping")
        static let pong = Notification.Name("com.voicemore.ime.pong")
        static let ready = Notification.Name("com.voicemore.ime.ready")
        static let updateMarked = Notification.Name("com.voicemore.ime.updateMarked")
        static let commit = Notification.Name("com.voicemore.ime.commit")
        static let commitCurrent = Notification.Name("com.voicemore.ime.commitCurrent")
        static let cancel = Notification.Name("com.voicemore.ime.cancel")
        static let ack = Notification.Name("com.voicemore.ime.ack")
        static let userInterrupted = Notification.Name("com.voicemore.ime.userInterrupted")
    }

    enum Key {
        static let sessionID = "sessionID"
        static let text = "text"
        static let seq = "seq"
        static let kind = "kind"
        static let ok = "ok"
        static let hasClient = "hasClient"
        static let clientBundleID = "clientBundleID"
        static let hostPID = "hostPID"
    }

    /// HIToolbox's `IMKInputSession_Modern` maps 64-bit `NSNotFound` to 32-bit `0x7fffffff`
    /// (`Int32.max`) across XPC replies; treat both as invalid/not-found sentinels.
    nonisolated static func isInvalidIMKIndex(_ value: Int) -> Bool {
        value == NSNotFound || value == Int(Int32.max) || value < 0
    }

    /// Returns true only when `range` represents a live, non-empty IMK range.
    /// Handles AppKit (`{NSNotFound, 0}`), HIToolbox 32-bit sentinel (`{0x7fffffff, ...}`),
    /// and Flutter (`{0, 0}` when not composing).
    nonisolated static func hasLiveMarkedRange(_ range: NSRange) -> Bool {
        !isInvalidIMKIndex(range.location)
            && !isInvalidIMKIndex(range.length)
            && range.length > 0
    }

    /// When VoiceMoreIME previously inserted marked text, committing is safe only while the client
    /// still reports a live marked range. If no marked draft was written (single-shot commit),
    /// inserting at the current caret is always valid.
    nonisolated static func shouldInsertCommit(
        hadLocalMarkedText: Bool,
        clientMarkedRange: NSRange
    ) -> Bool {
        hadLocalMarkedText ? hasLiveMarkedRange(clientMarkedRange) : true
    }

    /// Cross-checks live `IMKTextInput` queries (`markedRange` and `attributedSubstring`) because
    /// HIToolbox's `IMKInputSession_Modern.markedRange()` reads a cached ivar without querying the
    /// client's `NSTextInputClient.markedRange()`, and `client.length()` returns `0` on clients
    /// like Flutter that do not implement optional document-length accessors.
    /// Verifying the live substring detects cleared/modified drafts AND Flutter's
    /// `TextInputModel::SetText` corruption (`selection_.base_ > text_.size()`, where Flutter's
    /// `attributedSubstringForProposedRange:` returns `nil` because `range.location >= text.length`).
    nonisolated static func isClientMarkedDraftSafeToCommit(
        expectedMarkedText: String,
        markedRange: NSRange,
        supportsDocumentAccess: Bool,
        substringAtMarkedRange: String?,
        substringBeforeCaret: String?
    ) -> Bool {
        guard !expectedMarkedText.isEmpty else { return true }
        guard hasLiveMarkedRange(markedRange) else { return false }

        if let sub = substringAtMarkedRange, sub == expectedMarkedText {
            return true
        }
        if let beforeCaret = substringBeforeCaret, beforeCaret == expectedMarkedText {
            return true
        }

        // If the client returned non-nil text that doesn't match, or supports TSMDocumentAccess
        // and returned nil for the expected marked range (e.g. Flutter's attributedSubstring
        // returns nil when range.location >= text_.size()), the marked draft is no longer live.
        if substringAtMarkedRange != nil || substringBeforeCaret != nil || supportsDocumentAccess {
            return false
        }

        return true
    }
}

/// Bounded FIFO tracker for ended IME dictation sessions (committed, cancelled, interrupted, or
/// deactivated) so late out-of-order distributed notifications can never resurrect marked text.
struct IMEEndedSessionTracker: Sendable {
    private let capacity: Int
    private var order: [String] = []
    private var lookup: Set<String> = []

    init(capacity: Int = 32) {
        self.capacity = max(1, capacity)
    }

    mutating func markEnded(_ sessionID: String) {
        guard !sessionID.isEmpty, lookup.insert(sessionID).inserted else { return }
        order.append(sessionID)
        if order.count > capacity {
            let evicted = order.removeFirst()
            lookup.remove(evicted)
        }
    }

    func isEnded(_ sessionID: String) -> Bool {
        !sessionID.isEmpty && lookup.contains(sessionID)
    }
}
