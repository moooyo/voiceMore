import Foundation

enum DiffPiece: Equatable, Sendable {
    case same(String)
    case removed(String)
    case added(String)
}

/// Pure token-level diff for comparing raw ASR transcripts against polished final text.
enum TranscriptDiff {
    static let maxTokenLimit = 4_000

    static func canCompare(raw: String, final: String) -> Bool {
        let rawTokens = tokenize(raw)
        let finalTokens = tokenize(final)
        return rawTokens.count + finalTokens.count <= maxTokenLimit
    }

    static func compare(raw: String, final: String) -> [DiffPiece] {
        if raw == final {
            return raw.isEmpty ? [] : [.same(raw)]
        }

        let rawTokens = tokenize(raw)
        let finalTokens = tokenize(final)
        if rawTokens.isEmpty && finalTokens.isEmpty {
            return []
        }
        if rawTokens.count + finalTokens.count > maxTokenLimit {
            return [.same(final)]
        }

        let diff = finalTokens.difference(from: rawTokens)
        var removedIndices = Set<Int>()
        var insertedByOffset: [Int: [String]] = [:]

        for change in diff {
            switch change {
            case .remove(let offset, _, _):
                removedIndices.insert(offset)
            case .insert(let offset, let element, _):
                insertedByOffset[offset, default: []].append(element)
            }
        }

        // Reconstruct ordered stream of same/removed/added tokens.
        var pieces: [DiffPiece] = []
        var rawIdx = 0
        var finalIdx = 0

        while rawIdx < rawTokens.count || finalIdx < finalTokens.count {
            if rawIdx < rawTokens.count && removedIndices.contains(rawIdx) {
                pieces.append(.removed(rawTokens[rawIdx]))
                rawIdx += 1
            } else if let inserts = insertedByOffset[finalIdx], !inserts.isEmpty {
                for tok in inserts {
                    pieces.append(.added(tok))
                }
                finalIdx += inserts.count
            } else if rawIdx < rawTokens.count && finalIdx < finalTokens.count {
                pieces.append(.same(finalTokens[finalIdx]))
                rawIdx += 1
                finalIdx += 1
            } else if rawIdx < rawTokens.count {
                pieces.append(.removed(rawTokens[rawIdx]))
                rawIdx += 1
            } else {
                pieces.append(.added(finalTokens[finalIdx]))
                finalIdx += 1
            }
        }

        let merged = mergeAdjacent(pieces)
        let smoothed = absorbSingleCharBridges(merged)
        let normalized = normalizeEditRuns(smoothed)
        let trimmed = trimCommonAffixesInEditPairs(normalized)
        return splitNewlines(mergeAdjacent(trimmed))
    }

    static func tokenize(_ text: String) -> [String] {
        var tokens: [String] = []
        var asciiWord = ""

        func flushASCII() {
            if !asciiWord.isEmpty {
                tokens.append(asciiWord)
                asciiWord.removeAll(keepingCapacity: true)
            }
        }

        for char in text {
            if char.isNewline {
                flushASCII()
                tokens.append(String(char))
            } else if isASCIIWordChar(char) {
                asciiWord.append(char)
            } else {
                flushASCII()
                tokens.append(String(char))
            }
        }
        flushASCII()
        return tokens
    }

    private static func isASCIIWordChar(_ char: Character) -> Bool {
        guard char.unicodeScalars.count == 1, let scalar = char.unicodeScalars.first else {
            return false
        }
        return scalar.isASCII && (CharacterSet.alphanumerics.contains(scalar) || scalar == "_" || scalar == "'")
    }

    private static func mergeAdjacent(_ pieces: [DiffPiece]) -> [DiffPiece] {
        var out: [DiffPiece] = []
        out.reserveCapacity(pieces.count)

        for piece in pieces {
            switch (out.last, piece) {
            case (.same(let lhs), .same(let rhs)):
                out[out.count - 1] = .same(lhs + rhs)
            case (.removed(let lhs), .removed(let rhs)):
                out[out.count - 1] = .removed(lhs + rhs)
            case (.added(let lhs), .added(let rhs)):
                out[out.count - 1] = .added(lhs + rhs)
            default:
                out.append(piece)
            }
        }
        return out
    }

    /// Absorbs a 1-character `.same` sandwiched between edits so diffs stay readable instead of fragmented.
    private static func absorbSingleCharBridges(_ pieces: [DiffPiece]) -> [DiffPiece] {
        guard pieces.count >= 3 else { return pieces }
        var out: [DiffPiece] = []
        var idx = 0

        while idx < pieces.count {
            if idx > 0,
               idx + 1 < pieces.count,
               case .same(let middle) = pieces[idx],
               middle.count == 1,
               !middle.contains("\n"),
               isEdit(out.last),
               isEdit(pieces[idx + 1]) {
                out.append(.removed(middle))
                out.append(.added(middle))
                idx += 1
            } else {
                out.append(pieces[idx])
                idx += 1
            }
        }
        return out
    }

