using System.Text;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Personalization;

/// <summary>
/// Pure token-level diff for comparing raw ASR transcripts against polished final text.
/// </summary>
public static class TranscriptDiff
{
    public const int MaxTokenLimit = 4_000;

    public static bool CanCompare(string raw, string final)
    {
        IReadOnlyList<string> rawTokens = Tokenize(raw ?? string.Empty);
        IReadOnlyList<string> finalTokens = Tokenize(final ?? string.Empty);
        return rawTokens.Count + finalTokens.Count <= MaxTokenLimit;
    }

    public static IReadOnlyList<DiffPiece> Compare(string raw, string final)
    {
        raw ??= string.Empty;
        final ??= string.Empty;

        if (string.Equals(raw, final, StringComparison.Ordinal))
        {
            return raw.Length == 0 ? [] : [DiffPiece.Same(raw)];
        }

        IReadOnlyList<string> rawTokens = Tokenize(raw);
        IReadOnlyList<string> finalTokens = Tokenize(final);
        if (rawTokens.Count == 0 && finalTokens.Count == 0)
        {
            return [];
        }

        if (rawTokens.Count + finalTokens.Count > MaxTokenLimit)
        {
            return [DiffPiece.Same(final)];
        }

        List<DiffPiece> pieces = ComputeMyersPieces(rawTokens, finalTokens);
        List<DiffPiece> merged = MergeAdjacent(pieces);
        List<DiffPiece> smoothed = AbsorbSingleCharBridges(merged);
        List<DiffPiece> normalized = NormalizeEditRuns(smoothed);
        List<DiffPiece> trimmed = TrimCommonAffixesInEditPairs(normalized);
        return SplitNewlines(MergeAdjacent(trimmed));
    }

    /// <summary>
    /// Splits text into contiguous ASCII word tokens (<c>[A-Za-z0-9_']</c>) while keeping every
    /// other Unicode scalar (CJK ideographs, punctuation, spaces, emojis, newlines) as a single token.
    /// </summary>
    public static IReadOnlyList<string> Tokenize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        List<string> tokens = [];
        StringBuilder asciiWord = new();

        void FlushAscii()
        {
            if (asciiWord.Length > 0)
            {
                tokens.Add(asciiWord.ToString());
                asciiWord.Clear();
            }
        }

        Rune[] runes = ToRunes(text);
        int i = 0;
        while (i < runes.Length)
        {
            Rune r = runes[i];
            if (r.Value == '\r' && i + 1 < runes.Length && runes[i + 1].Value == '\n')
            {
                FlushAscii();
                tokens.Add("\r\n");
                i += 2;
                continue;
            }

            if (IsNewline(r))
            {
                FlushAscii();
                tokens.Add(r.ToString());
            }
            else if (IsAsciiWordRune(r))
            {
                asciiWord.Append((char)r.Value);
            }
            else
            {
                FlushAscii();
                tokens.Add(r.ToString());
            }

            i++;
        }

