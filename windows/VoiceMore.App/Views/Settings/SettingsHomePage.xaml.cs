using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Workflow;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Settings Home page displaying the 5 category navigation cards with live issue cues
/// (matching settings-onboarding-tray.md Section 2.1 priority rules verbatim) and the About section.
/// </summary>
public sealed partial class SettingsHomePage : Page, ISettingsSubpage
{
    private SettingsPane? _deferredFocusPane;

    public AppViewModel? ViewModel { get; private set; }
    public bool IsGeneralCueVisible => GeneralCuePanel.Visibility == Visibility.Visible;
    public bool IsKeysCueVisible => KeysCuePanel.Visibility == Visibility.Visible;
    public bool IsInputCueVisible => InputCuePanel.Visibility == Visibility.Visible;
    public bool IsModelsCueVisible => ModelsCuePanel.Visibility == Visibility.Visible;

    public SettingsHomePage()
    {
        InitializeComponent();
        ConfigureActionIcons();
        VersionCard.Description = $"版本 {AppViewModel.AppVersionString}";
        Loaded += OnPageLoaded;
    }

    public void ResetScrollToTop()
    {
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    public void CleanupOnLeave()
    {
        _deferredFocusPane = null;
    }

    public void DetachFromViewModel() => DetachViewModel();

    /// <summary>
    /// Restores keyboard focus to the category card that was opened prior to returning to Settings Home.
    /// </summary>
    public void FocusCategoryCard(SettingsPane pane)
    {
        if (!IsLoaded)
        {
            _deferredFocusPane = pane;
            return;
        }

        Control? card = pane switch
        {
            SettingsPane.General => GeneralCard,
            SettingsPane.Audio => AudioCard,
            SettingsPane.Keys => KeysCard,
            SettingsPane.Input => InputCard,
            SettingsPane.Models => ModelsCard,
            _ => null,
        };

        card?.Focus(FocusState.Programmatic);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachViewModel();
        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;

        ResetScrollToTop();
        SyncCues();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        CleanupOnLeave();
        DetachViewModel();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_deferredFocusPane.HasValue)
        {
            SettingsPane pane = _deferredFocusPane.Value;
            _deferredFocusPane = null;
            FocusCategoryCard(pane);
        }
    }

    private void ConfigureActionIcons()
    {
        GeneralCard.ActionIcon = FluentIcons.CreatePathIcon(FluentIcons.ChevronRight20Regular, displaySize: 16);
        AudioCard.ActionIcon = FluentIcons.CreatePathIcon(FluentIcons.ChevronRight20Regular, displaySize: 16);
        KeysCard.ActionIcon = FluentIcons.CreatePathIcon(FluentIcons.ChevronRight20Regular, displaySize: 16);
        InputCard.ActionIcon = FluentIcons.CreatePathIcon(FluentIcons.ChevronRight20Regular, displaySize: 16);
        ModelsCard.ActionIcon = FluentIcons.CreatePathIcon(FluentIcons.ChevronRight20Regular, displaySize: 16);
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
            case nameof(AppViewModel.MicGranted):
            case nameof(AppViewModel.SettingsGeneralCue):
            case nameof(AppViewModel.HasReceivedRightFn):
            case nameof(AppViewModel.IsRightFnUnverified):
            case nameof(AppViewModel.SettingsKeysCue):
            case nameof(AppViewModel.ImeState):
            case nameof(AppViewModel.SettingsInputCue):
            case nameof(AppViewModel.ServerState):
            case nameof(AppViewModel.ModelDownloadState):
            case nameof(AppViewModel.DownloadPercent):
            case nameof(AppViewModel.DownloadSnapshot):
            case nameof(AppViewModel.SettingsModelsCue):
            case nameof(AppViewModel.Settings):
                SyncCues();
                break;
        }
    }

    private void SyncCues()
    {
        if (ViewModel is null)
        {
            return;
        }

        // 1. 常规: !micOk -> "需要麦克风权限" (with warning icon)
        string? generalCue = ViewModel.SettingsGeneralCue;
        GeneralCueText.Text = generalCue ?? string.Empty;
        GeneralCuePanel.Visibility = string.IsNullOrEmpty(generalCue) ? Visibility.Collapsed : Visibility.Visible;

        // 3. 快捷键与翻译: noFn -> "还没收到过右 Fn" (with warning icon)
        string? keysCue = ViewModel.SettingsKeysCue;
        KeysCueText.Text = keysCue ?? string.Empty;
        KeysCuePanel.Visibility = string.IsNullOrEmpty(keysCue) ? Visibility.Collapsed : Visibility.Visible;

        // 4. 输入: enableLiveCursorDraft && ime != enabled -> "输入法未启用" (with warning icon)
        string? inputCue = ViewModel.SettingsInputCue;
        InputCueText.Text = inputCue ?? string.Empty;
        InputCuePanel.Visibility = string.IsNullOrEmpty(inputCue) ? Visibility.Collapsed : Visibility.Visible;

        // 5. AI 模型: 6-level priority rules (off/wait/none/run/stop/cut) with exact warning icon gating
        SettingsCueInfo? modelsCue = ViewModel.SettingsModelsCue;
        if (modelsCue is null || string.IsNullOrEmpty(modelsCue.Text))
        {
            ModelsCueText.Text = string.Empty;
            ModelsCueWarnIcon.Visibility = Visibility.Collapsed;
            ModelsCuePanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            ModelsCueText.Text = modelsCue.Text;
            ModelsCueWarnIcon.Visibility = modelsCue.ShowWarningIcon ? Visibility.Visible : Visibility.Collapsed;
            ModelsCuePanel.Visibility = Visibility.Visible;
        }
    }

    private void OnGeneralCardClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateToSettings(SettingsPane.General);
    private void OnAudioCardClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateToSettings(SettingsPane.Audio);
    private void OnKeysCardClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateToSettings(SettingsPane.Keys);
    private void OnInputCardClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateToSettings(SettingsPane.Input);
    private void OnModelsCardClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateToSettings(SettingsPane.Models);
    private void OnReplayOnboardingClick(object sender, RoutedEventArgs e) => ViewModel?.RequestOpenOnboarding();
    private void OnOpenGitHubClick(object sender, RoutedEventArgs e) => ViewModel?.OpenGitHub();
}