    /// Groups contiguous removed/added edits so deletions precede additions within each edit span.
    private static func normalizeEditRuns(_ pieces: [DiffPiece]) -> [DiffPiece] {
        var out: [DiffPiece] = []
        var removedBuf = ""
        var addedBuf = ""

        func flushEdits() {
            if !removedBuf.isEmpty {
                out.append(.removed(removedBuf))
                removedBuf.removeAll(keepingCapacity: true)
            }
            if !addedBuf.isEmpty {
                out.append(.added(addedBuf))
                addedBuf.removeAll(keepingCapacity: true)
            }
        }

        for piece in pieces {
            switch piece {
            case .same(let text):
                flushEdits()
                if case .same(let prev) = out.last {
                    out[out.count - 1] = .same(prev + text)
                } else {
                    out.append(.same(text))
                }
            case .removed(let text):
                removedBuf += text
            case .added(let text):
                addedBuf += text
            }
        }
        flushEdits()
        return out
    }

    /// Shifts shared token prefixes/suffixes out of adjacent removed+added pairs into `.same`,
    /// turning fragmented self-corrections like `[-嗯明天周三哦不对周][+周][四]` into `[-嗯明天周三哦不对][周四]`
    /// without ever splitting English words mid-word (e.g. keeping `VoiceMore` intact vs `voice more`).
    private static func trimCommonAffixesInEditPairs(_ pieces: [DiffPiece]) -> [DiffPiece] {
        var out: [DiffPiece] = []
        var idx = 0
        while idx < pieces.count {
            if idx + 1 < pieces.count,
               case .removed(let rem) = pieces[idx],
               case .added(let add) = pieces[idx + 1] {
                let remToks = tokenize(rem)
                let addToks = tokenize(add)

                var prefixLen = 0
                while prefixLen < remToks.count && prefixLen < addToks.count && remToks[prefixLen] == addToks[prefixLen] {
                    prefixLen += 1
                }

                var suffixLen = 0
                while suffixLen < (remToks.count - prefixLen)
                        && suffixLen < (addToks.count - prefixLen)
                        && remToks[remToks.count - 1 - suffixLen] == addToks[addToks.count - 1 - suffixLen] {
                    suffixLen += 1
                }

                if prefixLen > 0 {
                    out.append(.same(remToks[0..<prefixLen].joined()))
                }
                let remMid = remToks[prefixLen..<(remToks.count - suffixLen)]
                let addMid = addToks[prefixLen..<(addToks.count - suffixLen)]
                if !remMid.isEmpty {
                    out.append(.removed(remMid.joined()))
                }
                if !addMid.isEmpty {
                    out.append(.added(addMid.joined()))
                }
                if suffixLen > 0 {
                    out.append(.same(remToks[(remToks.count - suffixLen)...].joined()))
                }
                idx += 2
            } else {
                out.append(pieces[idx])
                idx += 1
            }
        }
        return out
    }

    private static func isEdit(_ piece: DiffPiece?) -> Bool {
        switch piece {
        case .removed, .added: true
        default: false
        }
    }

    /// Never highlight newline characters as added or removed; emit them as plain `.same` line breaks.
    private static func splitNewlines(_ pieces: [DiffPiece]) -> [DiffPiece] {
        var out: [DiffPiece] = []
        for piece in pieces {
            switch piece {
            case .same:
                out.append(piece)
            case .removed(let text):
                for segment in splitKeepingNewlines(text) {
                    if segment.allSatisfy(\.isNewline) {
                        // Drop removed newlines from visible flow or keep plain? Removing old newlines shouldn't break layout.
                        continue
                    } else {
                        out.append(.removed(segment))
                    }
                }
            case .added(let text):
                for segment in splitKeepingNewlines(text) {
                    if segment.allSatisfy(\.isNewline) {
                        out.append(.same(segment))
                    } else {
                        out.append(.added(segment))
                    }
                }
            }
        }
        return mergeAdjacent(out)
    }

    private static func splitKeepingNewlines(_ text: String) -> [String] {
        var result: [String] = []
        var current = ""
        var currentIsNewline: Bool?

        for ch in text {
            let nl = ch.isNewline
            if let prev = currentIsNewline, prev != nl {
                if !current.isEmpty { result.append(current) }
                current = String(ch)
                currentIsNewline = nl
            } else {
                current.append(ch)
                currentIsNewline = nl
            }
        }
        if !current.isEmpty {
            result.append(current)
        }
        return result
    }
}
