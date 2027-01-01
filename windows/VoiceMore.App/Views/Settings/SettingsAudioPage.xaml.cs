using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Models;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Settings › 音频 subpage covering WASAPI microphone selection, real-time 44-bar input level test,
/// whisper mode, hybrid AEC background audio mode, and interaction chimes.
/// </summary>
public sealed partial class SettingsAudioPage : Page, ISettingsSubpage
{
    private const int MeterBarCount = 44;
    private const double IdleBarHeight = 4.0;
    private const double MaxBarHeight = 28.0;

    private readonly Border[] _meterBars = new Border[MeterBarCount];
    private readonly double[] _barPhases = new double[MeterBarCount];
    private readonly double[] _barHeights = new double[MeterBarCount];
    private DispatcherQueueTimer? _meterTimer;
    private double _animationTick;
    private bool _isSyncing;

    public AppViewModel? ViewModel { get; private set; }
    public int MeterBarElementCount => LevelMeterGrid.Children.Count;
    public string MicTestButtonLabel => MicTestButton.Content?.ToString() ?? string.Empty;
    public string BackgroundAudioDescription => BackgroundAudioCard.Description?.ToString() ?? string.Empty;

    public void SelectBackgroundAudioForWalkthrough(BackgroundAudioProcessingMode mode)
    {
        string tag = mode.ToWireValue();
        for (int i = 0; i < BackgroundAudioComboBox.Items.Count; i++)
        {
            if (BackgroundAudioComboBox.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                BackgroundAudioComboBox.SelectedIndex = i;
                return;
            }
        }
    }

    public SettingsAudioPage()
    {
        InitializeComponent();
        BuildLevelMeterBars();
        ActualThemeChanged += OnActualThemeChanged;
    }

    public void ResetScrollToTop()
    {
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    public void CleanupOnLeave()
    {
        StopMeterTimer();
        ViewModel?.StopMicLevelTest();
        SettingsVisualHelpers.CloseComboBoxes(MicrophoneComboBox, BackgroundAudioComboBox);
    }

    public void DetachFromViewModel() => DetachViewModel();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachViewModel();
        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;

        ViewModel.RefreshAudioDevices();
        ResetScrollToTop();
        SyncFromViewModel();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CleanupOnLeave();
        DetachViewModel();
    }

    private void DetachViewModel()
    {
        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyMeterBarColors(ViewModel?.IsMicLevelTesting == true);
    }

    private void BuildLevelMeterBars()
    {
        LevelMeterGrid.Children.Clear();
        LevelMeterGrid.ColumnDefinitions.Clear();

        Brush idleBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "ControlStrongFillColorDefaultBrush");

        for (int i = 0; i < MeterBarCount; i++)
        {
            LevelMeterGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border bar = new()
            {
                Width = 3,
                Height = IdleBarHeight,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = idleBrush,
            };

            Grid.SetColumn(bar, i);
            LevelMeterGrid.Children.Add(bar);
            _meterBars[i] = bar;
            _barPhases[i] = (i * 0.43) + ((i * 29 % 13) * 0.17);
            _barHeights[i] = IdleBarHeight;
        }
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
                SyncFromViewModel();
                break;

            case nameof(AppViewModel.AudioInputDevices):
                SyncMicrophoneList();
                break;

