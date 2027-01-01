using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using VoiceMore.Core.Models;
using Windows.Foundation;

namespace VoiceMore.App.Controls;

/// <summary>
/// Custom WinUI 3 daily word-count bar chart for the Overview page (main-window.md Section 6.3).
/// Supports 7-day and 30-day modes, adaptive window-height scaling, keyboard-focusable bars,
/// system-accent 45%/100% highlighting, and horizontally clamped floating tooltips.
/// </summary>
public sealed partial class OverviewChartControl : UserControl
{
    private const double UnselectedBarOpacity = 0.45;
    private const double SelectedBarOpacity = 1.0;
    private const double RightAxisReservedWidth = 48.0;

    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(
        nameof(Series),
        typeof(IReadOnlyList<DailyWordCount>),
        typeof(OverviewChartControl),
        new PropertyMetadata(null, OnDataOrLayoutChanged));

    public static readonly DependencyProperty RangeDaysProperty = DependencyProperty.Register(
        nameof(RangeDays),
        typeof(int),
        typeof(OverviewChartControl),
        new PropertyMetadata(30, OnDataOrLayoutChanged));

    public static readonly DependencyProperty IsNoticeVisibleProperty = DependencyProperty.Register(
        nameof(IsNoticeVisible),
        typeof(bool),
        typeof(OverviewChartControl),
        new PropertyMetadata(false, OnHeightPropertyChanged));

    public static readonly DependencyProperty WindowHeightProperty = DependencyProperty.Register(
        nameof(WindowHeight),
        typeof(double),
        typeof(OverviewChartControl),
        new PropertyMetadata(680.0, OnHeightPropertyChanged));

    private readonly List<Button> _barButtons = [];
    private readonly List<Border> _barFills = [];
    private IReadOnlyList<DailyWordCount> _visibleSeries = [];
    private int _yAxisTop = 400;
    private int? _hoveredIndex;
    private int? _pointerHoveredIndex;
    private int? _focusedIndex;
    private int? _pinnedTooltipIndex;

    public OverviewChartControl()
    {
        InitializeComponent();
        UpdatePlotHeight();
        RebuildChart();
    }

    public double PlotHeight => PlotContainerGrid.Height;
    public int VisibleBarCount => _barButtons.Count;

    public IReadOnlyList<DailyWordCount>? Series
    {
        get => (IReadOnlyList<DailyWordCount>?)GetValue(SeriesProperty);
        set => SetValue(SeriesProperty, value);
    }

    public int RangeDays
    {
        get => (int)GetValue(RangeDaysProperty);
        set => SetValue(RangeDaysProperty, value);
    }

    public bool IsNoticeVisible
    {
        get => (bool)GetValue(IsNoticeVisibleProperty);
        set => SetValue(IsNoticeVisibleProperty, value);
    }

    public double WindowHeight
    {
        get => (double)GetValue(WindowHeightProperty);
        set => SetValue(WindowHeightProperty, value);
    }

    /// <summary>
    /// Programmatically pins or clears the floating hover tooltip for a specific bar index
    /// (used by the UI walkthrough harness to capture deterministic chart tooltip states).
    /// </summary>
    public void ShowTooltipForBarIndex(int? barIndex)
    {
        if (barIndex.HasValue && (barIndex.Value < 0 || barIndex.Value >= _visibleSeries.Count))
        {
            _pinnedTooltipIndex = null;
        }
        else
        {
            _pinnedTooltipIndex = barIndex;
        }

        _pointerHoveredIndex = null;
        _focusedIndex = null;
        SetActiveHoverIndex(_pinnedTooltipIndex);
    }

    /// <summary>
    /// Clears any active hover, focus, or pinned tooltip state so today's bar returns to highlight.
    /// </summary>
    public void ClearHover()
    {
        _pinnedTooltipIndex = null;
        _pointerHoveredIndex = null;
        _focusedIndex = null;
        SetActiveHoverIndex(null);
    }

