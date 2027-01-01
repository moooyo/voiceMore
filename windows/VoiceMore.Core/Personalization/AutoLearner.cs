using System.Text;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Personalization;

/// <summary>
/// Pure diff extractor that detects tight post-dictation user spelling/term corrections
/// while ignoring unrelated surrounding text or large rewrites.
/// Uses <see cref="Rune"/> iteration so CJK characters and UTF-16 surrogate pairs behave
/// identically to Swift's Unicode-scalar / Character semantics.
/// </summary>
public static class CorrectionExtractor
{
    private const int MinInsertedLength = 2;
    private const int MaxInsertedLength = 800;
    private const int MaxTermLength = 24;
    private const int MinWrittenLength = 2;

    private static readonly HashSet<int> ExtraOuterPunctuation =
    [
        '，', '。', '！', '？', '、', '；', '：',
        '“', '”', '‘', '’', '（', '）', '【', '】', '《', '》', '—', '…',
    ];

    /// <summary>Quotes and clause/sentence punctuation that should never appear inside a single learned term.</summary>
    private static readonly HashSet<int> DisallowedInternalPunctuation =
    [
        '"', '`', '“', '”', '‘', '’',
        '，', '。', '！', '？', '、', '；', '：',
        ',', '!', '?', ';', ':', '(', ')',
        '（', '）', '【', '】', '《', '》', '—', '…',
    ];

    /// <summary>
    /// Compares the text Voice More inserted against the focused text field's value read after user edits.
    /// </summary>
    public static IReadOnlyList<LearnedCorrection> ExtractCorrections(
        string inserted,
        string fieldValueAfterEdit)
    {
        if (string.IsNullOrEmpty(inserted) || string.IsNullOrEmpty(fieldValueAfterEdit))
        {
            return [];
        }

        string orig = TrimWhitespace(inserted);
        Rune[] origRunes = ToRunes(orig);
        if (origRunes.Length < MinInsertedLength || origRunes.Length > MaxInsertedLength)
        {
            return [];
        }

        // Exact match means the user did not modify the dictated text.
        if (fieldValueAfterEdit.Contains(orig, StringComparison.Ordinal))
        {
            return [];
        }

        // Locate the edited window corresponding to `orig` inside a potentially larger text field.
        string? candidateWindow = LocateEditedWindow(orig, origRunes, fieldValueAfterEdit);
        if (candidateWindow is null)
        {
            return [];
        }

        return DiffSingleSpanCorrection(orig, origRunes, candidateWindow);
    }

    /// <summary>
    /// Maps ASCII letters into coarse phonetic equivalence classes (collapsing vowels and silent
    /// trailing 'e') so genuine ZH-EN ASR slips ("math" -> "NAS", "Web calling" -> "vibe coding",
    /// "Jungle" -> "oncall") pass while unrelated content edits ("Alice" -> "Bob", "Apple" -> "Google")
    /// remain rejected.
    /// </summary>
    public static string PhoneticSkeleton(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        Rune[] runes = ToRunes(raw.ToLowerInvariant());
        int length = runes.Length;
        if (length > 2 && runes[length - 1].Value == 'e')
        {
            length--;
        }

        StringBuilder result = new(length);
        int lastMapped = -1;
        for (int i = 0; i < length; i++)
        {
            Rune r = runes[i];
            int? mapped = r.Value switch
            {
                'a' or 'e' or 'i' or 'o' or 'u' or 'y' => 'a',
                'w' or 'v' or 'f' => 'v',
                'c' or 'k' or 'g' or 'q' => 'k',
                'p' or 'b' => 'b',
                't' or 'd' => 'd',
                'z' or 's' or 'j' => 's',
                'm' or 'n' => 'n',
                'r' or 'l' => 'l',
                'h' => null,
                _ => (Rune.IsLetter(r) || Rune.IsNumber(r)) ? r.Value : null,
            };

            if (mapped.HasValue && mapped.Value != lastMapped)
            {
                result.Append(new Rune(mapped.Value));
                lastMapped = mapped.Value;
            }
        }

        return result.ToString();
    }

