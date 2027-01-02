using System.Runtime.InteropServices;
using VoiceMore.Platform.Interop;

namespace VoiceMore.E2E.Infrastructure;

/// <summary>
/// Clean dedicated real Win32 top-level window hosting a classic multi-line <c>EDIT</c> child control
/// on an isolated STA message-pump thread for deterministic foreground dictation, selection-edit,
/// queueing, and focus-steal E2E verification.
/// </summary>
public sealed partial class Win32TargetEditorWindow : IDisposable
{
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000u;
    private const uint WS_VSCROLL = 0x00200000u;
    private const uint ES_MULTILINE = 0x0004u;
    private const uint ES_AUTOVSCROLL = 0x0040u;
    private const uint ES_WANTRETURN = 0x1000u;
    private const uint ES_NOHIDESEL = 0x0100u;

    private const uint WM_SIZE = 0x0005u;
    private const uint WM_SETFOCUS = 0x0007u;
    private const uint WM_SETTEXT = 0x000Cu;
    private const uint WM_GETTEXT = 0x000Du;
    private const uint WM_GETTEXTLENGTH = 0x000Eu;
    private const uint EM_SETSEL = 0x00B1u;

    private readonly string _title;
    private readonly string _className;
    private readonly int _x;
    private readonly int _y;
    private readonly int _width;
    private readonly int _height;
    private readonly Win32Native.WndProcDelegate _wndProc;
    private readonly ManualResetEventSlim _ready = new(false);

    private Thread? _thread;
    private nint _topHwnd;
    private nint _editHwnd;
    private bool _disposed;

    public nint TopHwnd => Volatile.Read(ref _topHwnd);
    public nint EditHwnd => Volatile.Read(ref _editHwnd);
    public string Title => _title;

