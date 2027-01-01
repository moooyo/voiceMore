using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using VoiceMore.App.Services;
using VoiceMore.Core.Models;
using VoiceMore.Core.Workflow;
using VoiceMore.Platform.Interop;

namespace VoiceMore.App.VoiceBar;

/// <summary>
/// Pure Win32 <c>WS_POPUP</c> layered (<c>WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST</c>)
/// Direct2D/DirectWrite VoiceBar overlay window implementing <see cref="IVoiceBarHost"/>.
/// Renders without WinUI window transparency quirks, never steals foreground focus, locks to the
/// recording monitor 12 epx above the taskbar, supports hover-pause and non-activating button clicks,
/// handles per-monitor DPI and High Contrast changes, and announces transitions via UI Automation.
/// </summary>
public sealed unsafe class VoiceBarWindow : IVoiceBarHost
{
    private const string WindowClassName = "VoiceMore_Direct2D_VoiceBar_Window";
    private const nuint AnimationTimerId = 0x5642_0001u;
    private const uint AnimationFrameIntervalMs = 33u; // ~30 fps while animating; 0% CPU when static/hidden
    private const float TaskbarBottomMarginDip = 12.0f;

    private const uint WM_NCHITTEST = 0x0084u;
    private const uint WM_SETCURSOR = 0x0020u;
    private const uint WM_MOUSEACTIVATE = 0x0021u;
    private const uint WM_MOUSELEAVE = 0x02A3u;
    private const uint WM_GETOBJECT = 0x003Du;

    private const nint MA_NOACTIVATE = 3;
    private const nint HTTRANSPARENT = -1;
    private const nint HTCLIENT = 1;

    private const uint ULW_ALPHA = 0x00000002u;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint DIB_RGB_COLORS = 0u;
    private const uint BI_RGB = 0u;
    private const uint TME_LEAVE = 0x00000002u;
    private const uint MDT_EFFECTIVE_DPI = 0u;

    private static readonly nint IDC_ARROW = 32512;
    private static readonly nint IDC_HAND = 32649;

    // UIA NotificationKind & NotificationProcessing constants
    private const int NotificationKind_Other = 4;
    private const int NotificationProcessing_ImportantMostRecent = 3;

    private static readonly object ClassRegistrationLock = new();
    private static bool _classRegistered;
    private static readonly Dictionary<nint, VoiceBarWindow> ActiveInstances = [];
    private static readonly Win32Native.WndProcDelegate StaticWndProcDelegate = StaticWndProc;

    private readonly DictationPipelineCoordinator? _coordinator;
    private readonly Func<bool>? _isOnboardingOpen;
    private readonly VoiceBarRenderer _renderer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private nint _hwnd;
    private ElementTheme _requestedTheme = ElementTheme.Default;
    private VoiceBarThemeColors _themeColors;
    private VoiceBarState _state = VoiceBarState.Hidden;
    private VoiceBarRenderResult? _lastRender;

    private bool _isVisible;
    private bool _isHovered;
    private bool _trackingMouseLeave;
    private VoiceBarHitTarget _hoveredTarget = VoiceBarHitTarget.None;
    private float _previewScrollOffsetDip;

    // Monitor & DPI state
    private nint _lockedMonitor;
    private float _dpiScale = 1.0f;

    // Animation state
    private bool _timerRunning;
    private double _appearStartSec = -10.0;
    private double _doneFadeStartSec = -10.0;
    private double _languageFlashStartSec = -10.0;
    private string? _lastLanguageBadge;
    private string? _lastAnnouncement;
    private bool _isClickThroughExStyle;

    private bool _disposed;

    public event Action<VoiceBarHitTarget, VoiceBarState>? ActionInvoked;
    public event Action<bool>? HoveredChanged;

    public VoiceBarWindow(
        DictationPipelineCoordinator? coordinator = null,
        Func<bool>? isOnboardingOpen = null)
    {
        _coordinator = coordinator;
        _isOnboardingOpen = isOnboardingOpen;
        _renderer = new VoiceBarRenderer();
        _themeColors = VoiceBarThemeColors.Resolve(_requestedTheme);
    }