    private static void OnDataOrLayoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OverviewChartControl control)
        {
            control._pinnedTooltipIndex = null;
            control._pointerHoveredIndex = null;
            control._focusedIndex = null;
            control._hoveredIndex = null;
            control.RebuildChart();
        }
    }

    private static void OnHeightPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is OverviewChartControl control)
        {
            control.UpdatePlotHeight();
            control.UpdateBarHeights();
            control.UpdateTooltipVisual();
        }
    }

    private double ComputePlotHeight()
    {
        double baseHeight = IsNoticeVisible ? 60.0 : 124.0;
        double extraHeight = Math.Clamp(WindowHeight - 680.0, 0.0, 140.0);
        return baseHeight + extraHeight;
    }

    private void UpdatePlotHeight()
    {
        double height = ComputePlotHeight();
        PlotContainerGrid.Height = height;

        TopAxisLabel.Margin = new Thickness(0, -18, 0, 0);
        MidAxisLabel.Margin = new Thickness(0, Math.Round(height * 0.5) - 18, 0, 0);
        BottomAxisLabel.Margin = new Thickness(0, Math.Round(height) - 18, 0, 0);
    }

    private IReadOnlyList<DailyWordCount> ResolveVisibleSeries()
    {
        int desiredDays = RangeDays <= 7 ? 7 : 30;
        IReadOnlyList<DailyWordCount>? source = Series;
        if (source is null || source.Count == 0)
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.Now);
            DateOnly start = today.AddDays(-(desiredDays - 1));
            DailyWordCount[] zeros = new DailyWordCount[desiredDays];
            for (int i = 0; i < desiredDays; i++)
            {
                zeros[i] = new DailyWordCount(start.AddDays(i), 0);
            }

            return zeros;
        }

        if (source.Count > desiredDays)
        {
            int offset = source.Count - desiredDays;
            DailyWordCount[] slice = new DailyWordCount[desiredDays];
            for (int i = 0; i < desiredDays; i++)
            {
                slice[i] = source[offset + i];
            }

            return slice;
        }

        return source;
    }

    private void RebuildChart()
    {
        _visibleSeries = ResolveVisibleSeries();
        int maxVal = 0;
        foreach (DailyWordCount item in _visibleSeries)
        {
            if (item.Words > maxVal)
            {
                maxVal = item.Words;
            }
        }

        _yAxisTop = Math.Max(400, (int)Math.Ceiling(maxVal / 400.0) * 400);
        TopAxisLabel.Text = _yAxisTop.ToString("N0", CultureInfo.InvariantCulture);
        MidAxisLabel.Text = (_yAxisTop / 2).ToString("N0", CultureInfo.InvariantCulture);
        BottomAxisLabel.Text = "0";

        RebuildBars();
        RebuildXAxis();
        UpdateBarHeights();
        UpdateBarHighlights();
        UpdateTooltipVisual();
    }

    private void RebuildBars()
    {
        BarsHostGrid.Children.Clear();
        BarsHostGrid.ColumnDefinitions.Clear();
        _barButtons.Clear();
        _barFills.Clear();

        bool isSevenDay = _visibleSeries.Count <= 7;
        BarsHostGrid.ColumnSpacing = isSevenDay ? 20.0 : 6.0;

        Style barButtonStyle = (Style)Resources["ChartBarButtonStyle"];
        Style barFillStyle = (Style)Resources["ChartBarFillStyle"];

        for (int i = 0; i < _visibleSeries.Count; i++)
        {
            BarsHostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            DailyWordCount entry = _visibleSeries[i];
            int barIndex = i;

            Border fill = new()
            {
                Style = barFillStyle,
                Height = 0,
            };

            Button barButton = new()
            {
                Style = barButtonStyle,
                Content = fill,
                Tag = barIndex,
            };

            string ariaLabel = string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.Date.Month}月{entry.Date.Day}日，{entry.Words} 字");
            AutomationProperties.SetName(barButton, ariaLabel);

            barButton.PointerEntered += OnBarPointerEntered;
            barButton.GotFocus += OnBarGotFocus;
            barButton.LostFocus += OnBarLostFocus;

            Grid.SetColumn(barButton, i);
            BarsHostGrid.Children.Add(barButton);
            _barButtons.Add(barButton);
            _barFills.Add(fill);
        }
    }

    private void RebuildXAxis()
    {
        XAxisHostGrid.Children.Clear();
        XAxisHostGrid.ColumnDefinitions.Clear();

        if (_visibleSeries.Count == 0)
        {
            return;
        }

        Style? captionStyle = Application.Current.Resources.TryGetValue("CaptionTextStyle", out object? cs)
            ? cs as Style
            : null;

        bool isSevenDay = _visibleSeries.Count <= 7;
        if (isSevenDay)
        {
            XAxisHostGrid.ColumnSpacing = 20.0;
            for (int i = 0; i < _visibleSeries.Count; i++)
            {
                XAxisHostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                string labelText = i == _visibleSeries.Count - 1
                    ? "今天"
                    : FormatWeekdayZh(_visibleSeries[i].Date.DayOfWeek);

                TextBlock label = new()
                {
                    Text = labelText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                };
                if (captionStyle is not null)
                {
                    label.Style = captionStyle;
                }

                Grid.SetColumn(label, i);
                XAxisHostGrid.Children.Add(label);
            }
        }
        else
        {
            XAxisHostGrid.ColumnSpacing = 0.0;
            XAxisHostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            XAxisHostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            XAxisHostGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int midIndex = Math.Min(15, _visibleSeries.Count - 1);
            (string Text, HorizontalAlignment Align, int Col)[] labels =
            [
                (FormatMonthDayZh(_visibleSeries[0].Date), HorizontalAlignment.Left, 0),
                (FormatMonthDayZh(_visibleSeries[midIndex].Date), HorizontalAlignment.Center, 1),
                ("今天", HorizontalAlignment.Right, 2),
            ];

            foreach ((string text, HorizontalAlignment align, int col) in labels)
            {
                TextBlock label = new()
                {
                    Text = text,
                    HorizontalAlignment = align,
                    TextWrapping = TextWrapping.NoWrap,
                };
                if (captionStyle is not null)
                {
                    label.Style = captionStyle;
                }

                Grid.SetColumn(label, col);
                XAxisHostGrid.Children.Add(label);
            }
        }
    }

    private void UpdateBarHeights()
    {
        double plotHeight = ComputePlotHeight();
        for (int i = 0; i < _barFills.Count && i < _visibleSeries.Count; i++)
        {
            int words = _visibleSeries[i].Words;
            if (words <= 0 || _yAxisTop <= 0)
            {
                _barFills[i].Height = 0.0;
            }
            else
            {
                double ratio = Math.Clamp((double)words / _yAxisTop, 0.02, 1.0);
                _barFills[i].Height = Math.Round(ratio * plotHeight, 1);
            }
        }
    }

    private void UpdateBarHighlights()
    {
        int highlightedIndex = _hoveredIndex ?? (_visibleSeries.Count - 1);
        for (int i = 0; i < _barFills.Count; i++)
        {
            _barFills[i].Opacity = i == highlightedIndex ? SelectedBarOpacity : UnselectedBarOpacity;
        }
    }

    private void UpdateTooltipVisual()
    {
        if (!_hoveredIndex.HasValue
            || _hoveredIndex.Value < 0
            || _hoveredIndex.Value >= _visibleSeries.Count)
        {
            TooltipCard.Visibility = Visibility.Collapsed;
            return;
        }

        int idx = _hoveredIndex.Value;
        DailyWordCount item = _visibleSeries[idx];

        TooltipDateText.Text = $"{FormatMonthDayZh(item.Date)} {FormatWeekdayZh(item.Date.DayOfWeek)}";
        TooltipValueText.Text = string.Create(CultureInfo.InvariantCulture, $"{item.Words:N0} 字");
        TooltipCard.Visibility = Visibility.Visible;

        double plotWidth = PlotContainerGrid.ActualWidth;
        double plotHeight = ComputePlotHeight();
        if (plotWidth <= RightAxisReservedWidth)
        {
            return;
        }

        TooltipCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipWidth = Math.Max(60.0, TooltipCard.DesiredSize.Width);
        double tipHeight = Math.Max(40.0, TooltipCard.DesiredSize.Height);

        double barsWidth = Math.Max(1.0, plotWidth - RightAxisReservedWidth);
        int count = _visibleSeries.Count;
        double gap = count <= 7 ? 20.0 : 6.0;
        double slotWidth = Math.Max(1.0, (barsWidth - gap * Math.Max(0, count - 1)) / Math.Max(1, count));
        double barCenterX = idx * (slotWidth + gap) + (slotWidth * 0.5);

        // Center tooltip above the bar and clamp horizontally so first/last bars never clip.
        double idealLeft = barCenterX - (tipWidth * 0.5);
        double maxLeft = Math.Max(0.0, plotWidth - tipWidth);
        double clampedLeft = Math.Clamp(idealLeft, 0.0, maxLeft);

        double barHeight = idx < _barFills.Count ? _barFills[idx].Height : 0.0;
        double tipTop = plotHeight - barHeight - 8.0 - tipHeight;
        // Prevent clipping far above the top of the chart card while keeping tooltip above the bar.
        tipTop = Math.Max(-22.0, tipTop);

        Canvas.SetLeft(TooltipCard, Math.Round(clampedLeft));
        Canvas.SetTop(TooltipCard, Math.Round(tipTop));
    }

    private void SetActiveHoverIndex(int? index)
    {
        if (_hoveredIndex == index)
        {
            UpdateTooltipVisual();
            return;
        }

        _hoveredIndex = index;
        UpdateBarHighlights();
        UpdateTooltipVisual();
    }

    private void OnBarPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
        {
            _pinnedTooltipIndex = null;
            _pointerHoveredIndex = index;
            SetActiveHoverIndex(index);
        }
    }

    private void OnBarsHostPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerHoveredIndex = null;
        if (_pinnedTooltipIndex.HasValue)
        {
            SetActiveHoverIndex(_pinnedTooltipIndex);
        }
        else
        {
            SetActiveHoverIndex(_focusedIndex);
        }
    }

    private void OnBarGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index })
        {
            _pinnedTooltipIndex = null;
            _focusedIndex = index;
            SetActiveHoverIndex(index);
        }
    }

    private void OnBarLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index } && _focusedIndex == index)
        {
            _focusedIndex = null;
            SetActiveHoverIndex(_pointerHoveredIndex ?? _pinnedTooltipIndex);
        }
    }

    private void OnPlotContainerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_hoveredIndex.HasValue)
        {
            UpdateTooltipVisual();
        }
    }

    private static string FormatMonthDayZh(DateOnly date) =>
        string.Create(CultureInfo.InvariantCulture, $"{date.Month}月{date.Day}日");

    private static string FormatWeekdayZh(DayOfWeek dayOfWeek) => dayOfWeek switch
    {
        DayOfWeek.Monday => "周一",
        DayOfWeek.Tuesday => "周二",
        DayOfWeek.Wednesday => "周三",
        DayOfWeek.Thursday => "周四",
        DayOfWeek.Friday => "周五",
        DayOfWeek.Saturday => "周六",
        DayOfWeek.Sunday => "周日",
        _ => "周一",
    };
}
