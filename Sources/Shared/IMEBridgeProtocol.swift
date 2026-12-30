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
        static let targetBundleID = "targetBundleID"
        static let preexistingMarkedLocation = "preexistingMarkedLocation"
        static let preexistingMarkedLength = "preexistingMarkedLength"
        static let hostPID = "hostPID"
    }

    /// Parses an optional pre-existing keyboard IME marked range (captured via AXTextInputMarkedRange)
    /// from an IPC notification payload, returning `nil` if absent or invalid.
    nonisolated static func parsePreexistingMarkedRange(from info: [AnyHashable: Any]) -> NSRange? {
        guard let loc = info[Key.preexistingMarkedLocation] as? Int,
              let len = info[Key.preexistingMarkedLength] as? Int else {
            return nil
        }
        let range = NSRange(location: loc, length: len)
        return hasLiveMarkedRange(range) ? range : nil
    }

    /// Verifies that an incoming IME command targets the currently attached IMK client bundle
    /// so a rapid Cmd+Tab app switch between host focus check and IPC delivery never writes
    /// into the newly activated app.
    nonisolated static func matchesClientBundle(
        expectedTargetBundleID: String?,
        clientBundleID: String?
    ) -> Bool {
        guard let expected = expectedTargetBundleID, !expected.isEmpty else {
            return true
        }
        guard let actual = clientBundleID, !actual.isEmpty else {
            return true
        }
        return expected == actual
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

    private nonisolated static func normalizeNewlinesToSpace(_ text: String) -> String {
        text.replacingOccurrences(of: "\r\n", with: " ")
            .replacingOccurrences(of: "\r", with: " ")
            .replacingOccurrences(of: "\n", with: " ")
            .replacingOccurrences(of: "\u{00A0}", with: " ")
    }

    private nonisolated static func stripNewlines(_ text: String) -> String {
        text.replacingOccurrences(of: "\r", with: "")
            .replacingOccurrences(of: "\n", with: "")
            .replacingOccurrences(of: "\u{00A0}", with: " ")
    }

    /// Returns true when a live `attributedSubstring` returned by the IMK client is consistent
    /// with `expected` marked text:
    /// - exact equality,
    /// - NBSP / newline-normalized equality (HTML contenteditable & single-line fields),
    /// - non-empty prefix match (`maxLength`-clamped fields & Chromium async renderer lag),
    /// - >=4-character suffix match (virtualized editors returning only a tail window around caret).
    nonisolated static func matchesClientMarkedSubstring(expected: String, actual: String) -> Bool {
        guard !expected.isEmpty, !actual.isEmpty else { return false }
        if actual == expected {
            return true
        }

        let normSpaceExpected = normalizeNewlinesToSpace(expected)
        let normSpaceActual = normalizeNewlinesToSpace(actual)
        if normSpaceActual == normSpaceExpected {
            return true
        }

        let strippedExpected = stripNewlines(expected)
        let strippedActual = stripNewlines(actual)
        if strippedActual == strippedExpected {
            return true
        }

        let minPrefixCount = min(2, normSpaceExpected.count)
        if normSpaceActual.count >= minPrefixCount && normSpaceExpected.hasPrefix(normSpaceActual) {
            return true
        }
        let minStrippedPrefixCount = min(2, strippedExpected.count)
        if strippedActual.count >= minStrippedPrefixCount && strippedExpected.hasPrefix(strippedActual) {
            return true
        }

        if normSpaceActual.count >= 4 && normSpaceExpected.hasSuffix(normSpaceActual) {
            return true
        }
        if strippedActual.count >= 4 && strippedExpected.hasSuffix(strippedActual) {
            return true
        }

        return false
    }

    /// Cross-checks live `IMKTextInput` queries (`markedRange` and `attributedSubstring`) because
    /// HIToolbox's `IMKInputSession_Modern.markedRange()` reads a cached ivar without querying the
    /// client's `NSTextInputClient.markedRange()`, and `client.length()` returns `0` on clients
    /// like Flutter that do not implement optional document-length accessors.
    /// - When a client previously confirmed live `attributedSubstring` echoing after `setMarkedText`
    ///   (e.g. Flutter / AppKit), receiving `nil` across all probes proves the draft vanished or
    ///   the client's `TextInputModel` range is out-of-bounds (BaoCode crash state).
    /// - When a client never exposed marked text via `attributedSubstring` (e.g. Chromium async
    ///   `TextInputState` or virtualized editors like Monaco / Google Docs), all-`nil` probes fall
    ///   back to the live `markedRange` without false-negative clipboard fallbacks.
    nonisolated static func isClientMarkedDraftSafeToCommit(
        expectedMarkedText: String,
        markedRange: NSRange,
        clientVerifiedLiveSubstring: Bool,
        substringAtMarkedRange: String?,
        substringBeforeCaret: String?,
        tailSubstringBeforeCaret: String? = nil
    ) -> Bool {
        guard !expectedMarkedText.isEmpty else { return true }
        guard hasLiveMarkedRange(markedRange) else { return false }

        if let sub = substringAtMarkedRange,
           matchesClientMarkedSubstring(expected: expectedMarkedText, actual: sub) {
            return true
        }
        if let beforeCaret = substringBeforeCaret,
           matchesClientMarkedSubstring(expected: expectedMarkedText, actual: beforeCaret) {
            return true
        }
        if let tail = tailSubstringBeforeCaret,
           matchesClientMarkedSubstring(expected: expectedMarkedText, actual: tail) {
            return true
        }

        // If the client returned non-nil text (including "") that does not match our draft,
        // the marked text was replaced, cleared, or edited outside VoiceMoreIME.
        if substringAtMarkedRange != nil || substringBeforeCaret != nil || tailSubstringBeforeCaret != nil {
            return false
        }

        return !clientVerifiedLiveSubstring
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
