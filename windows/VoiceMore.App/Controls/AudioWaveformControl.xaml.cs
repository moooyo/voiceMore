using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace VoiceMore.App.Controls;

/// <summary>
/// Custom 56-bar audio waveform display for the History detail playback footer (main-window.md Section 7.3).
/// Bars span 3..25px inside a 28px container with 2px gaps; the played portion renders in
/// <c>AccentFillColorDefaultBrush</c> and the unplayed portion in <c>WaveformUnplayedBrush</c>.
/// </summary>
public sealed partial class AudioWaveformControl : UserControl
{
    public const int BarCount = 56;
    private const double MinBarHeight = 3.0;
    private const double MaxBarHeight = 25.0;

    public static readonly DependencyProperty BarsProperty = DependencyProperty.Register(
        nameof(Bars),
        typeof(IReadOnlyList<float>),
        typeof(AudioWaveformControl),
        new PropertyMetadata(null, OnShapePropertyChanged));

    public static readonly DependencyProperty SeedProperty = DependencyProperty.Register(
        nameof(Seed),
        typeof(long),
        typeof(AudioWaveformControl),
        new PropertyMetadata(1L, OnShapePropertyChanged));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress),
        typeof(double),
        typeof(AudioWaveformControl),
        new PropertyMetadata(0.0, OnPlaybackPropertyChanged));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(AudioWaveformControl),
        new PropertyMetadata(false, OnPlaybackPropertyChanged));

    private readonly Border[] _bars = new Border[BarCount];
    private readonly bool[] _playedStates = new bool[BarCount];
    private Style? _playedStyle;
    private Style? _unplayedStyle;

    public AudioWaveformControl()
    {
        InitializeComponent();
        _playedStyle = (Style)Resources["WaveformBarPlayedStyle"];
        _unplayedStyle = (Style)Resources["WaveformBarUnplayedStyle"];
        BuildBars();
        UpdateBarHeights();
        UpdateBarColors(force: true);
    }

    public IReadOnlyList<float>? Bars
    {
        get => (IReadOnlyList<float>?)GetValue(BarsProperty);
        set => SetValue(BarsProperty, value);
    }

    public long Seed
    {
        get => (long)GetValue(SeedProperty);
        set => SetValue(SeedProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    private static void OnShapePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AudioWaveformControl control)
        {
            control.UpdateBarHeights();
        }
    }

    private static void OnPlaybackPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AudioWaveformControl control)
        {
            control.UpdateBarColors(force: false);
        }
    }

    private void BuildBars()
    {
        BarsGrid.Children.Clear();
        BarsGrid.ColumnDefinitions.Clear();

        for (int i = 0; i < BarCount; i++)
        {
            BarsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border bar = new()
            {
                Style = _unplayedStyle,
                Height = MinBarHeight,
            };

            Grid.SetColumn(bar, i);
            BarsGrid.Children.Add(bar);
            _bars[i] = bar;
            _playedStates[i] = false;
        }
    }

    private void UpdateBarHeights()
    {
        IReadOnlyList<float>? source = Bars;
        bool hasRealBars = source is { Count: > 0 };
        double seedVal = Seed == 0 ? 1.0 : Seed;

        for (int i = 0; i < BarCount; i++)
        {
            double normalized;
            if (hasRealBars && source is not null)
            {
                int srcIdx = source.Count == BarCount
                    ? i
                    : Math.Clamp((int)Math.Floor((double)i / BarCount * source.Count), 0, source.Count - 1);
                normalized = Math.Clamp(source[srcIdx], 0.0, 1.0);
            }
            else
            {
                // Deterministic fallback matching AppWindow.dc.html waveform cadence until real PCM bars load.
                normalized = Math.Abs(Math.Sin(i * 0.9 + seedVal) * Math.Cos(i * 0.37 + seedVal * 2.0));
            }

            double height = Math.Round(MinBarHeight + normalized * (MaxBarHeight - MinBarHeight));
            _bars[i].Height = Math.Clamp(height, MinBarHeight, MaxBarHeight);
        }
    }

    private void UpdateBarColors(bool force)
    {
        bool playing = IsPlaying;
        double clampedProgress = Math.Clamp(Progress, 0.0, 1.0);

        for (int i = 0; i < BarCount; i++)
        {
            bool isPlayed = playing && ((double)i / BarCount < clampedProgress);
            if (force || _playedStates[i] != isPlayed)
            {
                _playedStates[i] = isPlayed;
                _bars[i].Style = isPlayed ? _playedStyle : _unplayedStyle;
            }
        }
    }
}
