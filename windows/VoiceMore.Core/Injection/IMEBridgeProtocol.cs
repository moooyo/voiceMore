using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Injection;

public enum ImeCommandKind
{
    Unknown,
    Ping,
    UpdateMarked,
    Commit,
    CommitCurrent,
    Cancel,
    TrackCommit,
    ReplaceTracked,
}

public enum ImeResponseKind
{
    Unknown,
    Ready,
    Pong,
    Ack,
    UserInterrupted,
}

public enum ImeMessageKind
{
    Ping,
    Pong,
    Ready,
    UpdateMarked,
    Commit,
    CommitCurrent,
    Cancel,
    Ack,
    UserInterrupted,
    TrackCommit,
    ReplaceTracked,
}

public sealed record ImePipeCommand
{
    public required ImeCommandKind Kind { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public long Seq { get; init; }
    public string Text { get; init; } = string.Empty;
    public string TargetApp { get; init; } = string.Empty;
    public int HostPid { get; init; }
    public string TrackId { get; init; } = string.Empty;
    public bool PolishStyle { get; init; }
    public TextSpanRange? PreexistingMarkedRange { get; init; }
}

public sealed record ImePipeResponse
{
    public required ImeResponseKind Kind { get; init; }
    public string SessionId { get; init; } = string.Empty;
    public string AckKind { get; init; } = string.Empty;
    public bool Ok { get; init; }
    public bool HasClient { get; init; }
    public string ClientApp { get; init; } = string.Empty;
    public string TrackId { get; init; } = string.Empty;
}

/// <summary>
/// Cross-platform IPC protocol helpers, JSON-line serialization matching <c>VoiceMore.Ime.dll</c>
/// (<c>json_protocol.cpp</c>), and marked-text safety guards matching macOS <c>IMEBridgeProtocol.swift</c>
/// and <c>shared/ime/live_draft_guard.hpp</c>.
/// </summary>
public static class IMEBridgeProtocol
{
    private static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    public static ImeProtocolSpec Spec => SharedSpecLoader.ImeProtocol;

    public static string HostBundleId => Spec.Identifiers.MacOS.HostBundleID;
    public static string ImeBundleId => Spec.Identifiers.MacOS.ImeBundleID;
    public static string ImeInputSourceId => Spec.Identifiers.MacOS.ImeInputSourceID;
    public static string ConnectionName => Spec.Identifiers.MacOS.ConnectionName;
    public static string ImeAppName => Spec.Identifiers.MacOS.ImeAppName;

    public static long SyntheticEventMarker => Spec.TextInjection.SyntheticEventMarker;
    public static int MaxClipboardSnapshotBytes => Spec.TextInjection.MaxClipboardSnapshotBytes;
    public static int ClipboardRestoreDelayMs => Spec.TextInjection.ClipboardRestoreDelayMs;

    /// <summary>
    /// Returns the per-session Windows named pipe path used between <c>VoiceMore.App</c>
    /// and <c>VoiceMore.Ime.dll</c> (e.g. <c>\\.\pipe\VoiceMore.TSF.1</c>).
    /// </summary>
    public static string GetWindowsNamedPipeName(int windowsSessionId) =>
        Spec.Identifiers.Windows.NamedPipeFormat.Replace(
            "{sessionId}",
            windowsSessionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);

    #region JSON-Line Wire Serialization (VoiceMore.Ime C++ DLL Parity)

    public static string ToWireName(ImeCommandKind kind) => kind switch
    {
        ImeCommandKind.Ping => "ping",
        ImeCommandKind.UpdateMarked => "updateMarked",
        ImeCommandKind.Commit => "commit",
        ImeCommandKind.CommitCurrent => "commitCurrent",
        ImeCommandKind.Cancel => "cancel",
        ImeCommandKind.TrackCommit => "trackCommit",
        ImeCommandKind.ReplaceTracked => "replaceTracked",
        _ => "unknown",
    };

