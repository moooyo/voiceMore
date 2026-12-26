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
        let rows = parseRows(csvText)
        guard !rows.isEmpty else { return [] }

        var startIndex = 0
        var spokenCol: Int?
        var writtenCol: Int?
        var notesCol: Int?
        var categoryCol: Int?

        let firstRowLower = rows[0].map {
            $0.trimmingCharacters(in: .whitespacesAndNewlines)
                .trimmingCharacters(in: CharacterSet(charactersIn: "\u{FEFF}"))
                .lowercased()
        }

        let headerHints: Set<String> = [
            "spoken", "spoken_form", "misheard", "from",
            "written", "written_form", "word", "term", "phrase", "to", "spelling",
            "notes", "note", "category", "tag"
        ]
        if firstRowLower.contains(where: { headerHints.contains($0) }) {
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
        if value.contains(",") || value.contains("\"") || value.contains("\n") || value.contains("\r") {
            let escaped = value.replacingOccurrences(of: "\"", with: "\"\"")
            return "\"\(escaped)\""
        }
        return value
    }

    private static func parseRows(_ text: String) -> [[String]] {
        var rows: [[String]] = []
        var currentRow: [String] = []
        var currentField = ""
        var inQuotes = false

        let chars = Array(text)
        var i = 0
        while i < chars.count {
            let c = chars[i]
            if inQuotes {
                if c == "\"" {
                    if i + 1 < chars.count && chars[i + 1] == "\"" {
                        currentField.append("\"")
                        i += 2
                        continue
                    } else {
                        inQuotes = false
                    }
                } else {
                    currentField.append(c)
                }
            } else {
                if c == "\"" && currentField.isEmpty {
                    inQuotes = true
                } else if c == "," {
                    currentRow.append(currentField)
                    currentField = ""
                } else if c == "\n" || c == "\r" {
                    if c == "\r" && i + 1 < chars.count && chars[i + 1] == "\n" {
                        i += 1
                    }
                    currentRow.append(currentField)
                    rows.append(currentRow)
                    currentRow = []
                    currentField = ""
                } else {
                    currentField.append(c)
                }
            }
            i += 1
        }

        if !currentField.isEmpty || !currentRow.isEmpty {
            currentRow.append(currentField)
            rows.append(currentRow)
        }
        return rows
    }
}