    public bool IsVisible => _isVisible && !_disposed;
    public nint WindowHandle => _hwnd;
    public VoiceBarRenderer Renderer => _renderer;
    public VoiceBarState CurrentState => _state;

    public void ApplyTheme(ElementTheme theme)
    {
        if (_disposed)
        {
            return;
        }

        _requestedTheme = theme;
        _themeColors = VoiceBarThemeColors.Resolve(theme);
        if (_isVisible)
        {
            RenderAndPresent();
        }
    }

    public void UpdateState(VoiceBarState state)
    {
        if (_disposed)
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(state);

        if (state.Kind == VoiceBarStateKind.Hidden)
        {
            Hide();
            return;
        }

        EnsureWindowCreated();

        double now = _clock.Elapsed.TotalSeconds;
        VoiceBarState previous = _state;
        bool wasVisible = _isVisible;
        _state = state;

        // Lock monitor when recording starts; release lock once not recording/processing.
        if (IsRecordingKind(state.Kind))
        {
            if (_lockedMonitor == 0)
            {
                _lockedMonitor = ResolveMouseMonitor();
            }
        }
        else if (!IsProcessingKind(state.Kind))
        {
            _lockedMonitor = 0;
        }

        // Reset scroll when entering or changing Selection-Edit preview text
        if (state.Kind != VoiceBarStateKind.SelectionEditPreview
            || !string.Equals(previous.SelectionEditResult, state.SelectionEditResult, StringComparison.Ordinal))
        {
            _previewScrollOffsetDip = 0f;
        }

        // Detect language badge switch -> trigger 1.2 s white flash
        if ((state.Mode == DictationMode.Translation || state.Kind == VoiceBarStateKind.TranslationRecording)
            && !string.IsNullOrEmpty(state.TargetLanguageBadge))
        {
            if (!string.Equals(_lastLanguageBadge, state.TargetLanguageBadge, StringComparison.Ordinal))
            {
                bool hadPriorBadge = _lastLanguageBadge is not null
                    && (previous.Mode == DictationMode.Translation || previous.Kind == VoiceBarStateKind.TranslationRecording);
                _lastLanguageBadge = state.TargetLanguageBadge;
                if (hadPriorBadge)
                {
                    _languageFlashStartSec = now;
                }
            }
        }
        else if (state.Kind != VoiceBarStateKind.Processing)
        {
            _lastLanguageBadge = null;
        }

        if (!wasVisible)
        {
            _appearStartSec = now;
            _doneFadeStartSec = -10.0;
            _hoveredTarget = VoiceBarHitTarget.None;
            _isHovered = false;
        }

        if (state.Kind == VoiceBarStateKind.Done && previous.Kind != VoiceBarStateKind.Done)
        {
            _doneFadeStartSec = now;
        }
        else if (state.Kind != VoiceBarStateKind.Done)
        {
            _doneFadeStartSec = -10.0;
        }

        // Refresh High Contrast & system theme in case OS changed while hidden
        _themeColors = VoiceBarThemeColors.Resolve(_requestedTheme);

        _isVisible = true;
        RenderAndPresent();

        if (!wasVisible && _hwnd != 0)
        {
            Win32Native.ShowWindow(_hwnd, Win32Native.SW_SHOWNOACTIVATE);
            Win32Native.SetWindowPos(
                _hwnd,
                Win32Native.HWND_TOPMOST,
                0,
                0,
                0,
                0,
                Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOMOVE | Win32Native.SWP_NOSIZE | Win32Native.SWP_SHOWWINDOW);
        }

        UpdateAnimationTimerState(now);
        RaiseUiaAnnouncementIfChanged(state);
    }

    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        StopAnimationTimer();

        if (_isHovered)
        {
            _isHovered = false;
            _coordinator?.SetVoiceBarHovered(false);
            HoveredChanged?.Invoke(false);
        }