    public static ImeCommandKind ParseCommandKind(string? value) => value switch
    {
        "ping" => ImeCommandKind.Ping,
        "updateMarked" => ImeCommandKind.UpdateMarked,
        "commit" => ImeCommandKind.Commit,
        "commitCurrent" => ImeCommandKind.CommitCurrent,
        "cancel" => ImeCommandKind.Cancel,
        "trackCommit" => ImeCommandKind.TrackCommit,
        "replaceTracked" => ImeCommandKind.ReplaceTracked,
        _ => ImeCommandKind.Unknown,
    };

    public static string ToWireName(ImeResponseKind kind) => kind switch
    {
        ImeResponseKind.Ready => "ready",
        ImeResponseKind.Pong => "pong",
        ImeResponseKind.Ack => "ack",
        ImeResponseKind.UserInterrupted => "userInterrupted",
        _ => "unknown",
    };

    public static ImeResponseKind ParseResponseKind(string? value) => value switch
    {
        "ready" => ImeResponseKind.Ready,
        "pong" => ImeResponseKind.Pong,
        "ack" => ImeResponseKind.Ack,
        "userInterrupted" => ImeResponseKind.UserInterrupted,
        _ => ImeResponseKind.Unknown,
    };

    /// <summary>
    /// Serializes a host-to-IME command to a newline-terminated JSON line matching
    /// <c>voicemore::ime::serializeCommandLine</c> in <c>VoiceMore.Ime/json_protocol.cpp</c>.
    /// </summary>
    public static string SerializeCommandLine(ImePipeCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        using MemoryStream buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer, CompactWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("cmd", ToWireName(command.Kind));

            if (!string.IsNullOrEmpty(command.SessionId))
            {
                writer.WriteString("sessionId", command.SessionId);
            }

            if (command.Kind == ImeCommandKind.UpdateMarked)
            {
                writer.WriteNumber("seq", command.Seq);
            }

            if (command.Kind is ImeCommandKind.UpdateMarked
                or ImeCommandKind.Commit
                or ImeCommandKind.TrackCommit
                or ImeCommandKind.ReplaceTracked)
            {
                writer.WriteString("text", command.Text ?? string.Empty);
            }

            if (!string.IsNullOrEmpty(command.TargetApp))
            {
                writer.WriteString("targetApp", command.TargetApp);
            }

            if (command.HostPid > 0)
            {
                writer.WriteNumber("hostPid", command.HostPid);
            }

            if (!string.IsNullOrEmpty(command.TrackId))
            {
                writer.WriteString("trackId", command.TrackId);
            }

            if (command.PolishStyle)
            {
                writer.WriteBoolean("polishStyle", true);
            }

            if (command.PreexistingMarkedRange is { } range && HasLiveMarkedRange(range))
            {
                writer.WriteNumber("preexistingMarkedLocation", range.Location);
                writer.WriteNumber("preexistingMarkedLength", range.Length);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length) + "\n";
    }

    /// <summary>
    /// Parses a single JSON-line command (accepting both C++ camelCase keys and macOS spec aliases).
    /// </summary>
    public static bool TryParseCommandLine(string? jsonLine, out ImePipeCommand? command)
    {
        command = null;
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonLine);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            JsonElement root = doc.RootElement;
            string? cmdName = ReadFirstString(root, "cmd", "type");
            ImeCommandKind kind = ParseCommandKind(cmdName);
            if (kind == ImeCommandKind.Unknown)
            {
                return false;
            }

            string sessionId = ReadFirstString(root, "sessionId", "sessionID") ?? string.Empty;
            string text = ReadFirstString(root, "text") ?? string.Empty;
            string targetApp = ReadFirstString(root, "targetApp", "targetBundleID", "targetExe") ?? string.Empty;
            string trackId = ReadFirstString(root, "trackId", "trackID") ?? string.Empty;
            long seq = ReadFirstInt64(root, "seq") ?? 0;
            int hostPid = (int)Math.Clamp(ReadFirstInt64(root, "hostPid", "hostPID") ?? 0, 0, int.MaxValue);
            bool polishStyle = ReadFirstBool(root, "polishStyle") ?? false;