        FlushAscii();
        return tokens;
    }

    private static List<DiffPiece> ComputeMyersPieces(
        IReadOnlyList<string> rawTokens,
        IReadOnlyList<string> finalTokens)
    {
        int prefixLen = 0;
        while (prefixLen < rawTokens.Count
            && prefixLen < finalTokens.Count
            && string.Equals(rawTokens[prefixLen], finalTokens[prefixLen], StringComparison.Ordinal))
        {
            prefixLen++;
        }

        int suffixLen = 0;
        while (suffixLen < (rawTokens.Count - prefixLen)
            && suffixLen < (finalTokens.Count - prefixLen)
            && string.Equals(
                rawTokens[rawTokens.Count - 1 - suffixLen],
                finalTokens[finalTokens.Count - 1 - suffixLen],
                StringComparison.Ordinal))
        {
            suffixLen++;
        }

        List<DiffPiece> pieces = new(rawTokens.Count + finalTokens.Count);
        for (int i = 0; i < prefixLen; i++)
        {
            pieces.Add(DiffPiece.Same(finalTokens[i]));
        }

        int n = rawTokens.Count - prefixLen - suffixLen;
        int m = finalTokens.Count - prefixLen - suffixLen;

        if (n == 0)
        {
            for (int j = 0; j < m; j++)
            {
                pieces.Add(DiffPiece.Added(finalTokens[prefixLen + j]));
            }
        }
        else if (m == 0)
        {
            for (int i = 0; i < n; i++)
            {
                pieces.Add(DiffPiece.Removed(rawTokens[prefixLen + i]));
            }
        }
        else
        {
            int max = n + m;
            int offset = max;
            int[] v = new int[2 * max + 1];
            List<int[]> trace = new();

            int foundD = max;
            for (int d = 0; d <= max; d++)
            {
                bool reachedEnd = false;
                for (int k = -d; k <= d; k += 2)
                {
                    int x;
                    if (d == 0)
                    {
                        x = 0;
                    }
                    else if (k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]))
                    {
                        x = v[offset + k + 1];
                    }
                    else
                    {
                        x = v[offset + k - 1] + 1;
                    }

                    int y = x - k;
                    while (x < n
                        && y < m
                        && string.Equals(rawTokens[prefixLen + x], finalTokens[prefixLen + y], StringComparison.Ordinal))
                    {
                        x++;
                        y++;
                    }

                    v[offset + k] = x;
                    if (x >= n && y >= m)
                    {
                        foundD = d;
                        reachedEnd = true;
                        break;
                    }
                }

                if (reachedEnd)
                {
                    break;
                }

                int[] snapshot = new int[d + 1];
                for (int idx = 0; idx <= d; idx++)
                {
                    int diag = -d + (idx * 2);
                    snapshot[idx] = v[offset + diag];
                }

                trace.Add(snapshot);
            }

            bool[] removed = new bool[n];
            bool[] inserted = new bool[m];

            int cx = n;
            int cy = m;
            for (int d = foundD; d > 0; d--)
            {
                int[] prevV = trace[d - 1];
                int k = cx - cy;
                int prevK;
                if (k == -d
                    || (k != d && prevV[(k - 1 + (d - 1)) / 2] < prevV[(k + 1 + (d - 1)) / 2]))
                {
                    prevK = k + 1;
                }
                else
                {
                    prevK = k - 1;
                }

                int prevX = prevV[(prevK + (d - 1)) / 2];
                int prevY = prevX - prevK;

                while (cx > prevX && cy > prevY)
                {
                    cx--;
                    cy--;
                }

                if (cx == prevX)
                {
                    inserted[prevY] = true;
                }
                else
                {
                    removed[prevX] = true;
                }

                cx = prevX;
                cy = prevY;
            }

            int rawIdx = 0;
            int finalIdx = 0;
            while (rawIdx < n || finalIdx < m)
            {
                if (rawIdx < n && removed[rawIdx])
                {
                    pieces.Add(DiffPiece.Removed(rawTokens[prefixLen + rawIdx]));
                    rawIdx++;
                }
                else if (finalIdx < m && inserted[finalIdx])
                {
                    pieces.Add(DiffPiece.Added(finalTokens[prefixLen + finalIdx]));
                    finalIdx++;
                }
                else if (rawIdx < n && finalIdx < m)
                {
                    pieces.Add(DiffPiece.Same(finalTokens[prefixLen + finalIdx]));
                    rawIdx++;
                    finalIdx++;
                }
                else if (rawIdx < n)
                {
                    pieces.Add(DiffPiece.Removed(rawTokens[prefixLen + rawIdx]));
                    rawIdx++;
                }
                else
                {
                    pieces.Add(DiffPiece.Added(finalTokens[prefixLen + finalIdx]));
                    finalIdx++;
                }
            }
        }

        for (int i = 0; i < suffixLen; i++)
        {
            pieces.Add(DiffPiece.Same(finalTokens[finalTokens.Count - suffixLen + i]));
        }

        return pieces;
    }

    private static List<DiffPiece> MergeAdjacent(List<DiffPiece> pieces)
    {
        List<DiffPiece> result = new(pieces.Count);
        foreach (DiffPiece piece in pieces)
        {
            if (result.Count > 0 && result[^1].Kind == piece.Kind)
            {
                result[^1] = new DiffPiece(piece.Kind, result[^1].Text + piece.Text);
            }
            else
            {
                result.Add(piece);
            }
        }

        return result;
    }

    /// <summary>
    /// Absorbs a 1-character <see cref="DiffPieceKind.Same"/> sandwiched between edits so diffs
    /// stay readable instead of fragmented.
    /// </summary>
    private static List<DiffPiece> AbsorbSingleCharBridges(List<DiffPiece> pieces)
    {
        if (pieces.Count < 3)
        {
            return pieces;
        }

        List<DiffPiece> result = new(pieces.Count);
        for (int idx = 0; idx < pieces.Count; idx++)
        {
            DiffPiece current = pieces[idx];
            if (idx > 0
                && idx + 1 < pieces.Count
                && current.Kind == DiffPieceKind.Same
                && CountRunes(current.Text) == 1
                && !ContainsNewline(current.Text)
                && IsEdit(result[^1])
                && IsEdit(pieces[idx + 1]))
            {
                result.Add(DiffPiece.Removed(current.Text));
                result.Add(DiffPiece.Added(current.Text));
            }
            else
            {
                result.Add(current);
            }
        }

        return result;
    }

    /// <summary>
    /// Groups contiguous removed/added edits so deletions precede additions within each edit span.
    /// </summary>
    private static List<DiffPiece> NormalizeEditRuns(List<DiffPiece> pieces)
    {
        List<DiffPiece> result = new(pieces.Count);
        StringBuilder removedBuf = new();
        StringBuilder addedBuf = new();

        void FlushEdits()
        {
            if (removedBuf.Length > 0)
            {
                result.Add(DiffPiece.Removed(removedBuf.ToString()));
                removedBuf.Clear();
            }

            if (addedBuf.Length > 0)
            {
                result.Add(DiffPiece.Added(addedBuf.ToString()));
                addedBuf.Clear();
            }
        }

        foreach (DiffPiece piece in pieces)
        {
            switch (piece.Kind)
            {
                case DiffPieceKind.Same:
                    FlushEdits();
                    if (result.Count > 0 && result[^1].Kind == DiffPieceKind.Same)
                    {
                        result[^1] = DiffPiece.Same(result[^1].Text + piece.Text);
                    }
                    else
                    {
                        result.Add(piece);
                    }

                    break;
                case DiffPieceKind.Removed:
                    removedBuf.Append(piece.Text);
                    break;
                case DiffPieceKind.Added:
                    addedBuf.Append(piece.Text);
                    break;
            }
        }

        FlushEdits();
        return result;
    }

    /// <summary>
    /// Shifts shared token prefixes/suffixes out of adjacent removed+added pairs into
    /// <see cref="DiffPieceKind.Same"/> without ever splitting English words mid-word.
    /// </summary>
    private static List<DiffPiece> TrimCommonAffixesInEditPairs(List<DiffPiece> pieces)
    {
        List<DiffPiece> result = new(pieces.Count);
        int idx = 0;
        while (idx < pieces.Count)
        {
            if (idx + 1 < pieces.Count
                && pieces[idx].Kind == DiffPieceKind.Removed
                && pieces[idx + 1].Kind == DiffPieceKind.Added)
            {
                IReadOnlyList<string> remToks = Tokenize(pieces[idx].Text);
                IReadOnlyList<string> addToks = Tokenize(pieces[idx + 1].Text);

                int prefixLen = 0;
                while (prefixLen < remToks.Count
                    && prefixLen < addToks.Count
                    && string.Equals(remToks[prefixLen], addToks[prefixLen], StringComparison.Ordinal))
                {
                    prefixLen++;
                }

                int suffixLen = 0;
                while (suffixLen < (remToks.Count - prefixLen)
                    && suffixLen < (addToks.Count - prefixLen)
                    && string.Equals(
                        remToks[remToks.Count - 1 - suffixLen],
                        addToks[addToks.Count - 1 - suffixLen],
                        StringComparison.Ordinal))
                {
                    suffixLen++;
                }

                if (prefixLen > 0)
                {
                    result.Add(DiffPiece.Same(JoinRange(remToks, 0, prefixLen)));
                }

                int remMidCount = remToks.Count - prefixLen - suffixLen;
                if (remMidCount > 0)
                {
                    result.Add(DiffPiece.Removed(JoinRange(remToks, prefixLen, remMidCount)));
                }

                int addMidCount = addToks.Count - prefixLen - suffixLen;
                if (addMidCount > 0)
                {
                    result.Add(DiffPiece.Added(JoinRange(addToks, prefixLen, addMidCount)));
                }

                if (suffixLen > 0)
                {
                    result.Add(DiffPiece.Same(JoinRange(remToks, remToks.Count - suffixLen, suffixLen)));
                }

                idx += 2;
            }
            else
            {
                result.Add(pieces[idx]);
                idx++;
            }
        }

        return result;
    }

    /// <summary>
    /// Never highlights newline characters as added or removed: drops removed newlines and emits
    /// added newlines as plain <see cref="DiffPieceKind.Same"/> line breaks.
    /// </summary>
    private static List<DiffPiece> SplitNewlines(List<DiffPiece> pieces)
    {
        List<DiffPiece> result = new(pieces.Count);
        foreach (DiffPiece piece in pieces)
        {
            switch (piece.Kind)
            {
                case DiffPieceKind.Same:
                    result.Add(piece);
                    break;
                case DiffPieceKind.Removed:
                    foreach ((string segment, bool isNewline) in SplitKeepingNewlines(piece.Text))
                    {
                        if (!isNewline)
                        {
                            result.Add(DiffPiece.Removed(segment));
                        }
                    }

                    break;
                case DiffPieceKind.Added:
                    foreach ((string segment, bool isNewline) in SplitKeepingNewlines(piece.Text))
                    {
                        result.Add(isNewline ? DiffPiece.Same(segment) : DiffPiece.Added(segment));
                    }

                    break;
            }
        }

        return MergeAdjacent(result);
    }

    private static List<(string Segment, bool IsNewline)> SplitKeepingNewlines(string text)
    {
        List<(string, bool)> result = [];
        StringBuilder current = new();
        bool? currentIsNewline = null;

        foreach (Rune r in text.EnumerateRunes())
        {
            bool nl = IsNewline(r);
            if (currentIsNewline.HasValue && currentIsNewline.Value != nl)
            {
                if (current.Length > 0)
                {
                    result.Add((current.ToString(), currentIsNewline.Value));
                }

                current.Clear();
                current.Append(r);
                currentIsNewline = nl;
            }
            else
            {
                current.Append(r);
                currentIsNewline = nl;
            }
        }

        if (current.Length > 0 && currentIsNewline.HasValue)
        {
            result.Add((current.ToString(), currentIsNewline.Value));
        }

        return result;
    }

    private static string JoinRange(IReadOnlyList<string> tokens, int start, int count)
    {
        StringBuilder sb = new();
        for (int i = 0; i < count; i++)
        {
            sb.Append(tokens[start + i]);
        }

        return sb.ToString();
    }

    private static bool IsEdit(DiffPiece piece) =>
        piece.Kind is DiffPieceKind.Removed or DiffPieceKind.Added;

    private static bool IsAsciiWordRune(Rune r) =>
        r.Value is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '\'';

    private static bool IsNewline(Rune r) =>
        r.Value is '\n' or '\r' or '\v' or '\f' or 0x0085 or 0x2028 or 0x2029;

    private static bool ContainsNewline(string text)
    {
        foreach (Rune r in text.EnumerateRunes())
        {
            if (IsNewline(r))
            {
                return true;
            }
        }

        return false;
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

    private static Rune[] ToRunes(string text)
    {
        List<Rune> runes = new(text.Length);
        foreach (Rune r in text.EnumerateRunes())
        {
            runes.Add(r);
        }

        return runes.ToArray();
    }
}