            case nameof(AppViewModel.IsMicLevelTesting):
                SyncMicTestState();
                break;
        }
    }

    private void SyncFromViewModel()
    {
        if (ViewModel is null)
        {
            return;
        }

        AppSettings s = ViewModel.Settings;
        _isSyncing = true;
        try
        {
            SyncMicrophoneListInternal(s.SelectedMicrophoneUID);

            WhisperToggle.IsOn = s.EnableWhisperMode;
            WhisperStateText.Text = s.EnableWhisperMode ? "开" : "关";

            BackgroundAudioCard.Description = s.BackgroundAudioMode.GetZhCaption();
            string bgTag = s.BackgroundAudioMode.ToWireValue();
            for (int i = 0; i < BackgroundAudioComboBox.Items.Count; i++)
            {
                if (BackgroundAudioComboBox.Items[i] is ComboBoxItem item
                    && string.Equals(item.Tag as string, bgTag, StringComparison.OrdinalIgnoreCase))
                {
                    if (BackgroundAudioComboBox.SelectedIndex != i)
                    {
                        BackgroundAudioComboBox.SelectedIndex = i;
                    }

                    break;
                }
            }

            InteractionSoundsToggle.IsOn = s.EnableInteractionSounds;
            InteractionSoundsStateText.Text = s.EnableInteractionSounds ? "开" : "关";
        }
        finally
        {
            _isSyncing = false;
        }

        SyncMicTestState();
    }

    private void SyncMicrophoneList()
    {
        if (ViewModel is null)
        {
            return;
        }

        _isSyncing = true;
        try
        {
            SyncMicrophoneListInternal(ViewModel.Settings.SelectedMicrophoneUID);
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void SyncMicrophoneListInternal(string selectedUid)
    {
        MicrophoneComboBox.Items.Clear();

        ComboBoxItem systemItem = new()
        {
            Content = "跟随系统",
            Tag = string.Empty,
        };
        MicrophoneComboBox.Items.Add(systemItem);

        int selectedIndex = 0;
        if (ViewModel is not null)
        {
            foreach (AudioInputDevice device in ViewModel.AudioInputDevices)
            {
                ComboBoxItem item = new()
                {
                    Content = device.Name,
                    Tag = device.Uid,
                };
                MicrophoneComboBox.Items.Add(item);

                if (!string.IsNullOrEmpty(selectedUid)
                    && string.Equals(device.Uid, selectedUid, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIndex = MicrophoneComboBox.Items.Count - 1;
                }
            }
        }

        // Spec §3.2: If a previously selected microphone is disconnected, temporarily fall back
        // to the Windows default input without overwriting persisted selectedMicrophoneUID.
        MicrophoneComboBox.SelectedIndex = selectedIndex;
    }

    private void SyncMicTestState()
    {
        bool testing = ViewModel?.IsMicLevelTesting == true;
        MicTestButton.Content = testing ? "停止" : "测试";
        ApplyMeterBarColors(testing);

        if (testing)
        {
            StartMeterTimer();
        }
        else
        {
            StopMeterTimer();
            ResetMeterBarsToIdle();
        }
    }

    private void ApplyMeterBarColors(bool live)
    {
        Brush brush = live
            ? SettingsVisualHelpers.ResolveThemeBrush(this, "AppAccentVisualBrush")
            : SettingsVisualHelpers.ResolveThemeBrush(this, "ControlStrongFillColorDefaultBrush");

        for (int i = 0; i < MeterBarCount; i++)
        {
            _meterBars[i].Background = brush;
        }
    }

    private void StartMeterTimer()
    {
        if (_meterTimer is null)
        {
            _meterTimer = DispatcherQueue.CreateTimer();
            _meterTimer.Interval = TimeSpan.FromMilliseconds(33);
            _meterTimer.Tick += OnMeterTimerTick;
        }

        if (!_meterTimer.IsRunning)
        {
            _meterTimer.Start();
        }
    }

    private void StopMeterTimer()
    {
        if (_meterTimer is not null && _meterTimer.IsRunning)
        {
            _meterTimer.Stop();
        }
    }

    private void ResetMeterBarsToIdle()
    {
        for (int i = 0; i < MeterBarCount; i++)
        {
            _barHeights[i] = IdleBarHeight;
            _meterBars[i].Height = IdleBarHeight;
        }
    }

    private void OnMeterTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (ViewModel is null || !ViewModel.IsMicLevelTesting)
        {
            StopMeterTimer();
            ResetMeterBarsToIdle();
            return;
        }

        _animationTick += 0.24;
        double level = Math.Clamp(ViewModel.CurrentMicLevel, 0.0f, 1.0f);
        // Subtle floor shimmer while live monitoring so users see the meter is active even in a quiet room.
        double effectiveLevel = Math.Max(level, 0.08);

        for (int i = 0; i < MeterBarCount; i++)
        {
            double normalizedPos = (double)i / (MeterBarCount - 1);
            double centerWeight = 0.55 + 0.45 * Math.Sin(normalizedPos * Math.PI);
            double wave = 0.5 + 0.5 * Math.Sin(_animationTick * 1.9 + _barPhases[i])
                * Math.Cos(_animationTick * 0.85 - i * 0.21);

            double targetHeight = IdleBarHeight + (MaxBarHeight - IdleBarHeight) * effectiveLevel * centerWeight * (0.35 + 0.65 * wave);
            targetHeight = Math.Clamp(targetHeight, IdleBarHeight, MaxBarHeight);

            double smoothed = _barHeights[i] * 0.45 + targetHeight * 0.55;
            _barHeights[i] = smoothed;
            _meterBars[i].Height = smoothed;
        }
    }

    private async void OnMicrophoneSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        if (MicrophoneComboBox.SelectedItem is ComboBoxItem { Tag: string uid })
        {
            if (string.Equals(ViewModel.Settings.SelectedMicrophoneUID, uid, StringComparison.Ordinal))
            {
                return;
            }

            bool wasTesting = ViewModel.IsMicLevelTesting;
            if (wasTesting)
            {
                ViewModel.StopMicLevelTest();
            }

            ViewModel.UpdateSettings(s => s with { SelectedMicrophoneUID = uid });

            if (wasTesting)
            {
                await ViewModel.ToggleMicLevelTestAsync();
            }
        }
    }

    private async void OnMicTestButtonClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        await ViewModel.ToggleMicLevelTestAsync();
    }

    private void OnWhisperToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = WhisperToggle.IsOn;
        WhisperStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnableWhisperMode = isOn });
    }

    private void OnBackgroundAudioSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        if (BackgroundAudioComboBox.SelectedItem is ComboBoxItem { Tag: string tag }
            && BackgroundAudioProcessingModeExtensions.TryParseWire(tag, out BackgroundAudioProcessingMode mode))
        {
            BackgroundAudioCard.Description = mode.GetZhCaption();
            ViewModel.UpdateSettings(s => s with { BackgroundAudioMode = mode });
        }
    }

    private void OnInteractionSoundsToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = InteractionSoundsToggle.IsOn;
        InteractionSoundsStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnableInteractionSounds = isOn });
    }
}