            TextSpanRange? preexisting = null;
            long? preLoc = ReadFirstInt64(root, "preexistingMarkedLocation");
            long? preLen = ReadFirstInt64(root, "preexistingMarkedLength");
            if (preLoc.HasValue && preLen.HasValue
                && preLoc.Value is >= 0 and <= int.MaxValue
                && preLen.Value is >= 0 and <= int.MaxValue)
            {
                TextSpanRange candidate = new((int)preLoc.Value, (int)preLen.Value);
                if (HasLiveMarkedRange(candidate))
                {
                    preexisting = candidate;
                }
            }

            command = new ImePipeCommand
            {
                Kind = kind,
                SessionId = sessionId,
                Seq = seq,
                Text = text,
                TargetApp = targetApp,
                HostPid = hostPid,
                TrackId = trackId,
                PolishStyle = polishStyle,
                PreexistingMarkedRange = preexisting,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Serializes an IME-to-host response event to a newline-terminated JSON line matching
    /// <c>voicemore::ime::serializeResponseLine</c> in <c>VoiceMore.Ime/json_protocol.cpp</c>.
    /// </summary>
    public static string SerializeResponseLine(ImePipeResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        using MemoryStream buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer, CompactWriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("event", ToWireName(response.Kind));

            switch (response.Kind)
            {
                case ImeResponseKind.Ready:
                    writer.WriteBoolean("hasClient", response.HasClient);
                    writer.WriteString("clientApp", response.ClientApp ?? string.Empty);
                    break;

                case ImeResponseKind.Pong:
                    writer.WriteString("sessionId", response.SessionId ?? string.Empty);
                    writer.WriteBoolean("hasClient", response.HasClient);
                    writer.WriteString("clientApp", response.ClientApp ?? string.Empty);
                    break;

                case ImeResponseKind.Ack:
                    writer.WriteString("sessionId", response.SessionId ?? string.Empty);
                    writer.WriteString("kind", response.AckKind ?? string.Empty);
                    writer.WriteBoolean("ok", response.Ok);
                    if (!string.IsNullOrEmpty(response.TrackId))
                    {
                        writer.WriteString("trackId", response.TrackId);
                    }

                    break;

                case ImeResponseKind.UserInterrupted:
                    writer.WriteString("sessionId", response.SessionId ?? string.Empty);
                    break;
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length) + "\n";
    }

    /// <summary>
    /// Parses a single JSON-line response emitted by <c>VoiceMore.Ime.dll</c>.
    /// </summary>
    public static bool TryParseResponseLine(string? jsonLine, out ImePipeResponse? response)
    {
        response = null;
        if (string.IsNullOrWhiteSpace(jsonLine))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonLine);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            JsonElement root = doc.RootElement;
            string? eventName = ReadFirstString(root, "event", "type");
            ImeResponseKind kind = ParseResponseKind(eventName);
            if (kind == ImeResponseKind.Unknown)
            {
                return false;
            }

            response = new ImePipeResponse
            {
                Kind = kind,
                SessionId = ReadFirstString(root, "sessionId", "sessionID") ?? string.Empty,
                AckKind = ReadFirstString(root, "kind") ?? string.Empty,
                Ok = ReadFirstBool(root, "ok") ?? false,
                HasClient = ReadFirstBool(root, "hasClient") ?? false,
                ClientApp = ReadFirstString(root, "clientApp", "clientBundleID") ?? string.Empty,
                TrackId = ReadFirstString(root, "trackId", "trackID") ?? string.Empty,
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    #endregion

    #region Marked-Range & Substring Safety Guards

    /// <summary>
    /// Treats negative values and the 32-bit HIToolbox/XPC sentinel <c>0x7fffffff</c> (<see cref="int.MaxValue"/>)
    /// as invalid range indices.
    /// </summary>
    public static bool IsInvalidImkIndex(int value) =>
        value < 0 || value == Spec.MarkedSubstringGuard.InvalidIndexSentinel32Bit;

    public static bool IsInvalidImkIndex(long value) =>
        value < 0 || value == Spec.MarkedSubstringGuard.InvalidIndexSentinel32Bit || value == long.MaxValue;

    /// <summary>
    /// Returns true only when <paramref name="range"/> represents a live, non-empty marked range.
    /// </summary>
    public static bool HasLiveMarkedRange(TextSpanRange range) =>
        !IsInvalidImkIndex(range.Location)
        && !IsInvalidImkIndex(range.Length)
        && range.Length > 0;

    public static bool HasLiveMarkedRange(int location, int length) =>
        HasLiveMarkedRange(new TextSpanRange(location, length));

    /// <summary>
    /// When the IME previously inserted marked text, committing is safe only while the client
    /// still reports a live marked range. Single-shot commits (no prior draft) are always permitted.
    /// </summary>
    public static bool ShouldInsertCommit(bool hadLocalMarkedText, TextSpanRange clientMarkedRange) =>
        hadLocalMarkedText ? HasLiveMarkedRange(clientMarkedRange) : true;

    /// <summary>
    /// Verifies that an incoming IME command targets the currently attached client app so a rapid
    /// window switch between host focus check and IPC delivery never writes into the newly activated app.
    /// Empty expected or empty actual is permitted (matching macOS <c>IMEBridge.matchesClientBundle</c>).
    /// </summary>
    public static bool MatchesClientBundle(
        string? expectedTargetBundleId,
        string? clientBundleId,
        bool caseInsensitive = false)
    {
        if (string.IsNullOrEmpty(expectedTargetBundleId) || string.IsNullOrEmpty(clientBundleId))
        {
            return true;
        }

        return string.Equals(
            expectedTargetBundleId,
            clientBundleId,
            caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public static bool MatchesClientTarget(string? expectedTarget, string? actualClient, bool caseInsensitive = true) =>
        MatchesClientBundle(expectedTarget, actualClient, caseInsensitive);

    /// <summary>
    /// Returns true when a live marked substring returned by the client is consistent with
    /// <paramref name="expected"/> marked text (exact parity with <c>IMEBridge.matchesClientMarkedSubstring</c>
    /// and <c>shared/ime/live_draft_guard.hpp</c>):
    /// <list type="bullet">
    /// <item>Exact equality</item>
    /// <item>NBSP (<c>U+00A0</c>) and CRLF/CR/LF-to-space normalized equality</item>
    /// <item>Stripped-newline (with NBSP-to-space) equality</item>
    /// <item>Surrogate-safe prefix match with length &gt;= min(2, codePoints(expected))</item>
    /// <item>Surrogate-safe suffix match with length &gt;= 4 code points</item>
    /// </list>
    /// </summary>
    public static bool MatchesClientMarkedSubstring(string? expected, string? actual)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual))
        {
            return false;
        }

        if (string.Equals(actual, expected, StringComparison.Ordinal))
        {
            return true;
        }

        string normSpaceExpected = NormalizeNewlinesToSpace(expected);
        string normSpaceActual = NormalizeNewlinesToSpace(actual);
        if (string.Equals(normSpaceActual, normSpaceExpected, StringComparison.Ordinal))
        {
            return true;
        }

        string strippedExpected = StripNewlines(expected);
        string strippedActual = StripNewlines(actual);
        if (string.Equals(strippedActual, strippedExpected, StringComparison.Ordinal))
        {
            return true;
        }

        int minPrefixSpec = Spec.MarkedSubstringGuard.MinPrefixMatchChars;
        int minSuffixSpec = Spec.MarkedSubstringGuard.MinSuffixMatchChars;

        int normExpectedCp = CountCodePoints(normSpaceExpected);
        int normActualCp = CountCodePoints(normSpaceActual);
        int minPrefixCount = Math.Min(minPrefixSpec, normExpectedCp);
        if (normSpaceActual.Length > 0
            && normActualCp >= minPrefixCount
            && HasPrefixSurrogateSafe(normSpaceExpected, normSpaceActual))
        {
            return true;
        }

        int strippedExpectedCp = CountCodePoints(strippedExpected);
        int strippedActualCp = CountCodePoints(strippedActual);
        int minStrippedPrefixCount = Math.Min(minPrefixSpec, strippedExpectedCp);
        if (strippedActual.Length > 0
            && strippedActualCp >= minStrippedPrefixCount
            && HasPrefixSurrogateSafe(strippedExpected, strippedActual))
        {
            return true;
        }

        if (normActualCp >= minSuffixSpec && HasSuffixSurrogateSafe(normSpaceExpected, normSpaceActual))
        {
            return true;
        }

        if (strippedActualCp >= minSuffixSpec && HasSuffixSurrogateSafe(strippedExpected, strippedActual))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Strict equality / newline-NBSP normalization check for committed tracked ranges
    /// (prefix/suffix truncation is NOT accepted so user edits are never overwritten).
    /// </summary>
    public static bool MatchesTrackedRangeText(string? expected, string? actual)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual))
        {
            return false;
        }