    private static string? LocateEditedWindow(string inserted, Rune[] insertedRunes, string field)
    {
        string trimmedField = TrimWhitespace(field);
        Rune[] trimmedFieldRunes = ToRunes(trimmedField);

        // If field length is close to inserted text and shares its line shape, compare directly.
        bool insertedHasNewline = ContainsNewline(insertedRunes);
        bool lineShapeMatches = insertedHasNewline || !ContainsNewline(trimmedFieldRunes);
        if (lineShapeMatches
            && Math.Abs(trimmedFieldRunes.Length - insertedRunes.Length) <= Math.Max(24, insertedRunes.Length / 2))
        {
            return trimmedField;
        }

        // Try anchoring by leading or trailing context slice.
        int anchorLen = Math.Min(insertedRunes.Length, Math.Min(8, Math.Max(3, insertedRunes.Length / 3)));
        ReadOnlySpan<Rune> prefixAnchor = insertedRunes.AsSpan(0, anchorLen);
        ReadOnlySpan<Rune> suffixAnchor = insertedRunes.AsSpan(insertedRunes.Length - anchorLen, anchorLen);

        Rune[] fieldRunes = ToRunes(field);

        int startIdx = LastIndexOfRunes(fieldRunes, prefixAnchor);
        if (startIdx >= 0)
        {
            int maxEndOffset = Math.Min(fieldRunes.Length - startIdx, insertedRunes.Length + 24);
            ReadOnlySpan<Rune> slice = fieldRunes.AsSpan(startIdx, maxEndOffset);
            int suffixIdx = LastIndexOfRunes(slice, suffixAnchor);
            if (suffixIdx >= 0)
            {
                return FromRunes(slice[..(suffixIdx + suffixAnchor.Length)]);
            }

            if (!insertedHasNewline)
            {
                int newlineIdx = FirstNewlineIndex(slice);
                if (newlineIdx >= 0)
                {
                    slice = slice[..newlineIdx];
                }
            }

            return TrimWhitespace(FromRunes(slice));
        }

        int endAnchorStart = LastIndexOfRunes(fieldRunes, suffixAnchor);
        if (endAnchorStart >= 0)
        {
            int endUpper = endAnchorStart + suffixAnchor.Length;
            int windowLen = Math.Min(endUpper, insertedRunes.Length + 20);
            int windowStart = endUpper - windowLen;
            return TrimWhitespace(FromRunes(fieldRunes.AsSpan(windowStart, windowLen)));
        }

        return null;
    }

