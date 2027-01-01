using System.Runtime.InteropServices;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Input;

/// <summary>
/// Lightweight global <c>WH_MOUSE_LL</c> monitor running on a dedicated background Win32 message-pump
/// thread. Armed only after hotkey release as a live-draft rewrite guard and disarmed immediately
/// on commit or cancel so everyday desktop mouse movement incurs zero hook overhead.
/// </summary>
public sealed class Win32MouseClickMonitor : IMouseClickMonitor
{
    private readonly object _lifecycleLock = new();
    private readonly Action? _onUserMouseClick;
    private readonly Win32Native.HookProc _hookProc;
    private readonly nint _hookProcPtr;

    private Thread? _pumpThread;
    private uint _pumpThreadId;
    private nint _hookHandle;
    private volatile bool _isArmed;
    private volatile bool _isRunning;
    private bool _disposed;

    public event Action? MouseClicked;

    public bool IsArmed => _isArmed;
    public bool IsRunning => _isRunning;

    public Win32MouseClickMonitor(Action? onUserMouseClick = null)
    {
        _onUserMouseClick = onUserMouseClick;
        _hookProc = MouseHookCallback;
        _hookProcPtr = Marshal.GetFunctionPointerForDelegate(_hookProc);
    }

    /// <summary>
    /// Arms the rewrite-guard click monitor and installs <c>WH_MOUSE_LL</c> on a dedicated
    /// background Win32 message loop.
    /// </summary>
    public void Start()
    {
        ManualResetEventSlim? readyEvent = null;
        Thread? threadToStart = null;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _isArmed = true;
            if (_pumpThread is not null)
            {
                return;
            }

            readyEvent = new ManualResetEventSlim(false);
            ManualResetEventSlim capturedReady = readyEvent;
            threadToStart = new Thread(() => RunMessagePump(capturedReady))
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "VoiceMore.MouseClickMonitor",
            };
            _pumpThread = threadToStart;
        }

        threadToStart.Start();
        try
        {
            readyEvent.Wait(TimeSpan.FromSeconds(2));
        }
        finally
        {
            readyEvent.Dispose();
        }
    }

    /// <summary>
    /// Immediately disarms the monitor and tears down the <c>WH_MOUSE_LL</c> hook and pump thread.
    /// </summary>
    public void Stop()
    {
        Thread? threadToJoin;
        uint threadIdToQuit;

        lock (_lifecycleLock)
        {
            _isArmed = false;
            threadToJoin = _pumpThread;
            threadIdToQuit = _pumpThreadId;
            _pumpThread = null;
            _pumpThreadId = 0;
        }

        if (threadIdToQuit != 0)
        {
            _ = Win32Native.PostThreadMessageW(threadIdToQuit, Win32Native.WM_QUIT, 0, 0);
        }

        if (threadToJoin is not null && !ReferenceEquals(Thread.CurrentThread, threadToJoin))
        {
            _ = threadToJoin.Join(TimeSpan.FromSeconds(2));
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
    }

    /// <summary>
    /// Evaluates a low-level mouse message and asynchronously dispatches <see cref="OnUserMouseClick"/>
    /// for non-synthetic <c>WM_LBUTTONDOWN</c> / <c>WM_RBUTTONDOWN</c> events only while armed.
    /// </summary>
    internal bool ProcessMouseHookMessage(uint message, nuint extraInfo = 0)
    {
        if (!_isArmed)
        {
            return false;
        }

        if (message is not (Win32Native.WM_LBUTTONDOWN or Win32Native.WM_RBUTTONDOWN))
        {
            return false;
        }

        if (extraInfo == Win32Native.SyntheticEventMarkerPtr)
        {
            return false;
        }

        ThreadPool.UnsafeQueueUserWorkItem(
            static state => ((Win32MouseClickMonitor)state!).OnUserMouseClick(),
            this);
        return true;
    }

    private void OnUserMouseClick()
    {
        if (!_isArmed || _disposed)
        {
            return;
        }

        _onUserMouseClick?.Invoke();
        MouseClicked?.Invoke();
    }

    private unsafe nint MouseHookCallback(int nCode, nuint wParam, nint lParam)
    {
        if (nCode == Win32Native.HC_ACTION && _isArmed)
        {
            uint message = (uint)wParam;
            if (message is Win32Native.WM_LBUTTONDOWN or Win32Native.WM_RBUTTONDOWN)
            {
                nuint extraInfo = 0;
                if (lParam != 0)
                {
                    Win32Native.MSLLHOOKSTRUCT* ms = (Win32Native.MSLLHOOKSTRUCT*)lParam;
                    extraInfo = ms->DwExtraInfo;
                }

                _ = ProcessMouseHookMessage(message, extraInfo);
            }
        }

        return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private void RunMessagePump(ManualResetEventSlim readyEvent)
    {
        nint hook = 0;
        try
        {
            // Force creation of the thread message queue before publishing thread ID so PostThreadMessageW never races.
            _ = Win32Native.PeekMessageW(out _, 0, 0, 0, Win32Native.PM_NOREMOVE);

            uint currentThreadId = Win32Native.GetCurrentThreadId();
            nint moduleHandle = Win32Native.GetModuleHandleW(null);
            hook = Win32Native.SetWindowsHookExW(Win32Native.WH_MOUSE_LL, _hookProcPtr, moduleHandle, 0);

            bool shouldPump;
            lock (_lifecycleLock)
            {
                _pumpThreadId = currentThreadId;
                _hookHandle = hook;
                shouldPump = hook != 0 && _isArmed && !_disposed && ReferenceEquals(_pumpThread, Thread.CurrentThread);
                _isRunning = shouldPump;
            }

            readyEvent.Set();

            if (!shouldPump)
            {
                return;
            }

            while (Win32Native.GetMessageW(out Win32Native.MSG msg, 0, 0, 0) > 0)
            {
                _ = Win32Native.TranslateMessage(ref msg);
                _ = Win32Native.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            if (hook != 0)
            {
                _ = Win32Native.UnhookWindowsHookEx(hook);
            }

            lock (_lifecycleLock)
            {
                if (_hookHandle == hook)
                {
                    _hookHandle = 0;
                }

                if (ReferenceEquals(_pumpThread, Thread.CurrentThread))
                {
                    _pumpThread = null;
                    _pumpThreadId = 0;
                }

                _isRunning = false;
            }

            readyEvent.Set();
        }
    }
}