        if (string.Equals(actual, expected, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(NormalizeNewlinesToSpace(actual), NormalizeNewlinesToSpace(expected), StringComparison.Ordinal))
        {
            return true;
        }

        string strippedExpected = StripNewlines(expected);
        string strippedActual = StripNewlines(actual);
        return strippedExpected.Length > 0 && string.Equals(strippedActual, strippedExpected, StringComparison.Ordinal);
    }

    /// <summary>
    /// Cross-checks live client probes before committing or clearing a marked draft
    /// (exact port of <c>IMEBridge.isClientMarkedDraftSafeToCommit</c>).
    /// </summary>
    public static bool IsClientMarkedDraftSafeToCommit(
        string expectedMarkedText,
        TextSpanRange markedRange,
        bool clientVerifiedLiveSubstring,
        string? substringAtMarkedRange,
        string? substringBeforeCaret,
        string? tailSubstringBeforeCaret = null) =>
        IsClientMarkedDraftSafeToCommit(
            expectedMarkedText,
            HasLiveMarkedRange(markedRange),
            clientVerifiedLiveSubstring,
            substringAtMarkedRange,
            substringBeforeCaret,
            tailSubstringBeforeCaret);

    public static bool IsClientMarkedDraftSafeToCommit(
        string expectedMarkedText,
        bool hasLiveMarkedRange,
        bool clientVerifiedLiveSubstring,
        string? substringAtMarkedRange,
        string? substringBeforeCaret = null,
        string? tailSubstringBeforeCaret = null)
    {
        if (string.IsNullOrEmpty(expectedMarkedText))
        {
            return true;
        }

        if (!hasLiveMarkedRange)
        {
            return false;
        }

        if (substringAtMarkedRange is not null
            && MatchesClientMarkedSubstring(expectedMarkedText, substringAtMarkedRange))
        {
            return true;
        }

        if (substringBeforeCaret is not null
            && MatchesClientMarkedSubstring(expectedMarkedText, substringBeforeCaret))
        {
            return true;
        }

        if (tailSubstringBeforeCaret is not null
            && MatchesClientMarkedSubstring(expectedMarkedText, tailSubstringBeforeCaret))
        {
            return true;
        }

        // Non-null text (including "") that does not match our draft proves the text was mutated or cleared.
        if (substringAtMarkedRange is not null
            || substringBeforeCaret is not null
            || tailSubstringBeforeCaret is not null)
        {
            return false;
        }

        return !clientVerifiedLiveSubstring;
    }

