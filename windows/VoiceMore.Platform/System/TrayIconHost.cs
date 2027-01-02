using System.Runtime.InteropServices;
using Microsoft.Win32;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.SystemServices;

/// <summary>
/// Hosts the Win32 system tray icon via <c>Shell_NotifyIconW</c> on a dedicated hidden top-level
/// message window so it reliably receives <c>TaskbarCreated</c> explorer-restart broadcasts and
/// <c>WM_SETTINGCHANGE</c> light/dark taskbar theme changes with zero foreground disturbance.
/// </summary>
public sealed partial class TrayIconHost : IDisposable
{
    public const string TriggerLeftClickMessageName = "VoiceMore.Tray.TriggerLeftClick";
    public const string TriggerRightClickMessageName = "VoiceMore.Tray.TriggerRightClick";
    public const string TriggerDoubleClickMessageName = "VoiceMore.Tray.TriggerDoubleClick";

    private const uint TrayCallbackMessage = Win32Native.WM_APP + 101u;
    private const uint UpdateTooltipMessage = Win32Native.WM_APP + 102u;
    private const uint RefreshThemeMessage = Win32Native.WM_APP + 103u;
    private const uint TrayIconId = 1u;

    private const int SmCxSmIcon = 49;
    private const uint DibRgbColors = 0u;
    private const uint BiBitfields = 3u;

    private const string PersonalizeRegPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    // Exact 5-bar waveform coordinates from tray_waveform.svg (16x16 viewBox, stroke-width 1.5, round caps):
    // M2 7v2 M5 4.8v6.4 M8 2.5v11 M11 4.8v6.4 M14 7v2
    private static readonly (float X, float Y0, float Y1)[] WaveformBars =
    [
        (2.0f, 7.0f, 9.0f),
        (5.0f, 4.8f, 11.2f),
        (8.0f, 2.5f, 13.5f),
        (11.0f, 4.8f, 11.2f),
        (14.0f, 7.0f, 9.0f),
    ];

    private const float WaveformViewBox = 16.0f;
    private const float WaveformStrokeRadius = 0.75f;

    private readonly object _stateLock = new();
    private readonly ManualResetEventSlim _readyEvent = new(false);
    private readonly bool _registerWithShell;
    private readonly bool _enableAutomationMessages;
    private readonly string _windowClassName;
    private readonly Win32Native.WndProcDelegate _wndProc;

    private Thread? _messageThread;
    private nint _hwnd;
    private nint _hInstance;
    private uint _taskbarCreatedMessage;
    private uint _triggerLeftClickMessage;
    private uint _triggerRightClickMessage;
    private uint _triggerDoubleClickMessage;
    private nint _darkTaskbarIcon;
    private nint _lightTaskbarIcon;
    private bool _isLightTaskbar;
    private bool _isIconRegistered;
    private bool _isVersion4;
    private string _tooltip = "Voice More";
    private bool _disposed;

    public nint WindowHandle => Volatile.Read(ref _hwnd);
    public bool IsIconRegistered => Volatile.Read(ref _isIconRegistered);
    public bool CurrentIsLightTaskbar => Volatile.Read(ref _isLightTaskbar);

    public event Action? LeftClick;
    public event Action? DoubleClick;
    public event Action? RightClick;

    public TrayIconHost(string? initialTooltip = null, bool registerWithShell = true, bool enableAutomationMessages = false)
    {
        if (!string.IsNullOrWhiteSpace(initialTooltip))
        {
            _tooltip = initialTooltip;
        }

        _registerWithShell = registerWithShell;
        _enableAutomationMessages = enableAutomationMessages;
        _windowClassName = $"VoiceMoreTrayHost_{Guid.NewGuid():N}";
        _wndProc = WindowProc;

        _messageThread = new Thread(RunMessageLoop)
        {
            IsBackground = true,
            Name = "VoiceMore.TrayIconHost",
        };
        _messageThread.SetApartmentState(ApartmentState.STA);
        _messageThread.Start();

        _readyEvent.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Updates the tray icon tooltip (e.g. <c>"Voice More · 就绪 · 本机处理"</c>).
    /// Thread-safe and non-blocking.
    /// </summary>
    public void SetTooltip(string tooltip)
    {
        if (_disposed)
        {
            return;
        }

        string normalized = string.IsNullOrEmpty(tooltip) ? "Voice More" : tooltip;
        lock (_stateLock)
        {
            _tooltip = normalized;
        }

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0)
        {
            Win32Native.PostMessageW(hwnd, UpdateTooltipMessage, 0, 0);
        }
    }

