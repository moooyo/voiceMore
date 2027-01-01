using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.Controls;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;

namespace VoiceMore.App.Views;

/// <summary>
/// Overview dashboard page (main-window.md Section 6): time-range switch, 8-priority Need* banner,
/// KPI summary with adaptive bar chart, Recent dictations (hover-swap copy), and Top Apps.
/// </summary>
public sealed partial class OverviewPage : Page
{
    // Fluent System Icons checkmark_20_regular (20x20 viewBox) for 1.2s copy confirmation feedback.
    private const string Checkmark20RegularPath =
        "M 7.03 13.9 L 3.85 10.72 a 0.5 0.5 0 0 0 -0.7 0.7 l 3.53 3.54 c 0.2 0.2 0.5 0.2 0.7 0 l 9.47 -9.46 a 0.5 0.5 0 0 0 -0.7 -0.71 z";

    private readonly Dictionary<long, RecentRowVisual> _recentRowVisuals = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _copyFeedbackTimer;
    private long? _copiedRecordId;
    private bool _syncingRangeControl;
    private double? _windowHeightOverride;
    private MainWindow? _trackedMainWindow;

    public AppViewModel? ViewModel { get; private set; }

    public OverviewPage()
    {
        InitializeComponent();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        SizeChanged += OnPageSizeChanged;
    }

    #region Public Walkthrough / Automation Helpers

    public void SetRangeDays(OverviewRangeDays range)
    {
        ViewModel?.SetOverviewRange(range);
        SyncRangeSelection();
    }

    public void ShowChartTooltipAt(int? barIndex)
    {
        UsageChart.ShowTooltipForBarIndex(barIndex);
    }

    public void UpdateAdaptiveWindowHeight(double windowHeightDip)
    {
        _windowHeightOverride = windowHeightDip;
        UsageChart.WindowHeight = windowHeightDip;
    }

    public bool IsBannerVisible => OverviewBannerBorder.Visibility == Visibility.Visible;
    public bool IsBannerProgressVisible => BannerProgressBar.Visibility == Visibility.Visible;
    public double BannerProgressValue => BannerProgressBar.Value;
    public string BannerPrimaryLabel => BannerPrimaryButton.Content?.ToString() ?? string.Empty;
    public bool IsBannerSecondaryVisible => BannerSecondaryButton.Visibility == Visibility.Visible;
    public bool IsBannerDismissVisible => BannerDismissButton.Visibility == Visibility.Visible;
    public string HeroRangeLabelText => HeroRangeLabel.Text;
    public double ChartPlotHeight => UsageChart.PlotHeight;
    public int ChartVisibleBarCount => UsageChart.VisibleBarCount;
    public bool IsRecentEmptyVisible => RecentEmptyCard.Visibility == Visibility.Visible;
    public bool IsTopAppsEmptyVisible => TopAppsEmptyCard.Visibility == Visibility.Visible;

