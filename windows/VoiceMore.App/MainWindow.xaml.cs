using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using VoiceMore.App.Views;
using VoiceMore.App.Views.Settings;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace VoiceMore.App;

/// <summary>
/// Primary application window hosting the custom 48px TitleBar, responsive NavigationView (860px breakpoint),
/// global categorized search flyout, rounded content Frame, toast overlay, and Win32 minimum-size enforcement.
/// </summary>
public sealed partial class MainWindow : Window
{
    public const int DefaultWidthDip = 1000;
    public const int DefaultHeightDip = 680;
    public const int MinWidthDip = 720;
    public const int MinHeightDip = 560;

    private const uint WmGetMinMaxInfo = 0x0024u;
    private const nuint MinSizeSubclassId = 0x564D_0001u;

    private readonly AppViewModel _viewModel;
    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private readonly SubclassProcDelegate _subclassProc;
    private readonly List<Button> _suggestionButtons = [];

    private nint _hwnd;
    private XamlRoot? _trackedXamlRoot;
    private double _lastPassthroughScale;
    private bool _subclassInstalled;
    private bool _syncingNavSelection;
    private bool _syncingSearchText;
    private bool _isSearchBoxFocused;
    private bool _allowClose;
    private bool _hasCenteredOnce;
    private volatile bool _isWindowVisible;

    public AppViewModel ViewModel => _viewModel;
    public nint WindowHandle => _hwnd;
    public bool IsVisibleSafe => _isWindowVisible;
    public FrameworkElement VisualRoot => RootGrid;
    public NavigationView NavigationViewControl => NavView;
    public Page? ActiveContentPage => ContentFrame.Content as Page;

    public void SetNavigationPaneOpen(bool isOpen)
    {
        NavView.IsPaneOpen = isOpen;
        _viewModel.IsNavigationPaneOpen = isOpen;
        UpdatePaneToggleTooltip();
    }

    public bool HandleWalkthroughEscape()
    {
        if (_viewModel.IsSearchSuggestionsOpen || !string.IsNullOrEmpty(_viewModel.SearchQuery))
        {
            _viewModel.ClearSearch();
            return true;
        }

        if (NavView.DisplayMode != NavigationViewDisplayMode.Expanded && NavView.IsPaneOpen)
        {
            NavView.IsPaneOpen = false;
            _viewModel.IsNavigationPaneOpen = false;
            UpdatePaneToggleTooltip();
            return true;
        }

        return false;
    }

    public void CleanupActivePage()
    {
        if (ContentFrame.Content is SettingsShellPage settingsShell)
        {
            settingsShell.CleanupActiveSubpage();
        }
    }

    public MainWindow(AppViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
        _subclassProc = WindowSubclassProc;

        InitializeComponent();

        SystemBackdrop = new MicaBackdrop();
        _hwnd = WindowNative.GetWindowHandle(this);

        ConfigureWindowChrome();
        InstallMinSizeSubclass();
        LoadTitleBarAssets();

        _viewModel.PropertyChanged += HandleViewModelPropertyChanged;
        _viewModel.PageNavigationRequested += HandlePageNavigationRequested;

        Activated += OnWindowActivated;
        Closed += OnWindowClosed;
        AppWindow.Closing += OnAppWindowClosing;
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            UpdateTitleBarCaptionColors(RootGrid.RequestedTheme);
            UpdateStatusFooter();
            if (_viewModel.IsSearchSuggestionsOpen)
            {
                RebuildSearchSuggestionsUi();
            }
        };

