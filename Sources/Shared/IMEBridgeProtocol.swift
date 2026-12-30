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

    /// Returns true only when the client reports a live, non-empty marked range.
    /// Checking both `location != NSNotFound` and `length > 0` handles both AppKit clients
    /// (`{NSNotFound, 0}`) and cross-platform clients like Flutter (`{0, 0}` when not composing).
    nonisolated static func hasLiveMarkedRange(_ range: NSRange) -> Bool {
        range.location != NSNotFound && range.length > 0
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
