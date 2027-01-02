using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VoiceMore.App.Helpers;
using VoiceMore.App.Services;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace VoiceMore.App.Views;

/// <summary>
/// Borderless 360px Acrylic Windows 11 Quick-Settings-style tray popover window implementing <see cref="ITrayPanelHost"/>.
/// Houses the 3x2 Quick-Toggle tile grid, Hotkey &amp; Translation Language card with aligned language switcher,
/// 2-line Last Result card with 1.2s copy checkmark feedback, and 48px shared-status footer bar.
/// </summary>
public sealed partial class TrayPanelWindow : Window, ITrayPanelHost
{
    public const int PanelWidthDip = 360;
    private const int WorkAreaMarginDip = 12;
    private const long DeactivateClickDebounceMs = 80;

    // Official Fluent System Icons 20px regular checkmark path for 1.2s copy confirmation feedback.
    private const string Checkmark20RegularPath =
        "M 7.03 13.9 L 3.35 10.22 a 0.5 0.5 0 0 0 -0.7 0.7 l 4.03 4.04 a 0.5 0.5 0 0 0 0.7 0 l 9.97 -9.97 a 0.5 0.5 0 0 0 -0.7 -0.7 L 7.03 13.9 z";

    private const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33u;
    private const int DWMWCP_ROUND = 2;

    private readonly AppViewModel _viewModel;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _uiDispatcher;
    private readonly nint _hwnd;
    private readonly DispatcherQueueTimer _copyIconResetTimer;
    private readonly List<Button> _languageMenuButtons = [];

    private bool _isOpen;
    private bool _allowClose;
    private bool _disposed;
    private bool _isCopiedFeedbackActive;
    private bool _suppressDeactivateHide;
    private long _lastDeactivateHideTickMs;
    private string _currentLastResultFullText = string.Empty;

    public bool IsOpen => _isOpen && !_disposed;
    public nint WindowHandle => _hwnd;
    public FrameworkElement VisualRoot => RootGrid;
    public string LanguageTriggerText => LanguageTriggerLabel.Text;
    public string LastResultDisplay => LastResultText.Text;
    public bool IsCopyLastResultVisible => CopyLastResultButton.Visibility == Visibility.Visible;
    public bool IsLanguageMenuVisible => LanguageMenuOverlay.Visibility == Visibility.Visible;

    public int MeasurePreferredHeightDip()
    {
        SyncAllBindings();
        RootGrid.Measure(new Windows.Foundation.Size(PanelWidthDip, double.PositiveInfinity));
        int h = (int)Math.Ceiling(Math.Max(380.0, RootGrid.DesiredSize.Height));
        LanguageMenuBackdrop.Height = h;
        return h;
    }

    public void RefreshBindingsForWalkthrough() => SyncAllBindings();

    public void TriggerTileToggleForWalkthrough(int tileIndex)
    {
        switch (tileIndex)
        {
            case 0: OnTilePolishClick(TilePolishButton, new RoutedEventArgs()); break;
            case 1: OnTileLiveDraftClick(TileLiveDraftButton, new RoutedEventArgs()); break;
            case 2: OnTileSelectionEditClick(TileSelectionEditButton, new RoutedEventArgs()); break;
            case 3: OnTileWhisperClick(TileWhisperButton, new RoutedEventArgs()); break;
            case 4: OnTileIncognitoClick(TileIncognitoButton, new RoutedEventArgs()); break;
            case 5: OnTileSoundsClick(TileSoundsButton, new RoutedEventArgs()); break;
        }
    }

    public void TriggerCopyLastResultForWalkthrough() =>
        OnCopyLastResultClick(CopyLastResultButton, new RoutedEventArgs());

    public void ResetCopyFeedbackForWalkthrough()
    {
        _copyIconResetTimer.Stop();
        _isCopiedFeedbackActive = false;
        UpdateCopyButtonIcon();
    }