    private static IReadOnlyList<LearnedCorrection> DiffSingleSpanCorrection(
        string original,
        Rune[] origChars,
        string edited)
    {
        if (string.Equals(original, edited, StringComparison.Ordinal))
        {
            return [];
        }

        Rune[] editChars = ToRunes(edited);

        int prefixLen = 0;
        while (prefixLen < origChars.Length
            && prefixLen < editChars.Length
            && origChars[prefixLen] == editChars[prefixLen])
        {
            prefixLen++;
        }

        int suffixLen = 0;
        while (suffixLen < (origChars.Length - prefixLen)
            && suffixLen < (editChars.Length - prefixLen)
            && origChars[origChars.Length - 1 - suffixLen] == editChars[editChars.Length - 1 - suffixLen])
        {
            suffixLen++;
        }

        // Expand ASCII word boundaries so partial-word diffs (e.g. "kuber" -> "Kuber") capture the whole token.
        int origStart = prefixLen;
        int editStart = prefixLen;
        while (origStart > 0 && editStart > 0 && IsAsciiWordRune(origChars[origStart - 1]))
        {
            origStart--;
            editStart--;
        }

        int origEnd = origChars.Length - suffixLen;
        int editEnd = editChars.Length - suffixLen;
        while (origEnd < origChars.Length && editEnd < editChars.Length && IsAsciiWordRune(origChars[origEnd]))
        {
            origEnd++;
            editEnd++;
        }

        string spokenRaw = TrimOuterPunctuationAndWhitespace(origChars.AsSpan(origStart, origEnd - origStart));
        string writtenRaw = TrimOuterPunctuationAndWhitespace(editChars.AsSpan(editStart, editEnd - editStart));

        Rune[] spokenRunes = ToRunes(spokenRaw);
        Rune[] writtenRunes = ToRunes(writtenRaw);

        // Filter out pure deletions, pure insertions, multiline spans, punctuation-only tweaks,
        // quote/clause fragments, or long sentence rewrites.
        if (spokenRunes.Length == 0
            || writtenRunes.Length == 0
            || ContainsNewline(spokenRunes)
            || ContainsNewline(writtenRunes)
            || ContainsDisallowedInternalPunctuation(spokenRunes)
            || ContainsDisallowedInternalPunctuation(writtenRunes)
            || string.Equals(spokenRaw, writtenRaw, StringComparison.Ordinal)
            || spokenRunes.Length > MaxTermLength
            || writtenRunes.Length > MaxTermLength
            || writtenRunes.Length < MinWrittenLength)
        {
            return [];
        }

        // Never learn bare Arabic digit tokens as global replacements (e.g. "30" -> "40" or "07" -> "临期"),
        // while keeping Chinese numeral homophones like "零七" -> "临期" learnable.
        if (AllAsciiDigits(spokenRunes))
        {
            return [];
        }

        // Keep CJK terms concise and reject multi-edit clause spans that sandwich unchanged CJK text.
        bool spokenHasCjk = ContainsCjk(spokenRunes);
        bool writtenHasCjk = ContainsCjk(writtenRunes);
        if (writtenHasCjk && writtenRunes.Length > 8)
        {
            return [];
        }

        if (spokenHasCjk && spokenRunes.Length > (writtenHasCjk ? 8 : 10))
        {
            return [];
        }

        if (spokenHasCjk && writtenHasCjk && HasSharedCjkSubstring(spokenRunes, writtenRaw, minLength: 2))
        {
            return [];
        }

        // Reject pure sentence continuations or deletions where the original word was preserved
        // verbatim and extra words were merely appended/removed (e.g. "PR" -> "PR before 5pm").
        string spokenLower = spokenRaw.ToLowerInvariant();
        string writtenLower = writtenRaw.ToLowerInvariant();
        if (writtenLower.StartsWith(spokenLower + " ", StringComparison.Ordinal)
            || writtenLower.EndsWith(" " + spokenLower, StringComparison.Ordinal)
            || spokenLower.StartsWith(writtenLower + " ", StringComparison.Ordinal)
            || spokenLower.EndsWith(" " + writtenLower, StringComparison.Ordinal))
        {
            return [];
        }

        int sharedContext = origStart + (origChars.Length - origEnd);

        bool spokenIsAscii = AllAscii(spokenRunes);
        bool writtenIsAscii = AllAscii(writtenRunes);
        int spokenWords = CountWhitespaceWords(spokenRunes);
        int writtenWords = CountWhitespaceWords(writtenRunes);

        string finalSpoken = spokenRaw;
        string finalWritten = writtenRaw;

        if (spokenIsAscii && writtenIsAscii)
        {
            if (writtenWords > spokenWords)
            {
                return [];
            }

            (string Spoken, string Written)? compoundExpansion = (spokenWords == 1 && writtenWords == 1)
                ? ExpandWithAdjacentCapitalizedAsciiWord(
                    origChars,
                    origStart,
                    origEnd,
                    spokenRaw,
                    writtenRaw,
                    spokenRunes.Length,
                    writtenRunes.Length)
                : null;

            string compactSpoken = StripWhitespace(spokenLower);
            string compactWritten = StripWhitespace(writtenLower);
            bool hasCjkContext = sharedContext >= 4
                && (ContainsCjk(origChars.AsSpan(0, origStart))
                    || ContainsCjk(origChars.AsSpan(origEnd, origChars.Length - origEnd)));

            bool similar = HasReasonableSimilarity(compactSpoken, compactWritten);
            if (!similar
                && (hasCjkContext || compoundExpansion.HasValue)
                && spokenWords <= 2
                && writtenWords <= 2)
            {
                string spokenSkel = PhoneticSkeleton(compactSpoken);
                string writtenSkel = PhoneticSkeleton(compactWritten);
                int spokenSkelLen = CountRunes(spokenSkel);
                int writtenSkelLen = CountRunes(writtenSkel);
                int minSkeletonLen = compoundExpansion.HasValue ? 2 : 3;
                if (Math.Min(spokenSkelLen, writtenSkelLen) >= minSkeletonLen)
                {
                    similar = HasReasonableSimilarity(spokenSkel, writtenSkel, maxNormalizedDistance: 0.4);
                }
            }

            if (!similar)
            {
                return [];
            }

            if (compoundExpansion is { } expanded)
            {
                finalSpoken = expanded.Spoken;
                finalWritten = expanded.Written;
            }
        }
        else if (spokenIsAscii != writtenIsAscii)
        {
            if (writtenWords > 2)
            {
                return [];
            }
        }

        if (sharedContext < 2)
        {
            bool isCompactSingleTerm = origChars.Length <= 12
                && !ContainsWhitespace(spokenRunes)
                && !ContainsWhitespace(writtenRunes);
            if (!isCompactSingleTerm || !HasReasonableSimilarity(spokenLower, writtenLower))
            {
                return [];
            }
        }

        return [new LearnedCorrection(finalSpoken, finalWritten)];
    }