    /// <summary>
    /// Convenience helper formatting the canonical <c>"Voice More · " + status</c> tooltip.
    /// </summary>
    public void SetStatusTooltip(string status) =>
        SetTooltip(string.IsNullOrWhiteSpace(status) ? "Voice More" : $"Voice More · {status}");

    /// <summary>
    /// Re-queries the Windows taskbar theme and updates the tray icon if light/dark mode changed.
    /// </summary>
    public void RefreshThemeIcon()
    {
        if (_disposed)
        {
            return;
        }

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd != 0)
        {
            Win32Native.PostMessageW(hwnd, RefreshThemeMessage, 0, 0);
        }
    }

    /// <summary>
    /// Returns the screen bounding rectangle of the tray icon via <c>Shell_NotifyIconGetRect</c>,
    /// or <c>null</c> if the icon is not registered or cannot be queried.
    /// </summary>
    public Win32Native.RECT? GetIconAnchorRect()
    {
        if (_disposed || !Volatile.Read(ref _isIconRegistered))
        {
            return null;
        }

        nint hwnd = Volatile.Read(ref _hwnd);
        if (hwnd == 0)
        {
            return null;
        }

        Win32Native.NOTIFYICONIDENTIFIER id = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.NOTIFYICONIDENTIFIER>(),
            HWnd = hwnd,
            UID = TrayIconId,
            GuidItem = Guid.Empty,
        };

        int hr = Win32Native.Shell_NotifyIconGetRect(ref id, out Win32Native.RECT rect);
        return hr == Win32Native.S_OK ? rect : null;
    }

    /// <summary>
    /// Reads Windows taskbar light/dark mode from
    /// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize</c>
    /// (<c>SystemUsesLightTheme</c>, falling back to <c>AppsUseLightTheme</c>).
    /// </summary>
    public static bool IsLightTaskbar()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeRegPath, writable: false);
            if (key is null)
            {
                return false;
            }

            if (key.GetValue("SystemUsesLightTheme") is int sysLight)
            {
                return sysLight != 0;
            }

            if (key.GetValue("AppsUseLightTheme") is int appLight)
            {
                return appLight != 0;
            }
        }
        catch (Exception)
        {
            // Default to dark taskbar glyph on registry failure.
        }

        return false;
    }

    /// <summary>
    /// Computes the crisp 1:1 native pixel size for the system tray icon at the current system DPI.
    /// </summary>
    public static int GetRecommendedTrayIconSizePx()
    {
        int smIcon = GetSystemMetrics(SmCxSmIcon);
        if (smIcon is >= 16 and <= 64)
        {
            return smIcon;
        }

        uint dpi = Win32Native.GetDpiForSystem();
        if (dpi == 0)
        {
            dpi = 96u;
        }

        return Math.Clamp((int)Math.Round(16.0 * dpi / 96.0), 16, 64);
    }

    /// <summary>
    /// Synthesizes a crisp anti-aliased 32-bit ARGB <c>HICON</c> matching <c>tray_waveform.svg</c>
    /// directly in memory (dark ink for light taskbar, pure white for dark taskbar).
    /// Caller owns the returned handle and must free it with <see cref="Win32Native.DestroyIcon"/>.
    /// </summary>
    public static unsafe nint CreateWaveformIcon(int sizePx, bool lightTaskbar)
    {
        int size = Math.Clamp(sizePx, 16, 128);

        // Windows 11 monochrome tray glyph tones: dark charcoal on light taskbar, white on dark taskbar.
        byte inkR = lightTaskbar ? (byte)0x1A : (byte)0xFF;
        byte inkG = lightTaskbar ? (byte)0x1A : (byte)0xFF;
        byte inkB = lightTaskbar ? (byte)0x1A : (byte)0xFF;

        BITMAPV5HEADER header = new()
        {
            BV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            BV5Width = size,
            BV5Height = -size, // Top-down DIB
            BV5Planes = 1,
            BV5BitCount = 32,
            BV5Compression = BiBitfields,
            BV5RedMask = 0x00FF0000u,
            BV5GreenMask = 0x0000FF00u,
            BV5BlueMask = 0x000000FFu,
            BV5AlphaMask = 0xFF000000u,
        };

        nint hColorBitmap = CreateDIBSection(0, ref header, DibRgbColors, out nint bitsPtr, 0, 0);
        if (hColorBitmap == 0 || bitsPtr == 0)
        {
            if (hColorBitmap != 0)
            {
                DeleteObject(hColorBitmap);
            }

            return 0;
        }

        int maskStride = ((size + 15) / 16) * 2;
        byte[] maskBytes = new byte[maskStride * size];
        float viewUnitsPerPixel = WaveformViewBox / size;

        byte* pixels = (byte*)bitsPtr;
        for (int py = 0; py < size; py++)
        {
            float sy = (py + 0.5f) * viewUnitsPerPixel;
            for (int px = 0; px < size; px++)
            {
                float sx = (px + 0.5f) * viewUnitsPerPixel;
                float coverage = SampleWaveformCoverage(sx, sy, viewUnitsPerPixel);

                int offset = ((py * size) + px) * 4;
                byte a = (byte)Math.Clamp((int)MathF.Round(coverage * 255.0f), 0, 255);
                // Premultiplied BGRA for 32-bit ARGB Win32 HICON.
                pixels[offset + 0] = (byte)((inkB * a + 127) / 255);
                pixels[offset + 1] = (byte)((inkG * a + 127) / 255);
                pixels[offset + 2] = (byte)((inkR * a + 127) / 255);
                pixels[offset + 3] = a;

                if (a == 0)
                {
                    int maskByteIndex = (py * maskStride) + (px >> 3);
                    maskBytes[maskByteIndex] |= (byte)(0x80 >> (px & 7));
                }
            }
        }

        nint hMaskBitmap = 0;
        try
        {
            fixed (byte* maskPtr = maskBytes)
            {
                hMaskBitmap = CreateBitmap(size, size, 1u, 1u, maskPtr);
            }

            if (hMaskBitmap == 0)
            {
                return 0;
            }

            ICONINFO iconInfo = new()
            {
                FIcon = 1,
                XHotspot = 0,
                YHotspot = 0,
                HbmMask = hMaskBitmap,
                HbmColor = hColorBitmap,
            };

            return CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (hMaskBitmap != 0)
            {
                DeleteObject(hMaskBitmap);
            }

            DeleteObject(hColorBitmap);
        }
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
        _taskbarCreatedMessage = Win32Native.RegisterWindowMessageW("TaskbarCreated");
        if (_enableAutomationMessages)
        {
            _triggerLeftClickMessage = Win32Native.RegisterWindowMessageW(TriggerLeftClickMessageName);
            _triggerRightClickMessage = Win32Native.RegisterWindowMessageW(TriggerRightClickMessageName);
            _triggerDoubleClickMessage = Win32Native.RegisterWindowMessageW(TriggerDoubleClickMessageName);
        }

        int iconSize = GetRecommendedTrayIconSizePx();
        _darkTaskbarIcon = CreateWaveformIcon(iconSize, lightTaskbar: false);
        _lightTaskbarIcon = CreateWaveformIcon(iconSize, lightTaskbar: true);
        _isLightTaskbar = IsLightTaskbar();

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
            CleanupIcons();
            _readyEvent.Set();
            return;
        }

        // Must be a hidden top-level window (NOT HWND_MESSAGE) so TaskbarCreated and
        // WM_SETTINGCHANGE broadcasts are delivered by Windows.
        nint hwnd = Win32Native.CreateWindowExW(
            Win32Native.WS_EX_TOOLWINDOW | Win32Native.WS_EX_NOACTIVATE,
            _windowClassName,
            "VoiceMoreTrayHost",
            Win32Native.WS_POPUP,
            0, 0, 0, 0,
            0,
            0,
            _hInstance,
            0);

        if (hwnd == 0)
        {
            Win32Native.UnregisterClassW(_windowClassName, _hInstance);
            CleanupIcons();
            _readyEvent.Set();
            return;
        }

        Volatile.Write(ref _hwnd, hwnd);

        if (_taskbarCreatedMessage != 0)
        {
            Win32Native.CHANGEFILTERSTRUCT filter = new()
            {
                CbSize = (uint)Marshal.SizeOf<Win32Native.CHANGEFILTERSTRUCT>(),
            };
            Win32Native.ChangeWindowMessageFilterEx(hwnd, _taskbarCreatedMessage, Win32Native.MSGFLT_ALLOW, ref filter);
        }

        if (_registerWithShell)
        {
            AddTrayIcon(hwnd);
        }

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
            RemoveTrayIcon(hwnd);
            if (Win32Native.IsWindow(hwnd))
            {
                Win32Native.DestroyWindow(hwnd);
            }

            Volatile.Write(ref _hwnd, 0);
            Win32Native.UnregisterClassW(_windowClassName, _hInstance);
            CleanupIcons();
        }
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == TrayCallbackMessage)
        {
            HandleTrayCallback(lParam);
            return 0;
        }

        if (msg == UpdateTooltipMessage)
        {
            ModifyTrayTooltip(hwnd);
            return 0;
        }

        if (msg == RefreshThemeMessage)
        {
            UpdateThemeIconIfChanged(hwnd, force: true);
            return 0;
        }

        if (_enableAutomationMessages)
        {
            if (_triggerLeftClickMessage != 0 && msg == _triggerLeftClickMessage)
            {
                InvokeSafe(LeftClick);
                return 0;
            }

            if (_triggerRightClickMessage != 0 && msg == _triggerRightClickMessage)
            {
                InvokeSafe(RightClick);
                return 0;
            }

            if (_triggerDoubleClickMessage != 0 && msg == _triggerDoubleClickMessage)
            {
                InvokeSafe(DoubleClick);
                return 0;
            }
        }

        if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            if (_registerWithShell)
            {
                Volatile.Write(ref _isIconRegistered, false);
                AddTrayIcon(hwnd);
            }

            return 0;
        }

        if (msg == Win32Native.WM_SETTINGCHANGE)
        {
            if (IsThemeSettingChange(lParam))
            {
                UpdateThemeIconIfChanged(hwnd, force: false);
            }

            return 0;
        }

        if (msg == Win32Native.WM_DPICHANGED)
        {
            RebuildIconsForCurrentDpi(hwnd);
            return 0;
        }

        if (msg == Win32Native.WM_CLOSE)
        {
            RemoveTrayIcon(hwnd);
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

    private void HandleTrayCallback(nint lParam)
    {
        uint ev = unchecked((uint)(lParam.ToInt64() & 0xFFFFL));
        if (_isVersion4)
        {
            switch (ev)
            {
                case Win32Native.NIN_SELECT:
                case Win32Native.NIN_KEYSELECT:
                    InvokeSafe(LeftClick);
                    break;
                case Win32Native.WM_LBUTTONDBLCLK:
                    InvokeSafe(DoubleClick);
                    break;
                case Win32Native.WM_CONTEXTMENU:
                    InvokeSafe(RightClick);
                    break;
            }
        }
        else
        {
            switch (ev)
            {
                case Win32Native.WM_LBUTTONUP:
                    InvokeSafe(LeftClick);
                    break;
                case Win32Native.WM_LBUTTONDBLCLK:
                    InvokeSafe(DoubleClick);
                    break;
                case Win32Native.WM_RBUTTONUP:
                    InvokeSafe(RightClick);
                    break;
            }
        }
    }

    private void AddTrayIcon(nint hwnd)
    {
        Win32Native.NOTIFYICONDATAW nid = CreateBaseNotifyIconData(hwnd);
        nid.UFlags = Win32Native.NIF_MESSAGE | Win32Native.NIF_ICON | Win32Native.NIF_TIP | Win32Native.NIF_SHOWTIP;
        nid.UCallbackMessage = TrayCallbackMessage;
        nid.HIcon = GetActiveIconHandle();
        nid.SetTip(GetTooltipSnapshot());

        if (!Win32Native.Shell_NotifyIconW(Win32Native.NIM_ADD, ref nid))
        {
            Volatile.Write(ref _isIconRegistered, false);
            return;
        }

        Volatile.Write(ref _isIconRegistered, true);

        Win32Native.NOTIFYICONDATAW ver = CreateBaseNotifyIconData(hwnd);
        ver.UTimeoutOrVersion = Win32Native.NOTIFYICON_VERSION_4;
        _isVersion4 = Win32Native.Shell_NotifyIconW(Win32Native.NIM_SETVERSION, ref ver);
    }

    private void ModifyTrayTooltip(nint hwnd)
    {
        if (!_registerWithShell || !Volatile.Read(ref _isIconRegistered))
        {
            return;
        }

        Win32Native.NOTIFYICONDATAW nid = CreateBaseNotifyIconData(hwnd);
        nid.UFlags = Win32Native.NIF_TIP | Win32Native.NIF_SHOWTIP;
        nid.SetTip(GetTooltipSnapshot());
        Win32Native.Shell_NotifyIconW(Win32Native.NIM_MODIFY, ref nid);
    }

    private void UpdateThemeIconIfChanged(nint hwnd, bool force)
    {
        bool newLight = IsLightTaskbar();
        bool changed = newLight != Volatile.Read(ref _isLightTaskbar);
        Volatile.Write(ref _isLightTaskbar, newLight);

        if ((!changed && !force) || !_registerWithShell || !Volatile.Read(ref _isIconRegistered))
        {
            return;
        }

        Win32Native.NOTIFYICONDATAW nid = CreateBaseNotifyIconData(hwnd);
        nid.UFlags = Win32Native.NIF_ICON | Win32Native.NIF_SHOWTIP;
        nid.HIcon = GetActiveIconHandle();
        Win32Native.Shell_NotifyIconW(Win32Native.NIM_MODIFY, ref nid);
    }

    private void RebuildIconsForCurrentDpi(nint hwnd)
    {
        int iconSize = GetRecommendedTrayIconSizePx();
        nint newDark = CreateWaveformIcon(iconSize, lightTaskbar: false);
        nint newLight = CreateWaveformIcon(iconSize, lightTaskbar: true);
        if (newDark == 0 || newLight == 0)
        {
            if (newDark != 0) Win32Native.DestroyIcon(newDark);
            if (newLight != 0) Win32Native.DestroyIcon(newLight);
            return;
        }

        nint oldDark = _darkTaskbarIcon;
        nint oldLight = _lightTaskbarIcon;
        _darkTaskbarIcon = newDark;
        _lightTaskbarIcon = newLight;

        UpdateThemeIconIfChanged(hwnd, force: true);

        if (oldDark != 0) Win32Native.DestroyIcon(oldDark);
        if (oldLight != 0) Win32Native.DestroyIcon(oldLight);
    }

    private void RemoveTrayIcon(nint hwnd)
    {
        if (!Volatile.Read(ref _isIconRegistered))
        {
            return;
        }

        Win32Native.NOTIFYICONDATAW nid = CreateBaseNotifyIconData(hwnd);
        Win32Native.Shell_NotifyIconW(Win32Native.NIM_DELETE, ref nid);
        Volatile.Write(ref _isIconRegistered, false);
    }

    private void CleanupIcons()
    {
        if (_darkTaskbarIcon != 0)
        {
            Win32Native.DestroyIcon(_darkTaskbarIcon);
            _darkTaskbarIcon = 0;
        }

        if (_lightTaskbarIcon != 0)
        {
            Win32Native.DestroyIcon(_lightTaskbarIcon);
            _lightTaskbarIcon = 0;
        }
    }

    private nint GetActiveIconHandle() =>
        Volatile.Read(ref _isLightTaskbar) ? _lightTaskbarIcon : _darkTaskbarIcon;

    private string GetTooltipSnapshot()
    {
        lock (_stateLock)
        {
            return _tooltip;
        }
    }

    private static Win32Native.NOTIFYICONDATAW CreateBaseNotifyIconData(nint hwnd) => new()
    {
        CbSize = (uint)Marshal.SizeOf<Win32Native.NOTIFYICONDATAW>(),
        HWnd = hwnd,
        UID = TrayIconId,
    };

    private static bool IsThemeSettingChange(nint lParam)
    {
        if (lParam == 0)
        {
            return true;
        }

        string? section = Marshal.PtrToStringUni(lParam);
        return string.IsNullOrEmpty(section)
            || string.Equals(section, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase)
            || string.Equals(section, "AppsUseLightTheme", StringComparison.OrdinalIgnoreCase)
            || string.Equals(section, "SystemUsesLightTheme", StringComparison.OrdinalIgnoreCase);
    }

    private static float SampleWaveformCoverage(float sx, float sy, float viewUnitsPerPixel)
    {
        float maxCoverage = 0.0f;
        for (int i = 0; i < WaveformBars.Length; i++)
        {
            (float bx, float by0, float by1) = WaveformBars[i];
            float clampedY = Math.Clamp(sy, by0, by1);
            float dx = sx - bx;
            float dy = sy - clampedY;
            float signedDistance = MathF.Sqrt((dx * dx) + (dy * dy)) - WaveformStrokeRadius;
            float coverage = Math.Clamp(0.5f - (signedDistance / viewUnitsPerPixel), 0.0f, 1.0f);
            if (coverage > maxCoverage)
            {
                maxCoverage = coverage;
            }
        }

        return maxCoverage;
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
            // Keep message loop alive if a UI subscriber throws.
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CIEXYZ
    {
        public int CiexyzX;
        public int CiexyzY;
        public int CiexyzZ;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CIEXYZTRIPLE
    {
        public CIEXYZ CiexyzRed;
        public CIEXYZ CiexyzGreen;
        public CIEXYZ CiexyzBlue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint BV5Size;
        public int BV5Width;
        public int BV5Height;
        public ushort BV5Planes;
        public ushort BV5BitCount;
        public uint BV5Compression;
        public uint BV5SizeImage;
        public int BV5XPelsPerMeter;
        public int BV5YPelsPerMeter;
        public uint BV5ClrUsed;
        public uint BV5ClrImportant;
        public uint BV5RedMask;
        public uint BV5GreenMask;
        public uint BV5BlueMask;
        public uint BV5AlphaMask;
        public uint BV5CSType;
        public CIEXYZTRIPLE BV5Endpoints;
        public uint BV5GammaRed;
        public uint BV5GammaGreen;
        public uint BV5GammaBlue;
        public uint BV5Intent;
        public uint BV5ProfileData;
        public uint BV5ProfileSize;
        public uint BV5Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int FIcon;
        public uint XHotspot;
        public uint YHotspot;
        public nint HbmMask;
        public nint HbmColor;
    }

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint CreateIconIndirect(ref ICONINFO piconinfo);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateDIBSection(
        nint hdc,
        ref BITMAPV5HEADER pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static unsafe partial nint CreateBitmap(
        int nWidth,
        int nHeight,
        uint nPlanes,
        uint nBitCount,
        void* lpBits);

    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint ho);
}