    public Win32TargetEditorWindow(string title, int x = 120, int y = 120, int width = 560, int height = 340)
    {
        _title = title;
        _className = $"VoiceMore_E2E_TargetEditor_{Guid.NewGuid():N}";
        _x = x;
        _y = y;
        _width = width;
        _height = height;
        _wndProc = WindowProc;

        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = $"E2E.TargetEditor.{title}",
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(5)) || TopHwnd == 0 || EditHwnd == 0)
        {
            throw new InvalidOperationException($"Failed to create Win32 target editor window '{title}'.");
        }
    }

    public async Task FocusAndVerifyForegroundAsync(int timeoutMs = 4000)
    {
        nint top = TopHwnd;
        if (top == 0)
        {
            throw new InvalidOperationException("Target editor window is closed.");
        }

        await UiaDriver.EnsureForegroundAsync(top, timeoutMs).ConfigureAwait(false);
        if (Win32Native.GetWindowRect(EditHwnd, out Win32Native.RECT r) && r.Width > 20 && r.Height > 20)
        {
            await InputDriver.ClickScreenAsync(r.Left + 30, r.Top + 24, holdMs: 25).ConfigureAwait(false);
        }

        E2eAssert.Equal(top, Win32Native.GetForegroundWindow(), $"Win32 target editor '{_title}' foreground verification");
    }

    public unsafe string GetText()
    {
        nint edit = EditHwnd;
        if (edit == 0)
        {
            return string.Empty;
        }

        int len = (int)Win32Native.SendMessageW(edit, WM_GETTEXTLENGTH, 0, 0);
        if (len <= 0)
        {
            return string.Empty;
        }

        char[] buf = new char[len + 1];
        fixed (char* p = buf)
        {
            int copied = (int)Win32Native.SendMessageW(edit, WM_GETTEXT, (nuint)buf.Length, (nint)p);
            return copied > 0 ? new string(p, 0, Math.Min(copied, len)) : string.Empty;
        }
    }

    public unsafe void SetText(string text)
    {
        nint edit = EditHwnd;
        if (edit == 0)
        {
            return;
        }

        fixed (char* p = text ?? string.Empty)
        {
            _ = Win32Native.SendMessageW(edit, WM_SETTEXT, 0, (nint)p);
        }
    }

    public void Clear() => SetText(string.Empty);

    public void SelectAll()
    {
        nint edit = EditHwnd;
        if (edit != 0)
        {
            _ = Win32Native.SendMessageW(edit, EM_SETSEL, 0, -1);
        }
    }

    public async Task<string> WaitForTextAsync(Func<string, bool> predicate, int timeoutMs = 8000, int pollMs = 50)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        string latest = string.Empty;
        while (DateTime.UtcNow < deadline)
        {
            latest = GetText();
            if (predicate(latest))
            {
                return latest;
            }

            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        return GetText();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        nint top = Volatile.Read(ref _topHwnd);
        if (top != 0)
        {
            _ = Win32Native.PostMessageW(top, Win32Native.WM_CLOSE, 0, 0);
        }

        Thread? t = _thread;
        _thread = null;
        if (t is not null && t.IsAlive && t != Thread.CurrentThread)
        {
            _ = t.Join(TimeSpan.FromSeconds(3));
        }

        _ready.Dispose();
    }

    private void RunLoop()
    {
        nint hInstance = Win32Native.GetModuleHandleW(null);
        Win32Native.WNDCLASSEXW wc = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.WNDCLASSEXW>(),
            LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            HInstance = hInstance,
            HbrBackground = 6, // COLOR_WINDOW + 1
            LpszClassName = _className,
        };

        if (Win32Native.RegisterClassExW(ref wc) == 0
            && Marshal.GetLastWin32Error() != Win32Native.ERROR_CLASS_ALREADY_EXISTS)
        {
            _ready.Set();
            return;
        }

        nint top = Win32Native.CreateWindowExW(
            0,
            _className,
            _title,
            WS_OVERLAPPEDWINDOW | Win32Native.WS_VISIBLE,
            _x,
            _y,
            _width,
            _height,
            0,
            0,
            hInstance,
            0);

        if (top == 0)
        {
            Win32Native.UnregisterClassW(_className, hInstance);
            _ready.Set();
            return;
        }

        Win32Native.GetClientRect(top, out Win32Native.RECT client);
        nint edit = Win32Native.CreateWindowExW(
            0,
            "EDIT",
            string.Empty,
            Win32Native.WS_CHILD | Win32Native.WS_VISIBLE | WS_VSCROLL | ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN | ES_NOHIDESEL,
            0,
            0,
            Math.Max(100, client.Width),
            Math.Max(100, client.Height),
            top,
            101,
            hInstance,
            0);

        Volatile.Write(ref _topHwnd, top);
        Volatile.Write(ref _editHwnd, edit);

        Win32Native.ShowWindow(top, Win32Native.SW_SHOWNORMAL);
        SetFocus(edit);
        _ready.Set();

        try
        {
            while (Win32Native.GetMessageW(out Win32Native.MSG msg, 0, 0, 0) > 0)
            {
                Win32Native.TranslateMessage(ref msg);
                Win32Native.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            Volatile.Write(ref _editHwnd, 0);
            Volatile.Write(ref _topHwnd, 0);
            Win32Native.UnregisterClassW(_className, hInstance);
        }
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_SIZE:
            {
                nint edit = Volatile.Read(ref _editHwnd);
                if (edit != 0)
                {
                    int w = (int)(lParam & 0xFFFF);
                    int h = (int)((lParam >> 16) & 0xFFFF);
                    MoveWindow(edit, 0, 0, w, h, true);
                }

                return 0;
            }

            case WM_SETFOCUS:
            {
                nint edit = Volatile.Read(ref _editHwnd);
                if (edit != 0)
                {
                    SetFocus(edit);
                }

                return 0;
            }

            case Win32Native.WM_CLOSE:
                Win32Native.DestroyWindow(hwnd);
                return 0;

            case Win32Native.WM_DESTROY:
                Win32Native.PostQuitMessage(0);
                return 0;
        }

        return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [LibraryImport("user32.dll")]
    private static partial nint SetFocus(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveWindow(nint hWnd, int x, int y, int nWidth, int nHeight, [MarshalAs(UnmanagedType.Bool)] bool bRepaint);
}
