using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Models;
using VoiceMore.Core.Workflow;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Settings › AI 模型 subpage covering llama.cpp server URL &amp; live status, all 4 conditional InfoBars
/// (offline install chips, pack download/missing progress, remote address warning, outdated version warning),
/// preset/custom ASR &amp; LLM model selectors with 5 custom validation states, forced language, AI polish,
/// global instruction, and startup model preload.
/// </summary>
public sealed partial class SettingsModelsPage : Page, ISettingsSubpage
{
    private const string InstallCommandsClipboardText = "winget install llama.cpp\nllama service start";

    private readonly HashSet<string> _completedCustomModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _uiDispatcher;

    private bool _isSyncing;
    private bool _asrCustomMode;
    private bool _llmCustomMode;
    private string _asrCustomDraft = string.Empty;
    private string _llmCustomDraft = string.Empty;
    private bool _asrLoadingPreset;
    private bool _llmLoadingPreset;
    private string? _pendingCustomAsrDownloadId;
    private string? _pendingCustomLlmDownloadId;
    private string _lastObservedAsrModelId = string.Empty;
    private string _lastObservedLlmModelId = string.Empty;

    public AppViewModel? ViewModel { get; private set; }
    public bool IsOfflineBannerVisible => OfflineInfoBar.Visibility == Visibility.Visible;
    public bool IsModelDownloadBannerVisible => ModelDownloadInfoBar.Visibility == Visibility.Visible;
    public bool IsRemoteBannerVisible => RemoteAddressInfoBar.Visibility == Visibility.Visible;
    public bool IsOutdatedBannerVisible => OutdatedVersionInfoBar.Visibility == Visibility.Visible;
    public string ModelDownloadActionLabel => ModelDownloadActionButton.Content?.ToString() ?? string.Empty;
    public string LlmModelStatusLabel => LlmModelStatusText.Text;
    public bool IsLlmDownloadCustomVisible => LlmDownloadCustomButton.Visibility == Visibility.Visible;

    public void TriggerCopyInstallCommandsForWalkthrough() =>
        OnCopyInstallCommandsClick(CopyCommandsButton, new RoutedEventArgs());

    public void EnterCustomModelModeForWalkthrough(bool isAsr) =>
        EnterCustomModelMode(isAsr);

    public void SetCustomModelDraftForWalkthrough(bool isAsr, string draft) =>
        HandleCustomModelDraftChanged(isAsr, draft);

    public Task SelectPresetModelForWalkthroughAsync(ModelPresetInfo preset, bool isAsr) =>
        SelectPresetModelAsync(preset, isAsr);

    public SettingsModelsPage()
    {
        InitializeComponent();
        _uiDispatcher = DispatcherQueue;
        ActualThemeChanged += OnActualThemeChanged;
    }

