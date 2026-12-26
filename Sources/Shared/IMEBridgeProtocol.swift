import Foundation

/// Shared IPC contract between Voice More (host app) and VoiceMoreIME (InputMethodKit companion).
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
        static let cancel = Notification.Name("com.voicemore.ime.cancel")
        static let ack = Notification.Name("com.voicemore.ime.ack")
        static let userInterrupted = Notification.Name("com.voicemore.ime.userInterrupted")
        static let nudge = Notification.Name("com.voicemore.ime.nudge")
    }

    enum Key {
        static let sessionID = "sessionID"
        static let text = "text"
        static let seq = "seq"
        static let kind = "kind"
        static let ok = "ok"
        static let hasClient = "hasClient"
        static let clientBundleID = "clientBundleID"
        static let targetPID = "targetPID"
        static let hostPID = "hostPID"
        static let restoreInputSourceID = "restoreInputSourceID"
    }
}