    public bool SelectLanguageMenuItemForWalkthrough(string languageCode)
    {
        if (LanguageMenuOverlay.Visibility != Visibility.Visible)
        {
            OpenLanguageMenu();
        }

        Button? match = _languageMenuButtons.FirstOrDefault(
            b => b.Tag is string code && string.Equals(code, languageCode, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            return false;
        }

        OnLanguageMenuItemClick(match, new RoutedEventArgs());
        return true;
    }

    public TrayPanelWindow(AppViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;

        InitializeComponent();

        SystemBackdrop = new DesktopAcrylicBackdrop();
        _uiDispatcher = DispatcherQueue;
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureBorderlessChrome();

        _copyIconResetTimer = DispatcherQueue.CreateTimer();
        _copyIconResetTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _copyIconResetTimer.IsRepeating = false;
        _copyIconResetTimer.Tick += (_, _) =>
        {
            _isCopiedFeedbackActive = false;
            UpdateCopyButtonIcon();
        };

        _viewModel.PropertyChanged += HandleViewModelPropertyChanged;
        RootGrid.ActualThemeChanged += (_, _) => SyncAllBindings();
        Activated += OnWindowActivated;
        AppWindow.Closing += OnAppWindowClosing;

        SyncAllBindings();
    }

    public void Toggle(Win32Native.RECT? anchorRect = null)
    {
        if (_disposed)
        {
            return;
        }

        if (_isOpen)
        {
            Hide();
            return;
        }

        // 80ms debounce so clicking the tray icon while the panel is open closes it cleanly
        // rather than immediately re-opening after OS focus deactivation.
        long elapsedMs = Environment.TickCount64 - _lastDeactivateHideTickMs;
        if (elapsedMs >= 0 && elapsedMs < DeactivateClickDebounceMs)
        {
            return;
        }

        Show(anchorRect);
    }

    public void Show(Win32Native.RECT? anchorRect = null)
    {
        if (_disposed || App.Current.LaunchOptions.IsUiWalkthrough)
        {
            return;
        }

        CloseLanguageMenu(restoreFocus: false);
        _viewModel.RefreshSystemStatus();
        SyncAllBindings();
        ResizeAndPosition(anchorRect);

        _isOpen = true;
        AppWindow.Show();
        Activate();
        Win32Native.SetForegroundWindow(_hwnd);
    }

    public void Hide()
    {
        if (_disposed)
        {
            return;
        }

        CloseLanguageMenu(restoreFocus: false);
        _isOpen = false;
        AppWindow.Hide();
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
        SyncAllBindings();
    }

    /// <summary>
    /// Opens or closes the aligned translation language switcher menu deterministically
    /// (used both by interactive clicks and off-screen walkthrough captures for <c>StateTrayLang</c>).
    /// </summary>
    public void SetLanguageMenuOpen(bool open)
    {
        if (open)
        {
            OpenLanguageMenu();
        }
        else
        {
            CloseLanguageMenu(restoreFocus: false);
        }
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
        _copyIconResetTimer.Stop();
        _viewModel.PropertyChanged -= HandleViewModelPropertyChanged;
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

    #region Window Chrome & Work-Area Positioning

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

        // Elevate language menu overlay slightly for authentic WinUI drop shadow.
        LanguageMenuBorder.Translation = new System.Numerics.Vector3(0, 0, 32);
    }

    private void ResizeAndPosition(Win32Native.RECT? anchorRect)
    {
        RootGrid.Measure(new Windows.Foundation.Size(PanelWidthDip, double.PositiveInfinity));
        double desiredHeightDip = Math.Ceiling(Math.Max(380.0, RootGrid.DesiredSize.Height));
        LanguageMenuBackdrop.Height = desiredHeightDip;

        nint hMonitor = ResolveTargetMonitor(anchorRect);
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

        int widthPx = (int)Math.Round(PanelWidthDip * scale);
        int heightPx = (int)Math.Round(desiredHeightDip * scale);
        int marginPx = (int)Math.Round(WorkAreaMarginDip * scale);

        // Spec §1.6 & §7: 12px from screen right edge and 12px above taskbar, clamped strictly to work area.
        int x = mi.RcWork.Right - marginPx - widthPx;
        int y = mi.RcWork.Bottom - marginPx - heightPx;

        x = Math.Clamp(x, mi.RcWork.Left + marginPx, Math.Max(mi.RcWork.Left + marginPx, mi.RcWork.Right - widthPx - marginPx));
        y = Math.Clamp(y, mi.RcWork.Top + marginPx, Math.Max(mi.RcWork.Top + marginPx, mi.RcWork.Bottom - heightPx - marginPx));

        AppWindow.MoveAndResize(new RectInt32(x, y, widthPx, heightPx));
    }

    private static nint ResolveTargetMonitor(Win32Native.RECT? anchorRect)
    {
        if (anchorRect is { } r && (r.Width > 0 || r.Height > 0))
        {
            Win32Native.POINT pt = new() { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2 };
            nint m = Win32Native.MonitorFromPoint(pt, Win32Native.MONITOR_DEFAULTTONEAREST);
            if (m != 0) return m;
        }

        if (Win32Native.GetCursorPos(out Win32Native.POINT cursor))
        {
            nint m = Win32Native.MonitorFromPoint(cursor, Win32Native.MONITOR_DEFAULTTONEAREST);
            if (m != 0) return m;
        }

        return Win32Native.MonitorFromPoint(new Win32Native.POINT { X = 0, Y = 0 }, Win32Native.MONITOR_DEFAULTTOPRIMARY);
    }

    #endregion

    #region Data Synchronization

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
            case nameof(AppViewModel.AppStatus):
            case nameof(AppViewModel.AllHistoryRecords):
                _uiDispatcher.TryEnqueue(SyncAllBindings);
                break;
        }
    }

    private void SyncAllBindings()
    {
        if (_disposed)
        {
            return;
        }

        AppSettings s = _viewModel.Settings;

        // Section 1: 6 Quick-Toggle Tiles
        SetTileState(TilePolishButton, TilePolishIcon, FluentIcons.Sparkle20Regular, s.EnableLLMRewrite);
        SetTileState(TileLiveDraftButton, TileLiveDraftIcon, FluentIcons.Textbox20Regular, s.EnableLiveCursorDraft);
        SetTileState(TileSelectionEditButton, TileSelectionEditIcon, FluentIcons.Highlight20Regular, s.EnableSelectionEdit);
        SetTileState(TileWhisperButton, TileWhisperIcon, FluentIcons.PersonVoice20Regular, s.EnableWhisperMode);
        SetTileState(TileIncognitoButton, TileIncognitoIcon, FluentIcons.EyeOff20Regular, s.IncognitoMode);
        SetTileState(TileSoundsButton, TileSoundsIcon, FluentIcons.Speaker220Regular, s.EnableInteractionSounds);

        // Section 2: Hotkey & Translation Language Card
        IReadOnlyList<string> dictParts = s.DictationShortcuts.Count > 0
            ? s.DictationShortcuts[0].KeycapParts
            : ["右 Fn"];
        PopulateKeycapChips(DictationKeycapsPanel, dictParts);

        IReadOnlyList<string> transParts = s.TranslationShortcuts.Count > 0
            ? s.TranslationShortcuts[0].KeycapParts
            : ["未设置"];
        PopulateKeycapChips(TranslationKeycapsPanel, transParts);

        TranslationLanguage activeLang = s.ActiveTranslationLanguage;
        LanguageTriggerLabel.Text = $"翻译为 {activeLang.ZhDisplayName}";

        // Section 3: Last Result Card (unchanged in incognito because incognito skips saving history)
        DictationRecord? latest = _viewModel.AllHistoryRecords.FirstOrDefault(static r =>
            !r.IsFailed && (!string.IsNullOrWhiteSpace(r.FinalText) || !string.IsNullOrWhiteSpace(r.RawTranscript)));

        if (latest is not null)
        {
            string raw = !string.IsNullOrWhiteSpace(latest.FinalText) ? latest.FinalText : latest.RawTranscript;
            _currentLastResultFullText = raw;
            LastResultText.Text = MainWindowFormatters.CollapseNewlinesToSingleLine(raw);
            CopyLastResultButton.Visibility = Visibility.Visible;
        }
        else
        {
            _currentLastResultFullText = string.Empty;
            LastResultText.Text = "还没有记录";
            CopyLastResultButton.Visibility = Visibility.Collapsed;
        }

        UpdateCopyButtonIcon();

        // Section 4: Footer Status
        AppStatusInfo status = _viewModel.AppStatus;
        FooterStatusText.Text = status.Text;
        FooterStatusDot.Fill = status.Tone switch
        {
            AppStatusTone.Ok => GetThemeBrush("SystemFillColorSuccessBrush"),
            AppStatusTone.Warning => GetThemeBrush("SystemFillColorCautionBrush"),
            AppStatusTone.Accent => GetThemeBrush("AppAccentVisualBrush"),
            _ => GetThemeBrush("TextFillColorDisabledBrush"),
        };

        if (LanguageMenuOverlay.Visibility == Visibility.Visible)
        {
            BuildLanguageMenuItems();
        }
    }

    private void SetTileState(ToggleButton button, Viewbox iconHost, string iconPath, bool isOn)
    {
        button.IsChecked = isOn;
        iconHost.Child = CreateInheritedPathIcon(iconPath);
    }

    private void UpdateCopyButtonIcon()
    {
        string path = _isCopiedFeedbackActive ? Checkmark20RegularPath : FluentIcons.Copy20Regular;
        CopyLastResultIconHost.Child = CreateInheritedPathIcon(path);
    }

    private static PathIcon CreateInheritedPathIcon(string pathData) => new()
    {
        Width = 20,
        Height = 20,
        Data = FluentIcons.ToGeometry(pathData),
    };

    private static void PopulateKeycapChips(StackPanel panel, IReadOnlyList<string> parts)
    {
        panel.Children.Clear();
        Style? borderStyle = Application.Current?.Resources.TryGetValue("KeycapBorderStyle", out object? bs) == true ? bs as Style : null;
        Style? textStyle = Application.Current?.Resources.TryGetValue("KeycapTextStyle", out object? ts) == true ? ts as Style : null;

        foreach (string part in parts)
        {
            TextBlock label = new()
            {
                Text = part,
                FontWeight = Microsoft.UI.Text.FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (textStyle is not null)
            {
                label.Style = textStyle;
                label.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            }

            Border chip = new()
            {
                Height = 24,
                MinWidth = 24,
                Padding = new Thickness(8, 0, 8, 0),
                Child = label,
            };
            if (borderStyle is not null)
            {
                chip.Style = borderStyle;
                chip.Height = 24;
                chip.MinWidth = 24;
                chip.Padding = new Thickness(8, 0, 8, 0);
            }

            panel.Children.Add(chip);
        }
    }

    #endregion

    #region Aligned Language Switcher Overlay

    private void OnLanguageTriggerClick(object sender, RoutedEventArgs e)
    {
        if (LanguageMenuOverlay.Visibility == Visibility.Visible)
        {
            CloseLanguageMenu(restoreFocus: true);
        }
        else
        {
            OpenLanguageMenu();
        }
    }

    private void OpenLanguageMenu()
    {
        int activeIndex = BuildLanguageMenuItems();
        if (_languageMenuButtons.Count == 0)
        {
            return;
        }

        // Align menu left with trigger button and vertically so active item overlaps trigger button.
        double left = 40.0;
        double top = 250.0;
        try
        {
            GeneralTransform transform = LanguageTriggerButton.TransformToVisual(OuterFrame);
            Windows.Foundation.Point pt = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
            left = Math.Round(pt.X);
            top = Math.Round(pt.Y - 2.0 - Math.Max(0, activeIndex) * 36.0);
        }
        catch
        {
            // Fallback coordinates before visual realization.
        }

        double menuHeight = 4.0 + _languageMenuButtons.Count * 36.0;
        double panelHeight = OuterFrame.ActualHeight > 0 ? OuterFrame.ActualHeight : 423.0;
        double maxMenuHeight = Math.Max(72.0, panelHeight - 16.0);
        LanguageMenuBorder.MaxHeight = maxMenuHeight;

        double visibleMenuHeight = Math.Min(menuHeight, maxMenuHeight);
        top = Math.Clamp(top, 8.0, Math.Max(8.0, panelHeight - visibleMenuHeight - 8.0));
        left = Math.Clamp(left, 8.0, PanelWidthDip - 158.0);

        Canvas.SetLeft(LanguageMenuBorder, left);
        Canvas.SetTop(LanguageMenuBorder, top);
        LanguageMenuOverlay.Visibility = Visibility.Visible;

        int focusIdx = Math.Clamp(activeIndex, 0, _languageMenuButtons.Count - 1);
        _languageMenuButtons[focusIdx].StartBringIntoView();
        _languageMenuButtons[focusIdx].Focus(FocusState.Keyboard);
    }

    private int BuildLanguageMenuItems()
    {
        LanguageMenuItemsPanel.Children.Clear();
        _languageMenuButtons.Clear();

        IReadOnlyList<TranslationLanguage> languages = TranslationCatalog.LanguagesForCodes(
            _viewModel.Settings.TranslationTargetLanguages);
        string activeCode = _viewModel.Settings.ActiveTranslationLanguage.Code;
        int activeIndex = 0;

        Brush selectedBg = GetThemeBrush("SubtleFillColorSecondaryBrush");
        Brush accentBrush = GetThemeBrush("AppAccentVisualBrush");
        Style? bodyStyle = Application.Current?.Resources.TryGetValue("BodyTextStyle", out object? bs) == true ? bs as Style : null;

        for (int i = 0; i < languages.Count; i++)
        {
            TranslationLanguage lang = languages[i];
            bool isSelected = string.Equals(lang.Code, activeCode, StringComparison.OrdinalIgnoreCase);
            if (isSelected)
            {
                activeIndex = i;
            }

            Grid contentGrid = new();
            if (isSelected)
            {
                Border accentPill = new()
                {
                    Width = 3,
                    Height = 16,
                    CornerRadius = new CornerRadius(1.5),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(-11, 0, 0, 0),
                    Background = accentBrush,
                };
                contentGrid.Children.Add(accentPill);
            }

            TextBlock text = new()
            {
                Text = lang.ZhDisplayName,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (bodyStyle is not null) text.Style = bodyStyle;
            contentGrid.Children.Add(text);

            Button itemBtn = new()
            {
                Content = contentGrid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Height = 32,
                Margin = new Thickness(4, 2, 4, 2),
                Padding = new Thickness(11, 0, 11, 0),
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(0),
                Background = isSelected ? selectedBg : new SolidColorBrush(Colors.Transparent),
                Tag = lang.Code,
            };
            AutomationProperties.SetName(itemBtn, lang.ZhDisplayName);
            itemBtn.Click += OnLanguageMenuItemClick;

            LanguageMenuItemsPanel.Children.Add(itemBtn);
            _languageMenuButtons.Add(itemBtn);
        }

        return activeIndex;
    }

    private void OnLanguageMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string code })
        {
            _viewModel.SetActiveTranslationLanguage(code);
        }

        CloseLanguageMenu(restoreFocus: true);
    }

    private void OnLanguageBackdropPressed(object sender, PointerRoutedEventArgs e)
    {
        CloseLanguageMenu(restoreFocus: true);
    }

    private void OnLanguageMenuPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_languageMenuButtons.Count == 0)
        {
            return;
        }

        int focused = _languageMenuButtons.FindIndex(static b => b.FocusState != FocusState.Unfocused);
        switch (e.Key)
        {
            case VirtualKey.Down:
                _languageMenuButtons[(focused + 1) % _languageMenuButtons.Count].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Up:
                _languageMenuButtons[(focused <= 0 ? _languageMenuButtons.Count - 1 : focused - 1)].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Home:
                _languageMenuButtons[0].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.End:
                _languageMenuButtons[^1].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Escape:
                CloseLanguageMenu(restoreFocus: true);
                e.Handled = true;
                break;
        }
    }

    private void CloseLanguageMenu(bool restoreFocus)
    {
        if (LanguageMenuOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        LanguageMenuOverlay.Visibility = Visibility.Collapsed;
        if (restoreFocus)
        {
            LanguageTriggerButton.Focus(FocusState.Programmatic);
        }
    }

    #endregion

    #region Tile, Copy, Footer & Window Handlers

    private void OnTilePolishClick(object sender, RoutedEventArgs e) =>
        _viewModel.UpdateSettings(s => s with { EnableLLMRewrite = !s.EnableLLMRewrite });

    private void OnTileLiveDraftClick(object sender, RoutedEventArgs e) =>
        _viewModel.UpdateSettings(s => s with { EnableLiveCursorDraft = !s.EnableLiveCursorDraft });

    private void OnTileSelectionEditClick(object sender, RoutedEventArgs e) =>
        _viewModel.UpdateSettings(s => s with { EnableSelectionEdit = !s.EnableSelectionEdit });

    private void OnTileWhisperClick(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleWhisperMode();

    private void OnTileIncognitoClick(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleIncognitoMode();

    private void OnTileSoundsClick(object sender, RoutedEventArgs e) =>
        _viewModel.UpdateSettings(s => s with { EnableInteractionSounds = !s.EnableInteractionSounds });

    private void OnCopyLastResultClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentLastResultFullText))
        {
            return;
        }

        try
        {
            ITextInjector? textInjector = App.Current.Services.GetService<ITextInjector>();
            if (textInjector is not null)
            {
                textInjector.CopyToClipboard(_currentLastResultFullText);
            }
            else if (!App.Current.LaunchOptions.IsUiWalkthrough)
            {
                DataPackage pkg = new();
                pkg.SetText(_currentLastResultFullText);
                Clipboard.SetContent(pkg);
                Clipboard.Flush();
            }
        }
        catch
        {
            // Ignore clipboard errors.
        }

        _isCopiedFeedbackActive = true;
        UpdateCopyButtonIcon();
        _copyIconResetTimer.Stop();
        _copyIconResetTimer.Start();
    }

    private void OnOpenAppClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _viewModel.RequestShowMainWindow();
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _viewModel.RequestShowMainWindow();
        _viewModel.NavigateToSettings(SettingsPane.Home);
    }

    private void OnQuitClick(object sender, RoutedEventArgs e)
    {
        Hide();
        _viewModel.RequestExitApplication();
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            if (LanguageMenuOverlay.Visibility == Visibility.Visible)
            {
                CloseLanguageMenu(restoreFocus: true);
            }
            else
            {
                Hide();
            }

            e.Handled = true;
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated && _isOpen && !_suppressDeactivateHide)
        {
            _lastDeactivateHideTickMs = Environment.TickCount64;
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

    #endregion

    #region Helpers & P/Invoke

    private Brush GetThemeBrush(string key) =>
        ThemeResources.GetBrush(RootGrid, key, new SolidColorBrush(Colors.Gray));

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint dwAttribute, ref int pvAttribute, int cbAttribute);

    #endregion
}
