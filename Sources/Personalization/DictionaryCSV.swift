import Foundation

struct DictionaryImportItem: Equatable, Sendable {
    let spokenForm: String
    let writtenForm: String
    let notes: String
    let category: String
}

/// RFC-4180 compliant CSV importer/exporter for Personal Dictionary entries.
/// Supports 1-column (`written_form`), 2-column (`spoken_form,written_form`),
/// 3-column (`spoken_form,written_form,notes`), and 4-column (`spoken_form,written_form,notes,category`) files.
enum DictionaryCSV {
    static func export(entries: [DictionaryEntry]) -> String {
        var lines: [String] = ["spoken_form,written_form,notes,category"]
        for entry in entries {
            let cols = [entry.spokenForm, entry.writtenForm, entry.notes, entry.category]
                .map(escapeCSVField)
            lines.append(cols.joined(separator: ","))
        }
        return lines.joined(separator: "\n") + "\n"
    }

    static func parse(_ csvText: String) -> [DictionaryImportItem] {
        let normalizedText: String
        if csvText.unicodeScalars.first == "\u{FEFF}" {
            normalizedText = String(csvText.unicodeScalars.dropFirst())
        } else {
            normalizedText = csvText
        }

        let rows = parseRows(normalizedText)
        guard !rows.isEmpty else { return [] }

        var startIndex = 0
        var spokenCol: Int?
        var writtenCol: Int?
        var notesCol: Int?
        var categoryCol: Int?

        let firstRowLower = rows[0].map {
            $0.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        }

        let strongHeaderNames: Set<String> = [
            "spoken_form", "written_form", "misheard", "spelling"
        ]
        let singleColumnHeaderNames: Set<String> = strongHeaderNames.union([
            "written", "spoken", "word", "term", "phrase"
        ])
        let headerHints: Set<String> = strongHeaderNames.union([
            "spoken", "from",
            "written", "word", "term", "phrase", "to",
            "notes", "note", "category", "tag"
        ])

        let isHeader: Bool
        if firstRowLower.count == 1 {
            let cell = firstRowLower[0]
            isHeader = strongHeaderNames.contains(cell)
                || (rows.count > 1 && singleColumnHeaderNames.contains(cell))
        } else {
            let hasStrongHeader = firstRowLower.contains { strongHeaderNames.contains($0) }
            let hintMatchCount = firstRowLower.filter { headerHints.contains($0) }.count
            isHeader = hasStrongHeader || hintMatchCount >= 2
        }

        if isHeader {
            startIndex = 1
            for (idx, col) in firstRowLower.enumerated() {
                switch col {
                case "spoken", "spoken_form", "misheard", "from":
                    spokenCol = idx
                case "written", "written_form", "word", "term", "phrase", "to", "spelling":
                    writtenCol = idx
                case "notes", "note":
                    notesCol = idx
                case "category", "tag":
                    categoryCol = idx
                default:
                    break
                }
            }
        }

        var items: [DictionaryImportItem] = []
        for row in rows.dropFirst(startIndex) {
            let trimmedRow = row.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            if trimmedRow.allSatisfy(\.isEmpty) { continue }

            let spoken: String
            let written: String
            let notes: String
            let category: String

            if let wIdx = writtenCol {
                written = wIdx < trimmedRow.count ? trimmedRow[wIdx] : ""
                spoken = spokenCol.flatMap { $0 < trimmedRow.count ? trimmedRow[$0] : nil } ?? ""
                notes = notesCol.flatMap { $0 < trimmedRow.count ? trimmedRow[$0] : nil } ?? ""
                category = categoryCol.flatMap { $0 < trimmedRow.count ? trimmedRow[$0] : nil } ?? ""
            } else if trimmedRow.count == 1 {
                spoken = ""
                written = trimmedRow[0]
                notes = ""
                category = ""
            } else {
                spoken = trimmedRow[0]
                written = trimmedRow[1]
                notes = trimmedRow.count > 2 ? trimmedRow[2] : ""
                category = trimmedRow.count > 3 ? trimmedRow[3] : ""
            }

            guard !written.isEmpty else { continue }
            items.append(DictionaryImportItem(
                spokenForm: spoken,
                writtenForm: written,
                notes: notes,
                category: category
            ))
        }

        return items
    }

    private static func escapeCSVField(_ value: String) -> String {
        let needsQuoting = value.unicodeScalars.contains {
            $0 == "," || $0 == "\"" || $0 == "\n" || $0 == "\r"
        }
        if needsQuoting {
            let escaped = value.replacingOccurrences(of: "\"", with: "\"\"")
            return "\"\(escaped)\""
        }
        return value
    }

    private static func parseRows(_ text: String) -> [[String]] {
        var rows: [[String]] = []
        var currentRow: [String] = []
        var currentField = String.UnicodeScalarView()
        var inQuotes = false

        let quote: Unicode.Scalar = "\""
        let comma: Unicode.Scalar = ","
        let lf: Unicode.Scalar = "\n"
        let cr: Unicode.Scalar = "\r"

        let scalars = Array(text.unicodeScalars)
        var i = 0
        while i < scalars.count {
            let s = scalars[i]
            if inQuotes {
                if s == quote {
                    if i + 1 < scalars.count && scalars[i + 1] == quote {
                        currentField.append(quote)
                        i += 2
                        continue
                    } else {
                        inQuotes = false
                    }
                } else {
                    currentField.append(s)
                }
            } else {
                if s == quote && currentField.isEmpty {
                    inQuotes = true
                } else if s == comma {
                    currentRow.append(String(currentField))
                    currentField.removeAll(keepingCapacity: true)
                } else if s == lf || s == cr {
                    if s == cr && i + 1 < scalars.count && scalars[i + 1] == lf {
                        i += 1
                    }
                    currentRow.append(String(currentField))
                    rows.append(currentRow)
                    currentRow = []
                    currentField.removeAll(keepingCapacity: true)
                } else {
                    currentField.append(s)
                }
            }
            i += 1
        }

        if !currentField.isEmpty || !currentRow.isEmpty {
            currentRow.append(String(currentField))
            rows.append(currentRow)
        }
        return rows
    }
}
