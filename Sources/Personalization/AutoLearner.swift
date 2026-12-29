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

    /// Quotes and clause/sentence punctuation that should never appear inside a single learned term.
    private static let disallowedInternalPunctuation = CharacterSet(
        charactersIn: "\"`“”‘’，。！？、；：,!?;:()（）【】《》—…"
    )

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

        // Filter out pure deletions, pure insertions, multiline spans, punctuation-only tweaks,
        // quote/clause fragments, or long sentence rewrites.
        guard !spokenRaw.isEmpty,
              !writtenRaw.isEmpty,
              !spokenRaw.contains(where: \.isNewline),
              !writtenRaw.contains(where: \.isNewline),
              !containsDisallowedInternalPunctuation(spokenRaw),
              !containsDisallowedInternalPunctuation(writtenRaw),
              spokenRaw != writtenRaw,
              spokenRaw.count <= 24,
              writtenRaw.count <= 24,
              writtenRaw.count >= 2 else {
            return []
        }

        // Never learn bare Arabic digit tokens as global replacements (e.g. "30" -> "40" or "07" -> "临期"),
        // while keeping Chinese numeral homophones like "零七" -> "临期" learnable.
        guard !spokenRaw.unicodeScalars.allSatisfy({ (0x30...0x39).contains($0.value) }) else {
            return []
        }

        // Keep CJK terms concise and reject multi-edit clause spans that sandwich unchanged CJK text
        // (e.g. '07"识别成了"0 和 7' -> '临期里程识别成了').
        let spokenHasCJK = containsCJK(Array(spokenRaw)[...])
        let writtenHasCJK = containsCJK(Array(writtenRaw)[...])
        if writtenHasCJK {
            guard writtenRaw.count <= 8 else { return [] }
        }
        if spokenHasCJK {
            guard spokenRaw.count <= (writtenHasCJK ? 8 : 10) else { return [] }
        }
        if spokenHasCJK && writtenHasCJK && hasSharedCJKSubstring(spokenRaw, writtenRaw, minLength: 2) {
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

        // Require meaningful shared surrounding context unless the entire dictation was a single
        // short term that still resembles the edited term (prevents learning two unrelated chat
        // messages typed back-to-back in the same input box).
        let sharedContext = origStart + (origChars.count - origEnd)

        // Guard against unrelated word substitutions or multi-word continuations while preserving
        // ASCII spacing/typo fixes ("voice more" -> "VoiceMore"), CJK-embedded English phonetic fixes
        // ("math" -> "NAS", "Web calling" -> "vibe coding"), proper-noun compound fixes
        // ("Key Translator" -> "Kiss Translator"), and cross-script fixes ("库伯内提斯" -> "Kubernetes").
        let spokenIsASCII = spokenRaw.unicodeScalars.allSatisfy(\.isASCII)
        let writtenIsASCII = writtenRaw.unicodeScalars.allSatisfy(\.isASCII)
        let spokenWords = spokenRaw.split(whereSeparator: \.isWhitespace).count
        let writtenWords = writtenRaw.split(whereSeparator: \.isWhitespace).count
        var finalSpoken = spokenRaw
        var finalWritten = writtenRaw
        if spokenIsASCII && writtenIsASCII {
            guard writtenWords <= spokenWords else { return [] }
            let compoundExpansion = (spokenWords == 1 && writtenWords == 1)
                ? expandWithAdjacentCapitalizedASCIIWord(
                    origChars: origChars,
                    origStart: origStart,
                    origEnd: origEnd,
                    spokenWord: spokenRaw,
                    writtenWord: writtenRaw
                )
                : nil
            let compactSpoken = spokenLower.filter { !$0.isWhitespace }
            let compactWritten = writtenLower.filter { !$0.isWhitespace }
            let hasCJKContext = sharedContext >= 4
                && (containsCJK(origChars[0..<origStart]) || containsCJK(origChars[origEnd..<origChars.count]))
            var similar = hasReasonableSimilarity(compactSpoken, compactWritten)
            if !similar && (hasCJKContext || compoundExpansion != nil) && spokenWords <= 2 && writtenWords <= 2 {
                let spokenSkel = phoneticSkeleton(compactSpoken)
                let writtenSkel = phoneticSkeleton(compactWritten)
                // Standalone short words with 2-char skeletons (e.g. "key" -> "ka") collide with many
                // unrelated words ("kiss", "code", "car"), so require >= 3 skeleton chars unless anchored
                // by a multi-word proper noun like "Key Translator" -> "Kiss Translator".
                let minSkeletonLen = compoundExpansion != nil ? 2 : 3
                if min(spokenSkel.count, writtenSkel.count) >= minSkeletonLen {
                    similar = hasReasonableSimilarity(spokenSkel, writtenSkel, maxNormalizedDistance: 0.4)
                }
            }
            guard similar else { return [] }
            if let expanded = compoundExpansion {
                finalSpoken = expanded.spoken
                finalWritten = expanded.written
            }
        } else if spokenIsASCII != writtenIsASCII {
            guard writtenWords <= 2 else { return [] }
        }

        if sharedContext < 2 {
            let isCompactSingleTerm = origChars.count <= 12
                && !spokenRaw.contains(where: { $0.isWhitespace })
                && !writtenRaw.contains(where: { $0.isWhitespace })
            guard isCompactSingleTerm && hasReasonableSimilarity(spokenLower, writtenLower) else {
                return []
            }
        }

        return [LearnedCorrection(spokenForm: finalSpoken, writtenForm: finalWritten)]
    }

    private static func hasReasonableSimilarity(
        _ a: String,
        _ b: String,
        maxNormalizedDistance: Double = 0.5
    ) -> Bool {
        let aChars = Array(a)
        let bChars = Array(b)
        let maxLen = max(aChars.count, bChars.count)
        guard maxLen > 0 else { return false }

        // Require normalized Levenshtein distance <= maxNormalizedDistance (default 0.5 for exact chars).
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
        return Double(prev[bChars.count]) / Double(maxLen) <= maxNormalizedDistance
    }

    /// Maps ASCII letters into coarse phonetic equivalence classes (collapsing vowels and silent
    /// trailing 'e') so genuine ZH-EN ASR slips ("math" -> "NAS", "Web calling" -> "vibe coding",
    /// "Jungle" -> "oncall") pass while unrelated content edits ("Alice" -> "Bob", "Apple" -> "Google")
    /// remain rejected.
    private static func phoneticSkeleton(_ raw: String) -> String {
        var trimmed = raw.lowercased()
        if trimmed.count > 2 && trimmed.hasSuffix("e") {
            trimmed.removeLast()
        }
        var result: [Character] = []
        result.reserveCapacity(trimmed.count)
        for ch in trimmed {
            let mapped: Character? = switch ch {
            case "a", "e", "i", "o", "u", "y": "a"
            case "w", "v", "f": "v"
            case "c", "k", "g", "q": "k"
            case "p", "b": "b"
            case "t", "d": "d"
            case "z", "s", "j": "s"
            case "m", "n": "n"
            case "r", "l": "l"
            case "h": nil
            default: ch.isLetter || ch.isNumber ? ch : nil
            }
            if let mapped, result.last != mapped {
                result.append(mapped)
            }
        }
        return String(result)
    }

    private static func containsDisallowedInternalPunctuation(_ text: String) -> Bool {
        text.unicodeScalars.contains { disallowedInternalPunctuation.contains($0) }
    }

    /// Detects multi-edit CJK spans that enclose an unchanged interior phrase (e.g. two edits
    /// flanking "识别成了" or "开会去").
    private static func hasSharedCJKSubstring(_ a: String, _ b: String, minLength: Int) -> Bool {
        let aChars = Array(a)
        guard aChars.count >= minLength else { return false }
        for i in 0...(aChars.count - minLength) {
            let slice = aChars[i..<(i + minLength)]
            if slice.allSatisfy(isCJKCharacter), b.contains(String(slice)) {
                return true
            }
        }
        return false
    }

    /// Expands a single-word ASCII correction into a 2-word proper-noun phrase when immediately
    /// paired with a capitalized ASCII neighbor (e.g. "Key Translator" -> "Kiss Translator" or
    /// "React Naive" -> "React Native"), preventing risky standalone replacements like "Key" -> "Kiss".
    private static func expandWithAdjacentCapitalizedASCIIWord(
        origChars: [Character],
        origStart: Int,
        origEnd: Int,
        spokenWord: String,
        writtenWord: String
    ) -> (spoken: String, written: String)? {
        // Prefer an immediately following capitalized ASCII word (never sentence-initial).
        if origEnd + 2 < origChars.count && origChars[origEnd] == " " {
            let wordStart = origEnd + 1
            var wordEnd = wordStart
            while wordEnd < origChars.count && isASCIIWordChar(origChars[wordEnd]) {
                wordEnd += 1
            }
            let wordLen = wordEnd - wordStart
            if wordLen >= 2,
               isASCIIUppercase(origChars[wordStart]),
               spokenWord.count + 1 + wordLen <= 24,
               writtenWord.count + 1 + wordLen <= 24 {
                let neighbor = String(origChars[wordStart..<wordEnd])
                return ("\(spokenWord) \(neighbor)", "\(writtenWord) \(neighbor)")
            }
        }

        // Otherwise check an immediately preceding mid-sentence capitalized ASCII word.
        if origStart >= 3 && origChars[origStart - 1] == " " {
            let wordEnd = origStart - 1
            var wordStart = wordEnd
            while wordStart > 0 && isASCIIWordChar(origChars[wordStart - 1]) {
                wordStart -= 1
            }
            let wordLen = wordEnd - wordStart
            if wordLen >= 2,
               wordStart > 0,
               !isSentenceBoundaryBefore(origChars, index: wordStart),
               isASCIIUppercase(origChars[wordStart]),
               spokenWord.count + 1 + wordLen <= 24,
               writtenWord.count + 1 + wordLen <= 24 {
                let neighbor = String(origChars[wordStart..<wordEnd])
                return ("\(neighbor) \(spokenWord)", "\(neighbor) \(writtenWord)")
            }
        }

        return nil
    }

    private static func isSentenceBoundaryBefore(_ chars: [Character], index: Int) -> Bool {
        var i = index - 1
        while i >= 0 && chars[i].isWhitespace && !chars[i].isNewline {
            i -= 1
        }
        guard i >= 0 else { return true }
        return ".!?。！？\n".contains(chars[i])
    }

    private static func isASCIIUppercase(_ ch: Character) -> Bool {
        guard let scalar = ch.unicodeScalars.first, ch.unicodeScalars.count == 1 else { return false }
        return (0x41...0x5A).contains(scalar.value)
    }

    private static func isCJKCharacter(_ ch: Character) -> Bool {
        ch.unicodeScalars.contains { s in
            (0x4E00...0x9FFF).contains(s.value) || (0x3400...0x4DBF).contains(s.value)
        }
    }

    private static func containsCJK(_ slice: ArraySlice<Character>) -> Bool {
        slice.contains(where: isCJKCharacter)
    }

    private static func isASCIIWordChar(_ ch: Character) -> Bool {
        guard let scalar = ch.unicodeScalars.first, ch.unicodeScalars.count == 1 else { return false }
        return CharacterSet.alphanumerics.contains(scalar) && scalar.isASCII
            || ch == "_" || ch == "-"
    }
}