        _isVisible = false;
        _trackingMouseLeave = false;
        _hoveredTarget = VoiceBarHitTarget.None;
        _lockedMonitor = 0;
        _previewScrollOffsetDip = 0f;
        _lastLanguageBadge = null;
        _lastAnnouncement = null;
        _state = VoiceBarState.Hidden;

        if (_hwnd != 0)
        {
            Win32Native.ShowWindow(_hwnd, Win32Native.SW_HIDE);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopAnimationTimer();

        nint hwnd = _hwnd;
        _hwnd = 0;
        if (hwnd != 0)
        {
            lock (ClassRegistrationLock)
            {
                ActiveInstances.Remove(hwnd);
            }

            Win32Native.DestroyWindow(hwnd);
        }

        _renderer.Dispose();
    }

    #region Win32 Window Creation & Message Loop

    private void EnsureWindowCreated()
    {
        if (_hwnd != 0)
        {
            return;
        }

        nint hInstance = Win32Native.GetModuleHandleW(null);
        lock (ClassRegistrationLock)
        {
            if (!_classRegistered)
            {
                Win32Native.WNDCLASSEXW wc = new()
                {
                    CbSize = (uint)Marshal.SizeOf<Win32Native.WNDCLASSEXW>(),
                    Style = 0,
                    LpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProcDelegate),
                    HInstance = hInstance,
                    HCursor = LoadCursorW(0, IDC_ARROW),
                    LpszClassName = WindowClassName,
                };

                ushort atom = Win32Native.RegisterClassExW(ref wc);
                if (atom == 0 && Marshal.GetLastWin32Error() != Win32Native.ERROR_CLASS_ALREADY_EXISTS)
                {
                    throw new InvalidOperationException($"RegisterClassExW failed for VoiceBar (error {Marshal.GetLastWin32Error()}).");
                }

                _classRegistered = true;
            }
        }

        const uint exStyle = Win32Native.WS_EX_LAYERED
            | Win32Native.WS_EX_NOACTIVATE
            | Win32Native.WS_EX_TOOLWINDOW
            | Win32Native.WS_EX_TOPMOST
            | Win32Native.WS_EX_TRANSPARENT;
        _isClickThroughExStyle = true;

        _hwnd = Win32Native.CreateWindowExW(
            exStyle,
            WindowClassName,
            "Voice More 语音条",
            Win32Native.WS_POPUP,
            0,
            0,
            1,
            1,
            0,
            0,
            hInstance,
            0);

        if (_hwnd == 0)
        {
            throw new InvalidOperationException($"CreateWindowExW failed for VoiceBar (error {Marshal.GetLastWin32Error()}).");
        }

        lock (ClassRegistrationLock)
        {
            ActiveInstances[_hwnd] = this;
        }