        SyncAllShellBindings();
        NavigateContentFrame(_viewModel.ActiveTab, suppressTransition: true);
    }

    public void AllowCloseAndClose()
    {
        _allowClose = true;
        Close();
    }

    public void ShowAndFocus()
    {
        if (App.Current.LaunchOptions.IsUiWalkthrough)
        {
            return;
        }

        if (!_hasCenteredOnce)
        {
            ResizeAndCenterDefault();
            _hasCenteredOnce = true;
        }

        if (AppWindow.Presenter is OverlappedPresenter presenter
            && presenter.State == OverlappedPresenterState.Minimized)
        {
            presenter.Restore();
        }

        AppWindow.Show();
        _isWindowVisible = true;
        Activate();
        Win32Native.SetForegroundWindow(_hwnd);
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
        UpdateTitleBarCaptionColors(theme);
    }

    #region Window Chrome, Sizing & Win32 WM_GETMINMAXINFO Subclass

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);

        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        if (!App.Current.LaunchOptions.IsUiWalkthrough)
        {
            ResizeAndCenterDefault();
        }
    }

    private void ResizeAndCenterDefault()
    {
        uint dpi = GetDpiForWindow(_hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int widthPx = (int)Math.Round(DefaultWidthDip * scale);
        int heightPx = (int)Math.Round(DefaultHeightDip * scale);
        AppWindow.Resize(new SizeInt32(widthPx, heightPx));

        DisplayArea displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        RectInt32 workArea = displayArea.WorkArea;
        int x = workArea.X + Math.Max(0, (workArea.Width - widthPx) / 2);
        int y = workArea.Y + Math.Max(0, (workArea.Height - heightPx) / 2);
        AppWindow.Move(new PointInt32(x, y));
        _hasCenteredOnce = true;
    }

    private void LoadTitleBarAssets()
    {
        string smallIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon-small.png");
        if (File.Exists(smallIconPath))
        {
            TitleAppIcon.Source = new BitmapImage(new Uri(smallIconPath));
        }

        GlobalSearchBox.QueryIcon = FluentIcons.CreatePathIcon(FluentIcons.Search20Regular, displaySize: 16);
    }

    private void UpdateTitleBarCaptionColors(ElementTheme theme)
    {
        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        if (_accessibilitySettings.HighContrast)
        {
            // Restore native OS High Contrast caption button colors instead of hardcoded Light/Dark ARGB.
            titleBar.ButtonForegroundColor = null;
            titleBar.ButtonInactiveForegroundColor = null;
            titleBar.ButtonHoverForegroundColor = null;
            titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonPressedForegroundColor = null;
            titleBar.ButtonPressedBackgroundColor = null;
            return;
        }

        bool isDark = theme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => RootGrid.ActualTheme == ElementTheme.Dark,
        };

        titleBar.ButtonForegroundColor = isDark
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(230, 0, 0, 0);
        titleBar.ButtonInactiveForegroundColor = isDark
            ? Color.FromArgb(140, 255, 255, 255)
            : Color.FromArgb(140, 0, 0, 0);
        titleBar.ButtonHoverForegroundColor = titleBar.ButtonForegroundColor;
        titleBar.ButtonHoverBackgroundColor = isDark
            ? Color.FromArgb(18, 255, 255, 255)
            : Color.FromArgb(12, 0, 0, 0);
        titleBar.ButtonPressedForegroundColor = titleBar.ButtonForegroundColor;
        titleBar.ButtonPressedBackgroundColor = isDark
            ? Color.FromArgb(10, 255, 255, 255)
            : Color.FromArgb(8, 0, 0, 0);
    }

    private void UpdateTitleBarPassthroughRegions()
    {
        if (RootGrid.XamlRoot is null)
        {
            return;
        }

        double scale = RootGrid.XamlRoot.RasterizationScale;
        _lastPassthroughScale = scale;
        List<RectInt32> rects = [];

        AddElementPassthroughRect(PaneToggleButton, scale, rects);
        AddElementPassthroughRect(GlobalSearchBox, scale, rects);

        try
        {
            InputNonClientPointerSource nonClientSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            nonClientSource.SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
        }
        catch
        {
            // Ignore transient initialization errors before window handle realization.
        }
    }

    private void AddElementPassthroughRect(FrameworkElement element, double scale, List<RectInt32> rects)
    {
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return;
        }

        GeneralTransform transform = element.TransformToVisual(null);
        Windows.Foundation.Rect bounds = transform.TransformBounds(
            new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));

        rects.Add(new RectInt32(
            _X: (int)Math.Floor(bounds.X * scale),
            _Y: (int)Math.Floor(bounds.Y * scale),
            _Width: (int)Math.Ceiling(bounds.Width * scale),
            _Height: (int)Math.Ceiling(bounds.Height * scale)));
    }

    private void InstallMinSizeSubclass()
    {
        if (_hwnd == 0 || _subclassInstalled)
        {
            return;
        }

        _subclassInstalled = SetWindowSubclass(_hwnd, _subclassProc, MinSizeSubclassId, 0);
    }

    private void RemoveMinSizeSubclass()
    {
        if (_hwnd == 0 || !_subclassInstalled)
        {
            return;
        }

        RemoveWindowSubclass(_hwnd, _subclassProc, MinSizeSubclassId);
        _subclassInstalled = false;
    }

    private unsafe nint WindowSubclassProc(nint hwnd, uint msg, nuint wParam, nint lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (msg == WmGetMinMaxInfo && lParam != 0)
        {
            uint dpi = GetDpiForWindow(hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;

            MINMAXINFO* mmi = (MINMAXINFO*)lParam;
            mmi->PtMinTrackSize.X = (int)Math.Ceiling(MinWidthDip * scale);
            mmi->PtMinTrackSize.Y = (int)Math.Ceiling(MinHeightDip * scale);
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    #endregion

    #region NavigationView & Shell Synchronization

    private void OnNavViewLoaded(object sender, RoutedEventArgs e)
    {
        if (NavView.SettingsItem is NavigationViewItem settingsItem)
        {
            string settingsLabel = UiStrings.Get("Nav_Settings");
            settingsItem.Content = settingsLabel;
            ToolTipService.SetToolTip(settingsItem, settingsLabel);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(settingsItem, settingsLabel);
        }

        UpdateNavItemIcons(_viewModel.ActiveTab);
        SyncNavSelection(_viewModel.ActiveTab);
        UpdatePaneToggleTooltip();
        HookXamlRootChanged();
        UpdateTitleBarPassthroughRegions();
    }

    private void HookXamlRootChanged()
    {
        XamlRoot? current = RootGrid.XamlRoot;
        if (ReferenceEquals(_trackedXamlRoot, current))
        {
            return;
        }

        if (_trackedXamlRoot is not null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
        }

        _trackedXamlRoot = current;
        if (_trackedXamlRoot is not null)
        {
            _trackedXamlRoot.Changed += OnXamlRootChanged;
        }
    }

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (Math.Abs(sender.RasterizationScale - _lastPassthroughScale) > 0.001)
        {
            UpdateTitleBarPassthroughRegions();
        }
    }

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTitleBarPassthroughRegions();
    }

    private void OnPaneToggleButtonClick(object sender, RoutedEventArgs e)
    {
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
        _viewModel.IsNavigationPaneOpen = NavView.IsPaneOpen;
        UpdatePaneToggleTooltip();
    }

    private void OnNavPaneStateChanged(NavigationView sender, object args)
    {
        _viewModel.IsNavigationPaneOpen = NavView.IsPaneOpen;
        UpdatePaneToggleTooltip();
    }

    private void OnNavViewDisplayModeChanged(NavigationView sender, NavigationViewDisplayModeChangedEventArgs args)
    {
        _viewModel.IsNavigationPaneOpen = NavView.IsPaneOpen;
        UpdatePaneToggleTooltip();
    }

    private void UpdatePaneToggleTooltip()
    {
        string label = NavView.IsPaneOpen
            ? UiStrings.Get("Nav_CollapsePane")
            : UiStrings.Get("Nav_ExpandPane");

        ToolTipService.SetToolTip(PaneToggleButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PaneToggleButton, label);
    }

    private void OnNavViewSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNavSelection)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            _viewModel.NavigateToSettings(SettingsPane.Home);
            return;
        }

        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag && Enum.TryParse(tag, out AppTab tab))
        {
            _viewModel.NavigateToTab(tab);
        }
    }

    private void OnNavViewItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        // Spec §1.2: Clicking "设置" ALWAYS returns to Settings Home, even when already on a Settings subpage.
        if (args.IsSettingsInvoked)
        {
            _viewModel.NavigateToSettings(SettingsPane.Home);
            CollapseOverlayNavIfNarrow();
            return;
        }

        CollapseOverlayNavIfNarrow();
    }

    private void CollapseOverlayNavIfNarrow()
    {
        if (NavView.DisplayMode != NavigationViewDisplayMode.Expanded && NavView.IsPaneOpen)
        {
            NavView.IsPaneOpen = false;
            UpdatePaneToggleTooltip();
        }
    }

    private void SyncNavSelection(AppTab tab)
    {
        _syncingNavSelection = true;
        try
        {
            NavView.SelectedItem = tab switch
            {
                AppTab.Overview => NavItemOverview,
                AppTab.History => NavItemHistory,
                AppTab.Dictionary => NavItemDictionary,
                AppTab.WritingStyle => NavItemWritingStyle,
                AppTab.Settings => NavView.SettingsItem,
                _ => NavItemOverview,
            };
        }
        finally
        {
            _syncingNavSelection = false;
        }

        UpdateNavItemIcons(tab);
    }

    private void UpdateNavItemIcons(AppTab activeTab)
    {
        NavItemOverview.Icon = FluentIcons.CreatePathIcon(
            activeTab == AppTab.Overview ? FluentIcons.Home20Filled : FluentIcons.Home20Regular);
        NavItemHistory.Icon = FluentIcons.CreatePathIcon(
            activeTab == AppTab.History ? FluentIcons.History20Filled : FluentIcons.History20Regular);
        NavItemDictionary.Icon = FluentIcons.CreatePathIcon(
            activeTab == AppTab.Dictionary ? FluentIcons.BookOpen20Filled : FluentIcons.BookOpen20Regular);
        NavItemWritingStyle.Icon = FluentIcons.CreatePathIcon(
            activeTab == AppTab.WritingStyle ? FluentIcons.Edit20Filled : FluentIcons.Edit20Regular);

        if (NavView.SettingsItem is NavigationViewItem settingsItem)
        {
            settingsItem.Icon = FluentIcons.CreatePathIcon(
                activeTab == AppTab.Settings ? FluentIcons.Settings20Filled : FluentIcons.Settings20Regular);
        }
    }

    private void HandlePageNavigationRequested(AppTab tab, SettingsPane? settingsPane)
    {
        SyncNavSelection(tab);
        CollapseOverlayNavIfNarrow();
        NavigateContentFrame(tab, suppressTransition: false);
    }

    private void NavigateContentFrame(AppTab tab, bool suppressTransition)
    {
        Type targetType = tab switch
        {
            AppTab.Overview => typeof(OverviewPage),
            AppTab.History => typeof(HistoryPage),
            AppTab.Dictionary => typeof(DictionaryPage),
            AppTab.WritingStyle => typeof(WritingStylePage),
            AppTab.Settings => typeof(SettingsShellPage),
            _ => typeof(OverviewPage),
        };

        if (ContentFrame.CurrentSourcePageType == targetType)
        {
            return;
        }

        NavigationTransitionInfo transition = (!suppressTransition && _uiSettings.AnimationsEnabled && !App.Current.LaunchOptions.IsUiWalkthrough)
            ? new EntranceNavigationTransitionInfo()
            : new SuppressNavigationTransitionInfo();

        ContentFrame.Navigate(targetType, _viewModel, transition);
        ContentFrame.BackStack.Clear();
    }

    private void SyncAllShellBindings()
    {
        UpdateStatusFooter();
        UpdateToastHost();
        UpdateSearchBox();
        UpdateTitleBarActiveState();
        RebuildSearchSuggestionsUi();
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.AppStatus):
                UpdateStatusFooter();
                break;

            case nameof(AppViewModel.IsToastVisible):
            case nameof(AppViewModel.ToastText):
            case nameof(AppViewModel.ToastHasUndo):
            case nameof(AppViewModel.IsToastHistoryDetailPositioned):
                UpdateToastHost();
                break;

            case nameof(AppViewModel.SearchPlaceholder):
            case nameof(AppViewModel.SearchQuery):
                UpdateSearchBox();
                break;

            case nameof(AppViewModel.IsSearchSuggestionsOpen):
            case nameof(AppViewModel.SearchSuggestionGroups):
                RebuildSearchSuggestionsUi();
                break;

            case nameof(AppViewModel.IsWindowActive):
                UpdateTitleBarActiveState();
                break;

            case nameof(AppViewModel.IsRecordingHotkey):
                UpdateWindowKeyboardAccelerators();
                break;

            case nameof(AppViewModel.ActiveTab):
                SyncNavSelection(_viewModel.ActiveTab);
                UpdateSearchBox();
                UpdateToastHost();
                break;
        }
    }

    private void UpdateStatusFooter()
    {
        AppStatusInfo status = _viewModel.AppStatus;
        StatusCaptionText.Text = status.Text;
        ToolTipService.SetToolTip(StatusFooterRow, status.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StatusFooterRow, status.Text);

        string brushKey = status.Tone switch
        {
            AppStatusTone.Ok => "SystemFillColorSuccessBrush",
            AppStatusTone.Warning => "SystemFillColorCautionBrush",
            AppStatusTone.Accent => "AppAccentVisualBrush",
            _ => "TextFillColorDisabledBrush",
        };

        StatusDot.Fill = ThemeResources.GetBrush(RootGrid, brushKey);
    }

    private void UpdateToastHost()
    {
        ToastHost.ToastText = _viewModel.ToastText;
        ToastHost.HasUndo = _viewModel.ToastHasUndo;
        ToastHost.IsHistoryDetailPositioned = _viewModel.IsToastHistoryDetailPositioned;
        ToastHost.IsToastVisible = _viewModel.IsToastVisible;
    }

    private void UpdateSearchBox()
    {
        GlobalSearchBox.PlaceholderText = _viewModel.SearchPlaceholder;
        if (!string.Equals(GlobalSearchBox.Text, _viewModel.SearchQuery, StringComparison.Ordinal))
        {
            _syncingSearchText = true;
            try
            {
                GlobalSearchBox.Text = _viewModel.SearchQuery;
            }
            finally
            {
                _syncingSearchText = false;
            }
        }

        bool hasQuery = !string.IsNullOrEmpty(_viewModel.SearchQuery);
        // When focused, AutoSuggestBox displays its native DeleteButton; show custom ClearSearchButton
        // only while unfocused so two X buttons never render stacked on top of each other.
        ClearSearchButton.Visibility = hasQuery && !_isSearchBoxFocused
            ? Visibility.Visible
            : Visibility.Collapsed;
        GlobalSearchBox.QueryIcon = hasQuery
            ? null
            : FluentIcons.CreatePathIcon(FluentIcons.Search20Regular, displaySize: 16);
    }

    private void OnSearchBoxGotFocus(object sender, RoutedEventArgs e)
    {
        _isSearchBoxFocused = true;
        UpdateSearchBox();
    }

    private void OnSearchBoxLostFocus(object sender, RoutedEventArgs e)
    {
        _isSearchBoxFocused = false;
        UpdateSearchBox();
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        _viewModel.ClearSearch();
        GlobalSearchBox.Focus(FocusState.Programmatic);
    }

    private void UpdateTitleBarActiveState()
    {
        TitleBrandPanel.Opacity = _viewModel.IsWindowActive ? 1.0 : 0.55;
    }

    private void OnToastUndoRequested()
    {
        _viewModel.TriggerUndo();
    }

    #endregion

    #region Global Search Box & Categorized Suggestion Flyout

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_syncingSearchText)
        {
            return;
        }

        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            _viewModel.SearchQuery = sender.Text;
        }
    }

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _viewModel.SubmitSearch();
    }

    private void OnSearchBoxPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down && _viewModel.IsSearchSuggestionsOpen && _suggestionButtons.Count > 0)
        {
            _suggestionButtons[0].Focus(FocusState.Keyboard);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape && (_viewModel.IsSearchSuggestionsOpen || !string.IsNullOrEmpty(_viewModel.SearchQuery)))
        {
            _viewModel.ClearSearch();
            e.Handled = true;
        }
    }

    private void OnSearchSuggestionsPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_suggestionButtons.Count == 0)
        {
            return;
        }

        int focusedIdx = _suggestionButtons.FindIndex(static b => b.FocusState != FocusState.Unfocused);
        switch (e.Key)
        {
            case VirtualKey.Down:
                _suggestionButtons[(focusedIdx + 1) % _suggestionButtons.Count].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Up:
                if (focusedIdx <= 0)
                {
                    GlobalSearchBox.Focus(FocusState.Keyboard);
                }
                else
                {
                    _suggestionButtons[focusedIdx - 1].Focus(FocusState.Keyboard);
                }

                e.Handled = true;
                break;

            case VirtualKey.Home:
                _suggestionButtons[0].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.End:
                _suggestionButtons[^1].Focus(FocusState.Keyboard);
                e.Handled = true;
                break;

            case VirtualKey.Escape:
                _viewModel.ClearSearch();
                GlobalSearchBox.Focus(FocusState.Keyboard);
                e.Handled = true;
                break;
        }
    }

    private void OnSearchBackdropPressed(object sender, PointerRoutedEventArgs e)
    {
        _viewModel.ClearSearch();
    }

    private void RebuildSearchSuggestionsUi()
    {
        SearchSuggestionsListPanel.Children.Clear();
        _suggestionButtons.Clear();

        if (!_viewModel.IsSearchSuggestionsOpen || _viewModel.SearchSuggestionGroups.Count == 0)
        {
            SearchSuggestionsOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        Style? captionStyle = ThemeResources.GetStyle("CaptionTextStyle");
        Style? bodyStyle = ThemeResources.GetStyle("BodyTextStyle");
        Brush secondaryBrush = ThemeResources.GetBrush(RootGrid, "TextFillColorSecondaryBrush");

        foreach (SearchSuggestionGroup group in _viewModel.SearchSuggestionGroups)
        {
            if (!string.IsNullOrEmpty(group.Header))
            {
                TextBlock header = new()
                {
                    Text = group.Header,
                    Padding = new Thickness(11, 8, 11, 4),
                };
                if (captionStyle is not null)
                {
                    header.Style = captionStyle;
                }

                SearchSuggestionsListPanel.Children.Add(header);
            }

            foreach (SearchSuggestionItem item in group.Items)
            {
                Grid rowGrid = new()
                {
                    ColumnSpacing = 10,
                };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                Viewbox icon = FluentIcons.CreateScaledIcon(item.IconKey, size: 16, foreground: secondaryBrush);
                icon.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(icon, 0);
                rowGrid.Children.Add(icon);

                TextBlock title = new()
                {
                    Text = item.Title,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (bodyStyle is not null)
                {
                    title.Style = bodyStyle;
                }

                Grid.SetColumn(title, 1);
                rowGrid.Children.Add(title);

                if (!string.IsNullOrEmpty(item.Subtitle))
                {
                    TextBlock subtitle = new()
                    {
                        Text = item.Subtitle,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(6, 0, 0, 0),
                    };
                    if (captionStyle is not null)
                    {
                        subtitle.Style = captionStyle;
                    }

                    Grid.SetColumn(subtitle, 2);
                    rowGrid.Children.Add(subtitle);
                }

                Button itemButton = new()
                {
                    Content = rowGrid,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Height = 36,
                    Padding = new Thickness(10, 0, 10, 0),
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    Tag = item,
                };
                itemButton.Click += OnSuggestionItemButtonClick;

                SearchSuggestionsListPanel.Children.Add(itemButton);
                _suggestionButtons.Add(itemButton);
            }
        }

        SearchSuggestionsOverlay.Visibility = Visibility.Visible;
    }

    private void OnSuggestionItemButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SearchSuggestionItem item })
        {
            _viewModel.ActivateSearchSuggestion(item);
        }
    }

    #endregion

    #region Window-Level Keyboard Shortcuts & Lifecycle

    private void UpdateWindowKeyboardAccelerators()
    {
        bool enabled = !_viewModel.IsRecordingHotkey;
        SearchCtrlFAccelerator.IsEnabled = enabled;
        SearchCtrlEAccelerator.IsEnabled = enabled;
        NavigateBackAltLeftAccelerator.IsEnabled = enabled;
    }

    private void OnFocusSearchAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_viewModel.IsRecordingHotkey)
        {
            return;
        }

        GlobalSearchBox.Focus(FocusState.Programmatic);
        args.Handled = true;
    }

    private void OnNavigateBackAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_viewModel.IsRecordingHotkey)
        {
            return;
        }

        if (_viewModel.NavigateBackFromSettingsSubpage())
        {
            args.Handled = true;
        }
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_viewModel.IsRecordingHotkey)
        {
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (_viewModel.IsSearchSuggestionsOpen || !string.IsNullOrEmpty(_viewModel.SearchQuery))
            {
                _viewModel.ClearSearch();
                e.Handled = true;
                return;
            }

            if (NavView.DisplayMode != NavigationViewDisplayMode.Expanded && NavView.IsPaneOpen)
            {
                NavView.IsPaneOpen = false;
                UpdatePaneToggleTooltip();
                e.Handled = true;
                return;
            }
        }

        if (IsModalDialogOpen() || IsTextInputFocused())
        {
            return;
        }

        if (e.Key == VirtualKey.Delete)
        {
            if (_viewModel.ActiveTab == AppTab.History && _viewModel.SelectedHistoryRecord is { } histRec)
            {
                _viewModel.DeleteHistoryRecord(histRec.Id);
                e.Handled = true;
            }
            else if (_viewModel.ActiveTab == AppTab.Dictionary && _viewModel.SelectedDictionaryEntry is { } dictEntry)
            {
                _viewModel.DeleteDictionaryEntry(dictEntry.Id);
                e.Handled = true;
            }

            return;
        }

        if (e.Key == VirtualKey.C && IsCtrlPressed() && _viewModel.ActiveTab == AppTab.History)
        {
            if (HasSelectedTextInFocusedTextBlock())
            {
                return;
            }

            if (_viewModel.CopyHistoryRecordText())
            {
                e.Handled = true;
            }
        }
    }

    private bool IsModalDialogOpen()
    {
        if (RootGrid.XamlRoot is null)
        {
            return false;
        }

        foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot))
        {
            if (popup.Child is ContentDialog)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsTextInputFocused()
    {
        if (RootGrid.XamlRoot is null)
        {
            return false;
        }

        object? focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
        return focused is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or ComboBox;
    }

    private bool HasSelectedTextInFocusedTextBlock()
    {
        if (RootGrid.XamlRoot is null)
        {
            return false;
        }

        object? focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
        return focused is TextBlock tb && !string.IsNullOrEmpty(tb.SelectedText);
    }

    private static bool IsCtrlPressed()
    {
        Windows.UI.Core.CoreVirtualKeyStates state = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        return (state & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        bool active = args.WindowActivationState != WindowActivationState.Deactivated;
        _viewModel.IsWindowActive = active;

        if (active)
        {
            _viewModel.RefreshSystemStatus();
        }
    }

    private static bool IsAltOrF4Pressed()
    {
        static bool IsDown(int vk) => (Win32Native.GetAsyncKeyState(vk) & 0x8000) != 0;
        static bool IsUiDown(VirtualKey vk) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(vk) & Windows.UI.Core.CoreVirtualKeyStates.Down)
            == Windows.UI.Core.CoreVirtualKeyStates.Down;

        return IsDown(ShortcutBinding.VkMenu)
            || IsDown(ShortcutBinding.VkLMenu)
            || IsDown(ShortcutBinding.VkRMenu)
            || IsDown((int)VirtualKey.F4)
            || IsUiDown(VirtualKey.Menu)
            || IsUiDown(VirtualKey.LeftMenu)
            || IsUiDown(VirtualKey.RightMenu)
            || IsUiDown(VirtualKey.F4);
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowClose
            && _viewModel.IsRecordingHotkey
            && IsAltOrF4Pressed()
            && ContentFrame.Content is SettingsShellPage settingsShell
            && settingsShell.ActiveSubpage is SettingsKeysPage keysPage)
        {
            args.Cancel = true;
            keysPage.HandleInterceptedAltF4();
            return;
        }

        if (!_allowClose && _viewModel.Settings.KeepRunningOnClose && !App.Current.LaunchOptions.IsUiWalkthrough)
        {
            args.Cancel = true;
            CleanupActivePage();
            _viewModel.StopAudioPlayback();
            _viewModel.StopMicLevelTest();
            _isWindowVisible = false;
            AppWindow.Hide();
            return;
        }

        if (!_allowClose)
        {
            args.Cancel = true;
            _ = App.Current.ExitApplicationAsync();
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isWindowVisible = false;
        if (_trackedXamlRoot is not null)
        {
            _trackedXamlRoot.Changed -= OnXamlRootChanged;
            _trackedXamlRoot = null;
        }

        CleanupActivePage();
        _viewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        _viewModel.PageNavigationRequested -= HandlePageNavigationRequested;
        AppWindow.Closing -= OnAppWindowClosing;
        RemoveMinSizeSubclass();
    }

    #endregion

    #region Win32 Subclass P/Invoke

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProcDelegate(
        nint hWnd,
        uint uMsg,
        nuint wParam,
        nint lParam,
        nuint uIdSubclass,
        nuint dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT PtReserved;
        public POINT PtMaxSize;
        public POINT PtMaxPosition;
        public POINT PtMinTrackSize;
        public POINT PtMaxTrackSize;
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        nint hWnd,
        SubclassProcDelegate pfnSubclass,
        nuint uIdSubclass,
        nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        nint hWnd,
        SubclassProcDelegate pfnSubclass,
        nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(
        nint hWnd,
        uint uMsg,
        nuint wParam,
        nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hWnd);

    #endregion
}