/// Pure checkpoint state machine tracking a focused text field after dictation so edits are still
/// learned when the user fixes a term and hits Enter within a few seconds (WeChat, BaoCode, Slack).
struct PostDictationObservationTracker: Sendable {
    enum Action: Equatable, Sendable {
        case continueWaiting
        case commit([LearnedCorrection])
        case stop
    }

    let insertedText: String
    private(set) var lastObservedField: String?
    private(set) var pendingCorrections: [LearnedCorrection] = []

    init(insertedText: String) {
        self.insertedText = insertedText.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Advances one observation checkpoint. Passing `nil` or an empty field signals the user sent
    /// the message or moved focus away, committing any pending correction captured before send.
    mutating func record(fieldValue: String?, isFinalCheckpoint: Bool) -> Action {
        guard let raw = fieldValue,
              !raw.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else {
            return pendingCorrections.isEmpty ? .stop : .commit(pendingCorrections)
        }

        if raw.contains(insertedText) {
            lastObservedField = raw
            pendingCorrections = []
            return isFinalCheckpoint ? .stop : .continueWaiting
        }

        let corrections = CorrectionExtractor.extractCorrections(
            inserted: insertedText,
            fieldValueAfterEdit: raw
        )

        if raw == lastObservedField {
            return corrections.isEmpty ? .stop : .commit(corrections)
        }

        lastObservedField = raw
        pendingCorrections = corrections
        if isFinalCheckpoint {
            return corrections.isEmpty ? .stop : .commit(corrections)
        }
        return .continueWaiting
    }
}

/// Observes the focused text field across short checkpoints after a dictation finishes to detect
/// user spelling/term fixes via macOS Accessibility and add them to the Personal Dictionary.
@MainActor
final class PostDictationEditObserver {
    static let defaultCheckpointsSeconds: [Double] = [2.0, 4.5, 8.0, 12.0]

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
        checkpointsSeconds: [Double] = defaultCheckpointsSeconds,
        onLearned: @escaping @MainActor ([LearnedCorrection]) -> Void
    ) {
        cancel()
        let sortedCheckpoints = checkpointsSeconds.filter { $0 > 0 }.sorted()
        guard targetPID > 0,
              !sortedCheckpoints.isEmpty,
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

            var tracker = PostDictationObservationTracker(insertedText: insertedText)
            var elapsed: Double = 0

            for (index, targetTime) in sortedCheckpoints.enumerated() {
                let delta = max(0, targetTime - elapsed)
                if delta > 0 {
                    try? await Task.sleep(for: .seconds(delta))
                }
                elapsed = targetTime
                guard !Task.isCancelled, self != nil else { return }

                let isFinal = (index == sortedCheckpoints.count - 1)
                let fieldValue: String?
                if NSWorkspace.shared.frontmostApplication?.processIdentifier == targetPID {
                    // Perform cross-process AX IPC off MainActor so a stalled Electron/browser window never freezes UI.
                    fieldValue = await Task.detached(priority: .utility) {
                        Self.readFocusedFieldValue(pid: targetPID, expectedElement: initialElement.element)
                    }.value
                } else {
                    fieldValue = nil
                }
                guard !Task.isCancelled, self != nil else { return }

                switch tracker.record(fieldValue: fieldValue, isFinalCheckpoint: isFinal) {
                case .continueWaiting:
                    continue
                case .commit(let corrections):
                    onLearned(corrections)
                    return
                case .stop:
                    return
                }
            }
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