        uint dpi = Win32Native.GetDpiForWindow(_hwnd);
        _dpiScale = dpi > 0 ? dpi / 96.0f : 1.0f;
    }

    private static nint StaticWndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        VoiceBarWindow? instance;
        lock (ClassRegistrationLock)
        {
            ActiveInstances.TryGetValue(hWnd, out instance);
        }

        return instance is not null
            ? instance.HandleMessage(hWnd, msg, wParam, lParam)
            : Win32Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint HandleMessage(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                // Never steal foreground focus when the user clicks any VoiceBar button.
                return MA_NOACTIVATE;

            case WM_NCHITTEST:
                return HandleNcHitTest(hWnd, lParam);

            case WM_SETCURSOR:
            {
                nint cursor = LoadCursorW(0, _hoveredTarget != VoiceBarHitTarget.None ? IDC_HAND : IDC_ARROW);
                SetCursor(cursor);
                return 1;
            }

            case Win32Native.WM_MOUSEMOVE:
                HandleMouseMove(hWnd, lParam);
                return 0;

            case WM_MOUSELEAVE:
                HandleMouseLeave();
                return 0;

            case Win32Native.WM_LBUTTONUP:
                HandleLeftButtonUp(lParam);
                return 0;

            case Win32Native.WM_MOUSEWHEEL:
                HandleMouseWheel(wParam);
                return 0;

            case Win32Native.WM_TIMER:
                if (wParam == AnimationTimerId && _isVisible)
                {
                    double now = _clock.Elapsed.TotalSeconds;
                    RenderAndPresent();
                    UpdateAnimationTimerState(now);
                }

                return 0;

            case Win32Native.WM_DPICHANGED:
            {
                int newDpi = (int)((wParam >> 16) & 0xFFFF);
                if (newDpi > 0)
                {
                    _dpiScale = newDpi / 96.0f;
                    if (_isVisible)
                    {
                        RenderAndPresent();
                    }
                }

                return 0;
            }

            case Win32Native.WM_SETTINGCHANGE:
                _themeColors = VoiceBarThemeColors.Resolve(_requestedTheme);
                if (_isVisible)
                {
                    RenderAndPresent();
                }

                return 0;
        }

        return Win32Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private nint HandleNcHitTest(nint hWnd, nint lParam)
    {
        if (_lastRender is null
            || (_lastRender.HitRegions.Count == 0 && !_state.HoverPausesDismiss)
            || !Win32Native.GetWindowRect(hWnd, out Win32Native.RECT rect))
        {
            return HTTRANSPARENT;
        }

        int screenX = (short)(lParam & 0xFFFF);
        int screenY = (short)((lParam >> 16) & 0xFFFF);
        float dipX = (screenX - rect.Left) / _lastRender.DpiScale;
        float dipY = (screenY - rect.Top) / _lastRender.DpiScale;

        // Transparent drop-shadow gutter outside the visible pill/card stays click-through.
        return _lastRender.IsInsideCapsule(dipX, dipY) ? HTCLIENT : HTTRANSPARENT;
    }

    private void UpdateClickThroughExStyle(bool clickThrough)
    {
        if (_hwnd == 0 || _isClickThroughExStyle == clickThrough)
        {
            return;
        }

        nint current = Win32Native.GetWindowLongPtr(_hwnd, Win32Native.GWL_EXSTYLE);
        nint updated = clickThrough
            ? (current | (nint)Win32Native.WS_EX_TRANSPARENT)
            : (current & ~(nint)Win32Native.WS_EX_TRANSPARENT);
        Win32Native.SetWindowLongPtr(_hwnd, Win32Native.GWL_EXSTYLE, updated);
        _isClickThroughExStyle = clickThrough;
    }

    private void HandleMouseMove(nint hWnd, nint lParam)
    {
        if (!_trackingMouseLeave)
        {
            TRACKMOUSEEVENT tme = new()
            {
                CbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                DwFlags = TME_LEAVE,
                HwndTrack = hWnd,
                DwHoverTime = 0,
            };
            _trackingMouseLeave = TrackMouseEvent(ref tme);
        }

        if (!_isHovered)
        {
            _isHovered = true;
            _coordinator?.SetVoiceBarHovered(true);
            HoveredChanged?.Invoke(true);
        }

        if (_lastRender is null)
        {
            return;
        }

        int clientX = (short)(lParam & 0xFFFF);
        int clientY = (short)((lParam >> 16) & 0xFFFF);
        float dipX = clientX / _lastRender.DpiScale;
        float dipY = clientY / _lastRender.DpiScale;
        VoiceBarHitTarget hit = _lastRender.HitTest(dipX, dipY);

        if (hit != _hoveredTarget)
        {
            _hoveredTarget = hit;
            SetCursor(LoadCursorW(0, hit != VoiceBarHitTarget.None ? IDC_HAND : IDC_ARROW));
            RenderAndPresent();
        }
    }

    private void HandleMouseLeave()
    {
        _trackingMouseLeave = false;
        bool wasHovered = _isHovered;
        bool targetChanged = _hoveredTarget != VoiceBarHitTarget.None;

        _isHovered = false;
        _hoveredTarget = VoiceBarHitTarget.None;

        if (wasHovered)
        {
            _coordinator?.SetVoiceBarHovered(false);
            HoveredChanged?.Invoke(false);
        }

        if (targetChanged && _isVisible)
        {
            RenderAndPresent();
        }
    }

    private void HandleLeftButtonUp(nint lParam)
    {
        if (_lastRender is null)
        {
            return;
        }

        int clientX = (short)(lParam & 0xFFFF);
        int clientY = (short)((lParam >> 16) & 0xFFFF);
        float dipX = clientX / _lastRender.DpiScale;
        float dipY = clientY / _lastRender.DpiScale;
        VoiceBarHitTarget target = _lastRender.HitTest(dipX, dipY);
        if (target == VoiceBarHitTarget.None)
        {
            return;
        }

        VoiceBarState stateSnapshot = _state;
        ActionInvoked?.Invoke(target, stateSnapshot);

        if (_coordinator is null)
        {
            return;
        }

        switch (target)
        {
            case VoiceBarHitTarget.Cancel:
                _coordinator.CancelSelectionEditSession();
                break;

            case VoiceBarHitTarget.Continue:
                _ = _coordinator.StartSelectionFollowUpRecordingAsync();
                break;

            case VoiceBarHitTarget.Undo:
                _coordinator.UndoSelectionEditTurn();
                break;

            case VoiceBarHitTarget.Copy:
                _ = _coordinator.CopySelectionEditDraftAsync();
                break;

            case VoiceBarHitTarget.Replace:
                _ = _coordinator.ReplaceSelectionEditDraftAsync();
                break;

            case VoiceBarHitTarget.ActionButton:
                if (stateSnapshot.Kind == VoiceBarStateKind.KeptRaw)
                {
                    _coordinator.CopyKeptRawFinalText();
                }
                else
                {
                    bool onboardingOpen = _isOnboardingOpen?.Invoke() ?? false;
                    _coordinator.TriggerOpenSettingsFromVoiceBar(isOnboardingOpen: onboardingOpen);
                }

                break;
        }
    }

    private void HandleMouseWheel(nuint wParam)
    {
        if (_state.Kind != VoiceBarStateKind.SelectionEditPreview || _lastRender is null || _lastRender.MaxScrollOffsetDip <= 0.5f)
        {
            return;
        }

        short wheelDelta = (short)((wParam >> 16) & 0xFFFF);
        float nextOffset = Math.Clamp(
            _previewScrollOffsetDip - (wheelDelta / 120.0f) * 44.0f,
            0f,
            _lastRender.MaxScrollOffsetDip);

        if (MathF.Abs(nextOffset - _previewScrollOffsetDip) > 0.25f)
        {
            _previewScrollOffsetDip = nextOffset;
            RenderAndPresent();
        }
    }

    #endregion

    #region Direct2D Rendering, Positioning & UpdateLayeredWindow

    private void RenderAndPresent()
    {
        if (_hwnd == 0 || !_isVisible || _state.Kind == VoiceBarStateKind.Hidden)
        {
            return;
        }

        nint targetMonitor = _lockedMonitor != 0 ? _lockedMonitor : ResolveMouseMonitor();
        Win32Native.MONITORINFO mi = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.MONITORINFO>(),
        };

        if (!Win32Native.GetMonitorInfoW(targetMonitor, ref mi))
        {
            mi.RcWork = new Win32Native.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        }

        _dpiScale = ResolveMonitorDpiScale(targetMonitor);

        double now = _clock.Elapsed.TotalSeconds;
        bool animationsEnabled = VoiceBarThemeColors.AreClientAnimationsEnabled();
        (float contentScale, byte windowAlpha) = ComputeMotionValues(now, animationsEnabled);

        VoiceBarRenderResult rendered = _renderer.Render(
            state: _state,
            theme: _themeColors,
            dpiScale: _dpiScale,
            hoveredTarget: _hoveredTarget,
            animationTimeSeconds: animationsEnabled ? now : 0.0,
            languageFlashAgeSeconds: animationsEnabled ? (now - _languageFlashStartSec) : 99.0,
            scrollOffsetDip: _previewScrollOffsetDip,
            contentScale: contentScale,
            contentOpacity: 1.0f);

        _lastRender = rendered;
        _previewScrollOffsetDip = rendered.AppliedScrollOffsetDip;

        // Non-interactive states (Recording, Processing, Done, Copied, etc.) must be OS-level
        // click-through across processes via WS_EX_TRANSPARENT.
        bool isClickThrough = rendered.HitRegions.Count == 0 && !_state.HoverPausesDismiss;
        UpdateClickThroughExStyle(isClickThrough);

        // Horizontally center capsule on target monitor work area; bottom edge 12 epx above taskbar.
        int workCenterX = mi.RcWork.Left + (mi.RcWork.Width / 2);
        int capsuleCenterOffsetPx = (int)Math.Round((rendered.CapsuleLeftDip + rendered.CapsuleWidthDip * 0.5f) * _dpiScale);
        int x = workCenterX - capsuleCenterOffsetPx;

        int capsuleBottomOffsetPx = (int)Math.Round((rendered.CapsuleTopDip + rendered.CapsuleHeightDip) * _dpiScale);
        int bottomMarginPx = (int)Math.Round(TaskbarBottomMarginDip * _dpiScale);
        int y = (mi.RcWork.Bottom - bottomMarginPx) - capsuleBottomOffsetPx;

        // Clamp horizontally inside monitor work area if an unusually long bar exceeds edge
        int minX = mi.RcWork.Left - (int)Math.Round(rendered.CapsuleLeftDip * _dpiScale);
        int maxX = mi.RcWork.Right - (int)Math.Round((rendered.CapsuleLeftDip + rendered.CapsuleWidthDip) * _dpiScale);
        if (minX <= maxX)
        {
            x = Math.Clamp(x, minX, maxX);
        }

        PresentLayeredBitmap(_hwnd, rendered.BgraPixels, rendered.WidthPx, rendered.HeightPx, x, y, windowAlpha);
    }

    private (float Scale, byte WindowAlpha) ComputeMotionValues(double nowSec, bool animationsEnabled)
    {
        if (!animationsEnabled)
        {
            return _state.Kind == VoiceBarStateKind.Done ? (1.0f, (byte)0) : (1.0f, (byte)255);
        }

        // Done fade-out: 160 ms ease-in, scale 1.0 -> 0.92, opacity 1.0 -> 0.0
        if (_state.Kind == VoiceBarStateKind.Done && _doneFadeStartSec >= 0.0)
        {
            double elapsed = nowSec - _doneFadeStartSec;
            double p = Math.Clamp(elapsed / 0.16, 0.0, 1.0);
            double eased = p * p; // ease-in
            float scale = (float)(1.0 - 0.08 * eased);
            byte alpha = (byte)Math.Round((1.0 - eased) * 255.0);
            return (scale, alpha);
        }

        // Appear animation: 140 ms cubic-bezier(0.2, 0, 0, 1), scale 0.90 -> 1.00, opacity 0 -> 1
        double appearElapsed = nowSec - _appearStartSec;
        if (appearElapsed >= 0.0 && appearElapsed < 0.14)
        {
            double t = Math.Clamp(appearElapsed / 0.14, 0.0, 1.0);
            double eased = EaseDecelerate(t);
            float scale = (float)(0.90 + 0.10 * eased);
            byte alpha = (byte)Math.Clamp(Math.Round(eased * 255.0), 0, 255);
            return (scale, alpha);
        }

        return (1.0f, (byte)255);
    }

    private static double EaseDecelerate(double t)
    {
        // Smooth approximation of cubic-bezier(0.2, 0, 0, 1)
        double inv = 1.0 - t;
        return 1.0 - inv * inv * inv;
    }

    private void UpdateAnimationTimerState(double nowSec)
    {
        if (!_isVisible || _hwnd == 0)
        {
            StopAnimationTimer();
            return;
        }

        bool animationsEnabled = VoiceBarThemeColors.AreClientAnimationsEnabled();
        bool needsAnim = IsRecordingKind(_state.Kind)
            || (animationsEnabled && IsProcessingKind(_state.Kind))
            || (animationsEnabled && _state.Kind == VoiceBarStateKind.Done && (nowSec - _doneFadeStartSec) < 0.18)
            || (animationsEnabled && (nowSec - _appearStartSec) < 0.16)
            || (animationsEnabled && (nowSec - _languageFlashStartSec) < 1.25);

        if (needsAnim && !_timerRunning)
        {
            Win32Native.SetTimer(_hwnd, AnimationTimerId, AnimationFrameIntervalMs, 0);
            _timerRunning = true;
        }
        else if (!needsAnim && _timerRunning)
        {
            StopAnimationTimer();
        }
    }

    private void StopAnimationTimer()
    {
        if (_timerRunning && _hwnd != 0)
        {
            Win32Native.KillTimer(_hwnd, AnimationTimerId);
        }

        _timerRunning = false;
    }

    private static void PresentLayeredBitmap(
        nint hwnd,
        byte[] bgraPixels,
        int widthPx,
        int heightPx,
        int screenX,
        int screenY,
        byte masterAlpha)
    {
        nint screenDc = GetDC(0);
        if (screenDc == 0)
        {
            return;
        }

        nint memDc = 0;
        nint hBitmap = 0;
        nint oldBitmap = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0)
            {
                return;
            }

            BITMAPINFOHEADER bmi = new()
            {
                BiSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                BiWidth = widthPx,
                BiHeight = -heightPx, // top-down DIB matching WIC PBGRA row order
                BiPlanes = 1,
                BiBitCount = 32,
                BiCompression = BI_RGB,
            };

            hBitmap = CreateDIBSection(memDc, ref bmi, DIB_RGB_COLORS, out nint bitsPtr, 0, 0);
            if (hBitmap == 0 || bitsPtr == 0)
            {
                return;
            }

            Marshal.Copy(bgraPixels, 0, bitsPtr, bgraPixels.Length);
            oldBitmap = SelectObject(memDc, hBitmap);

            Win32Native.POINT dstPt = new() { X = screenX, Y = screenY };
            Win32Native.SIZE size = new() { Cx = widthPx, Cy = heightPx };
            Win32Native.POINT srcPt = new() { X = 0, Y = 0 };
            BLENDFUNCTION blend = new()
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = masterAlpha,
                AlphaFormat = AC_SRC_ALPHA,
            };

            UpdateLayeredWindow(hwnd, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != 0 && memDc != 0)
            {
                SelectObject(memDc, oldBitmap);
            }

            if (hBitmap != 0)
            {
                DeleteObject(hBitmap);
            }

            if (memDc != 0)
            {
                DeleteDC(memDc);
            }

            ReleaseDC(0, screenDc);
        }
    }

    private static nint ResolveMouseMonitor()
    {
        if (Win32Native.GetCursorPos(out Win32Native.POINT pt))
        {
            nint mon = Win32Native.MonitorFromPoint(pt, Win32Native.MONITOR_DEFAULTTONEAREST);
            if (mon != 0)
            {
                return mon;
            }
        }

        return Win32Native.MonitorFromPoint(new Win32Native.POINT { X = 0, Y = 0 }, Win32Native.MONITOR_DEFAULTTOPRIMARY);
    }

    private float ResolveMonitorDpiScale(nint hMonitor)
    {
        try
        {
            if (hMonitor != 0 && GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 96)
            {
                return dpiX / 96.0f;
            }
        }
        catch
        {
            // Fallback to window DPI below.
        }

        uint winDpi = _hwnd != 0 ? Win32Native.GetDpiForWindow(_hwnd) : Win32Native.GetDpiForSystem();
        return winDpi > 0 ? winDpi / 96.0f : 1.0f;
    }

    private static bool IsRecordingKind(VoiceBarStateKind kind) => kind is
        VoiceBarStateKind.Recording
        or VoiceBarStateKind.LockedRecording
        or VoiceBarStateKind.WhisperRecording
        or VoiceBarStateKind.TranslationRecording
        or VoiceBarStateKind.FallbackDraftRecording
        or VoiceBarStateKind.SelectionEditRecording;

    private static bool IsProcessingKind(VoiceBarStateKind kind) => kind is
        VoiceBarStateKind.Processing
        or VoiceBarStateKind.PreparingModels
        or VoiceBarStateKind.ModelsDownloading;

    #endregion

    #region UI Automation Screen Reader Notifications

    private void RaiseUiaAnnouncementIfChanged(VoiceBarState state)
    {
        if (_hwnd == 0)
        {
            return;
        }

        string? announcement = BuildAnnouncementText(state);
        if (string.IsNullOrWhiteSpace(announcement)
            || string.Equals(announcement, _lastAnnouncement, StringComparison.Ordinal))
        {
            return;
        }

        _lastAnnouncement = announcement;
        nint provider = 0;
        nint displayBstr = 0;
        nint activityBstr = 0;
        try
        {
            if (UiaHostProviderFromHwnd(_hwnd, out provider) == 0 && provider != 0)
            {
                displayBstr = Marshal.StringToBSTR(announcement);
                activityBstr = Marshal.StringToBSTR("VoiceMore.VoiceBar.State");
                _ = UiaRaiseNotificationEvent(
                    provider,
                    NotificationKind_Other,
                    NotificationProcessing_ImportantMostRecent,
                    displayBstr,
                    activityBstr);
            }
        }
        catch
        {
            // UIA notifications are best-effort; never interrupt dictation on accessibility host issues.
        }
        finally
        {
            if (displayBstr != 0) Marshal.FreeBSTR(displayBstr);
            if (activityBstr != 0) Marshal.FreeBSTR(activityBstr);
            VoiceBarD2DInterop.SafeRelease(ref provider);
        }
    }

    private static string? BuildAnnouncementText(VoiceBarState state) => state.Kind switch
    {
        VoiceBarStateKind.Recording => "正在录音",
        VoiceBarStateKind.LockedRecording => "已锁定，正在录音",
        VoiceBarStateKind.WhisperRecording => "轻声模式，正在录音",
        VoiceBarStateKind.TranslationRecording => $"正在翻译录音，目标语言 {state.TargetLanguageBadge ?? "EN"}",
        VoiceBarStateKind.FallbackDraftRecording => "正在录音",
        VoiceBarStateKind.SelectionEditRecording => "改写，正在录音",
        VoiceBarStateKind.Copied
            or VoiceBarStateKind.AdminWindowCopied
            or VoiceBarStateKind.KeptRaw
            or VoiceBarStateKind.PreparingModels
            or VoiceBarStateKind.ModelsDownloading
            or VoiceBarStateKind.ErrorNoMicPermission
            or VoiceBarStateKind.ErrorNoModels
            or VoiceBarStateKind.ErrorDownloadIncomplete
            or VoiceBarStateKind.ErrorServerUnreachable => state.StatusText,
        VoiceBarStateKind.SelectionEditPreview => string.IsNullOrWhiteSpace(state.SelectionEditResult)
            ? "改写结果已就绪"
            : $"改写结果：{state.SelectionEditResult}",
        _ => null,
    };

    #endregion

    #region Native GDI / User32 / Shcore / UIA P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint CbSize;
        public uint DwFlags;
        public nint HwndTrack;
        public uint DwHoverTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateCompatibleDC(nint hDC);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(
        nint hdc,
        ref BITMAPINFOHEADER pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        nint hWnd,
        nint hdcDst,
        ref Win32Native.POINT pptDst,
        ref Win32Native.SIZE psize,
        nint hdcSrc,
        ref Win32Native.POINT pptSrc,
        uint crKey,
        ref BLENDFUNCTION pblend,
        uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    private static extern nint LoadCursorW(nint hInstance, nint lpCursorName);

    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint hCursor);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, uint dpiType, out uint dpiX, out uint dpiY);

    [DllImport("UIAutomationCore.dll")]
    private static extern int UiaHostProviderFromHwnd(nint hwnd, out nint ppProvider);

    [DllImport("UIAutomationCore.dll")]
    private static extern int UiaRaiseNotificationEvent(
        nint provider,
        int notificationKind,
        int notificationProcessing,
        nint displayStringBstr,
        nint activityIdBstr);

    #endregion
}