    #endregion

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AttachViewModel(e.Parameter as AppViewModel ?? App.Current.ViewModel);
        RefreshAllSections();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ClearCopyFeedbackTimer();
        UsageChart.ClearHover();
        DetachViewModel();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            AttachViewModel(App.Current.ViewModel);
            RefreshAllSections();
        }

        AttachWindowSizeTracking();
        RefreshChartWindowHeight();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        DetachWindowSizeTracking();
        ClearCopyFeedbackTimer();
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RefreshChartWindowHeight();
    }

    private void AttachWindowSizeTracking()
    {
        DetachWindowSizeTracking();
        MainWindow? mainWindow = App.Current.MainWindow;
        if (mainWindow is not null)
        {
            _trackedMainWindow = mainWindow;
            _trackedMainWindow.SizeChanged += OnMainWindowSizeChanged;
        }
    }

    private void DetachWindowSizeTracking()
    {
        if (_trackedMainWindow is not null)
        {
            _trackedMainWindow.SizeChanged -= OnMainWindowSizeChanged;
            _trackedMainWindow = null;
        }
    }

    private void OnMainWindowSizeChanged(object sender, WindowSizeChangedEventArgs args)
    {
        _windowHeightOverride = null;
        RefreshChartWindowHeight();
    }

    private void RefreshChartWindowHeight()
    {
        if (_windowHeightOverride.HasValue)
        {
            UsageChart.WindowHeight = _windowHeightOverride.Value;
            return;
        }

        double winH = XamlRoot is { Size.Height: > 0 }
            ? XamlRoot.Size.Height
            : (ActualHeight > 0 ? ActualHeight + 48.0 : MainWindow.DefaultHeightDip);
        UsageChart.WindowHeight = winH;
    }

    private void AttachViewModel(AppViewModel vm)
    {
        if (ReferenceEquals(ViewModel, vm))
        {
            return;
        }

        DetachViewModel();
        ViewModel = vm;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;
    }

    private void DetachViewModel()
    {
        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
            ViewModel = null;
        }
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.OverviewBanner):
            case nameof(AppViewModel.ServerState):
            case nameof(AppViewModel.DownloadSnapshot):
            case nameof(AppViewModel.ModelDownloadState):
                UpdateBanner();
                break;

            case nameof(AppViewModel.OverviewRange):
                SyncRangeSelection();
                UpdateKpiAndChart();
                break;

            case nameof(AppViewModel.OverviewStats):
            case nameof(AppViewModel.OverviewChartSeries):
            case nameof(AppViewModel.FormattedTotalWords):
            case nameof(AppViewModel.FormattedAverageWpm):
            case nameof(AppViewModel.FormattedTimeSaved):
            case nameof(AppViewModel.FormattedStreak):
                UpdateKpiAndChart();
                break;

            case nameof(AppViewModel.RecentRecords):
            case nameof(AppViewModel.EmptyHistoryHintText):
            case nameof(AppViewModel.Settings):
                RebuildRecentList();
                break;

            case nameof(AppViewModel.TopApps):
                RebuildTopAppsList();
                break;
        }
    }

    private void RefreshAllSections()
    {
        SyncRangeSelection();
        UpdateBanner();
        UpdateKpiAndChart();
        RebuildRecentList();
        RebuildTopAppsList();
        RefreshChartWindowHeight();
    }

    #region Header & Range Selector

    private void SyncRangeSelection()
    {
        if (ViewModel is null)
        {
            return;
        }

        int targetIndex = ViewModel.OverviewRange == OverviewRangeDays.Seven ? 0 : 1;
        if (RangeSegmented.SelectedIndex == targetIndex)
        {
            return;
        }

        _syncingRangeControl = true;
        try
        {
            RangeSegmented.SelectedIndex = targetIndex;
        }
        finally
        {
            _syncingRangeControl = false;
        }
    }

    private void OnRangeSegmentedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingRangeControl || ViewModel is null)
        {
            return;
        }

        OverviewRangeDays selected = RangeSegmented.SelectedIndex == 0
            ? OverviewRangeDays.Seven
            : OverviewRangeDays.Thirty;
        ViewModel.SetOverviewRange(selected);
    }

    #endregion

    #region Conditional Need* InfoBar Banner

    private void UpdateBanner()
    {
        OverviewBannerInfo? banner = ViewModel?.OverviewBanner;
        if (banner is null || ViewModel is null)
        {
            OverviewBannerBorder.Visibility = Visibility.Collapsed;
            UsageChart.IsNoticeVisible = false;
            return;
        }

        bool isWarning = banner.Severity == BannerSeverity.Warning;
        OverviewBannerBorder.Style = (Style)Resources[isWarning ? "WarningBannerCardStyle" : "InfoBannerCardStyle"];
        BannerWarningIcon.Visibility = isWarning ? Visibility.Visible : Visibility.Collapsed;
        BannerInfoIcon.Visibility = isWarning ? Visibility.Collapsed : Visibility.Visible;

        BannerTitleText.Text = banner.Title;
        BannerDescriptionText.Text = banner.Description;

        if (banner.ProgressRatio.HasValue)
        {
            BannerProgressBar.Value = Math.Clamp(banner.ProgressRatio.Value * 100.0, 0.0, 100.0);
            BannerProgressBar.Visibility = Visibility.Visible;
        }
        else
        {
            BannerProgressBar.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrEmpty(banner.SecondaryActionLabel))
        {
            BannerSecondaryButton.Content = banner.SecondaryActionLabel;
            BannerSecondaryButton.Visibility = Visibility.Visible;
        }
        else
        {
            BannerSecondaryButton.Visibility = Visibility.Collapsed;
        }

        BannerPrimaryButton.Content = banner.PrimaryActionLabel;
        BannerPrimaryButton.IsEnabled = !(banner.Kind == OverviewBannerKind.NeedServer
            && ViewModel.ServerState == ServerConnectionState.Wait);

        BannerDismissButton.Visibility = banner.IsDismissible ? Visibility.Visible : Visibility.Collapsed;

        AutomationLiveSetting liveSetting = banner.Kind is OverviewBannerKind.NeedMic or OverviewBannerKind.NeedServer
            ? AutomationLiveSetting.Assertive
            : AutomationLiveSetting.Polite;
        AutomationProperties.SetLiveSetting(OverviewBannerBorder, liveSetting);
        AutomationProperties.SetName(OverviewBannerBorder, $"{banner.Title}，{banner.Description}");

        OverviewBannerBorder.Visibility = Visibility.Visible;
        UsageChart.IsNoticeVisible = true;
    }

    private async void OnBannerPrimaryButtonClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        await ViewModel.ExecuteOverviewBannerPrimaryActionAsync();
    }

    private void OnBannerSecondaryButtonClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.ExecuteOverviewBannerSecondaryAction();
    }

    private void OnBannerDismissButtonClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.DismissOverviewBanner();
    }

    #endregion

    #region KPI Summary & Chart

    private void UpdateKpiAndChart()
    {
        if (ViewModel is null)
        {
            return;
        }

        int rangeDays = (int)ViewModel.OverviewRange;
        HeroRangeLabel.Text = string.Create(CultureInfo.InvariantCulture, $"近 {rangeDays} 天听写");

        IReadOnlyList<DailyWordCount> series = ViewModel.OverviewChartSeries;
        UsageStatistics stats = ViewModel.OverviewStats;

        int rangeWords = series.Count > 0
            ? series.Sum(static d => d.Words)
            : stats.TotalWords;

        HeroWordCountText.Text = MainWindowFormatters.FormatNumberWithCommas(rangeWords);
        AvgWpmValueText.Text = rangeWords > 0 ? ViewModel.FormattedAverageWpm : "—";

        if (rangeWords <= 0)
        {
            TimeSavedValueText.Text = "—";
        }
        else if (rangeWords == stats.TotalWords)
        {
            TimeSavedValueText.Text = ViewModel.FormattedTimeSaved;
        }
        else
        {
            double rangeSavedSec = UsageAnalytics.EstimatedTimeSavedSeconds(rangeWords, stats.AverageWpm);
            TimeSavedValueText.Text = UsageAnalytics.FormatTimeSavedZh(rangeSavedSec, rangeWords);
        }

        StreakValueText.Text = ViewModel.FormattedStreak;

        UsageChart.RangeDays = rangeDays;
        UsageChart.Series = series;
        UsageChart.IsNoticeVisible = ViewModel.OverviewBanner is not null;
    }

    #endregion

    #region Recent List (Max 4 Rows, Hover-Swap Timestamp <-> Copy Button)

    private void RebuildRecentList()
    {
        RecentRowsPanel.Children.Clear();
        _recentRowVisuals.Clear();

        if (ViewModel is null)
        {
            return;
        }

        IReadOnlyList<DictationRecord> recent = ViewModel.RecentRecords;
        bool hasAny = recent.Count > 0;

        ViewAllHistoryLink.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
        RecentEmptyCard.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
        RecentListCard.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;

        if (!hasAny)
        {
            RecentEmptyHintText.Text = ViewModel.EmptyHistoryHintText;
            return;
        }

        Style rowNormalStyle = (Style)Resources["OverviewRowNormalStyle"];
        Style rowHoverStyle = (Style)Resources["OverviewRowHoverStyle"];
        Style dividerStyle = (Style)Resources["OverviewRowDividerStyle"];
        Style flatButtonStyle = (Style)Resources["FlatRowHitButtonStyle"];
        Style? bodyStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bs) ? bs as Style : null;
        Style? captionStyle = Application.Current.Resources.TryGetValue("CaptionTextStyle", out object? cs) ? cs as Style : null;
        Style? subtleIconButtonStyle = Application.Current.Resources.TryGetValue("SubtleIconButtonStyle", out object? sib) ? sib as Style : null;

        int count = Math.Min(4, recent.Count);
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                RecentRowsPanel.Children.Add(new Border { Style = dividerStyle });
            }

            DictationRecord record = recent[i];
            RecentRowVisual visual = BuildRecentRow(
                record,
                rowNormalStyle,
                rowHoverStyle,
                flatButtonStyle,
                bodyStyle,
                captionStyle,
                subtleIconButtonStyle);
            _recentRowVisuals[record.Id] = visual;
            RecentRowsPanel.Children.Add(visual.RowBorder);
        }
    }

    private RecentRowVisual BuildRecentRow(
        DictationRecord record,
        Style rowNormalStyle,
        Style rowHoverStyle,
        Style flatButtonStyle,
        Style? bodyStyle,
        Style? captionStyle,
        Style? subtleIconButtonStyle)
    {
        Grid rowGrid = new()
        {
            ColumnSpacing = 12,
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Main clickable area: 28x28 tile + collapsed single-line text
        Grid mainContentGrid = new()
        {
            ColumnSpacing = 12,
            Height = 40,
        };
        mainContentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainContentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AppTileControl tile = new()
        {
            AppName = record.AppName,
            BundleId = record.BundleId,
            ExecutablePath = AppTileHelper.ResolveExecutablePath(null, record.BundleId, record.AppName) ?? string.Empty,
            TileSize = 28,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(tile, 0);
        mainContentGrid.Children.Add(tile);

        string previewText = MainWindowFormatters.FormatRecordSingleLinePreview(record);
        TextBlock lineText = new()
        {
            Text = previewText,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (bodyStyle is not null)
        {
            lineText.Style = bodyStyle;
        }

        Grid.SetColumn(lineText, 1);
        mainContentGrid.Children.Add(lineText);

        Button openButton = new()
        {
            Style = flatButtonStyle,
            Content = mainContentGrid,
            Tag = record.Id,
        };
        ToolTipService.SetToolTip(openButton, "在历史记录中打开");
        AutomationProperties.SetName(openButton, $"{record.AppName}，{previewText}");
        openButton.Click += OnRecentOpenClick;
        Grid.SetColumn(openButton, 0);
        rowGrid.Children.Add(openButton);

        // Right .swap slot: timestamp <-> Copy icon button
        Grid swapGrid = new()
        {
            VerticalAlignment = VerticalAlignment.Center,
        };

        TextBlock timeText = new()
        {
            Text = MainWindowFormatters.FormatTime(record.CreatedAt),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (captionStyle is not null)
        {
            timeText.Style = captionStyle;
        }

        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(timeText, FontNumeralAlignment.Tabular);
        swapGrid.Children.Add(timeText);

        PathIcon copyIcon = CreateRowIcon(FluentIcons.Copy20Regular);
        PathIcon checkmarkIcon = CreateRowIcon(Checkmark20RegularPath);
        checkmarkIcon.Visibility = Visibility.Collapsed;

        Grid copyIconHost = new()
        {
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        copyIconHost.Children.Add(copyIcon);
        copyIconHost.Children.Add(checkmarkIcon);

        Button copyButton = new()
        {
            Content = copyIconHost,
            Margin = new Thickness(0, 0, -6, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.0,
            IsHitTestVisible = false,
            Tag = record,
        };
        if (subtleIconButtonStyle is not null)
        {
            copyButton.Style = subtleIconButtonStyle;
        }

        AutomationProperties.SetName(copyButton, UiStrings.Get("Common_Copy"));
        ToolTipService.SetToolTip(copyButton, UiStrings.Get("Common_Copy"));
        copyButton.Click += OnRecentCopyClick;
        swapGrid.Children.Add(copyButton);

        Grid.SetColumn(swapGrid, 1);
        rowGrid.Children.Add(swapGrid);

        Border rowBorder = new()
        {
            Style = rowNormalStyle,
            Child = rowGrid,
        };

        RecentRowVisual visual = new(
            record.Id,
            rowBorder,
            timeText,
            copyButton,
            copyIcon,
            checkmarkIcon,
            rowNormalStyle,
            rowHoverStyle);

        rowBorder.PointerEntered += (_, _) =>
        {
            visual.IsPointerOver = true;
            UpdateRecentRowVisual(visual);
        };
        rowBorder.PointerExited += (_, _) =>
        {
            visual.IsPointerOver = false;
            UpdateRecentRowVisual(visual);
        };
        copyButton.GotFocus += (_, _) =>
        {
            visual.IsCopyFocused = true;
            UpdateRecentRowVisual(visual);
        };
        copyButton.LostFocus += (_, _) =>
        {
            visual.IsCopyFocused = false;
            UpdateRecentRowVisual(visual);
        };

        UpdateRecentRowVisual(visual);
        return visual;
    }

    private void UpdateRecentRowVisual(RecentRowVisual visual)
    {
        bool isCopied = _copiedRecordId.HasValue && _copiedRecordId.Value == visual.RecordId;
        bool showCopy = visual.IsPointerOver || visual.IsCopyFocused || isCopied;

        visual.RowBorder.Style = visual.IsPointerOver ? visual.HoverStyle : visual.NormalStyle;
        visual.TimeText.Opacity = showCopy ? 0.0 : 1.0;
        visual.CopyButton.Opacity = showCopy ? 1.0 : 0.0;
        visual.CopyButton.IsHitTestVisible = showCopy;
        visual.CopyIcon.Visibility = isCopied ? Visibility.Collapsed : Visibility.Visible;
        visual.CheckmarkIcon.Visibility = isCopied ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRecentOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long recordId })
        {
            ViewModel?.OpenHistoryForRecord(recordId);
        }
    }

    private void OnRecentCopyClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not Button { Tag: DictationRecord record })
        {
            return;
        }

        // Spec §6.4 edge case: clicking Copy on an unrecognized failed recording opens it in History.
        if (record.IsFailed)
        {
            ViewModel.OpenHistoryForRecord(record.Id);
            return;
        }

        if (ViewModel.CopyHistoryRecordText(record))
        {
            ShowRecentCopyCheckmark(record.Id);
        }
    }

    private void ShowRecentCopyCheckmark(long recordId)
    {
        ClearCopyFeedbackTimer();
        _copiedRecordId = recordId;
        foreach (RecentRowVisual visual in _recentRowVisuals.Values)
        {
            UpdateRecentRowVisual(visual);
        }

        _copyFeedbackTimer = DispatcherQueue.CreateTimer();
        _copyFeedbackTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _copyFeedbackTimer.IsRepeating = false;
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copiedRecordId = null;
            foreach (RecentRowVisual visual in _recentRowVisuals.Values)
            {
                UpdateRecentRowVisual(visual);
            }
        };
        _copyFeedbackTimer.Start();
    }

    private void ClearCopyFeedbackTimer()
    {
        if (_copyFeedbackTimer is not null)
        {
            _copyFeedbackTimer.Stop();
            _copyFeedbackTimer = null;
        }

        _copiedRecordId = null;
    }

    private void OnViewAllHistoryClick(object sender, RoutedEventArgs e)
    {
        ViewModel?.NavigateToTab(AppTab.History);
    }

    #endregion

    #region Top Apps List (Max 4 Rows with Proportional ProgressBar)

    private void RebuildTopAppsList()
    {
        TopAppsRowsPanel.Children.Clear();

        if (ViewModel is null)
        {
            return;
        }

        IReadOnlyList<OverviewTopAppItem> topApps = ViewModel.TopApps;
        bool hasAny = topApps.Count > 0;

        TopAppsEmptyCard.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
        TopAppsListCard.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;

        if (!hasAny)
        {
            return;
        }

        Style rowNormalStyle = (Style)Resources["OverviewRowNormalStyle"];
        Style rowHoverStyle = (Style)Resources["OverviewRowHoverStyle"];
        Style dividerStyle = (Style)Resources["OverviewRowDividerStyle"];
        Style flatButtonStyle = (Style)Resources["FlatRowHitButtonStyle"];
        Style? bodyStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bs) ? bs as Style : null;
        Style? captionStyle = Application.Current.Resources.TryGetValue("CaptionTextStyle", out object? cs) ? cs as Style : null;

        int count = Math.Min(4, topApps.Count);
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                TopAppsRowsPanel.Children.Add(new Border { Style = dividerStyle });
            }

            OverviewTopAppItem app = topApps[i];

            Grid contentGrid = new()
            {
                ColumnSpacing = 12,
                Height = 40,
            };
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            AppTileControl tile = new()
            {
                AppName = app.AppName,
                BundleId = app.BundleId,
                ExecutablePath = app.ExecutablePath,
                TileSize = 28,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            };
            Grid.SetColumn(tile, 0);
            contentGrid.Children.Add(tile);

            StackPanel rightStack = new()
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 4,
            };

            Grid topLine = new();
            topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock nameText = new()
            {
                Text = app.AppName,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (bodyStyle is not null)
            {
                nameText.Style = bodyStyle;
            }

            Grid.SetColumn(nameText, 0);
            topLine.Children.Add(nameText);

            TextBlock countText = new()
            {
                Text = string.Create(CultureInfo.InvariantCulture, $"{app.Count} 次"),
                LineHeight = 20,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (captionStyle is not null)
            {
                countText.Style = captionStyle;
            }

            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(countText, FontNumeralAlignment.Tabular);
            Grid.SetColumn(countText, 1);
            topLine.Children.Add(countText);
            rightStack.Children.Add(topLine);

            ProgressBar bar = new()
            {
                Minimum = 0,
                Maximum = 100,
                Value = Math.Clamp(app.PercentOfTop, 0.0, 100.0),
                IsIndeterminate = false,
                Height = 3,
                IsHitTestVisible = false,
            };
            AutomationProperties.SetAccessibilityView(bar, AccessibilityView.Raw);
            rightStack.Children.Add(bar);

            Grid.SetColumn(rightStack, 1);
            contentGrid.Children.Add(rightStack);

            Button appRowButton = new()
            {
                Style = flatButtonStyle,
                Content = contentGrid,
                Tag = app.AppName,
            };
            ToolTipService.SetToolTip(appRowButton, "查看这个应用的历史");
            AutomationProperties.SetName(appRowButton, $"{app.AppName}，{app.Count} 次");
            appRowButton.Click += OnTopAppRowClick;

            Border rowBorder = new()
            {
                Style = rowNormalStyle,
                Child = appRowButton,
            };
            rowBorder.PointerEntered += (_, _) => rowBorder.Style = rowHoverStyle;
            rowBorder.PointerExited += (_, _) => rowBorder.Style = rowNormalStyle;

            TopAppsRowsPanel.Children.Add(rowBorder);
        }
    }

    private void OnTopAppRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string appName })
        {
            ViewModel?.OpenHistoryForApp(appName);
        }
    }

    #endregion

    private static PathIcon CreateRowIcon(string pathData) =>
        FluentIcons.CreatePathIcon(pathData, displaySize: 16);

    private sealed class RecentRowVisual(
        long recordId,
        Border rowBorder,
        TextBlock timeText,
        Button copyButton,
        PathIcon copyIcon,
        PathIcon checkmarkIcon,
        Style normalStyle,
        Style hoverStyle)
    {
        public long RecordId { get; } = recordId;
        public Border RowBorder { get; } = rowBorder;
        public TextBlock TimeText { get; } = timeText;
        public Button CopyButton { get; } = copyButton;
        public PathIcon CopyIcon { get; } = copyIcon;
        public PathIcon CheckmarkIcon { get; } = checkmarkIcon;
        public Style NormalStyle { get; } = normalStyle;
        public Style HoverStyle { get; } = hoverStyle;
        public bool IsPointerOver { get; set; }
        public bool IsCopyFocused { get; set; }
    }
}
