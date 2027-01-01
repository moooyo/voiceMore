using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VoiceMore.App.Services;
using VoiceMore.App.ViewModels;
using VoiceMore.Platform.Interop;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace VoiceMore.App.Views;

/// <summary>
/// Borderless 200px Acrylic context menu shown on right-clicking the Voice More system tray icon,
/// implementing <see cref="ITrayContextMenuHost"/> with keyboard Up/Down/Home/End/Enter/Esc navigation.
/// </summary>
public sealed partial class TrayContextMenuWindow : Window, ITrayContextMenuHost
{
    public const int MenuWidthDip = 200;
    private const int AnchorGapDip = 8;

    private const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33u;
    private const int DWMWCP_ROUND = 2;

    private readonly AppViewModel _viewModel;
    private readonly Action? _onBeforeShow;
    private readonly nint _hwnd;
    private readonly Button[] _menuItems;

    private bool _isOpen;
    private bool _allowClose;
    private bool _suppressDeactivateHide;
    private bool _disposed;

    public bool IsOpen => _isOpen && !_disposed;
    public nint WindowHandle => _hwnd;
    public FrameworkElement VisualRoot => RootGrid;
    public int MenuItemCount => _menuItems.Length;

    public int MeasurePreferredHeightDip()
    {
        RootGrid.Measure(new Windows.Foundation.Size(MenuWidthDip, double.PositiveInfinity));
        return (int)Math.Ceiling(Math.Max(148.0, RootGrid.DesiredSize.Height));
    }

    public TrayContextMenuWindow(AppViewModel viewModel, Action? onBeforeShow = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        _onBeforeShow = onBeforeShow;

        InitializeComponent();

        SystemBackdrop = new DesktopAcrylicBackdrop();
        _hwnd = WindowNative.GetWindowHandle(this);
        _menuItems = [OpenAppItem, SettingsItem, OnboardingItem, QuitItem];

        ConfigureBorderlessChrome();

        Activated += OnWindowActivated;
        AppWindow.Closing += OnAppWindowClosing;
    }

    public void Show(Win32Native.RECT? anchorRect = null)
    {
        if (_disposed || App.Current.LaunchOptions.IsUiWalkthrough)
        {
            return;
        }

        _onBeforeShow?.Invoke();
        ResizeAndPosition(anchorRect);

        _isOpen = true;
        AppWindow.Show();
        Activate();
        Win32Native.SetForegroundWindow(_hwnd);
        OpenAppItem.Focus(FocusState.Keyboard);
    }

    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        _isOpen = false;
        AppWindow.Hide();
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
    }

    public void SetSuppressDeactivateHide(bool suppress)
    {
        _suppressDeactivateHide = suppress;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AppWindow.Closing -= OnAppWindowClosing;

        _allowClose = true;
        try
        {
            Close();
        }
        catch
        {
            // Ignore close errors during shutdown.
        }
    }

    private void ConfigureBorderlessChrome()
    {
        AppWindow.IsShownInSwitchers = false;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(hasBorder: false, hasTitleBar: false);
            presenter.IsResizable = false;
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsAlwaysOnTop = true;
        }

        int cornerPref = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
    }

    private void ResizeAndPosition(Win32Native.RECT? anchorRect)
    {
        RootGrid.Measure(new Windows.Foundation.Size(MenuWidthDip, double.PositiveInfinity));
        double desiredHeightDip = Math.Ceiling(Math.Max(148.0, RootGrid.DesiredSize.Height));

        Win32Native.POINT anchorPoint;
        if (anchorRect is { } r && (r.Width > 0 || r.Height > 0))
        {
            anchorPoint = new Win32Native.POINT { X = r.Left, Y = r.Top };
        }
        else if (!Win32Native.GetCursorPos(out anchorPoint))
        {
            anchorPoint = new Win32Native.POINT { X = 1600, Y = 1000 };
        }

        nint hMonitor = Win32Native.MonitorFromPoint(anchorPoint, Win32Native.MONITOR_DEFAULTTONEAREST);
        Win32Native.MONITORINFO mi = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>(),
        };

        if (!Win32Native.GetMonitorInfoW(hMonitor, ref mi))
        {
            mi.RcWork = new Win32Native.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        }

        uint dpi = 0;
        if (hMonitor != 0
            && Win32Native.GetDpiForMonitor(hMonitor, Win32Native.MDT_EFFECTIVE_DPI, out uint monDpiX, out _) >= 0
            && monDpiX > 0)
        {
            dpi = monDpiX;
        }
        else
        {
            dpi = Win32Native.GetDpiForWindow(_hwnd);
        }

        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int widthPx = (int)Math.Round(MenuWidthDip * scale);
        int heightPx = (int)Math.Round(desiredHeightDip * scale);
        int gapPx = (int)Math.Round(AnchorGapDip * scale);

        // Prefer opening upward-left of the tray icon above the taskbar (matching TrayMenu.png).
        int x = anchorPoint.X - widthPx + (anchorRect is { } ar ? ar.Width : 0);
        int y = Math.Min(anchorPoint.Y, mi.RcWork.Bottom) - heightPx - gapPx;

        x = Math.Clamp(x, mi.RcWork.Left + gapPx, Math.Max(mi.RcWork.Left + gapPx, mi.RcWork.Right - widthPx - gapPx));
        y = Math.Clamp(y, mi.RcWork.Top + gapPx, Math.Max(mi.RcWork.Top + gapPx, mi.RcWork.Bottom - heightPx - gapPx));

        AppWindow.MoveAndResize(new RectInt32(x, y, widthPx, heightPx));
    }

    private void OnOpenAppClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _viewModel.RequestShowMainWindow();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _viewModel.RequestShowMainWindow();
        _viewModel.NavigateToSettings(SettingsPane.Home);
    }

    private void OnOnboardingClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _viewModel.RequestOpenOnboarding();
    }

    private void OnQuitClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _viewModel.RequestExitApplication();
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        int focused = Array.FindIndex(_menuItems, static b => b.FocusState != FocusState.Unfocused);
        switch (e.Key)
        {
            case VirtualKey.Down:
                _menuItems[(focused + 1) % _menuItems.Length].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Up:
                _menuItems[focused <= 0 ? _menuItems.Length - 1 : focused - 1].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Home:
                _menuItems[0].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.End:
                _menuItems[^1].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Escape:
                Hide();
                e.Handled = true;
                break;
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && _isOpen && !_suppressDeactivateHide)
        {
            Hide();
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowClose)
        {
            args.Cancel = true;
            Hide();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint dwAttribute, ref int pvAttribute, int cbAttribute);
}