    private static bool HasReasonableSimilarity(
        string a,
        string b,
        double maxNormalizedDistance = 0.5)
    {
        Rune[] aChars = ToRunes(a);
        Rune[] bChars = ToRunes(b);
        int maxLen = Math.Max(aChars.Length, bChars.Length);
        if (maxLen == 0)
        {
            return false;
        }

        if (aChars.Length == 0)
        {
            return (double)bChars.Length / maxLen <= maxNormalizedDistance;
        }

        if (bChars.Length == 0)
        {
            return (double)aChars.Length / maxLen <= maxNormalizedDistance;
        }

        int[] prev = new int[bChars.Length + 1];
        int[] curr = new int[bChars.Length + 1];
        for (int j = 0; j <= bChars.Length; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= aChars.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= bChars.Length; j++)
            {
                int cost = aChars[i - 1] == bChars[j - 1] ? 0 : 1;
                int del = prev[j] + 1;
                int ins = curr[j - 1] + 1;
                int sub = prev[j - 1] + cost;
                curr[j] = Math.Min(Math.Min(del, ins), sub);
            }

            (prev, curr) = (curr, prev);
        }

        return (double)prev[bChars.Length] / maxLen <= maxNormalizedDistance;
    }

    /// <summary>
    /// Expands a single-word ASCII correction into a 2-word proper-noun phrase when immediately
    /// paired with a capitalized ASCII neighbor (e.g. "Key Translator" -> "Kiss Translator" or
    /// "React Naive" -> "React Native").
    /// </summary>
    private static (string Spoken, string Written)? ExpandWithAdjacentCapitalizedAsciiWord(
        Rune[] origChars,
        int origStart,
        int origEnd,
        string spokenWord,
        string writtenWord,
        int spokenRuneLen,
        int writtenRuneLen)
    {
        // Prefer an immediately following capitalized ASCII word (never sentence-initial).
        if (origEnd + 2 < origChars.Length && origChars[origEnd].Value == ' ')
        {
            int wordStart = origEnd + 1;
            int wordEnd = wordStart;
            while (wordEnd < origChars.Length && IsAsciiWordRune(origChars[wordEnd]))
            {
                wordEnd++;
            }

            int wordLen = wordEnd - wordStart;
            if (wordLen >= 2
                && IsAsciiUppercase(origChars[wordStart])
                && spokenRuneLen + 1 + wordLen <= MaxTermLength
                && writtenRuneLen + 1 + wordLen <= MaxTermLength)
            {
                string neighbor = FromRunes(origChars.AsSpan(wordStart, wordLen));
                return ($"{spokenWord} {neighbor}", $"{writtenWord} {neighbor}");
            }
        }

        // Otherwise check an immediately preceding mid-sentence capitalized ASCII word.
        if (origStart >= 3 && origChars[origStart - 1].Value == ' ')
        {
            int wordEnd = origStart - 1;
            int wordStart = wordEnd;
            while (wordStart > 0 && IsAsciiWordRune(origChars[wordStart - 1]))
            {
                wordStart--;
            }

            int wordLen = wordEnd - wordStart;
            if (wordLen >= 2
                && wordStart > 0
                && !IsSentenceBoundaryBefore(origChars, wordStart)
                && IsAsciiUppercase(origChars[wordStart])
                && spokenRuneLen + 1 + wordLen <= MaxTermLength
                && writtenRuneLen + 1 + wordLen <= MaxTermLength)
            {
                string neighbor = FromRunes(origChars.AsSpan(wordStart, wordLen));
                return ($"{neighbor} {spokenWord}", $"{neighbor} {writtenWord}");
            }
        }

        return null;
    }

    private static bool IsSentenceBoundaryBefore(Rune[] chars, int index)
    {
        int i = index - 1;
        while (i >= 0 && Rune.IsWhiteSpace(chars[i]) && !IsNewline(chars[i]))
        {
            i--;
        }

        if (i < 0)
        {
            return true;
        }

        return chars[i].Value is '.' or '!' or '?' or '。' or '！' or '？' or '\n' or '\r';
    }

    private static bool HasSharedCjkSubstring(Rune[] aRunes, string b, int minLength)
    {
        if (aRunes.Length < minLength)
        {
            return false;
        }

        for (int i = 0; i <= aRunes.Length - minLength; i++)
        {
            bool allCjk = true;
            for (int k = 0; k < minLength; k++)
            {
                if (!IsCjkRune(aRunes[i + k]))
                {
                    allCjk = false;
                    break;
                }
            }

            if (allCjk)
            {
                string slice = FromRunes(aRunes.AsSpan(i, minLength));
                if (b.Contains(slice, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ContainsDisallowedInternalPunctuation(ReadOnlySpan<Rune> runes)
    {
        foreach (Rune r in runes)
        {
            if (DisallowedInternalPunctuation.Contains(r.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOuterPunctuationOrWhitespace(Rune r) =>
        Rune.IsWhiteSpace(r) || Rune.IsPunctuation(r) || ExtraOuterPunctuation.Contains(r.Value);

    private static string TrimOuterPunctuationAndWhitespace(ReadOnlySpan<Rune> runes)
    {
        int start = 0;
        while (start < runes.Length && IsOuterPunctuationOrWhitespace(runes[start]))
        {
            start++;
        }

        int end = runes.Length;
        while (end > start && IsOuterPunctuationOrWhitespace(runes[end - 1]))
        {
            end--;
        }

        return start >= end ? string.Empty : FromRunes(runes[start..end]);
    }

    private static string TrimWhitespace(string text)
    {
        Rune[] runes = ToRunes(text);
        int start = 0;
        while (start < runes.Length && Rune.IsWhiteSpace(runes[start]))
        {
            start++;
        }

        int end = runes.Length;
        while (end > start && Rune.IsWhiteSpace(runes[end - 1]))
        {
            end--;
        }

        if (start == 0 && end == runes.Length)
        {
            return text;
        }

        return start >= end ? string.Empty : FromRunes(runes.AsSpan(start, end - start));
    }

    private static string StripWhitespace(string text)
    {
        StringBuilder sb = new(text.Length);
        foreach (Rune r in text.EnumerateRunes())
        {
            if (!Rune.IsWhiteSpace(r))
            {
                sb.Append(r);
            }
        }

        return sb.ToString();
    }

    private static bool IsNewline(Rune r) =>
        r.Value is '\n' or '\r' or '\v' or '\f' or 0x0085 or 0x2028 or 0x2029;

    private static bool ContainsNewline(ReadOnlySpan<Rune> runes)
    {
        foreach (Rune r in runes)
        {
            if (IsNewline(r))
            {
                return true;
            }
        }

        return false;
    }

    private static int FirstNewlineIndex(ReadOnlySpan<Rune> runes)
    {
        for (int i = 0; i < runes.Length; i++)
        {
            if (IsNewline(runes[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool ContainsWhitespace(ReadOnlySpan<Rune> runes)
    {
        foreach (Rune r in runes)
        {
            if (Rune.IsWhiteSpace(r))
            {
                return true;
            }
        }

        return false;
    }

    private static int CountWhitespaceWords(ReadOnlySpan<Rune> runes)
    {
        int count = 0;
        bool inWord = false;
        foreach (Rune r in runes)
        {
            if (Rune.IsWhiteSpace(r))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                count++;
                inWord = true;
            }
        }

        return count;
    }

    private static bool AllAsciiDigits(ReadOnlySpan<Rune> runes)
    {
        if (runes.IsEmpty)
        {
            return false;
        }

        foreach (Rune r in runes)
        {
            if (r.Value is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static bool AllAscii(ReadOnlySpan<Rune> runes)
    {
        foreach (Rune r in runes)
        {
            if (!r.IsAscii)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAsciiUppercase(Rune r) => r.Value is >= 'A' and <= 'Z';

    private static bool IsAsciiWordRune(Rune r) =>
        r.Value is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-';

    private static bool IsCjkRune(Rune r) =>
        r.Value is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3400 and <= 0x4DBF);

    private static bool ContainsCjk(ReadOnlySpan<Rune> runes)
    {
        foreach (Rune r in runes)
        {
            if (IsCjkRune(r))
            {
                return true;
            }
        }

        return false;
    }

    private static int LastIndexOfRunes(ReadOnlySpan<Rune> haystack, ReadOnlySpan<Rune> needle)
    {
        if (needle.IsEmpty || needle.Length > haystack.Length)
        {
            return -1;
        }

        for (int i = haystack.Length - needle.Length; i >= 0; i--)
        {
            if (haystack.Slice(i, needle.Length).SequenceEqual(needle))
            {
                return i;
            }
        }

        return -1;
    }

    private static Rune[] ToRunes(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        List<Rune> list = new(text.Length);
        foreach (Rune r in text.EnumerateRunes())
        {
            list.Add(r);
        }

        return list.ToArray();
    }

    private static int CountRunes(string text)
    {
        int count = 0;
        foreach (Rune _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private static string FromRunes(ReadOnlySpan<Rune> runes)
    {
        if (runes.IsEmpty)
        {
            return string.Empty;
        }

        StringBuilder sb = new(runes.Length);
        foreach (Rune r in runes)
        {
            sb.Append(r);
        }

        return sb.ToString();
    }
}

public enum ObservationActionKind
{
    ContinueWaiting,
    Commit,
    Stop,
}

public sealed record ObservationAction(
    ObservationActionKind Kind,
    IReadOnlyList<LearnedCorrection> Corrections)
{
    public static ObservationAction ContinueWaiting { get; } = new(ObservationActionKind.ContinueWaiting, []);
    public static ObservationAction Stop { get; } = new(ObservationActionKind.Stop, []);

    public static ObservationAction Commit(IReadOnlyList<LearnedCorrection> corrections) =>
        new(ObservationActionKind.Commit, corrections);

    public bool Equals(ObservationAction? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return Kind == other.Kind && Corrections.SequenceEqual(other.Corrections);
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Kind);
        foreach (LearnedCorrection c in Corrections)
        {
            hash.Add(c);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Pure checkpoint state machine tracking a focused text field after dictation so edits are still
/// learned when the user fixes a term and hits Enter within a few seconds.
/// </summary>
public sealed class PostDictationObservationTracker
{
    public static IReadOnlyList<double> DefaultCheckpointsSeconds { get; } = [2.0, 4.5, 8.0, 12.0];

    private IReadOnlyList<LearnedCorrection> _pendingCorrections = [];

    public PostDictationObservationTracker(string insertedText)
    {
        InsertedText = (insertedText ?? string.Empty).Trim();
    }

    public string InsertedText { get; }

    public string? LastObservedField { get; private set; }

    public IReadOnlyList<LearnedCorrection> PendingCorrections => _pendingCorrections;

    /// <summary>
    /// Advances one observation checkpoint. Passing <see langword="null"/> or an empty/whitespace field
    /// signals the user sent the message or moved focus away, committing any pending correction captured before send.
    /// </summary>
    public ObservationAction Record(string? fieldValue, bool isFinalCheckpoint)
    {
        if (fieldValue is null || string.IsNullOrWhiteSpace(fieldValue))
        {
            return _pendingCorrections.Count == 0
                ? ObservationAction.Stop
                : ObservationAction.Commit(_pendingCorrections);
        }

        if (!string.IsNullOrEmpty(InsertedText)
            && fieldValue.Contains(InsertedText, StringComparison.Ordinal))
        {
            LastObservedField = fieldValue;
            _pendingCorrections = [];
            return isFinalCheckpoint ? ObservationAction.Stop : ObservationAction.ContinueWaiting;
        }

        IReadOnlyList<LearnedCorrection> corrections = CorrectionExtractor.ExtractCorrections(
            InsertedText,
            fieldValue);

        if (string.Equals(fieldValue, LastObservedField, StringComparison.Ordinal))
        {
            return corrections.Count == 0
                ? ObservationAction.Stop
                : ObservationAction.Commit(corrections);
        }

        LastObservedField = fieldValue;
        _pendingCorrections = corrections;
        if (isFinalCheckpoint)
        {
            return corrections.Count == 0
                ? ObservationAction.Stop
                : ObservationAction.Commit(corrections);
        }

        return ObservationAction.ContinueWaiting;
    }
}
