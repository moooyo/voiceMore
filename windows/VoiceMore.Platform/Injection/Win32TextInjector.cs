using System.Runtime.InteropServices;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Injection;

/// <summary>
/// Bounded snapshot of Win32 clipboard formats captured prior to transient paste injection.
/// </summary>
public sealed class ClipboardSnapshot
{
    public static ClipboardSnapshot Empty { get; } = new([], 0);

    public IReadOnlyList<ClipboardFormatEntry> Entries { get; }
    public int TotalBytes { get; }

    public ClipboardSnapshot(IReadOnlyList<ClipboardFormatEntry> entries, int totalBytes)
    {
        Entries = entries;
        TotalBytes = totalBytes;
    }
}

/// <summary>
/// Single captured Win32 clipboard format payload.
/// </summary>
public sealed record ClipboardFormatEntry(uint Format, byte[] Data);

/// <summary>
/// Win32 implementation of <see cref="ITextInjector"/> providing clipboard-preserving synthetic
/// <c>Ctrl+V</c> paste with Windows Clipboard History / Cloud Sync suppression and direct
/// user-facing clipboard copy.
/// </summary>
public sealed class Win32TextInjector : ITextInjector, IDisposable
{
    public const int DefaultMaxOpenClipboardAttempts = 10;
    public const int DefaultOpenClipboardBackoffMs = 10;

    private const ushort VkControl = 0x11;
    private const ushort VkDefaultV = 0x56;

    // Non-HGLOBAL / GDI / owner-drawn clipboard formats that cannot be safely copied with GlobalLock.
    private const uint CfMetafilePict = 3u;
    private const uint CfPalette = 9u;
    private const uint CfEnhMetafile = 14u;
    private const uint CfOwnerDisplay = 0x0080u;
    private const uint CfDspText = 0x0081u;
    private const uint CfDspBitmap = 0x0082u;
    private const uint CfDspMetafilePict = 0x0083u;
    private const uint CfDspEnhMetafile = 0x008Eu;
    private const uint CfPrivateFirst = 0x0200u;
    private const uint CfPrivateLast = 0x02FFu;
    private const uint CfGdiObjFirst = 0x0300u;
    private const uint CfGdiObjLast = 0x03FFu;

    private const string FormatNameRtf = "Rich Text Format";
    private const string FormatNameHtml = "HTML Format";