    #endregion

    private static string NormalizeNewlinesToSpace(string text)
    {
        StringBuilder sb = new(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                sb.Append(' ');
            }
            else if (ch is '\n' or '\u00A0')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static string StripNewlines(string text)
    {
        StringBuilder sb = new(text.Length);
        foreach (char ch in text)
        {
            if (ch is '\r' or '\n')
            {
                continue;
            }

            sb.Append(ch == '\u00A0' ? ' ' : ch);
        }

        return sb.ToString();
    }

    private static int CountCodePoints(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }

            count++;
        }

        return count;
    }

    private static bool HasPrefixSurrogateSafe(string haystack, string needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
        {
            return false;
        }

        if (!haystack.StartsWith(needle, StringComparison.Ordinal))
        {
            return false;
        }

        if (needle.Length < haystack.Length
            && char.IsHighSurrogate(needle[^1])
            && char.IsLowSurrogate(haystack[needle.Length]))
        {
            return false;
        }

        return true;
    }

    private static bool HasSuffixSurrogateSafe(string haystack, string needle)
    {
        if (needle.Length == 0 || needle.Length > haystack.Length)
        {
            return false;
        }

        int start = haystack.Length - needle.Length;
        if (!haystack.EndsWith(needle, StringComparison.Ordinal))
        {
            return false;
        }

        if (start > 0
            && char.IsHighSurrogate(haystack[start - 1])
            && char.IsLowSurrogate(needle[0]))
        {
            return false;
        }

        return true;
    }

