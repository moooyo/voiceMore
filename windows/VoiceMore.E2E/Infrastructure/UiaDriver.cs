using System.Runtime.InteropServices;
using VoiceMore.Platform.Interop;

namespace VoiceMore.E2E.Infrastructure;

public sealed record UiaNodeInfo(
    string Name,
    string AutomationId,
    string ClassName,
    int ControlType,
    bool IsEnabled,
    bool IsOffscreen,
    Win32Native.RECT Bounds,
    double? RangeValue,
    int? ToggleState,
    bool? IsSelected,
    string? ValueText)
{
    public int CenterX => Bounds.Left + Bounds.Width / 2;
    public int CenterY => Bounds.Top + Bounds.Height / 2;
    public bool HasValidBounds => Bounds.Width > 0 && Bounds.Height > 0;
}

/// <summary>
/// Pure raw COM <c>IUIAutomation</c> driver (<c>UIAutomationClient.h</c> SDK 10.0.26100.0 verified vtables)
/// for real foreground WinUI 3, Win32, and Notepad E2E inspection and interaction.
/// </summary>
public sealed partial class UiaDriver : IDisposable
{
    public const int ControlTypeButton = 50000;
    public const int ControlTypeCheckBox = 50002;
    public const int ControlTypeComboBox = 50003;
    public const int ControlTypeEdit = 50004;
    public const int ControlTypeHyperlink = 50005;
    public const int ControlTypeListItem = 50007;
    public const int ControlTypeList = 50008;
    public const int ControlTypeMenu = 50009;
    public const int ControlTypeMenuItem = 50011;
    public const int ControlTypeProgressBar = 50012;
    public const int ControlTypeRadioButton = 50013;
    public const int ControlTypeTabItem = 50019;
    public const int ControlTypeText = 50020;
    public const int ControlTypeCustom = 50025;
    public const int ControlTypeGroup = 50026;
    public const int ControlTypeDocument = 50030;
    public const int ControlTypeWindow = 50032;
    public const int ControlTypePane = 50033;

    private const int TreeScope_Element = 1;
    private const int TreeScope_Descendants = 4;
    private const int TreeScope_Subtree = TreeScope_Element | TreeScope_Descendants;

    private const int UIA_InvokePatternId = 10000;
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_RangeValuePatternId = 10003;
    private const int UIA_ExpandCollapsePatternId = 10005;
    private const int UIA_SelectionItemPatternId = 10010;
    private const int UIA_TextPatternId = 10014;
    private const int UIA_TogglePatternId = 10015;

    private static readonly Guid CLSID_CUIAutomation8 = new("e22ad333-b25f-460c-83d0-0581107395c9");
    private static readonly Guid CLSID_CUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    private static readonly Guid IID_IUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
    private static readonly Guid IID_IUIAutomationInvokePattern = new("fb377fbe-8ea6-46d5-9c73-6499642d3059");
    private static readonly Guid IID_IUIAutomationValuePattern = new("a94cd8b1-0844-4cd6-9d2d-640537ab39e9");
    private static readonly Guid IID_IUIAutomationRangeValuePattern = new("59213f4f-7346-49e5-b120-80555987a148");
    private static readonly Guid IID_IUIAutomationExpandCollapsePattern = new("619be086-1f4e-4ee4-bafa-210128738730");
    private static readonly Guid IID_IUIAutomationSelectionItemPattern = new("a8efa66a-0fda-421a-9194-38021f3578ea");
    private static readonly Guid IID_IUIAutomationTextPattern = new("32eba289-3583-42c9-9c59-3b6d9a1e9b6a");
    private static readonly Guid IID_IUIAutomationTogglePattern = new("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70");

    private nint _uia;
    private nint _trueCondition;
    private bool _mustUninit;
    private bool _disposed;