    private static readonly HashSet<string> SkippedRegisteredFormatNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // VoiceMore / Windows transient clipboard suppression markers
        Win32Native.ClipboardFormatExcludeFromMonitor,
        Win32Native.ClipboardFormatCanIncludeInHistory,
        Win32Native.ClipboardFormatCanUploadToCloud,
        "CanUploadToCloudClipboard",
        "Clipboard Viewer Ignore",
        // Delayed-render / OLE promise / virtual shell object formats that can hang or allocate huge streams
        "FileContents",
        "FileGroupDescriptor",
        "FileGroupDescriptorW",
        "DataObject",
        "Ole Private Data",
        "Object Descriptor",
        "Link Source",
        "Link Source Descriptor",
        "Embed Source",
        "Embedded Object",
        "OwnerLink",
        "ObjectLink",
        "Native",
        "EnterpriseDataProtectionId",
    };

    private static readonly Lazy<uint> ExcludeFromMonitorFormat = new(
        () => Win32Native.RegisterClipboardFormatW(Win32Native.ClipboardFormatExcludeFromMonitor),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<uint> CanIncludeInHistoryFormat = new(
        () => Win32Native.RegisterClipboardFormatW(Win32Native.ClipboardFormatCanIncludeInHistory),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<uint> CanUploadToCloudFormat = new(
        () => Win32Native.RegisterClipboardFormatW(Win32Native.ClipboardFormatCanUploadToCloud),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly SemaphoreSlim _clipboardOpLock = new(1, 1);
    private readonly object _pendingRestoreLock = new();
    private readonly int _maxSnapshotBytes;
    private readonly int _restoreDelayMs;
    private readonly int _maxOpenAttempts;
    private readonly int _openBackoffMs;
    private readonly Func<nint, bool> _pasteKeystrokeSender;

    private PendingRestoreState? _pendingRestore;
    private bool _disposed;

    private sealed class PendingRestoreState
    {
        public required ClipboardSnapshot Snapshot { get; init; }
        public required uint InjectedSequenceNumber { get; init; }
        public required CancellationTokenSource Cts { get; init; }
    }

    /// <summary>
    /// Creates a new <see cref="Win32TextInjector"/>. Optional parameters allow deterministic
    /// testing without disturbing the foreground window or waiting 500 ms.
    /// </summary>
    public Win32TextInjector(
        int maxSnapshotBytes = 0,
        int restoreDelayMs = -1,
        int maxOpenClipboardAttempts = DefaultMaxOpenClipboardAttempts,
        int openClipboardBackoffMs = DefaultOpenClipboardBackoffMs,
        Func<nint, bool>? pasteKeystrokeSender = null)
    {
        _maxSnapshotBytes = maxSnapshotBytes > 0 ? maxSnapshotBytes : IMEBridgeProtocol.MaxClipboardSnapshotBytes;
        _restoreDelayMs = restoreDelayMs >= 0 ? restoreDelayMs : IMEBridgeProtocol.ClipboardRestoreDelayMs;
        _maxOpenAttempts = Math.Max(1, maxOpenClipboardAttempts);
        _openBackoffMs = Math.Max(1, openClipboardBackoffMs);
        _pasteKeystrokeSender = pasteKeystrokeSender ?? SendCtrlVKeystroke;
    }

    /// <inheritdoc />
    public Task<bool> InjectViaPasteAsync(string text, CancellationToken cancellationToken = default) =>
        PasteAsync(text, targetHwnd: 0, cancellationToken);

    /// <summary>
    /// Performs transient clipboard-preserving paste into <paramref name="targetHwnd"/> (or the
    /// current foreground window when <paramref name="targetHwnd"/> is <c>0</c>):
    /// snapshots the previous clipboard up to 16 MB (coalescing any pending restore), writes
    /// <c>CF_UNICODETEXT</c> plus Windows Win+V / Cloud Clipboard suppression formats, sends
    /// layout-aware <c>Ctrl+V</c> tagged with <c>0x564D4F52</c>, and restores the original
    /// clipboard after 500 ms only if <c>GetClipboardSequenceNumber()</c> is unchanged.
    /// </summary>
    public async Task<bool> PasteAsync(
        string text,
        nint targetHwnd = 0,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        await _clipboardOpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // Cancel any in-flight restore timer inside _clipboardOpLock so overlapping PasteAsync
            // calls strictly serialize snapshot coalescing, Ctrl+V dispatch, and restore scheduling.
            PendingRestoreState? previousPending = TakePendingRestore(cancel: true);

            if (!await TryOpenClipboardAsync(cancellationToken).ConfigureAwait(false))
            {
                if (previousPending is not null)
                {
                    ScheduleClipboardRestore(previousPending.Snapshot, previousPending.InjectedSequenceNumber);
                }

                return false;
            }

            ClipboardSnapshot snapshot;
            bool wroteTransient = false;
            try
            {
                uint currentSequence = Win32Native.GetClipboardSequenceNumber();
                if (previousPending is not null && currentSequence == previousPending.InjectedSequenceNumber)
                {
                    // Previous injection has not restored yet and nothing else modified the clipboard:
                    // preserve the user's true pre-injection snapshot instead of snapshotting our text.
                    snapshot = previousPending.Snapshot;
                }
                else
                {
                    snapshot = CaptureOpenClipboardSnapshot(_maxSnapshotBytes);
                }

                if (!Win32Native.EmptyClipboard())
                {
                    return false;
                }

                if (!SetClipboardUnicodeText(text))
                {
                    return false;
                }

                WriteTransientSuppressionFormats();
                wroteTransient = true;
            }
            finally
            {
                Win32Native.CloseClipboard();
                if (!wroteTransient && previousPending is not null)
                {
                    ScheduleClipboardRestore(previousPending.Snapshot, previousPending.InjectedSequenceNumber);
                }
            }

            uint injectedSequence = Win32Native.GetClipboardSequenceNumber();
            bool sent = _pasteKeystrokeSender(targetHwnd);

            // Always schedule restore before releasing _clipboardOpLock so a concurrent PasteAsync
            // coalesces onto this snapshot rather than snapshotting our transient text.
            ScheduleClipboardRestore(snapshot, injectedSequence);

            return sent;
        }
        finally
        {
            _clipboardOpLock.Release();
        }
    }

    /// <inheritdoc />
    public void CopyToClipboard(string text) => CopyForUser(text);

    /// <summary>
    /// Copies <paramref name="text"/> directly as <c>CF_UNICODETEXT</c> for explicit user paste
    /// (<c>已复制，按 Ctrl+V 粘贴</c>): omits clipboard-history suppression formats and cancels any
    /// pending transient restore so the copied text remains available.
    /// </summary>
    public void CopyForUser(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (text is null)
        {
            return;
        }

        _clipboardOpLock.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _ = TakePendingRestore(cancel: true);

            if (!TryOpenClipboardSync())
            {
                return;
            }

            try
            {
                if (!Win32Native.EmptyClipboard())
                {
                    return;
                }

                SetClipboardUnicodeText(text);
            }
            finally
            {
                Win32Native.CloseClipboard();
            }
        }
        finally
        {
            _clipboardOpLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<string?> ReadClipboardTextAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _clipboardOpLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await TryOpenClipboardAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            try
            {
                if (!Win32Native.IsClipboardFormatAvailable(Win32Native.CF_UNICODETEXT))
                {
                    return null;
                }

                nint hData = Win32Native.GetClipboardData(Win32Native.CF_UNICODETEXT);
                if (hData == 0)
                {
                    return null;
                }

                nuint byteSize = Win32Native.GlobalSize(hData);
                if (byteSize < sizeof(char))
                {
                    return string.Empty;
                }

                nint ptr = Win32Native.GlobalLock(hData);
                if (ptr == 0)
                {
                    return null;
                }

                try
                {
                    return ReadNullTerminatedUtf16(ptr, byteSize);
                }
                finally
                {
                    Win32Native.GlobalUnlock(hData);
                }
            }
            finally
            {
                Win32Native.CloseClipboard();
            }
        }
        finally
        {
            _clipboardOpLock.Release();
        }
    }

    /// <summary>
    /// Resolves the virtual-key code producing lowercase <c>'v'</c> on the specified keyboard layout
    /// so <c>Ctrl+V</c> works reliably on non-QWERTY layouts such as Dvorak and Colemak.
    /// </summary>
    public static ushort ResolvePasteVirtualKey(nint hkl)
    {
        short vkScan = Win32Native.VkKeyScanExW('v', hkl);
        if (vkScan != -1)
        {
            ushort vk = (ushort)(vkScan & 0xFF);
            if (vk != 0)
            {
                return vk;
            }
        }

        return VkDefaultV;
    }

    /// <summary>
    /// Filters out transient, promise, and non-HGLOBAL formats and orders remaining formats by
    /// priority: <c>CF_UNICODETEXT</c>, <c>CF_HDROP</c>, RTF, HTML, then all others.
    /// </summary>
    public static IReadOnlyList<uint> OrderSnapshotFormats(
        IEnumerable<uint> formats,
        Func<uint, string?> formatNameResolver)
    {
        ArgumentNullException.ThrowIfNull(formats);
        ArgumentNullException.ThrowIfNull(formatNameResolver);

        List<uint> rawList = [];
        HashSet<uint> seen = [];
        bool hasUnicodeText = false;

        foreach (uint fmt in formats)
        {
            if (fmt == 0 || !seen.Add(fmt))
            {
                continue;
            }

            if (fmt == Win32Native.CF_UNICODETEXT)
            {
                hasUnicodeText = true;
            }

            rawList.Add(fmt);
        }

        List<(uint Format, int Priority, int OriginalIndex)> eligible = new(rawList.Count);
        for (int i = 0; i < rawList.Count; i++)
        {
            uint fmt = rawList[i];
            if (IsUnsafeNonHGlobalFormat(fmt))
            {
                continue;
            }

            // Windows automatically synthesizes CF_TEXT and CF_OEMTEXT from CF_UNICODETEXT.
            if (hasUnicodeText && fmt is Win32Native.CF_TEXT or Win32Native.CF_OEMTEXT)
            {
                continue;
            }

            string? name = fmt >= 0xC000u ? formatNameResolver(fmt) : null;
            if (!string.IsNullOrEmpty(name) && SkippedRegisteredFormatNames.Contains(name))
            {
                continue;
            }

            int priority = GetFormatPriority(fmt, name);
            eligible.Add((fmt, priority, i));
        }

        eligible.Sort(static (a, b) =>
        {
            int cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
        });

        uint[] ordered = new uint[eligible.Count];
        for (int i = 0; i < eligible.Count; i++)
        {
            ordered[i] = eligible[i].Format;
        }

        return ordered;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // Cancel any pending restore task; RestoreAfterDelayAsync owns and disposes its CTS.
        _ = TakePendingRestore(cancel: true);
    }

    private PendingRestoreState? TakePendingRestore(bool cancel)
    {
        PendingRestoreState? pending;
        lock (_pendingRestoreLock)
        {
            pending = _pendingRestore;
            _pendingRestore = null;
        }

        if (cancel && pending is not null)
        {
            try
            {
                pending.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by completing restore task.
            }
        }

        return pending;
    }

    private void ScheduleClipboardRestore(ClipboardSnapshot snapshot, uint injectedSequence)
    {
        CancellationTokenSource cts = new();
        PendingRestoreState state = new()
        {
            Snapshot = snapshot,
            InjectedSequenceNumber = injectedSequence,
            Cts = cts,
        };

        PendingRestoreState? superseded;
        lock (_pendingRestoreLock)
        {
            if (_disposed)
            {
                cts.Dispose();
                return;
            }

            superseded = _pendingRestore;
            _pendingRestore = state;
        }

        if (superseded is not null)
        {
            try
            {
                superseded.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by completing restore task.
            }
        }

        _ = RestoreAfterDelayAsync(state);
    }

    private async Task RestoreAfterDelayAsync(PendingRestoreState state)
    {
        try
        {
            if (_restoreDelayMs > 0)
            {
                await Task.Delay(_restoreDelayMs, state.Cts.Token).ConfigureAwait(false);
            }
            else if (state.Cts.IsCancellationRequested)
            {
                return;
            }

            lock (_pendingRestoreLock)
            {
                if (ReferenceEquals(_pendingRestore, state))
                {
                    _pendingRestore = null;
                }
            }

            if (state.Cts.IsCancellationRequested || _disposed)
            {
                return;
            }

            if (Win32Native.GetClipboardSequenceNumber() != state.InjectedSequenceNumber)
            {
                return;
            }

            await _clipboardOpLock.WaitAsync(state.Cts.Token).ConfigureAwait(false);
            try
            {
                if (state.Cts.IsCancellationRequested || _disposed)
                {
                    return;
                }

                if (Win32Native.GetClipboardSequenceNumber() != state.InjectedSequenceNumber)
                {
                    return;
                }

                if (!await TryOpenClipboardAsync(state.Cts.Token).ConfigureAwait(false))
                {
                    return;
                }

                try
                {
                    // Re-verify sequence number while holding the clipboard lock.
                    if (Win32Native.GetClipboardSequenceNumber() != state.InjectedSequenceNumber)
                    {
                        return;
                    }

                    if (!Win32Native.EmptyClipboard())
                    {
                        return;
                    }

                    foreach (ClipboardFormatEntry entry in state.Snapshot.Entries)
                    {
                        SetClipboardBytes(entry.Format, entry.Data);
                    }
                }
                finally
                {
                    Win32Native.CloseClipboard();
                }
            }
            finally
            {
                _clipboardOpLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by another paste/copy or Dispose().
        }
        catch (ObjectDisposedException)
        {
            // Injector disposed while restore task was winding down.
        }
        finally
        {
            lock (_pendingRestoreLock)
            {
                if (ReferenceEquals(_pendingRestore, state))
                {
                    _pendingRestore = null;
                }
            }

            state.Cts.Dispose();
        }
    }

    private async Task<bool> TryOpenClipboardAsync(CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < _maxOpenAttempts; attempt++)
        {
            if (Win32Native.OpenClipboard(0))
            {
                return true;
            }

            if (attempt + 1 < _maxOpenAttempts)
            {
                int delayMs = Math.Min(_openBackoffMs * (attempt + 1), 50);
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        return false;
    }

    private bool TryOpenClipboardSync()
    {
        for (int attempt = 0; attempt < _maxOpenAttempts; attempt++)
        {
            if (Win32Native.OpenClipboard(0))
            {
                return true;
            }

            if (attempt + 1 < _maxOpenAttempts)
            {
                int delayMs = Math.Min(_openBackoffMs * (attempt + 1), 50);
                Thread.Sleep(delayMs);
            }
        }

        return false;
    }

    private static unsafe ClipboardSnapshot CaptureOpenClipboardSnapshot(int maxBytes)
    {
        List<uint> enumerated = [];
        uint fmt = 0;
        while ((fmt = Win32Native.EnumClipboardFormats(fmt)) != 0)
        {
            enumerated.Add(fmt);
        }

        if (enumerated.Count == 0)
        {
            return ClipboardSnapshot.Empty;
        }

        IReadOnlyList<uint> ordered = OrderSnapshotFormats(enumerated, GetClipboardFormatNameSafe);
        List<ClipboardFormatEntry> entries = new(ordered.Count);
        int totalBytes = 0;

        foreach (uint format in ordered)
        {
            if (totalBytes >= maxBytes)
            {
                break;
            }

            nint hData = Win32Native.GetClipboardData(format);
            if (hData == 0)
            {
                continue;
            }

            nuint rawSize = Win32Native.GlobalSize(hData);
            if (rawSize == 0 || rawSize > (nuint)(maxBytes - totalBytes))
            {
                continue;
            }

            int byteCount = (int)rawSize;
            nint ptr = Win32Native.GlobalLock(hData);
            if (ptr == 0)
            {
                continue;
            }

            try
            {
                byte[] copy = new byte[byteCount];
                new ReadOnlySpan<byte>((void*)ptr, byteCount).CopyTo(copy);
                entries.Add(new ClipboardFormatEntry(format, copy));
                totalBytes += byteCount;
            }
            finally
            {
                Win32Native.GlobalUnlock(hData);
            }
        }

        return entries.Count == 0 ? ClipboardSnapshot.Empty : new ClipboardSnapshot(entries, totalBytes);
    }

    private static unsafe void WriteTransientSuppressionFormats()
    {
        byte* zeroDword = stackalloc byte[4];
        zeroDword[0] = 0;
        zeroDword[1] = 0;
        zeroDword[2] = 0;
        zeroDword[3] = 0;
        ReadOnlySpan<byte> zeroSpan = new(zeroDword, 4);

        uint excludeFmt = ExcludeFromMonitorFormat.Value;
        if (excludeFmt != 0)
        {
            SetClipboardBytes(excludeFmt, zeroSpan);
        }

        uint historyFmt = CanIncludeInHistoryFormat.Value;
        if (historyFmt != 0)
        {
            SetClipboardBytes(historyFmt, zeroSpan);
        }

        uint cloudFmt = CanUploadToCloudFormat.Value;
        if (cloudFmt != 0)
        {
            SetClipboardBytes(cloudFmt, zeroSpan);
        }
    }

    private static unsafe bool SetClipboardUnicodeText(string text)
    {
        int byteCount = checked((text.Length + 1) * sizeof(char));
        nint hMem = Win32Native.GlobalAlloc(Win32Native.GMEM_MOVEABLE, (nuint)byteCount);
        if (hMem == 0)
        {
            return false;
        }

        nint ptr = Win32Native.GlobalLock(hMem);
        if (ptr == 0)
        {
            Win32Native.GlobalFree(hMem);
            return false;
        }

        try
        {
            Span<char> dest = new((void*)ptr, text.Length + 1);
            text.AsSpan().CopyTo(dest);
            dest[text.Length] = '\0';
        }
        finally
        {
            Win32Native.GlobalUnlock(hMem);
        }

        if (Win32Native.SetClipboardData(Win32Native.CF_UNICODETEXT, hMem) == 0)
        {
            Win32Native.GlobalFree(hMem);
            return false;
        }

        // Ownership transferred to the Windows clipboard.
        return true;
    }

    private static unsafe bool SetClipboardBytes(uint format, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
        {
            return false;
        }

        nint hMem = Win32Native.GlobalAlloc(Win32Native.GMEM_MOVEABLE, (nuint)data.Length);
        if (hMem == 0)
        {
            return false;
        }

        nint ptr = Win32Native.GlobalLock(hMem);
        if (ptr == 0)
        {
            Win32Native.GlobalFree(hMem);
            return false;
        }

        try
        {
            data.CopyTo(new Span<byte>((void*)ptr, data.Length));
        }
        finally
        {
            Win32Native.GlobalUnlock(hMem);
        }

        if (Win32Native.SetClipboardData(format, hMem) == 0)
        {
            Win32Native.GlobalFree(hMem);
            return false;
        }

        return true;
    }

    private static unsafe bool SendCtrlVKeystroke(nint targetHwnd)
    {
        nint hwnd = targetHwnd != 0 ? targetHwnd : Win32Native.GetForegroundWindow();
        uint targetThreadId = hwnd != 0 ? Win32Native.GetWindowThreadProcessId(hwnd, out _) : 0u;
        nint hkl = Win32Native.GetKeyboardLayout(targetThreadId);

        ushort vVk = ResolvePasteVirtualKey(hkl);
        ushort vScan = (ushort)(Win32Native.MapVirtualKeyExW(vVk, Win32Native.MAPVK_VK_TO_VSC, hkl) & 0xFFu);
        ushort ctrlScan = (ushort)(Win32Native.MapVirtualKeyExW(VkControl, Win32Native.MAPVK_VK_TO_VSC, hkl) & 0xFFu);
        nuint marker = Win32Native.SyntheticEventMarkerPtr;

        Win32Native.INPUT* inputs = stackalloc Win32Native.INPUT[4];
        inputs[0] = Win32Native.INPUT.CreateKeyboard(VkControl, ctrlScan, 0u, marker);
        inputs[1] = Win32Native.INPUT.CreateKeyboard(vVk, vScan, 0u, marker);
        inputs[2] = Win32Native.INPUT.CreateKeyboard(vVk, vScan, Win32Native.KEYEVENTF_KEYUP, marker);
        inputs[3] = Win32Native.INPUT.CreateKeyboard(VkControl, ctrlScan, Win32Native.KEYEVENTF_KEYUP, marker);

        uint inserted = Win32Native.SendInput(4u, inputs, Marshal.SizeOf<Win32Native.INPUT>());
        return inserted == 4u;
    }

    private static unsafe string ReadNullTerminatedUtf16(nint ptr, nuint byteSize)
    {
        int maxChars = (int)Math.Min(byteSize / sizeof(char), (nuint)int.MaxValue);
        ReadOnlySpan<char> span = new((void*)ptr, maxChars);
        int nullIdx = span.IndexOf('\0');
        return nullIdx >= 0 ? new string(span[..nullIdx]) : new string(span);
    }

    private static unsafe string? GetClipboardFormatNameSafe(uint format)
    {
        char* buffer = stackalloc char[256];
        int len = Win32Native.GetClipboardFormatNameW(format, buffer, 256);
        return len > 0 ? new string(buffer, 0, len) : null;
    }

    private static bool IsUnsafeNonHGlobalFormat(uint format) => format switch
    {
        Win32Native.CF_BITMAP => true,
        CfMetafilePict => true,
        CfPalette => true,
        CfEnhMetafile => true,
        CfOwnerDisplay or CfDspText or CfDspBitmap or CfDspMetafilePict or CfDspEnhMetafile => true,
        >= CfPrivateFirst and <= CfPrivateLast => true,
        >= CfGdiObjFirst and <= CfGdiObjLast => true,
        _ => false,
    };

    private static int GetFormatPriority(uint format, string? name)
    {
        if (format == Win32Native.CF_UNICODETEXT)
        {
            return 0;
        }

        if (format == Win32Native.CF_HDROP)
        {
            return 1;
        }

        if (string.Equals(name, FormatNameRtf, StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (string.Equals(name, FormatNameHtml, StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return 4;
    }
}
