using System.Text;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Personalization;

/// <summary>
/// RFC-4180 compliant CSV importer/exporter for Personal Dictionary entries.
/// Supports 1-column (<c>written_form</c>), 2-column (<c>spoken_form,written_form</c>),
/// 3-column (<c>spoken_form,written_form,notes</c>), and 4-column
/// (<c>spoken_form,written_form,notes,category</c>) files.
/// </summary>
public static class DictionaryCSV
{
    public const string ExportHeader = "spoken_form,written_form,notes,category";

    private static readonly HashSet<string> StrongHeaderNames = new(StringComparer.Ordinal)
    {
        "spoken_form",
        "written_form",
        "misheard",
        "spelling",
    };

    private static readonly HashSet<string> SingleColumnHeaderNames = new(StringComparer.Ordinal)
    {
        "spoken_form",
        "written_form",
        "misheard",
        "spelling",
        "written",
        "spoken",
        "word",
        "term",
        "phrase",
    };

    private static readonly HashSet<string> HeaderHints = new(StringComparer.Ordinal)
    {
        "spoken_form",
        "written_form",
        "misheard",
        "spelling",
        "spoken",
        "from",
        "written",
        "word",
        "term",
        "phrase",
        "to",
        "notes",
        "note",
        "category",
        "tag",
    };

    public static string Export(IEnumerable<DictionaryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        StringBuilder sb = new();
        sb.Append(ExportHeader);
        sb.Append('\n');

        foreach (DictionaryEntry entry in entries)
        {
            sb.Append(EscapeCsvField(entry.SpokenForm));
            sb.Append(',');
            sb.Append(EscapeCsvField(entry.WrittenForm));
            sb.Append(',');
            sb.Append(EscapeCsvField(entry.Notes));
            sb.Append(',');
            sb.Append(EscapeCsvField(entry.Category));
            sb.Append('\n');
        }

        return sb.ToString();
    }

    public static IReadOnlyList<DictionaryImportItem> Parse(string? csvText)
    {
        if (string.IsNullOrEmpty(csvText))
        {
            return [];
        }

        string normalizedText = csvText[0] == '\uFEFF' ? csvText[1..] : csvText;
        List<List<string>> rows = ParseRows(normalizedText);
        if (rows.Count == 0)
        {
            return [];
        }

        int startIndex = 0;
        int? spokenCol = null;
        int? writtenCol = null;
        int? notesCol = null;
        int? categoryCol = null;

        string[] firstRowLower = new string[rows[0].Count];
        for (int i = 0; i < rows[0].Count; i++)
        {
            firstRowLower[i] = rows[0][i].Trim().ToLowerInvariant();
        }

        bool isHeader;
        if (firstRowLower.Length == 1)
        {
            string cell = firstRowLower[0];
            isHeader = StrongHeaderNames.Contains(cell)
                || (rows.Count > 1 && SingleColumnHeaderNames.Contains(cell));
        }
        else
        {
            bool hasStrongHeader = false;
            int hintMatchCount = 0;
            foreach (string cell in firstRowLower)
            {
                if (StrongHeaderNames.Contains(cell))
                {
                    hasStrongHeader = true;
                }

                if (HeaderHints.Contains(cell))
                {
                    hintMatchCount++;
                }
            }

            isHeader = hasStrongHeader || hintMatchCount >= 2;
        }

        if (isHeader)
        {
            startIndex = 1;
            for (int idx = 0; idx < firstRowLower.Length; idx++)
            {
                switch (firstRowLower[idx])
                {
                    case "spoken":
                    case "spoken_form":
                    case "misheard":
                    case "from":
                        spokenCol = idx;
                        break;
                    case "written":
                    case "written_form":
                    case "word":
                    case "term":
                    case "phrase":
                    case "to":
                    case "spelling":
                        writtenCol = idx;
                        break;
                    case "notes":
                    case "note":
                        notesCol = idx;
                        break;
                    case "category":
                    case "tag":
                        categoryCol = idx;
                        break;
                }
            }
        }

        List<DictionaryImportItem> items = [];
        for (int r = startIndex; r < rows.Count; r++)
        {
            List<string> rawRow = rows[r];
            string[] trimmedRow = new string[rawRow.Count];
            bool allEmpty = true;
            for (int c = 0; c < rawRow.Count; c++)
            {
                string trimmed = rawRow[c].Trim();
                trimmedRow[c] = trimmed;
                if (trimmed.Length > 0)
                {
                    allEmpty = false;
                }
            }

            if (allEmpty)
            {
                continue;
            }

            string spoken;
            string written;
            string notes;
            string category;

            if (writtenCol is int wIdx)
            {
                written = wIdx < trimmedRow.Length ? trimmedRow[wIdx] : string.Empty;
                spoken = spokenCol is int sIdx && sIdx < trimmedRow.Length ? trimmedRow[sIdx] : string.Empty;
                notes = notesCol is int nIdx && nIdx < trimmedRow.Length ? trimmedRow[nIdx] : string.Empty;
                category = categoryCol is int cIdx && cIdx < trimmedRow.Length ? trimmedRow[cIdx] : string.Empty;
            }
            else if (trimmedRow.Length == 1)
            {
                spoken = string.Empty;
                written = trimmedRow[0];
                notes = string.Empty;
                category = string.Empty;
            }
            else
            {
                spoken = trimmedRow[0];
                written = trimmedRow[1];
                notes = trimmedRow.Length > 2 ? trimmedRow[2] : string.Empty;
                category = trimmedRow.Length > 3 ? trimmedRow[3] : string.Empty;
            }

            if (written.Length == 0)
            {
                continue;
            }

            items.Add(new DictionaryImportItem(spoken, written, notes, category));
        }

        return items;
    }

    private static string EscapeCsvField(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        bool needsQuoting = false;
        foreach (char ch in value)
        {
            if (ch is ',' or '"' or '\n' or '\r')
            {
                needsQuoting = true;
                break;
            }
        }

        if (!needsQuoting)
        {
            return value;
        }

        string escaped = value.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static List<List<string>> ParseRows(string text)
    {
        List<List<string>> rows = [];
        List<string> currentRow = [];
        StringBuilder currentField = new();
        bool inQuotes = false;

        int i = 0;
        while (i < text.Length)
        {
            char ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        currentField.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = false;
                }
                else
                {
                    currentField.Append(ch);
                }
            }
            else
            {
                if (ch == '"' && currentField.Length == 0)
                {
                    inQuotes = true;
                }
                else if (ch == ',')
                {
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                }
                else if (ch is '\n' or '\r')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    currentRow.Add(currentField.ToString());
                    rows.Add(currentRow);
                    currentRow = [];
                    currentField.Clear();
                }
                else
                {
                    currentField.Append(ch);
                }
            }

            i++;
        }

        if (currentField.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(currentField.ToString());
            rows.Add(currentRow);
        }

        return rows;
    }
}
