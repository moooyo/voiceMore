using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Models;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Settings › 常规 subpage covering startup, tray persistence, theme, history retention &amp; audio quota,
/// learning toggles, microphone permission, and UAC elevation for admin windows.
/// </summary>
public sealed partial class SettingsGeneralPage : Page, ISettingsSubpage
{
    private bool _isSyncing;

    public AppViewModel? ViewModel { get; private set; }

    public void SetKeepRunningForWalkthrough(bool isOn) => KeepRunningToggle.IsOn = isOn;
    public void SetLearnDictForWalkthrough(bool isOn) => LearnDictToggle.IsOn = isOn;
    public void SelectHistoryRetentionForWalkthrough(HistoryRetentionPolicy policy) =>
        SelectComboByTag(HistoryRetentionComboBox, policy.ToWireValue());
    public void SelectAudioArchiveMaxForWalkthrough(int maxMb) =>
        SelectComboByTag(AudioArchiveMaxComboBox, ResolveArchiveBucketTag(maxMb));

    public SettingsGeneralPage()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => SyncFromViewModel();
    }

    public void ResetScrollToTop()
    {
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    public void CleanupOnLeave()
    {
        SettingsVisualHelpers.CloseComboBoxes(
            AppearanceComboBox,
            HistoryRetentionComboBox,
            AudioArchiveMaxComboBox);
    }

    public void DetachFromViewModel() => DetachViewModel();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachViewModel();
        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;

        ViewModel.RefreshAudioArchiveUsage();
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

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
            case nameof(AppViewModel.LaunchAtLogin):
            case nameof(AppViewModel.AudioArchiveUsedMB):
            case nameof(AppViewModel.AudioArchiveUsedBytes):
            case nameof(AppViewModel.MicGranted):
            case nameof(AppViewModel.IsElevated):
                SyncFromViewModel();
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
            SetToggle(LaunchAtLoginToggle, LaunchAtLoginStateText, ViewModel.LaunchAtLogin);
            SetToggle(KeepRunningToggle, KeepRunningStateText, s.KeepRunningOnClose);
            SelectComboByTag(AppearanceComboBox, s.Appearance.ToWireValue());

            SetToggle(IncognitoToggle, IncognitoStateText, s.IncognitoMode);
            SelectComboByTag(HistoryRetentionComboBox, s.HistoryRetention.ToWireValue());

            AudioArchiveCard.Description = string.Create(CultureInfo.InvariantCulture, $"已用 {ViewModel.AudioArchiveUsedMB} MB");
            SelectComboByTag(AudioArchiveMaxComboBox, ResolveArchiveBucketTag(s.AudioArchiveMaxMB));

            SetToggle(LearnDictToggle, LearnDictStateText, s.EnableAutoDictionaryLearning);
            SetToggle(LearnStyleToggle, LearnStyleStateText, s.EnablePersonalStyleLearning);

            MicPermissionCard.Description = ViewModel.MicGranted
                ? "Windows 已允许 Voice More 使用麦克风"
                : "Windows 没有允许 Voice More 使用麦克风";

            bool elevated = ViewModel.IsElevated;
            AdminPermissionCard.Description = elevated
                ? "现在可以直接写入以管理员身份运行的窗口"
                : "Windows 不让普通应用写入这类窗口，成稿会放进剪贴板";
            RestartAdminButton.IsEnabled = !elevated;
            RestartAdminButtonText.Text = elevated ? "已提升" : "以管理员身份重启";
            AdminShieldIcon.Foreground = elevated
                ? SettingsVisualHelpers.ResolveThemeBrush(this, "TextFillColorDisabledBrush")
                : SettingsVisualHelpers.ResolveThemeBrush(this, "AccentFillColorDefaultBrush");
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private static void SetToggle(ToggleSwitch toggle, TextBlock stateLabel, bool isOn)
    {
        toggle.IsOn = isOn;
        stateLabel.Text = isOn ? "开" : "关";
    }

    private static void SelectComboByTag(ComboBox comboBox, string tag)
    {
        for (int i = 0; i < comboBox.Items.Count; i++)
        {
            if (comboBox.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                if (comboBox.SelectedIndex != i)
                {
                    comboBox.SelectedIndex = i;
                }

                return;
            }
        }
    }

    private static string ResolveArchiveBucketTag(int maxMb) => maxMb switch
    {
        <= 100 => "100",
        <= 250 => "250",
        <= 500 => "500",
        _ => "1024",
    };

    private void OnLaunchAtLoginToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool desired = LaunchAtLoginToggle.IsOn;
        ViewModel.LaunchAtLogin = desired;
        // Re-sync in case OS startup registration refused the change.
        SyncFromViewModel();
    }

    private void OnKeepRunningToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = KeepRunningToggle.IsOn;
        KeepRunningStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { KeepRunningOnClose = isOn });
    }

    private void OnAppearanceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        if (AppearanceComboBox.SelectedItem is ComboBoxItem { Tag: string tag }
            && AppAppearanceExtensions.TryParseWire(tag, out AppAppearance appearance))
        {
            ViewModel.SetAppearance(appearance);
        }
    }

    private void OnIncognitoToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = IncognitoToggle.IsOn;
        IncognitoStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { IncognitoMode = isOn });
    }

    private void OnHistoryRetentionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        if (HistoryRetentionComboBox.SelectedItem is ComboBoxItem { Tag: string tag }
            && HistoryRetentionPolicyExtensions.TryParseWire(tag, out HistoryRetentionPolicy policy))
        {
            ViewModel.UpdateSettings(s => s with { HistoryRetention = policy });
            ViewModel.ApplyHistoryRetentionPruning();
        }
    }

    private void OnAudioArchiveMaxSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        if (AudioArchiveMaxComboBox.SelectedItem is ComboBoxItem { Tag: string tag }
            && int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxMb))
        {
            ViewModel.UpdateSettings(s => s with { AudioArchiveMaxMB = maxMb });
            ViewModel.EnforceAudioArchiveBudget();
        }
    }

    private void OnLearnDictToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = LearnDictToggle.IsOn;
        LearnDictStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnableAutoDictionaryLearning = isOn });
    }

    private void OnLearnStyleToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = LearnStyleToggle.IsOn;
        LearnStyleStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnablePersonalStyleLearning = isOn });
    }

    private void OnMicPrivacyClick(object sender, RoutedEventArgs e) =>
        ViewModel?.OpenMicrophonePrivacySettings();

    private void OnRestartAdminClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { IsElevated: false })
        {
            ViewModel.RestartAsAdministrator();
        }
    }
}
