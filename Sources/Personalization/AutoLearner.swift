import AppKit
import ApplicationServices
import Foundation

struct LearnedCorrection: Equatable, Hashable, Sendable {
    let spokenForm: String
    let writtenForm: String
}

/// Pure diff extractor that detects tight post-dictation user spelling/term corrections
/// while ignoring unrelated surrounding text or large rewrites.
enum CorrectionExtractor {
    private static let punctuationSet = CharacterSet.punctuationCharacters
        .union(.whitespacesAndNewlines)
        .union(CharacterSet(charactersIn: "，。！？、；：“”‘’（）【】《》—…"))

    /// Compares the text Voice More inserted against the focused text field's value read ~12 seconds later.
    static func extractCorrections(
        inserted: String,
        fieldValueAfterEdit: String
    ) -> [LearnedCorrection] {
        let orig = inserted.trimmingCharacters(in: .whitespacesAndNewlines)
        let field = fieldValueAfterEdit
        guard orig.count >= 2, orig.count <= 800, !field.isEmpty else { return [] }
        // Exact match means user didn't modify the dictated text.
        if field.contains(orig) { return [] }

        // Locate the edited window corresponding to `orig` inside a potentially larger text field.
        guard let candidateWindow = locateEditedWindow(inserted: orig, in: field) else {
            return []
        }

        return diffSingleSpanCorrection(original: orig, edited: candidateWindow)
    }

    private static func locateEditedWindow(inserted: String, in field: String) -> String? {
        let trimmedField = field.trimmingCharacters(in: .whitespacesAndNewlines)
        // If field length is close to inserted text, compare directly.
        if abs(trimmedField.count - inserted.count) <= max(24, inserted.count / 2) {
            return trimmedField
        }

        // Try anchoring by leading or trailing 6-character context slice.
        let anchorLen = min(8, max(3, inserted.count / 3))
        let prefixAnchor = String(inserted.prefix(anchorLen))
        let suffixAnchor = String(inserted.suffix(anchorLen))

        if let startRange = field.range(of: prefixAnchor, options: .backwards) {
            let maxEndOffset = min(
                field.distance(from: startRange.lowerBound, to: field.endIndex),
                inserted.count + 24
            )
            let endIdx = field.index(startRange.lowerBound, offsetBy: maxEndOffset)
            let slice = String(field[startRange.lowerBound..<endIdx])
            if let suffixRange = slice.range(of: suffixAnchor, options: .backwards) {
                return String(slice[..<suffixRange.upperBound])
            }
            return slice.trimmingCharacters(in: .whitespacesAndNewlines)
        }

        if let endRange = field.range(of: suffixAnchor, options: .backwards) {
            let dist = field.distance(from: field.startIndex, to: endRange.upperBound)
            let windowLen = min(dist, inserted.count + 20)
            let startIdx = field.index(endRange.upperBound, offsetBy: -windowLen)
            return String(field[startIdx..<endRange.upperBound]).trimmingCharacters(in: .whitespacesAndNewlines)
        }

        return nil
    }