    private static string? ReadFirstString(JsonElement root, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (root.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
        }

        return null;
    }

    private static long? ReadFirstInt64(JsonElement root, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (root.TryGetProperty(key, out JsonElement el)
                && el.ValueKind == JsonValueKind.Number
                && el.TryGetInt64(out long value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool? ReadFirstBool(JsonElement root, params string[] keys)
    {
        foreach (string key in keys)
        {
            if (root.TryGetProperty(key, out JsonElement el)
                && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return el.GetBoolean();
            }
        }

        return null;
    }
}

/// <summary>
/// Bounded FIFO tracker for ended IME dictation sessions (default capacity = 32) so late
/// out-of-order IPC commands can never resurrect marked text.
/// </summary>
public sealed class EndedSessionTracker
{
    private readonly int _capacity;
    private readonly Queue<string> _order = new();
    private readonly HashSet<string> _lookup = new(StringComparer.Ordinal);

    public int Capacity => _capacity;
    public int Count => _order.Count;

    public EndedSessionTracker(int? capacity = null)
    {
        int resolved = capacity ?? SharedSpecLoader.ImeProtocol.EndedSessionTracker.Capacity;
        _capacity = Math.Max(1, resolved);
    }

    public void MarkEnded(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || !_lookup.Add(sessionId))
        {
            return;
        }

        _order.Enqueue(sessionId);
        if (_order.Count > _capacity)
        {
            string evicted = _order.Dequeue();
            _lookup.Remove(evicted);
        }
    }

    public bool IsEnded(string? sessionId) =>
        !string.IsNullOrEmpty(sessionId) && _lookup.Contains(sessionId);

    public void Clear()
    {
        _order.Clear();
        _lookup.Clear();
    }
}

/// <summary>
/// Enforces monotonic command sequence numbers within a dictation session, rejecting any
/// out-of-order update whose <c>seq &lt; LastApplied</c>. Matches <c>voicemore::ime::MonotonicSeqGuard</c>.
/// </summary>
public sealed class MonotonicSeqGuard
{
    public long LastApplied { get; private set; } = -1;

    public bool Accept(long seq)
    {
        if (seq < LastApplied)
        {
            return false;
        }

        LastApplied = seq;
        return true;
    }

    public void Reset()
    {
        LastApplied = -1;
    }
}
