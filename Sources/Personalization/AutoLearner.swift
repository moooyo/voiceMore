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
        // If field length is close to inserted text and shares its line shape, compare directly.
        let lineShapeMatches = inserted.contains(where: \.isNewline) || !trimmedField.contains(where: \.isNewline)
        if lineShapeMatches && abs(trimmedField.count - inserted.count) <= max(24, inserted.count / 2) {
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
            var slice = String(field[startRange.lowerBound..<endIdx])
            if let suffixRange = slice.range(of: suffixAnchor, options: .backwards) {
                return String(slice[..<suffixRange.upperBound])
            }
            if !inserted.contains(where: \.isNewline),
               let newlineIdx = slice.firstIndex(where: \.isNewline) {
                slice = String(slice[..<newlineIdx])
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

        // Filter out pure deletions, pure insertions, multiline spans, punctuation-only tweaks, or long sentence rewrites.
        guard !spokenRaw.isEmpty,
              !writtenRaw.isEmpty,
              !spokenRaw.contains(where: \.isNewline),
              !writtenRaw.contains(where: \.isNewline),
              spokenRaw != writtenRaw,
              spokenRaw.count <= 24,
              writtenRaw.count <= 24,
              writtenRaw.count >= 2 else {
            return []
        }

        // Reject pure sentence continuations or deletions where the original word was preserved
        // verbatim and extra words were merely appended/removed (e.g. "PR" -> "PR before 5pm").
        let spokenLower = spokenRaw.lowercased()
        let writtenLower = writtenRaw.lowercased()
        if writtenLower.hasPrefix(spokenLower + " ")
            || writtenLower.hasSuffix(" " + spokenLower)
            || spokenLower.hasPrefix(writtenLower + " ")
            || spokenLower.hasSuffix(" " + writtenLower) {
            return []
        }

        // Guard against unrelated word substitutions or multi-word continuations while preserving
        // ASCII spacing/typo fixes ("voice more" -> "VoiceMore") and compact cross-script term fixes ("库伯内提斯" -> "Kubernetes").
        let spokenIsASCII = spokenRaw.unicodeScalars.allSatisfy(\.isASCII)
        let writtenIsASCII = writtenRaw.unicodeScalars.allSatisfy(\.isASCII)
        let spokenWords = spokenRaw.split(whereSeparator: \.isWhitespace).count
        let writtenWords = writtenRaw.split(whereSeparator: \.isWhitespace).count
        if spokenIsASCII && writtenIsASCII {
            guard writtenWords <= spokenWords else { return [] }
            let compactSpoken = spokenLower.filter { !$0.isWhitespace }
            let compactWritten = writtenLower.filter { !$0.isWhitespace }
            guard hasReasonableSimilarity(compactSpoken, compactWritten) else { return [] }
        } else if spokenIsASCII != writtenIsASCII {
            guard writtenWords <= 2 else { return [] }
        }

        // Require meaningful shared surrounding context unless the entire dictation was a single
        // short term that still resembles the edited term (prevents learning two unrelated chat
        // messages typed back-to-back in the same input box).
        let sharedContext = origStart + (origChars.count - origEnd)
        if sharedContext < 2 {
            let isCompactSingleTerm = origChars.count <= 12
                && !spokenRaw.contains(where: { $0.isWhitespace })
                && !writtenRaw.contains(where: { $0.isWhitespace })
            guard isCompactSingleTerm && hasReasonableSimilarity(spokenLower, writtenLower) else {
                return []
            }
        }

        // Ignore purely numeric edits (e.g. user changing "3点" to "4点").
        if spokenRaw.allSatisfy(\.isNumber) && writtenRaw.allSatisfy(\.isNumber) {
            return []
        }

        return [LearnedCorrection(spokenForm: spokenRaw, writtenForm: writtenRaw)]
    }

    private static func hasReasonableSimilarity(_ a: String, _ b: String) -> Bool {
        let aChars = Array(a)
        let bChars = Array(b)
        let maxLen = max(aChars.count, bChars.count)
        guard maxLen > 0 else { return false }

        // Require normalized Levenshtein distance <= 0.5 (e.g. "kuberntes"->"kubernetes", "王晓明"->"王小明").
        var prev = Array(0...bChars.count)
        var curr = Array(repeating: 0, count: bChars.count + 1)
        for i in 1...aChars.count {
            curr[0] = i
            for j in 1...bChars.count {
                let cost = aChars[i - 1] == bChars[j - 1] ? 0 : 1
                curr[j] = min(prev[j] + 1, curr[j - 1] + 1, prev[j - 1] + cost)
            }
            swap(&prev, &curr)
        }
        return Double(prev[bChars.count]) / Double(maxLen) <= 0.5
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
    private struct SendableAXElement: @unchecked Sendable {
        let element: AXUIElement
    }

    private nonisolated static let axMessagingTimeoutSeconds: Float = 0.15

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
            // Capture the focused AXUIElement off MainActor immediately before waiting so UI never stalls.
            let initialElement = await Task.detached(priority: .utility) {
                Self.copyFocusedElement(pid: targetPID).map(SendableAXElement.init)
            }.value
            guard !Task.isCancelled, self != nil, let initialElement else { return }

            try? await Task.sleep(for: .seconds(delaySeconds))
            guard !Task.isCancelled, self != nil else { return }

            // Only read when the original target app is still frontmost so unrelated apps/fields aren't diffed.
            guard NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID else {
                return
            }

            // Perform cross-process AX IPC off MainActor so a stalled Electron/browser window never freezes UI.
            let fieldValue = await Task.detached(priority: .utility) {
                Self.readFocusedFieldValue(pid: targetPID, expectedElement: initialElement.element)
            }.value
            guard !Task.isCancelled, let fieldValue else { return }

            let corrections = CorrectionExtractor.extractCorrections(
                inserted: insertedText,
                fieldValueAfterEdit: fieldValue
            )
            guard !corrections.isEmpty else { return }
            onLearned(corrections)
        }
    }

    private nonisolated static func copyFocusedElement(pid: pid_t) -> AXUIElement? {
        let appElement = AXUIElementCreateApplication(pid)
        AXUIElementSetMessagingTimeout(appElement, axMessagingTimeoutSeconds)
        var focusedValue: CFTypeRef?
        guard AXUIElementCopyAttributeValue(
            appElement,
            kAXFocusedUIElementAttribute as CFString,
            &focusedValue
        ) == .success,
              let focusedValue,
              CFGetTypeID(focusedValue) == AXUIElementGetTypeID() else {
            return nil
        }
        return (focusedValue as! AXUIElement)
    }

    private nonisolated static func isSecureTextElement(_ element: AXUIElement) -> Bool {
        AXUIElementSetMessagingTimeout(element, axMessagingTimeoutSeconds)
        var subroleValue: CFTypeRef?
        if AXUIElementCopyAttributeValue(element, kAXSubroleAttribute as CFString, &subroleValue) == .success,
           let subrole = subroleValue as? String,
           subrole == (kAXSecureTextFieldSubrole as String) {
            return true
        }
        var roleValue: CFTypeRef?
        if AXUIElementCopyAttributeValue(element, kAXRoleAttribute as CFString, &roleValue) == .success,
           let role = roleValue as? String,
           role == (kAXSecureTextFieldSubrole as String) {
            return true
        }
        return false
    }

    private nonisolated static func readFocusedFieldValue(
        pid: pid_t,
        expectedElement: AXUIElement
    ) -> String? {
        guard let element = copyFocusedElement(pid: pid) else {
            return nil
        }
        AXUIElementSetMessagingTimeout(element, axMessagingTimeoutSeconds)

        // If the user moved focus to a different text box in the same app (e.g. URL bar / another chat), skip.
        guard CFEqual(expectedElement, element) else {
            return nil
        }

        // Never inspect password / secure fields (AXSecureTextField is a Subrole on AXTextField).
        if isSecureTextElement(element) {
            return nil
        }

        // Avoid fetching multi-MB AXValue payloads over Mach IPC for large documents.
        var charCountRef: CFTypeRef?
        if AXUIElementCopyAttributeValue(
            element,
            kAXNumberOfCharactersAttribute as CFString,
            &charCountRef
        ) == .success,
           let charCount = (charCountRef as? NSNumber)?.intValue,
           charCount > 20_000 {
            var range = CFRange(location: max(0, charCount - 4_000), length: min(4_000, charCount))
            guard let rangeValue = AXValueCreate(.cfRange, &range) else {
                return nil
            }
            var sliceRef: CFTypeRef?
            guard AXUIElementCopyParameterizedAttributeValue(
                element,
                kAXStringForRangeParameterizedAttribute as CFString,
                rangeValue,
                &sliceRef
            ) == .success,
                  let slice = sliceRef as? String else {
                return nil
            }
            return slice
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