    private static func diffSingleSpanCorrection(original: String, edited: String) -> [LearnedCorrection] {
        guard original != edited else { return [] }

        let origChars = Array(original)
        let editChars = Array(edited)

        var prefixLen = 0
        while prefixLen < origChars.count && prefixLen < editChars.count
                && origChars[prefixLen] == editChars[prefixLen] {
            prefixLen += 1
        }

        var suffixLen = 0
        while suffixLen < (origChars.count - prefixLen)
                && suffixLen < (editChars.count - prefixLen)
                && origChars[origChars.count - 1 - suffixLen] == editChars[editChars.count - 1 - suffixLen] {
            suffixLen += 1
        }

        // Expand ASCII word boundaries so partial-word diffs (e.g. "kuber" -> "Kuber") capture the whole token.
        var origStart = prefixLen
        var editStart = prefixLen
        while origStart > 0 && editStart > 0 && isASCIIWordChar(origChars[origStart - 1]) {
            origStart -= 1
            editStart -= 1
        }

        var origEnd = origChars.count - suffixLen
        var editEnd = editChars.count - suffixLen
        while origEnd < origChars.count && editEnd < editChars.count && isASCIIWordChar(origChars[origEnd]) {
            origEnd += 1
            editEnd += 1
        }

        let spokenRaw = String(origChars[origStart..<origEnd]).trimmingCharacters(in: punctuationSet)
        let writtenRaw = String(editChars[editStart..<editEnd]).trimmingCharacters(in: punctuationSet)

        // Filter out pure deletions, pure insertions, punctuation-only tweaks, or long sentence rewrites.
        guard !spokenRaw.isEmpty,
              !writtenRaw.isEmpty,
              spokenRaw != writtenRaw,
              spokenRaw.count <= 24,
              writtenRaw.count <= 24,
              writtenRaw.count >= 2 else {
            return []
        }

        // Require meaningful shared surrounding context unless the entire dictation itself was a single short term.
        let sharedContext = origStart + (origChars.count - origEnd)
        let isSingleTerm = origChars.count <= 20
        guard isSingleTerm || sharedContext >= 2 else {
            return []
        }

        // Ignore purely numeric edits (e.g. user changing "3点" to "4点").
        if spokenRaw.allSatisfy(\.isNumber) && writtenRaw.allSatisfy(\.isNumber) {
            return []
        }

        return [LearnedCorrection(spokenForm: spokenRaw, writtenForm: writtenRaw)]
    }

    private static func isASCIIWordChar(_ ch: Character) -> Bool {
        guard let scalar = ch.unicodeScalars.first, ch.unicodeScalars.count == 1 else { return false }
        return CharacterSet.alphanumerics.contains(scalar) && scalar.isASCII
            || ch == "_" || ch == "-"
    }
}

/// Observes the focused text field ~12 seconds after a dictation finishes to detect user spelling fixes
/// via macOS Accessibility and automatically propose/add them to the Personal Dictionary.
@MainActor
final class PostDictationEditObserver {
    private static let excludedBundles: Set<String> = [
        "com.apple.Terminal",
        "com.googlecode.iterm2",
        "com.mitchellh.ghostty",
        "dev.warp.Warp-Stable",
        "net.kovidgoyal.kitty",
        "org.alacritty",
        "com.1password.1password",
        "com.bitwarden.desktop"
    ]

    private var observationTask: Task<Void, Never>?

    func cancel() {
        observationTask?.cancel()
        observationTask = nil
    }

    func scheduleObservation(
        targetPID: pid_t,
        bundleID: String,
        insertedText: String,
        delaySeconds: Double = 12.0,
        onLearned: @escaping @MainActor ([LearnedCorrection]) -> Void
    ) {
        cancel()
        guard targetPID > 0,
              !Self.excludedBundles.contains(bundleID),
              !insertedText.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty,
              AXIsProcessTrusted() else {
            return
        }

        observationTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(delaySeconds))
            guard !Task.isCancelled, self != nil else { return }

            // Only read if the same app is still active or still exposes a non-secure focused field.
            guard let fieldValue = Self.readFocusedFieldValue(pid: targetPID) else { return }
            let corrections = CorrectionExtractor.extractCorrections(
                inserted: insertedText,
                fieldValueAfterEdit: fieldValue
            )
            guard !corrections.isEmpty else { return }
            onLearned(corrections)
        }
    }

    private static func readFocusedFieldValue(pid: pid_t) -> String? {
        let appElement = AXUIElementCreateApplication(pid)
        var focusedValue: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedUIElementAttribute as CFString,
            &focusedValue
        ) == .success, let focusedValue else {
            return nil
        }
        let element = focusedValue as! AXUIElement

        // Never inspect password / secure fields.
        var roleValue: CFTypeRef?
        if AXUIElementCopyAttributeValue(element, kAXRoleAttribute as CFString, &roleValue) == .success,
           let role = roleValue as? String,
           role == "AXSecureTextField" {
            return nil
        }

        var valueRef: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, kAXValueAttribute as CFString, &valueRef) == .success,
              let text = valueRef as? String else {
            return nil
        }
        guard text.count <= 20_000 else {
            return String(text.suffix(4_000))
        }
        return text
    }
}
