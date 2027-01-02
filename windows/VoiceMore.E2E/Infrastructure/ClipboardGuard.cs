using System.Runtime.InteropServices;
using VoiceMore.Platform.Interop;

namespace VoiceMore.E2E.Infrastructure;

/// <summary>
/// Snapshots the user's real Windows clipboard text before E2E runs and guarantees restoration
/// on disposal, plus provides reliable Win32 CF_UNICODETEXT read/write helpers with contention retry.
/// </summary>
public sealed class ClipboardGuard : IDisposable
{
    private readonly bool _hadText;
    private readonly string? _originalText;
    private bool _disposed;

    public ClipboardGuard()
    {
        _originalText = TryReadUnicodeText(out bool hadText);
        _hadText = hadText;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hadText && _originalText is not null)
        {
            TrySetUnicodeText(_originalText);
        }
        else if (!_hadText)
        {
            TryClear();
        }
    }

    public static string? ReadText() => TryReadUnicodeText(out _);

    public static void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!TrySetUnicodeText(text))
        {
            throw new InvalidOperationException("Failed to write text to Windows clipboard after retries.");
        }
    }

    public static async Task<string?> WaitForTextAsync(
        Func<string?, bool> predicate,
        int timeoutMs = 4000,
        int pollMs = 40)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = ReadText();
            if (predicate(last))
            {
                return last;
            }

            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        return ReadText() ?? last;
    }

    private static unsafe string? TryReadUnicodeText(out bool hadText)
    {
        hadText = false;
        if (!TryOpenClipboardWithRetry())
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

            nuint sizeBytes = Win32Native.GlobalSize(hData);
            if (sizeBytes < sizeof(char))
            {
                hadText = true;
                return string.Empty;
            }

            nint ptr = Win32Native.GlobalLock(hData);
            if (ptr == 0)
            {
                return null;
            }

            try
            {
                int maxChars = (int)Math.Min(sizeBytes / sizeof(char), (nuint)int.MaxValue);
                ReadOnlySpan<char> span = new((void*)ptr, maxChars);
                int nullIdx = span.IndexOf('\0');
                hadText = true;
                return nullIdx >= 0 ? new string(span[..nullIdx]) : new string(span);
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

    private static unsafe bool TrySetUnicodeText(string text)
    {
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            if (!Win32Native.EmptyClipboard())
            {
                return false;
            }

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

            return true;
        }
        finally
        {
            Win32Native.CloseClipboard();
        }
    }

    private static void TryClear()
    {
        if (!TryOpenClipboardWithRetry())
        {
            return;
        }

        try
        {
            Win32Native.EmptyClipboard();
        }
        finally
        {
            Win32Native.CloseClipboard();
        }
    }

    private static bool TryOpenClipboardWithRetry()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            if (Win32Native.OpenClipboard(0))
            {
                return true;
            }

            Thread.Sleep(15);
        }

        return false;
    }
}
