using System.Runtime.InteropServices;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.SystemServices;

/// <summary>
/// Monitors Windows power-suspend (<c>WM_POWERBROADCAST</c> / <c>PBT_APMSUSPEND</c>) and
/// desktop session lock/unlock (<c>WTSRegisterSessionNotification</c> / <c>WTS_SESSION_LOCK</c>)
/// events on a dedicated hidden top-level message window with zero foreground disturbance.
/// </summary>
public sealed class PowerSessionMonitor : IDisposable
{
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly string _windowClassName;
    private readonly Win32Native.WndProcDelegate _wndProc;

    private Thread? _messageThread;
    private nint _hwnd;
    private nint _hInstance;
    private bool _wtsRegistered;
    private bool _disposed;

    public nint WindowHandle => Volatile.Read(ref _hwnd);
    public bool IsWtsRegistered => Volatile.Read(ref _wtsRegistered);

    /// <summary>Raised when the system suspends, locks, or disconnects the user session.</summary>
    public event Action? OnSystemSleepOrLock;

    /// <summary>Raised when the system resumes from sleep or the user session unlocks/reconnects.</summary>
    public event Action? OnSystemResumeOrUnlock;

    public PowerSessionMonitor()
    {
        _windowClassName = $"VoiceMorePowerMonitor_{Guid.NewGuid():N}";
        _wndProc = WindowProc;

        _messageThread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "VoiceMore.PowerSessionMonitor",
        };
        _messageThread.Start();

        _readyEvent.Wait(TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0)
        {
            Win32Native.PostMessageW(hwnd, Win32Native.WM_CLOSE, 0, 0);
        }

        Thread? thread = _messageThread;
        _messageThread = null;
        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(3));
        }

        _readyEvent.Dispose();
    }

    private void RunMessageLoop()
    {
        _hInstance = Win32Native.GetModuleHandleW(null);

        Win32Native.WNDCLASSEXW wc = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.WNDCLASSEXW>(),
            LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            HInstance = _hInstance,
            LpszClassName = _windowClassName,
        };

        ushort atom = Win32Native.RegisterClassExW(ref wc);
        if (atom == 0 && Marshal.GetLastWin32Error() != Win32Native.ERROR_CLASS_ALREADY_EXISTS)
        {
            _readyEvent.Set();
            return;
        }

        // Hidden top-level window (NOT HWND_MESSAGE) so WM_POWERBROADCAST is delivered.
        nint hwnd = Win32Native.CreateWindowExW(
            Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE,
            _windowClassName,
            "VoiceMorePowerSessionMonitor",
            Win32Native.WS_POPUP,
            0, 0, 0, 0,
            0,
            0,
            _hInstance,
            0);

        if (hwnd == 0)
        {
            Win32Native.UnregisterClassW(_windowClassName, _hInstance);
            _readyEvent.Set();
            return;
        }

        Volatile.Write(ref _hwnd, hwnd);

        bool wtsOk = Win32Native.WTSRegisterSessionNotification(hwnd, Win32Native.NOTIFY_FOR_THIS_SESSION);
        Volatile.Write(ref _wtsRegistered, wtsOk);

        _readyEvent.Set();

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
            UnregisterWts(hwnd);
            if (Win32Native.IsWindow(hwnd))
            {
                Win32Native.DestroyWindow(hwnd);
            }

            Volatile.Write(ref _hwnd, 0);
            Win32Native.UnregisterClassW(_windowClassName, _hInstance);
        }
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == Win32Native.WM_POWERBROADCAST)
        {
            if (wParam == Win32Native.PBT_APMSUSPEND)
            {
                InvokeSafe(OnSystemSleepOrLock);
            }
            else if (wParam is Win32Native.PBT_APMRESUMESUSPEND
                or Win32Native.PBT_APMRESUMEAUTOMATIC
                or Win32Native.PBT_APMRESUMECRITICAL)
            {
                InvokeSafe(OnSystemResumeOrUnlock);
            }

            return 1;
        }

        if (msg == Win32Native.WM_WTSSESSION_CHANGE)
        {
            if (wParam is Win32Native.WTS_SESSION_LOCK
                or Win32Native.WTS_CONSOLE_DISCONNECT
                or Win32Native.WTS_REMOTE_DISCONNECT)
            {
                InvokeSafe(OnSystemSleepOrLock);
            }
            else if (wParam is Win32Native.WTS_SESSION_UNLOCK
                or Win32Native.WTS_CONSOLE_CONNECT
                or Win32Native.WTS_REMOTE_CONNECT)
            {
                InvokeSafe(OnSystemResumeOrUnlock);
            }

            return 0;
        }

        if (msg == Win32Native.WM_CLOSE)
        {
            UnregisterWts(hwnd);
            Win32Native.DestroyWindow(hwnd);
            return 0;
        }

        if (msg == Win32Native.WM_DESTROY)
        {
            Win32Native.PostQuitMessage(0);
            return 0;
        }

        return Win32Native.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void UnregisterWts(nint hwnd)
    {
        if (Volatile.Read(ref _wtsRegistered))
        {
            Win32Native.WTSUnRegisterSessionNotification(hwnd);
            Volatile.Write(ref _wtsRegistered, false);
        }
    }

    private static void InvokeSafe(Action? handler)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception)
        {
            // Keep message loop healthy regardless of subscriber exceptions.
        }
    }
}