    public unsafe UiaDriver()
    {
        int coHr = Win32Native.CoInitializeEx(0, Win32Native.COINIT_MULTITHREADED);
        _mustUninit = coHr is Win32Native.S_OK or Win32Native.S_FALSE;

        int hr = Win32Native.CoCreateInstance(in CLSID_CUIAutomation8, 0, Win32Native.CLSCTX_INPROC_SERVER, in IID_IUIAutomation, out _uia);
        if (hr < 0 || _uia == 0)
        {
            hr = Win32Native.CoCreateInstance(in CLSID_CUIAutomation, 0, Win32Native.CLSCTX_INPROC_SERVER, in IID_IUIAutomation, out _uia);
        }

        if (hr < 0 || _uia == 0)
        {
            throw new InvalidOperationException($"Failed to initialize IUIAutomation (HR=0x{hr:X8}).");
        }

        // IUIAutomation slot 21: CreateTrueCondition
        void** vtbl = *(void***)_uia;
        nint cond = 0;
        hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[21])(_uia, &cond);
        if (hr < 0 || cond == 0)
        {
            throw new InvalidOperationException($"IUIAutomation::CreateTrueCondition failed (HR=0x{hr:X8}).");
        }

        _trueCondition = cond;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseCom(ref _trueCondition);
        ReleaseCom(ref _uia);
        if (_mustUninit)
        {
            Win32Native.CoUninitialize();
            _mustUninit = false;
        }
    }

    #region Win32 Top-Level Window Enumeration & Helpers

    public static List<nint> FindTopLevelWindowsByPid(int pid, bool visibleOnly = true)
    {
        List<nint> hwnds = [];
        Win32Native.EnumWindowsProc cb = (hwnd, lParam) =>
        {
            _ = lParam;
            _ = Win32Native.GetWindowThreadProcessId(hwnd, out uint winPid);
            if ((int)winPid != pid)
            {
                return true;
            }

            if (visibleOnly && !Win32Native.IsWindowVisible(hwnd))
            {
                return true;
            }

            hwnds.Add(hwnd);
            return true;
        };

        _ = Win32Native.EnumWindows(cb, 0);
        GC.KeepAlive(cb);
        return hwnds;
    }

    public static nint FindWindowByClassAndPid(int pid, string className, bool visibleOnly = false)
    {
        nint found = 0;
        Win32Native.EnumWindowsProc cb = (hwnd, lParam) =>
        {
            _ = lParam;
            _ = Win32Native.GetWindowThreadProcessId(hwnd, out uint winPid);
            if ((int)winPid != pid)
            {
                return true;
            }

            if (visibleOnly && !Win32Native.IsWindowVisible(hwnd))
            {
                return true;
            }

            string cls = Win32Native.GetWindowClassNameSafe(hwnd);
            if (string.Equals(cls, className, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }

            return true;
        };

        _ = Win32Native.EnumWindows(cb, 0);
        GC.KeepAlive(cb);
        return found;
    }

    public static nint FindWindowByTitleAndPid(int pid, string title, bool visibleOnly = false)
    {
        nint found = 0;
        Win32Native.EnumWindowsProc cb = (hwnd, lParam) =>
        {
            _ = lParam;
            _ = Win32Native.GetWindowThreadProcessId(hwnd, out uint winPid);
            if ((int)winPid != pid)
            {
                return true;
            }

            if (visibleOnly && !Win32Native.IsWindowVisible(hwnd))
            {
                return true;
            }

            string t = Win32Native.GetWindowTextSafe(hwnd);
            if (string.Equals(t, title, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }

            return true;
        };

        _ = Win32Native.EnumWindows(cb, 0);
        GC.KeepAlive(cb);
        return found;
    }

    public static nint FindTopLevelWindow(Func<nint, string, string, bool> predicate, bool visibleOnly = true)
    {
        nint found = 0;
        Win32Native.EnumWindowsProc cb = (hwnd, _) =>
        {
            if (visibleOnly && !Win32Native.IsWindowVisible(hwnd))
            {
                return true;
            }

            string title = Win32Native.GetWindowTextSafe(hwnd);
            string cls = Win32Native.GetWindowClassNameSafe(hwnd);
            if (predicate(hwnd, title, cls))
            {
                found = hwnd;
                return false;
            }

            return true;
        };

        _ = Win32Native.EnumWindows(cb, 0);
        GC.KeepAlive(cb);
        return found;
    }

    public static double GetDpiScale(nint hwnd)
    {
        uint dpi = hwnd != 0 ? Win32Native.GetDpiForWindow(hwnd) : Win32Native.GetDpiForSystem();
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    public static (double WidthDip, double HeightDip) GetWindowSizeDip(nint hwnd)
    {
        if (!Win32Native.GetWindowRect(hwnd, out Win32Native.RECT r))
        {
            return (0, 0);
        }

        double scale = GetDpiScale(hwnd);
        return (r.Width / scale, r.Height / scale);
    }

    public static void ResizeWindowDip(nint hwnd, int widthDip, int heightDip)
    {
        double scale = GetDpiScale(hwnd);
        int wPx = (int)Math.Round(widthDip * scale);
        int hPx = (int)Math.Round(heightDip * scale);
        _ = Win32Native.SetWindowPos(
            hwnd,
            0,
            0,
            0,
            wPx,
            hPx,
            Win32Native.SWP_NOMOVE | Win32Native.SWP_NOZORDER | Win32Native.SWP_SHOWWINDOW);
    }

    public static async Task EnsureForegroundAsync(nint hwnd, int timeoutMs = 4000)
    {
        if (hwnd == 0 || !Win32Native.IsWindow(hwnd))
        {
            throw new E2eAssertionsException($"Cannot focus invalid window handle 0x{hwnd:X}.");
        }

        _ = AllowSetForegroundWindow(unchecked((uint)-1));

        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (IsIconic(hwnd))
            {
                Win32Native.ShowWindow(hwnd, Win32Native.SW_RESTORE);
            }
            else
            {
                Win32Native.ShowWindow(hwnd, Win32Native.SW_SHOW);
            }

            // Guarantee the window is above any other non-topmost desktop window before focusing/clicking.
            uint exStyle = (uint)Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE);
            bool alreadyTopmost = (exStyle & Win32Native.WS_EX_TOPMOST) != 0;
            if (!alreadyTopmost)
            {
                _ = Win32Native.SetWindowPos(
                    hwnd,
                    Win32Native.HWND_TOPMOST,
                    0, 0, 0, 0,
                    Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_SHOWWINDOW);
                _ = Win32Native.SetWindowPos(
                    hwnd,
                    Win32Native.HWND_NOTOPMOST,
                    0, 0, 0, 0,
                    Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_SHOWWINDOW);
            }

            TryForceSetForeground(hwnd);
            if (Win32Native.GetForegroundWindow() == hwnd)
            {
                await Task.Delay(50).ConfigureAwait(false);
                return;
            }

            // Fallback: tap the window's top safe titlebar strip (now visually unoccluded on top of Z-order).
            if (Win32Native.GetWindowRect(hwnd, out Win32Native.RECT r) && r.Width > 180 && r.Height > 40)
            {
                await InputDriver.ClickScreenAsync(r.Left + Math.Min(160, r.Width / 3), r.Top + 14, holdMs: 25).ConfigureAwait(false);
                if (Win32Native.GetForegroundWindow() == hwnd)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                    return;
                }
            }

            await Task.Delay(70).ConfigureAwait(false);
        }

        if (Win32Native.GetForegroundWindow() != hwnd)
        {
            throw new E2eAssertionsException($"Could not bring HWND 0x{hwnd:X} to foreground (current fg=0x{Win32Native.GetForegroundWindow():X}).");
        }
    }

    private static void TryForceSetForeground(nint targetHwnd)
    {
        nint fgHwnd = Win32Native.GetForegroundWindow();
        uint fgThread = fgHwnd != 0 ? Win32Native.GetWindowThreadProcessId(fgHwnd, out _) : 0u;
        uint targetThread = Win32Native.GetWindowThreadProcessId(targetHwnd, out _);
        uint curThread = Win32Native.GetCurrentThreadId();

        bool attachedFg = fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != curThread && targetThread != fgThread && AttachThreadInput(curThread, targetThread, true);
        try
        {
            _ = BringWindowToTop(targetHwnd);
            _ = Win32Native.SetForegroundWindow(targetHwnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
            if (attachedFg) AttachThreadInput(curThread, fgThread, false);
        }
    }

    public static bool IsWindowMinimized(nint hwnd) => IsIconic(hwnd);

    #endregion

    #region UIA Snapshot, Search, Click & Pattern Operations

    public List<UiaNodeInfo> SnapshotWindow(nint hwnd)
    {
        List<UiaNodeInfo> list = [];
        nint root = ElementFromHandle(hwnd);
        if (root == 0)
        {
            return list;
        }

        try
        {
            nint arr = FindAllSubtree(root);
            if (arr == 0)
            {
                return list;
            }

            try
            {
                int count = ArrayGetLength(arr);
                for (int i = 0; i < count; i++)
                {
                    nint el = ArrayGetElement(arr, i);
                    if (el == 0)
                    {
                        continue;
                    }

                    try
                    {
                        list.Add(ReadNodeInfo(el));
                    }
                    finally
                    {
                        ReleaseCom(ref el);
                    }
                }
            }
            finally
            {
                ReleaseCom(ref arr);
            }
        }
        finally
        {
            ReleaseCom(ref root);
        }

        return list;
    }

    public List<UiaNodeInfo> SnapshotApp(int pid)
    {
        List<UiaNodeInfo> all = [];
        foreach (nint hwnd in FindTopLevelWindowsByPid(pid, visibleOnly: true))
        {
            all.AddRange(SnapshotWindow(hwnd));
        }

        return all;
    }

    public async Task<UiaNodeInfo> WaitForNodeInAppAsync(
        int pid,
        Func<UiaNodeInfo, bool> predicate,
        string description,
        int timeoutMs = 8000,
        int pollMs = 80)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            foreach (nint hwnd in FindTopLevelWindowsByPid(pid, visibleOnly: true))
            {
                UiaNodeInfo? match = FindFirstNodeInWindow(hwnd, predicate);
                if (match is not null)
                {
                    return match;
                }
            }

            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        List<UiaNodeInfo> diag = SnapshotApp(pid);
        string sample = string.Join(" | ", diag.Where(static n => !string.IsNullOrWhiteSpace(n.Name) || !string.IsNullOrWhiteSpace(n.AutomationId))
            .TakeLast(35)
            .Select(static n => $"{n.ControlType}:'{n.Name}'#{n.AutomationId}"));
        throw new E2eAssertionsException($"Timed out waiting for UIA node ({description}). Sample visible nodes: [{sample}]");
    }

    public async Task<UiaNodeInfo> WaitForNodeInWindowAsync(
        nint hwnd,
        Func<UiaNodeInfo, bool> predicate,
        string description,
        int timeoutMs = 8000,
        int pollMs = 80)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            UiaNodeInfo? match = FindFirstNodeInWindow(hwnd, predicate);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        List<UiaNodeInfo> diag = SnapshotWindow(hwnd);
        string sample = string.Join(" | ", diag.Where(static n => !string.IsNullOrWhiteSpace(n.Name) || !string.IsNullOrWhiteSpace(n.AutomationId))
            .TakeLast(35)
            .Select(static n => $"{n.ControlType}:'{n.Name}'#{n.AutomationId}"));
        throw new E2eAssertionsException($"Timed out waiting for UIA node ({description}) in HWND 0x{hwnd:X}. Sample nodes: [{sample}]");
    }

    public async Task WaitUntilNodeGoneInAppAsync(
        int pid,
        Func<UiaNodeInfo, bool> predicate,
        string description,
        int timeoutMs = 6000,
        int pollMs = 80)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            bool found = false;
            foreach (nint hwnd in FindTopLevelWindowsByPid(pid, visibleOnly: true))
            {
                if (FindFirstNodeInWindow(hwnd, predicate) is not null)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return;
            }

            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        throw new E2eAssertionsException($"Timed out waiting for UIA node to disappear ({description}).");
    }

    public static async Task<T> WaitForConditionAsync<T>(
        Func<T?> probe,
        Func<T?, bool> predicate,
        string description,
        int timeoutMs = 8000,
        int pollMs = 60)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        T? last = default;
        while (DateTime.UtcNow < deadline)
        {
            last = probe();
            if (predicate(last))
            {
                return last!;
            }

            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        last = probe();
        if (predicate(last))
        {
            return last!;
        }

        throw new E2eAssertionsException($"Timed out waiting for condition: {description} (last='{last}').");
    }

    public static async Task WaitUntilAsync(Func<bool> predicate, string description, int timeoutMs = 8000, int pollMs = 60)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(pollMs).ConfigureAwait(false);
        }

        if (!predicate())
        {
            throw new E2eAssertionsException($"Timed out waiting for: {description}");
        }
    }

    /// <summary>
    /// Clicks a UIA node using a REAL foreground mouse click on its bounding box center,
    /// falling back to UIA Invoke/Select/Toggle pattern only if its bounding rect is zero.
    /// </summary>
    public async Task ClickNodeInAppAsync(
        int pid,
        Func<UiaNodeInfo, bool> predicate,
        string description,
        int timeoutMs = 8000)
    {
        UiaNodeInfo node = await WaitForNodeInAppAsync(pid, predicate, description, timeoutMs).ConfigureAwait(false);

        // Wait briefly for WinUI 3 entrance/slide animations so bounds settle before clicking.
        if (node.HasValidBounds && !node.IsOffscreen)
        {
            for (int settle = 0; settle < 5; settle++)
            {
                await Task.Delay(60).ConfigureAwait(false);
                UiaNodeInfo? next = FindFirstNodeInApp(pid, predicate);
                if (next is null || !next.HasValidBounds)
                {
                    break;
                }

                bool sameBounds = Math.Abs(next.Bounds.Left - node.Bounds.Left) <= 1
                    && Math.Abs(next.Bounds.Top - node.Bounds.Top) <= 1
                    && Math.Abs(next.Bounds.Width - node.Bounds.Width) <= 1
                    && Math.Abs(next.Bounds.Height - node.Bounds.Height) <= 1;
                node = next;
                if (sameBounds)
                {
                    break;
                }
            }

            await InputDriver.ClickScreenAsync(node.CenterX, node.CenterY).ConfigureAwait(false);
            return;
        }

        if (!TryInvokeOrSelectInApp(pid, predicate))
        {
            throw new E2eAssertionsException($"Could not click or invoke node ({description}): bounds={node.Bounds.Width}x{node.Bounds.Height}, offscreen={node.IsOffscreen}.");
        }
    }

    public UiaNodeInfo? FindFirstNodeInApp(int pid, Func<UiaNodeInfo, bool> predicate)
    {
        foreach (nint hwnd in FindTopLevelWindowsByPid(pid, visibleOnly: true))
        {
            UiaNodeInfo? match = FindFirstNodeInWindow(hwnd, predicate);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    public bool TryInvokeOrSelectInApp(int pid, Func<UiaNodeInfo, bool> predicate)
    {
        foreach (nint hwnd in FindTopLevelWindowsByPid(pid, visibleOnly: true))
        {
            if (TryActionOnMatchingElement(hwnd, predicate, el =>
            {
                if (TryInvokeElement(el)) return true;
                if (TrySelectElement(el)) return true;
                if (TryToggleElement(el)) return true;
                return TryExpandElement(el);
            }))
            {
                return true;
            }
        }

        return false;
    }

    public bool TrySetFocusInApp(int pid, Func<UiaNodeInfo, bool> predicate)
    {
        foreach (nint hwnd in FindTopLevelWindowsByPid(pid, visibleOnly: true))
        {
            if (TryActionOnMatchingElement(hwnd, predicate, TryFocusElement))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryExpandInApp(int pid, Func<UiaNodeInfo, bool> predicate)
    {
        foreach (nint hwnd in FindTopLevelWindowsByPid(pid, visibleOnly: true))
        {
            if (TryActionOnMatchingElement(hwnd, predicate, TryExpandElement))
            {
                return true;
            }
        }

        return false;
    }

    public string? ReadWindowTextViaUia(nint hwnd)
    {
        nint root = ElementFromHandle(hwnd);
        if (root == 0)
        {
            return null;
        }

        try
        {
            nint arr = FindAllSubtree(root);
            if (arr == 0)
            {
                return null;
            }

            try
            {
                int count = ArrayGetLength(arr);
                for (int i = 0; i < count; i++)
                {
                    nint el = ArrayGetElement(arr, i);
                    if (el == 0) continue;
                    try
                    {
                        int ct = GetIntProperty(el, 21);
                        if (ct is ControlTypeDocument or ControlTypeEdit)
                        {
                            string? txt = TryReadTextPatternDocument(el) ?? TryReadValuePattern(el);
                            if (txt is not null)
                            {
                                return txt;
                            }
                        }
                    }
                    finally
                    {
                        ReleaseCom(ref el);
                    }
                }
            }
            finally
            {
                ReleaseCom(ref arr);
            }
        }
        finally
        {
            ReleaseCom(ref root);
        }

        return null;
    }

    public UiaNodeInfo? FindFirstNodeInWindow(nint hwnd, Func<UiaNodeInfo, bool> predicate)
    {
        nint root = ElementFromHandle(hwnd);
        if (root == 0)
        {
            return null;
        }

        try
        {
            nint arr = FindAllSubtree(root);
            if (arr == 0)
            {
                return null;
            }

            try
            {
                int count = ArrayGetLength(arr);
                for (int i = 0; i < count; i++)
                {
                    nint el = ArrayGetElement(arr, i);
                    if (el == 0) continue;
                    try
                    {
                        UiaNodeInfo info = ReadNodeInfo(el);
                        if (predicate(info))
                        {
                            return info;
                        }
                    }
                    finally
                    {
                        ReleaseCom(ref el);
                    }
                }
            }
            finally
            {
                ReleaseCom(ref arr);
            }
        }
        finally
        {
            ReleaseCom(ref root);
        }

        return null;
    }

    public bool TryClickTaskbarTrayIcon(string nameSubstring)
    {
        nint trayHwnd = FindTopLevelWindow(static (_, _, cls) =>
            string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase), visibleOnly: true);
        if (trayHwnd == 0)
        {
            return false;
        }

        UiaNodeInfo? icon = FindFirstNodeInWindow(trayHwnd, n =>
            n.ControlType == ControlTypeButton
            && n.HasValidBounds
            && !n.IsOffscreen
            && n.Name.Contains(nameSubstring, StringComparison.OrdinalIgnoreCase));

        if (icon is null)
        {
            return false;
        }

        InputDriver.ClickScreenAsync(icon.CenterX, icon.CenterY).GetAwaiter().GetResult();
        return true;
    }

    private bool TryActionOnMatchingElement(nint hwnd, Func<UiaNodeInfo, bool> predicate, Func<nint, bool> action)
    {
        nint root = ElementFromHandle(hwnd);
        if (root == 0)
        {
            return false;
        }

        try
        {
            nint arr = FindAllSubtree(root);
            if (arr == 0)
            {
                return false;
            }

            try
            {
                int count = ArrayGetLength(arr);
                for (int i = 0; i < count; i++)
                {
                    nint el = ArrayGetElement(arr, i);
                    if (el == 0) continue;
                    try
                    {
                        UiaNodeInfo info = ReadNodeInfo(el);
                        if (predicate(info))
                        {
                            return action(el);
                        }
                    }
                    finally
                    {
                        ReleaseCom(ref el);
                    }
                }
            }
            finally
            {
                ReleaseCom(ref arr);
            }
        }
        finally
        {
            ReleaseCom(ref root);
        }

        return false;
    }

    #endregion

    #region Low-Level COM Vtable Calls

    private unsafe nint ElementFromHandle(nint hwnd)
    {
        if (_uia == 0 || hwnd == 0) return 0;
        void** vtbl = *(void***)_uia;
        nint el = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)vtbl[6])(_uia, hwnd, &el);
        return hr >= 0 ? el : 0;
    }

    private unsafe nint FindAllSubtree(nint element)
    {
        if (element == 0 || _trueCondition == 0) return 0;
        void** vtbl = *(void***)element;
        nint arr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)vtbl[6])(element, TreeScope_Subtree, _trueCondition, &arr);
        return hr >= 0 ? arr : 0;
    }

    private static unsafe int ArrayGetLength(nint array)
    {
        void** vtbl = *(void***)array;
        int len = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[3])(array, &len);
        return hr >= 0 ? len : 0;
    }

    private static unsafe nint ArrayGetElement(nint array, int index)
    {
        void** vtbl = *(void***)array;
        nint el = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)vtbl[4])(array, index, &el);
        return hr >= 0 ? el : 0;
    }

    private static UiaNodeInfo ReadNodeInfo(nint el)
    {
        int controlType = GetIntProperty(el, 21);
        string name = GetStringProperty(el, 23);
        bool isEnabled = GetBoolProperty(el, 28);
        string automationId = GetStringProperty(el, 29);
        string className = GetStringProperty(el, 30);
        bool isOffscreen = GetBoolProperty(el, 38);
        Win32Native.RECT bounds = GetRectProperty(el, 43);

        double? rangeVal = controlType == ControlTypeProgressBar ? TryReadRangeValue(el) : null;
        int? toggleState = controlType is ControlTypeButton or ControlTypeCheckBox or ControlTypeCustom
            ? TryReadToggleState(el)
            : null;
        bool? isSelected = controlType is ControlTypeListItem or ControlTypeTabItem or ControlTypeRadioButton
            ? TryReadIsSelected(el)
            : null;
        string? valueText = controlType is ControlTypeEdit or ControlTypeComboBox
            ? TryReadValuePattern(el)
            : null;

        return new UiaNodeInfo(
            Name: name,
            AutomationId: automationId,
            ClassName: className,
            ControlType: controlType,
            IsEnabled: isEnabled,
            IsOffscreen: isOffscreen,
            Bounds: bounds,
            RangeValue: rangeVal,
            ToggleState: toggleState,
            IsSelected: isSelected,
            ValueText: valueText);
    }

    private static unsafe int GetIntProperty(nint el, int slot)
    {
        void** vtbl = *(void***)el;
        int v = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[slot])(el, &v);
        return hr >= 0 ? v : 0;
    }

    private static unsafe bool GetBoolProperty(nint el, int slot)
    {
        void** vtbl = *(void***)el;
        int v = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[slot])(el, &v);
        return hr >= 0 && v != 0;
    }

    private static unsafe string GetStringProperty(nint el, int slot)
    {
        void** vtbl = *(void***)el;
        nint bstr = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[slot])(el, &bstr);
        if (bstr == 0) return string.Empty;
        try
        {
            return hr >= 0 ? (Marshal.PtrToStringBSTR(bstr) ?? string.Empty) : string.Empty;
        }
        finally
        {
            SysFreeString(bstr);
        }
    }

    private static unsafe Win32Native.RECT GetRectProperty(nint el, int slot)
    {
        void** vtbl = *(void***)el;
        Win32Native.RECT r = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Win32Native.RECT*, int>)vtbl[slot])(el, &r);
        return hr >= 0 ? r : default;
    }

    private static unsafe nint GetPatternAs(nint el, int patternId, Guid iid)
    {
        void** vtbl = *(void***)el;
        nint pat = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)vtbl[14])(el, patternId, &iid, &pat);
        return hr >= 0 ? pat : 0;
    }

    private static unsafe bool TryFocusElement(nint el)
    {
        void** vtbl = *(void***)el;
        return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[3])(el) >= 0;
    }

    private static unsafe bool TryInvokeElement(nint el)
    {
        nint pat = GetPatternAs(el, UIA_InvokePatternId, IID_IUIAutomationInvokePattern);
        if (pat == 0) return false;
        try
        {
            void** vtbl = *(void***)pat;
            return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[3])(pat) >= 0;
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe bool TrySelectElement(nint el)
    {
        nint pat = GetPatternAs(el, UIA_SelectionItemPatternId, IID_IUIAutomationSelectionItemPattern);
        if (pat == 0) return false;
        try
        {
            void** vtbl = *(void***)pat;
            return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[3])(pat) >= 0;
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe bool TryToggleElement(nint el)
    {
        nint pat = GetPatternAs(el, UIA_TogglePatternId, IID_IUIAutomationTogglePattern);
        if (pat == 0) return false;
        try
        {
            void** vtbl = *(void***)pat;
            return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[3])(pat) >= 0;
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe bool TryExpandElement(nint el)
    {
        nint pat = GetPatternAs(el, UIA_ExpandCollapsePatternId, IID_IUIAutomationExpandCollapsePattern);
        if (pat == 0) return false;
        try
        {
            void** vtbl = *(void***)pat;
            return ((delegate* unmanaged[Stdcall]<nint, int>)vtbl[3])(pat) >= 0;
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe double? TryReadRangeValue(nint el)
    {
        nint pat = GetPatternAs(el, UIA_RangeValuePatternId, IID_IUIAutomationRangeValuePattern);
        if (pat == 0) return null;
        try
        {
            void** vtbl = *(void***)pat;
            double v = 0;
            return ((delegate* unmanaged[Stdcall]<nint, double*, int>)vtbl[4])(pat, &v) >= 0 ? v : null;
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe int? TryReadToggleState(nint el)
    {
        nint pat = GetPatternAs(el, UIA_TogglePatternId, IID_IUIAutomationTogglePattern);
        if (pat == 0) return null;
        try
        {
            void** vtbl = *(void***)pat;
            int s = 0;
            return ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[4])(pat, &s) >= 0 ? s : null;
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe bool? TryReadIsSelected(nint el)
    {
        nint pat = GetPatternAs(el, UIA_SelectionItemPatternId, IID_IUIAutomationSelectionItemPattern);
        if (pat == 0) return null;
        try
        {
            void** vtbl = *(void***)pat;
            int sel = 0;
            return ((delegate* unmanaged[Stdcall]<nint, int*, int>)vtbl[6])(pat, &sel) >= 0 ? sel != 0 : null;
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe string? TryReadValuePattern(nint el)
    {
        nint pat = GetPatternAs(el, UIA_ValuePatternId, IID_IUIAutomationValuePattern);
        if (pat == 0) return null;
        try
        {
            void** vtbl = *(void***)pat;
            nint bstr = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[4])(pat, &bstr);
            if (bstr == 0) return null;
            try
            {
                return hr >= 0 ? Marshal.PtrToStringBSTR(bstr) : null;
            }
            finally
            {
                SysFreeString(bstr);
            }
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe string? TryReadTextPatternDocument(nint el)
    {
        nint pat = GetPatternAs(el, UIA_TextPatternId, IID_IUIAutomationTextPattern);
        if (pat == 0) return null;
        try
        {
            void** vtbl = *(void***)pat;
            nint range = 0;
            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[7])(pat, &range) < 0 || range == 0)
            {
                return null;
            }

            try
            {
                void** rvtbl = *(void***)range;
                nint bstr = 0;
                int hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)rvtbl[12])(range, -1, &bstr);
                if (bstr == 0) return null;
                try
                {
                    return hr >= 0 ? Marshal.PtrToStringBSTR(bstr) : null;
                }
                finally
                {
                    SysFreeString(bstr);
                }
            }
            finally
            {
                ReleaseCom(ref range);
            }
        }
        finally
        {
            ReleaseCom(ref pat);
        }
    }

    private static unsafe void ReleaseCom(ref nint ptr)
    {
        nint p = Interlocked.Exchange(ref ptr, 0);
        if (p != 0)
        {
            void** vtbl = *(void***)p;
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(p);
        }
    }

    [LibraryImport("oleaut32.dll")]
    private static partial void SysFreeString(nint bstr);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(uint dwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BringWindowToTop(nint hWnd);

    #endregion
}