    public void ResetScrollToTop()
    {
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    public void CleanupOnLeave()
    {
        AsrModelMenuFlyout.Hide();
        LlmModelMenuFlyout.Hide();
        SettingsVisualHelpers.CloseComboBoxes(ForcedLanguageComboBox);
    }

    public void DetachFromViewModel() => DetachViewModel();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachViewModel();
        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;
        ViewModel.ModelDownloadManager.DownloadCompleted += HandleModelDownloadCompleted;

        InitializeCustomModeFromSettings(ViewModel.Settings);
        ResetScrollToTop();
        SyncAllFromViewModel(updateUrlTextBox: true);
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
            ViewModel.ModelDownloadManager.DownloadCompleted -= HandleModelDownloadCompleted;
        }
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        SyncServerRow(updateUrlTextBox: false);
        SyncModelSelectors();
    }

    private void InitializeCustomModeFromSettings(AppSettings s)
    {
        _lastObservedAsrModelId = s.AsrModelID;
        _asrCustomMode = ModelPresetInfo.FindByShortOrFullId(s.AsrModelID, isAsr: true) is null;
        _asrCustomDraft = _asrCustomMode ? s.AsrModelID : string.Empty;

        _lastObservedLlmModelId = s.LlmModelID;
        _llmCustomMode = ModelPresetInfo.FindByShortOrFullId(s.LlmModelID, isAsr: false) is null;
        _llmCustomDraft = _llmCustomMode ? s.LlmModelID : string.Empty;
    }

    private void SyncExternalModelIdChanges(AppSettings s)
    {
        if (!string.Equals(_lastObservedAsrModelId, s.AsrModelID, StringComparison.Ordinal))
        {
            _lastObservedAsrModelId = s.AsrModelID;
            bool isCustom = ModelPresetInfo.FindByShortOrFullId(s.AsrModelID, isAsr: true) is null;
            _asrCustomMode = isCustom;
            _asrCustomDraft = isCustom ? s.AsrModelID : string.Empty;
        }

        if (!string.Equals(_lastObservedLlmModelId, s.LlmModelID, StringComparison.Ordinal))
        {
            _lastObservedLlmModelId = s.LlmModelID;
            bool isCustom = ModelPresetInfo.FindByShortOrFullId(s.LlmModelID, isAsr: false) is null;
            _llmCustomMode = isCustom;
            _llmCustomDraft = isCustom ? s.LlmModelID : string.Empty;
        }
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
                if (ViewModel is not null)
                {
                    SyncExternalModelIdChanges(ViewModel.Settings);
                }

                SyncAllFromViewModel(updateUrlTextBox: ServerUrlTextBox.FocusState == FocusState.Unfocused);
                break;

            case nameof(AppViewModel.ServerState):
            case nameof(AppViewModel.IsOutdatedLlamaServer):
            case nameof(AppViewModel.LlamaServerVersion):
            case nameof(AppViewModel.ServerModels):
            case nameof(AppViewModel.ModelDownloadState):
            case nameof(AppViewModel.DownloadSnapshot):
            case nameof(AppViewModel.DownloadPercent):
            case nameof(AppViewModel.DownloadGotGB):
            case nameof(AppViewModel.DownloadTotalGB):
            case nameof(AppViewModel.DownloadEtaMinutes):
            case nameof(AppViewModel.SelectedModelPack):
                SyncServerRow(updateUrlTextBox: false);
                SyncConditionalBanners();
                SyncModelSelectors();
                break;
        }
    }

    private void HandleModelDownloadCompleted(ModelDownloadCompletedEventArgs args)
    {
        _uiDispatcher.TryEnqueue(async () =>
        {
            if (ViewModel is null) return;

            foreach (string id in args.CompletedModelIds)
            {
                _completedCustomModels.Add(id);
            }

            if (!string.IsNullOrEmpty(_pendingCustomAsrDownloadId)
                && args.CompletedModelIds.Any(id => MatchesModelId(id, _pendingCustomAsrDownloadId, isAsr: true)))
            {
                string readyId = _pendingCustomAsrDownloadId;
                _pendingCustomAsrDownloadId = null;
                _completedCustomModels.Add(readyId);
                ViewModel.UpdateSettings(s => s with { AsrModelID = readyId });
            }

            if (!string.IsNullOrEmpty(_pendingCustomLlmDownloadId)
                && args.CompletedModelIds.Any(id => MatchesModelId(id, _pendingCustomLlmDownloadId, isAsr: false)))
            {
                string readyId = _pendingCustomLlmDownloadId;
                _pendingCustomLlmDownloadId = null;
                _completedCustomModels.Add(readyId);
                ViewModel.UpdateSettings(s => s with { LlmModelID = readyId });
            }

            if (ViewModel.ServerState == ServerConnectionState.On)
            {
                await RefreshServerModelsBestEffortAsync();
            }

            SyncConditionalBanners();
            SyncModelSelectors();
        });
    }

    private void SyncAllFromViewModel(bool updateUrlTextBox)
    {
        if (ViewModel is null)
        {
            return;
        }

        AppSettings s = ViewModel.Settings;
        _isSyncing = true;
        try
        {
            SyncServerRow(updateUrlTextBox);
            SyncConditionalBanners();
            SyncModelSelectors();
            SyncForcedLanguage(s);

            LlmRewriteToggle.IsOn = s.EnableLLMRewrite;
            LlmRewriteStateText.Text = s.EnableLLMRewrite ? "开" : "关";
            LlmRewriteCard.Description = s.EnableLLMRewrite
                ? "去掉语气词和改口，补好标点与分段"
                : "已关闭，翻译和选区改写仍会用到模型";

            if (!string.Equals(GlobalInstructionTextBox.Text, s.CustomGlobalInstruction, StringComparison.Ordinal))
            {
                GlobalInstructionTextBox.Text = s.CustomGlobalInstruction;
            }

            AutoPreloadToggle.IsOn = s.EnableAutoPreload;
            AutoPreloadStateText.Text = s.EnableAutoPreload ? "开" : "关";
        }
        finally
        {
            _isSyncing = false;
        }
    }

    #region Server Address & Conditional Banners

    private void SyncServerRow(bool updateUrlTextBox)
    {
        if (ViewModel is null) return;

        if (updateUrlTextBox && !string.Equals(ServerUrlTextBox.Text, ViewModel.Settings.LlamaBaseURL, StringComparison.Ordinal))
        {
            ServerUrlTextBox.Text = ViewModel.Settings.LlamaBaseURL;
        }

        ServerConnectionState state = ViewModel.ServerState;
        ReconnectButton.IsEnabled = state != ServerConnectionState.Wait;

        (string statusText, string dotBrushKey) = state switch
        {
            ServerConnectionState.On => ("已连接", "SystemFillColorSuccessBrush"),
            ServerConnectionState.Wait => ("正在连接…", "ControlStrongFillColorDefaultBrush"),
            _ => ("未连接", "SystemFillColorCautionBrush"),
        };

        ServerStatusText.Text = statusText;
        ServerStatusDot.Fill = SettingsVisualHelpers.ResolveThemeBrush(this, dotBrushKey);
    }

    private void SyncConditionalBanners()
    {
        if (ViewModel is null) return;

        ServerConnectionState server = ViewModel.ServerState;
        ModelCollectionState modelState = ViewModel.ModelDownloadState;

        // 1. Offline Warning (SetOffline)
        bool showOffline = server == ServerConnectionState.Off;
        OfflineInfoBar.Visibility = showOffline ? Visibility.Visible : Visibility.Collapsed;

        // 2. Missing / Downloading / Paused / Interrupted Model Banner (SetNoModel)
        bool showModelBanner = server == ServerConnectionState.On && modelState != ModelCollectionState.Ready;
        if (!showModelBanner)
        {
            ModelDownloadInfoBar.IsOpen = false;
            ModelDownloadInfoBar.Visibility = Visibility.Collapsed;
            ModelDownloadProgressBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            double gotGb = ViewModel.DownloadGotGB;
            double totalGb = ViewModel.DownloadTotalGB;
            int pct = Math.Clamp(ViewModel.DownloadPercent, 0, 100);
            int etaMins = Math.Max(1, ViewModel.DownloadEtaMinutes);

            switch (modelState)
            {
                case ModelCollectionState.None:
                    ModelDownloadInfoBar.Severity = InfoBarSeverity.Warning;
                    ModelDownloadInfoBar.Title = "还没有模型";
                    ModelDownloadInfoBar.Message = string.Create(
                        CultureInfo.InvariantCulture,
                        $"下载识别和润色模型后才能听写，共 {totalGb:0.0} GB。");
                    ModelDownloadProgressBar.Visibility = Visibility.Collapsed;
                    ModelDownloadActionButton.Content = "下载";
                    break;

                case ModelCollectionState.Run:
                    ModelDownloadInfoBar.Severity = InfoBarSeverity.Informational;
                    ModelDownloadInfoBar.Title = "正在下载模型";
                    ModelDownloadInfoBar.Message = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{gotGb:0.0} / {totalGb:0.0} GB，还要约 {etaMins} 分钟");
                    ModelDownloadProgressBar.Value = pct;
                    ModelDownloadProgressBar.Visibility = Visibility.Visible;
                    ModelDownloadActionButton.Content = "暂停";
                    break;

                case ModelCollectionState.Stop:
                    ModelDownloadInfoBar.Severity = InfoBarSeverity.Warning;
                    ModelDownloadInfoBar.Title = "下载已暂停";
                    ModelDownloadInfoBar.Message = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{gotGb:0.0} / {totalGb:0.0} GB");
                    ModelDownloadProgressBar.Value = pct;
                    ModelDownloadProgressBar.Visibility = Visibility.Visible;
                    ModelDownloadActionButton.Content = "继续";
                    break;

                case ModelCollectionState.Cut:
                    ModelDownloadInfoBar.Severity = InfoBarSeverity.Warning;
                    ModelDownloadInfoBar.Title = "下载中断了";
                    ModelDownloadInfoBar.Message = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{gotGb:0.0} / {totalGb:0.0} GB");
                    ModelDownloadProgressBar.Value = pct;
                    ModelDownloadProgressBar.Visibility = Visibility.Visible;
                    ModelDownloadActionButton.Content = "继续";
                    break;
            }

            ModelDownloadInfoBar.Visibility = Visibility.Visible;
            ModelDownloadInfoBar.IsOpen = true;
        }

        // 3. Remote Address Warning (SetRemote)
        bool showRemote = server != ServerConnectionState.Off
            && !AppStatusEvaluator.IsLocalAddress(ViewModel.Settings.LlamaBaseURL);
        RemoteAddressInfoBar.Visibility = showRemote ? Visibility.Visible : Visibility.Collapsed;
        RemoteAddressInfoBar.IsOpen = showRemote;

        // 4. Outdated llama.cpp Version Warning (post-2026-12-21 required)
        bool showOutdated = server == ServerConnectionState.On && ViewModel.IsOutdatedLlamaServer;
        if (showOutdated)
        {
            OutdatedVersionInfoBar.Message = string.IsNullOrWhiteSpace(ViewModel.LlamaServerVersion)
                ? "请更新到 2026-12-21 之后的版本，否则词典热词和识别语言设置可能无法生效。"
                : $"当前版本（{ViewModel.LlamaServerVersion}）早于 2026-12-21，词典热词和识别语言设置可能无法生效，请更新 llama.cpp。";
        }

        OutdatedVersionInfoBar.Visibility = showOutdated ? Visibility.Visible : Visibility.Collapsed;
        OutdatedVersionInfoBar.IsOpen = showOutdated;
    }

    private async Task CommitUrlAndReconnectAsync(bool forceReconnect)
    {
        if (ViewModel is null) return;

        string trimmed = ServerUrlTextBox.Text.Trim();
        string saved = ViewModel.Settings.LlamaBaseURL;

        if (!string.IsNullOrEmpty(trimmed))
        {
            string normalized = LlamaCppClient.NormalizedRootUrl(trimmed) ?? trimmed;
            if (!string.Equals(normalized, saved, StringComparison.Ordinal))
            {
                ViewModel.UpdateSettings(s => s with { LlamaBaseURL = normalized });
                await ViewModel.CheckServerConnectionAsync();
                return;
            }
        }
        else if (!forceReconnect)
        {
            ServerUrlTextBox.Text = saved;
            return;
        }

        if (forceReconnect)
        {
            await ViewModel.CheckServerConnectionAsync();
        }
    }

    private void OnServerUrlPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            // Blur the TextBox (which triggers LostFocus -> reconnect if URL changed).
            ReconnectButton.Focus(FocusState.Programmatic);
        }
    }

    private async void OnServerUrlLostFocus(object sender, RoutedEventArgs e)
    {
        if (_isSyncing) return;
        await CommitUrlAndReconnectAsync(forceReconnect: false);
    }

    private async void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        await CommitUrlAndReconnectAsync(forceReconnect: true);
    }

    private void OnCopyInstallCommandsClick(object sender, RoutedEventArgs e)
    {
        try
        {
            ITextInjector? textInjector = App.Current.Services.GetService<ITextInjector>();
            if (textInjector is not null)
            {
                textInjector.CopyToClipboard(InstallCommandsClipboardText);
            }
            else if (!App.Current.LaunchOptions.IsUiWalkthrough)
            {
                DataPackage package = new();
                package.SetText(InstallCommandsClipboardText);
                Clipboard.SetContent(package);
                Clipboard.Flush();
            }
        }
        catch
        {
            // Ignore clipboard contention errors while still surfacing user feedback.
        }

        ViewModel?.ShowToast("已复制命令");
    }

    private async void OnModelDownloadActionClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;

        switch (ViewModel.ModelDownloadState)
        {
            case ModelCollectionState.None:
                await ViewModel.StartPackDownloadAsync(ViewModel.SelectedModelPack);
                break;

            case ModelCollectionState.Run:
                await ViewModel.PauseModelDownloadAsync();
                break;

            case ModelCollectionState.Stop:
            case ModelCollectionState.Cut:
                await ViewModel.ResumeModelDownloadAsync();
                break;
        }
    }

    #endregion

    #region Model Preset & Custom ID Selectors

    private void SyncModelSelectors()
    {
        if (ViewModel is null) return;

        SyncSingleModelSelector(
            isAsr: true,
            persistedModelId: ViewModel.Settings.AsrModelID,
            isCustomMode: _asrCustomMode,
            customDraft: _asrCustomDraft,
            isLocallyLoading: _asrLoadingPreset,
            statusTextBlock: AsrModelStatusText,
            customTextBox: AsrCustomModelTextBox,
            downloadButton: AsrDownloadCustomButton,
            dropDownButton: AsrModelDropDownButton,
            dropDownText: AsrModelDropDownText);

        SyncSingleModelSelector(
            isAsr: false,
            persistedModelId: ViewModel.Settings.LlmModelID,
            isCustomMode: _llmCustomMode,
            customDraft: _llmCustomDraft,
            isLocallyLoading: _llmLoadingPreset,
            statusTextBlock: LlmModelStatusText,
            customTextBox: LlmCustomModelTextBox,
            downloadButton: LlmDownloadCustomButton,
            dropDownButton: LlmModelDropDownButton,
            dropDownText: LlmModelDropDownText);
    }

    private void SyncSingleModelSelector(
        bool isAsr,
        string persistedModelId,
        bool isCustomMode,
        string customDraft,
        bool isLocallyLoading,
        TextBlock statusTextBlock,
        TextBox customTextBox,
        Button downloadButton,
        DropDownButton dropDownButton,
        TextBlock dropDownText)
    {
        if (ViewModel is null) return;

        Brush secondaryBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "TextFillColorSecondaryBrush");
        Brush warnBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "SystemFillColorCautionBrush");

        if (isCustomMode)
        {
            dropDownButton.MinWidth = 104;
            dropDownText.Text = "自定义";
            customTextBox.Visibility = Visibility.Visible;

            if (!string.Equals(customTextBox.Text, customDraft, StringComparison.Ordinal))
            {
                bool prevSync = _isSyncing;
                _isSyncing = true;
                try
                {
                    customTextBox.Text = customDraft;
                }
                finally
                {
                    _isSyncing = prevSync;
                }
            }

            string trimmed = customDraft.Trim();

            // Spec §3.5.4 — All 5 Custom Model States:
            if (string.IsNullOrEmpty(trimmed))
            {
                // State 1: Empty input -> retain previous active model.
                SetStatusCaption(statusTextBlock, "继续使用原来的模型", secondaryBrush);
                downloadButton.Visibility = Visibility.Collapsed;
                return;
            }

            if (!LlamaCppClient.ValidateCustomModelId(trimmed))
            {
                // State 2: Non-empty, fails format regex.
                SetStatusCaption(statusTextBlock, "格式：作者/仓库名:量化", secondaryBrush);
                downloadButton.Visibility = Visibility.Collapsed;
                return;
            }

            if (TryGetDownloadingProgress(trimmed, isAsr, out int downloadingPct))
            {
                // State 4: Actively downloading this custom model.
                SetStatusCaption(
                    statusTextBlock,
                    string.Create(CultureInfo.InvariantCulture, $"正在下载 {downloadingPct}%"),
                    secondaryBrush);
                downloadButton.Visibility = Visibility.Collapsed;
                return;
            }

            if (ViewModel.ServerState != ServerConnectionState.On)
            {
                SetStatusCaption(statusTextBlock, string.Empty, secondaryBrush);
                downloadButton.Visibility = Visibility.Collapsed;
                return;
            }

            LlamaModelInfo? serverEntry = FindServerModelEntry(trimmed, isAsr);
            bool isPresentOnServer = (serverEntry is not null && serverEntry.Status is not (LlamaModelStatus.Downloading or LlamaModelStatus.Incomplete or LlamaModelStatus.Unknown))
                || _completedCustomModels.Contains(trimmed)
                || IsTrackedCompleted(trimmed);

            if (isPresentOnServer)
            {
                // State 5: Present & ready/loaded on llama.cpp.
                string presentCaption = serverEntry?.Status == LlamaModelStatus.Loading
                    ? "正在载入…"
                    : (serverEntry?.Status == LlamaModelStatus.Loaded || ViewModel.Settings.EnableAutoPreload || _completedCustomModels.Contains(trimmed)
                        ? "已载入"
                        : "用到时再载入");
                SetStatusCaption(statusTextBlock, presentCaption, secondaryBrush);
                downloadButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                // State 3: Valid format, missing on llama.cpp -> warning + "下载" button.
                SetStatusCaption(statusTextBlock, "llama.cpp 上没有这个模型", warnBrush);
                downloadButton.Visibility = Visibility.Visible;
            }

            return;
        }

        // Preset Mode
        dropDownButton.MinWidth = 240;
        ModelPresetInfo? matchedPreset = ModelPresetInfo.FindByShortOrFullId(persistedModelId, isAsr);
        dropDownText.Text = matchedPreset?.ShortName ?? persistedModelId;
        customTextBox.Visibility = Visibility.Collapsed;
        downloadButton.Visibility = Visibility.Collapsed;

        string presetCaption = ResolvePresetRowCaption(persistedModelId, isAsr, isLocallyLoading);
        SetStatusCaption(statusTextBlock, presetCaption, secondaryBrush);
    }

    private string ResolvePresetRowCaption(string modelId, bool isAsr, bool isLocallyLoading)
    {
        if (ViewModel is null || ViewModel.ServerState != ServerConnectionState.On)
        {
            return string.Empty;
        }

        if (TryGetDownloadingProgress(modelId, isAsr, out _))
        {
            return "正在下载";
        }

        LlamaModelInfo? serverEntry = FindServerModelEntry(modelId, isAsr);
        if (serverEntry is not null)
        {
            return serverEntry.Status switch
            {
                LlamaModelStatus.Downloading => "正在下载",
                LlamaModelStatus.Incomplete => "未下载",
                LlamaModelStatus.Loading => "正在载入…",
                LlamaModelStatus.Loaded => "已载入",
                LlamaModelStatus.Unloaded or LlamaModelStatus.Sleeping => isLocallyLoading
                    ? "正在载入…"
                    : (ViewModel.Settings.EnableAutoPreload ? "已载入" : "用到时再载入"),
                _ => "未下载",
            };
        }

        if (ViewModel.ModelDownloadState == ModelCollectionState.Run)
        {
            return "正在下载";
        }

        if (ViewModel.ModelDownloadState != ModelCollectionState.Ready)
        {
            return "未下载";
        }

        if (isLocallyLoading)
        {
            return "正在载入…";
        }

        return ViewModel.Settings.EnableAutoPreload ? "已载入" : "用到时再载入";
    }

    private string ResolveMenuPresetStatusSubtext(ModelPresetInfo preset, string activeModelId, bool isAsr, bool isLocallyLoading)
    {
        if (ViewModel is null || ViewModel.ServerState != ServerConnectionState.On)
        {
            return string.Empty;
        }

        bool isActive = MatchesModelId(activeModelId, preset.ShortName, isAsr);
        LlamaModelInfo? serverEntry = FindServerModelEntry(preset.ShortName, isAsr);

        if (serverEntry is not null)
        {
            return serverEntry.Status switch
            {
                LlamaModelStatus.Loaded => "已载入",
                LlamaModelStatus.Loading => "正在载入",
                LlamaModelStatus.Unloaded or LlamaModelStatus.Sleeping => isActive && isLocallyLoading
                    ? "正在载入"
                    : "未载入",
                LlamaModelStatus.Downloading or LlamaModelStatus.Incomplete => "未下载",
                _ => "未下载",
            };
        }

        // Fallback when ServerModels list is empty (e.g., deterministic walkthrough snapshot).
        if (ViewModel.ModelDownloadState != ModelCollectionState.Ready)
        {
            return "未下载";
        }

        if (!isActive)
        {
            return "未载入";
        }

        if (isLocallyLoading)
        {
            return "正在载入";
        }

        return ViewModel.Settings.EnableAutoPreload ? "已载入" : "未载入";
    }

    private void PopulateModelMenu(MenuFlyout flyout, bool isAsr)
    {
        flyout.Items.Clear();
        if (ViewModel is null) return;

        IReadOnlyList<ModelPresetInfo> presets = isAsr ? ModelPresetInfo.AsrPresets : ModelPresetInfo.LlmPresets;
        string currentId = isAsr ? ViewModel.Settings.AsrModelID : ViewModel.Settings.LlmModelID;
        bool isCustomMode = isAsr ? _asrCustomMode : _llmCustomMode;
        bool isLocallyLoading = isAsr ? _asrLoadingPreset : _llmLoadingPreset;
        string groupName = isAsr ? "AsrModelPresetGroup" : "LlmModelPresetGroup";

        foreach (ModelPresetInfo preset in presets)
        {
            ModelPresetInfo captured = preset;
            string subtext = ResolveMenuPresetStatusSubtext(captured, currentId, isAsr, isLocallyLoading);

            RadioMenuFlyoutItem item = new()
            {
                GroupName = groupName,
                Text = captured.ShortName,
                IsChecked = !isCustomMode && MatchesModelId(currentId, captured.ShortName, isAsr),
            };

            if (!string.IsNullOrEmpty(subtext))
            {
                item.KeyboardAcceleratorTextOverride = subtext;
            }

            item.Click += (_, _) => _ = SelectPresetModelAsync(captured, isAsr);
            flyout.Items.Add(item);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());

        RadioMenuFlyoutItem customItem = new()
        {
            GroupName = groupName,
            Text = "输入模型 ID…",
            IsChecked = isCustomMode,
        };
        customItem.Click += (_, _) => EnterCustomModelMode(isAsr);
        flyout.Items.Add(customItem);
    }

    private async Task SelectPresetModelAsync(ModelPresetInfo preset, bool isAsr)
    {
        if (ViewModel is null) return;

        string previousId = isAsr ? ViewModel.Settings.AsrModelID : ViewModel.Settings.LlmModelID;
        bool changed = !MatchesModelId(previousId, preset.ShortName, isAsr);

        if (isAsr)
        {
            _asrCustomMode = false;
            _asrCustomDraft = string.Empty;
        }
        else
        {
            _llmCustomMode = false;
            _llmCustomDraft = string.Empty;
        }

        ViewModel.UpdateSettings(s => isAsr
            ? s with { AsrModelID = preset.ShortName }
            : s with { LlmModelID = preset.ShortName });

        if (changed && ViewModel.Settings.EnableAutoPreload && ViewModel.ServerState == ServerConnectionState.On)
        {
            SetLocalLoading(isAsr, true);
            SyncModelSelectors();

            try
            {
                ILlamaCppClient? llamaClient = App.Current.Services.GetService<ILlamaCppClient>();
                if (llamaClient is not null)
                {
                    await llamaClient.LoadModelAsync(ViewModel.Settings.LlamaBaseURL, preset.FullModelId);
                }

                await RefreshServerModelsBestEffortAsync();
            }
            catch
            {
                // Best-effort preload; status reconciles below.
            }
            finally
            {
                SetLocalLoading(isAsr, false);
                SyncModelSelectors();
            }
        }
        else
        {
            SyncModelSelectors();
        }
    }

    private void EnterCustomModelMode(bool isAsr)
    {
        if (isAsr)
        {
            if (!_asrCustomMode)
            {
                _asrCustomMode = true;
                _asrCustomDraft = string.Empty;
            }
        }
        else
        {
            if (!_llmCustomMode)
            {
                _llmCustomMode = true;
                _llmCustomDraft = string.Empty;
            }
        }

        SyncModelSelectors();

        TextBox targetBox = isAsr ? AsrCustomModelTextBox : LlmCustomModelTextBox;
        DispatcherQueue.TryEnqueue(() => targetBox.Focus(FocusState.Programmatic));
    }

    private void HandleCustomModelDraftChanged(bool isAsr, string newText)
    {
        if (_isSyncing || ViewModel is null) return;

        if (isAsr)
        {
            _asrCustomDraft = newText;
        }
        else
        {
            _llmCustomDraft = newText;
        }

        string trimmed = newText.Trim();
        // Spec §3.5.4: Retain previous active model until a valid custom model is ready on llama.cpp.
        if (LlamaCppClient.ValidateCustomModelId(trimmed) && ViewModel.ServerState == ServerConnectionState.On)
        {
            LlamaModelInfo? serverEntry = FindServerModelEntry(trimmed, isAsr);
            bool readyOnServer = (serverEntry is not null && serverEntry.Status is not (LlamaModelStatus.Downloading or LlamaModelStatus.Incomplete or LlamaModelStatus.Unknown))
                || _completedCustomModels.Contains(trimmed)
                || IsTrackedCompleted(trimmed);

            if (readyOnServer)
            {
                ViewModel.UpdateSettings(s => isAsr
                    ? s with { AsrModelID = trimmed }
                    : s with { LlmModelID = trimmed });
            }
        }

        SyncModelSelectors();
    }

    private async Task StartCustomModelDownloadAsync(bool isAsr)
    {
        if (ViewModel is null) return;

        string trimmed = (isAsr ? _asrCustomDraft : _llmCustomDraft).Trim();
        if (!LlamaCppClient.ValidateCustomModelId(trimmed))
        {
            return;
        }

        if (isAsr)
        {
            _pendingCustomAsrDownloadId = trimmed;
        }
        else
        {
            _pendingCustomLlmDownloadId = trimmed;
        }

        await ViewModel.StartSingleModelDownloadAsync(trimmed, isAsr);
        SyncModelSelectors();
    }

    private async Task RefreshServerModelsBestEffortAsync()
    {
        if (ViewModel is null) return;
        try
        {
            ILlamaCppClient? llamaClient = App.Current.Services.GetService<ILlamaCppClient>();
            if (llamaClient is not null)
            {
                ViewModel.ServerModels = await llamaClient.ListModelsAsync(ViewModel.Settings.LlamaBaseURL);
            }
        }
        catch
        {
            // Ignore transient refresh failures.
        }
    }

    private void SetLocalLoading(bool isAsr, bool value)
    {
        if (isAsr)
        {
            _asrLoadingPreset = value;
        }
        else
        {
            _llmLoadingPreset = value;
        }
    }

    private LlamaModelInfo? FindServerModelEntry(string shortOrFullId, bool isAsr)
    {
        if (ViewModel is null || string.IsNullOrWhiteSpace(shortOrFullId))
        {
            return null;
        }

        foreach (LlamaModelInfo info in ViewModel.ServerModels)
        {
            if (MatchesModelId(info.Id, shortOrFullId, isAsr))
            {
                return info;
            }
        }

        return null;
    }

    private bool TryGetDownloadingProgress(string shortOrFullId, bool isAsr, out int percent)
    {
        percent = 0;
        if (ViewModel is null || string.IsNullOrWhiteSpace(shortOrFullId))
        {
            return false;
        }

        if (ViewModel.ModelDownloadState != ModelCollectionState.Run
            && ViewModel.DownloadSnapshot.State != ModelCollectionState.Run)
        {
            return false;
        }

        if (ViewModel.ModelDownloadManager.TryGetModelProgress(shortOrFullId, out ModelDownloadItemProgress? item)
            && item is { Status: LlamaModelStatus.Downloading })
        {
            percent = item.Percentage;
            return true;
        }

        foreach (ModelDownloadItemProgress snapItem in ViewModel.DownloadSnapshot.Items)
        {
            if (snapItem.Status == LlamaModelStatus.Downloading
                && (MatchesModelId(snapItem.FullModelId, shortOrFullId, isAsr)
                    || MatchesModelId(snapItem.ShortName, shortOrFullId, isAsr)))
            {
                percent = snapItem.Percentage;
                return true;
            }
        }

        return false;
    }

    private bool IsTrackedCompleted(string shortOrFullId)
    {
        if (ViewModel is null) return false;
        return ViewModel.ModelDownloadManager.TryGetModelProgress(shortOrFullId, out ModelDownloadItemProgress? item)
            && item is { IsCompleted: true };
    }

    private static bool MatchesModelId(string left, string right, bool isAsr)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string resolvedLeft = ModelPresetInfo.ResolveFullModelId(left, isAsr);
        string resolvedRight = ModelPresetInfo.ResolveFullModelId(right, isAsr);
        return string.Equals(resolvedLeft, resolvedRight, StringComparison.OrdinalIgnoreCase);
    }

    private static void SetStatusCaption(TextBlock textBlock, string text, Brush foreground)
    {
        if (string.IsNullOrEmpty(text))
        {
            textBlock.Text = string.Empty;
            textBlock.Visibility = Visibility.Collapsed;
        }
        else
        {
            textBlock.Text = text;
            textBlock.Foreground = foreground;
            textBlock.Visibility = Visibility.Visible;
        }
    }

    private void OnAsrModelMenuOpening(object? sender, object e) => PopulateModelMenu(AsrModelMenuFlyout, isAsr: true);
    private void OnLlmModelMenuOpening(object? sender, object e) => PopulateModelMenu(LlmModelMenuFlyout, isAsr: false);

    private void OnAsrCustomModelTextChanged(object sender, TextChangedEventArgs e) =>
        HandleCustomModelDraftChanged(isAsr: true, AsrCustomModelTextBox.Text);

    private void OnLlmCustomModelTextChanged(object sender, TextChangedEventArgs e) =>
        HandleCustomModelDraftChanged(isAsr: false, LlmCustomModelTextBox.Text);

    private async void OnAsrDownloadCustomClick(object sender, RoutedEventArgs e) =>
        await StartCustomModelDownloadAsync(isAsr: true);

    private async void OnLlmDownloadCustomClick(object sender, RoutedEventArgs e) =>
        await StartCustomModelDownloadAsync(isAsr: false);

    #endregion

    #region Forced Language, Polish Toggle, Global Instruction & Preload

    private void SyncForcedLanguage(AppSettings s)
    {
        string target = s.ForcedLanguage ?? string.Empty;
        for (int i = 0; i < ForcedLanguageComboBox.Items.Count; i++)
        {
            if (ForcedLanguageComboBox.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag as string, target, StringComparison.OrdinalIgnoreCase))
            {
                if (ForcedLanguageComboBox.SelectedIndex != i)
                {
                    ForcedLanguageComboBox.SelectedIndex = i;
                }

                return;
            }
        }

        ForcedLanguageComboBox.SelectedIndex = 0;
    }

    private void OnForcedLanguageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        if (ForcedLanguageComboBox.SelectedItem is ComboBoxItem { Tag: string code })
        {
            ViewModel.UpdateSettings(s => s with { ForcedLanguage = code });
        }
    }

    private void OnLlmRewriteToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = LlmRewriteToggle.IsOn;
        LlmRewriteStateText.Text = isOn ? "开" : "关";
        LlmRewriteCard.Description = isOn
            ? "去掉语气词和改口，补好标点与分段"
            : "已关闭，翻译和选区改写仍会用到模型";
        ViewModel.UpdateSettings(s => s with { EnableLLMRewrite = isOn });
    }

    private void OnGlobalInstructionTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        string value = GlobalInstructionTextBox.Text;
        if (!string.Equals(ViewModel.Settings.CustomGlobalInstruction, value, StringComparison.Ordinal))
        {
            ViewModel.UpdateSettings(s => s with { CustomGlobalInstruction = value });
        }
    }

    private void OnAutoPreloadToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = AutoPreloadToggle.IsOn;
        AutoPreloadStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnableAutoPreload = isOn });
    }

    #endregion
}
