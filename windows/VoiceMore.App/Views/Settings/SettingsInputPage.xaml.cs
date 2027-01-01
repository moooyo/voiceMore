using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.Controls;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Models;
using Windows.System;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Settings › 输入 subpage covering live cursor drafting, 3-state Voice More TSF IME management,
/// expandable excluded applications list with running-app menu &amp; inline exe/series rule editor,
/// streaming VAD segmentation, and selection-edit rewrite toggle.
/// </summary>
public sealed partial class SettingsInputPage : Page, ISettingsSubpage
{
    private static readonly Dictionary<string, string> KnownAppDisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["devenv.exe"] = "Visual Studio",
        ["Code.exe"] = "VS Code",
        ["Code - Insiders.exe"] = "VS Code Insiders",
        ["Weixin.exe"] = "微信",
        ["WeChat.exe"] = "微信",
        ["Feishu.exe"] = "飞书",
        ["Lark.exe"] = "飞书",
        ["Notepad.exe"] = "记事本",
        ["ms-teams.exe"] = "Teams",
        ["Teams.exe"] = "Teams",
        ["OUTLOOK.EXE"] = "Outlook",
        ["olk.exe"] = "Outlook",
        ["WINWORD.EXE"] = "Word",
        ["Notion.exe"] = "Notion",
        ["Obsidian.exe"] = "Obsidian",
        ["Slack.exe"] = "Slack",
        ["Discord.exe"] = "Discord",
        ["msedge.exe"] = "Microsoft Edge",
        ["Cursor.exe"] = "Cursor",
        ["Zed.exe"] = "Zed",
    };

    private bool _isSyncing;
    private bool _isInlineExeEditorOpen;
    private FlyoutBase? _activeFlyout;

    public AppViewModel? ViewModel { get; private set; }
    public string LiveCursorDraftDescription => LiveCursorDraftCard.Description?.ToString() ?? string.Empty;
    public bool IsImeEnabledBadgeVisible => ImeEnabledBadge.Visibility == Visibility.Visible;
    public bool IsImeShieldVisible => ImeShieldIconBox.Visibility == Visibility.Visible;
    public string ImeActionLabel => ImeActionButtonText.Text;
    public string ExcludedCountLabel => ExcludedAppsCountText.Text;
    public bool IsInlineExeEditorVisible => InlineExeEditorGrid.Visibility == Visibility.Visible;

    public void OpenInlineExeEditorForWalkthrough(string? prefillText = null)
    {
        ExcludedAppsExpander.IsExpanded = true;
        OpenInlineExeEditor();
        if (!string.IsNullOrEmpty(prefillText))
        {
            InlineExeTextBox.Text = prefillText;
            InlineExeConfirmButton.IsEnabled = !string.IsNullOrWhiteSpace(prefillText);
        }
    }

    public void ConfirmInlineExeForWalkthrough() => AddExcludedRule(InlineExeTextBox.Text);
    public void RemoveExcludedRuleForWalkthrough(string rule) => RemoveExcludedRule(rule);

    public SettingsInputPage()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) =>
        {
            if (ViewModel is not null)
            {
                RebuildExcludedAppRows(ViewModel.Settings.ImeExcludedBundleIDs);
            }
        };
    }

    public void ResetScrollToTop()
    {
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    public void CleanupOnLeave()
    {
        CloseInlineExeEditor(restoreFocus: false);
        CloseActiveFlyout();
    }

    public void DetachFromViewModel() => DetachViewModel();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachViewModel();
        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;

        ViewModel.RefreshRunningApps();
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
            case nameof(AppViewModel.ImeState):
            case nameof(AppViewModel.RunningApps):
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
        ImeRegistrationState ime = ViewModel.ImeState;

        _isSyncing = true;
        try
        {
            // 1. 边说边上屏 (3-state dynamic caption)
            LiveCursorDraftToggle.IsOn = s.EnableLiveCursorDraft;
            LiveCursorDraftStateText.Text = s.EnableLiveCursorDraft ? "开" : "关";
            LiveCursorDraftCard.Description = !s.EnableLiveCursorDraft
                ? "草稿显示在语音条里"
                : ime == ImeRegistrationState.Enabled
                    ? "草稿出现在光标处，松开后原地润色"
                    : "启用输入法之前，草稿先显示在语音条里";

            // 2. Voice More 输入法 (3 states)
            SyncImeCard(s.EnableLiveCursorDraft, ime);

            // 3. 例外应用
            ExcludedAppsExpander.Description = s.EnableLiveCursorDraft
                ? "在这些应用里，草稿留在语音条，说完再粘贴"
                : "边说边上屏已关闭，暂时用不到";
            ExcludedAppsCountText.Text = string.Create(CultureInfo.InvariantCulture, $"{s.ImeExcludedBundleIDs.Count} 个");
            RebuildExcludedAppRows(s.ImeExcludedBundleIDs);

            // 4. 长语音分段识别
            StreamingVadToggle.IsOn = s.EnableStreamingVAD;
            StreamingVadStateText.Text = s.EnableStreamingVAD ? "开" : "关";

            // 5. 选区改写
            SelectionEditToggle.IsOn = s.EnableSelectionEdit;
            SelectionEditStateText.Text = s.EnableSelectionEdit ? "开" : "关";
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void SyncImeCard(bool liveCursorDraftEnabled, ImeRegistrationState imeState)
    {
        Style? primaryStyle = liveCursorDraftEnabled
            ? SettingsVisualHelpers.ResolveStyle("AccentButtonStyle")
            : null;

        switch (imeState)
        {
            case ImeRegistrationState.Enabled:
                ImeCard.Description = "只在说话时切换，结束后切回原来的输入法";
                ImeEnabledBadge.Visibility = Visibility.Visible;
                ImeActionButton.Visibility = Visibility.Collapsed;
                break;

            case ImeRegistrationState.Installed:
                ImeCard.Description = "已安装，还需要在 Windows 语言设置里添加";
                ImeEnabledBadge.Visibility = Visibility.Collapsed;
                ImeActionButton.Visibility = Visibility.Visible;
                ImeShieldIconBox.Visibility = Visibility.Collapsed;
                ImeActionButtonText.Text = "语言设置";
                ImeActionButton.Style = primaryStyle;
                break;

            default:
                ImeCard.Description = "装好后才能边说边上屏";
                ImeEnabledBadge.Visibility = Visibility.Collapsed;
                ImeActionButton.Visibility = Visibility.Visible;
                ImeShieldIconBox.Visibility = Visibility.Visible;
                ImeActionButtonText.Text = "安装…";
                ImeActionButton.Style = primaryStyle;
                break;
        }
    }

    private void RebuildExcludedAppRows(IReadOnlyList<string> rules)
    {
        ExcludedAppsRowsPanel.Children.Clear();

        Microsoft.UI.Xaml.Media.Brush dividerBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "DividerStrokeColorDefaultBrush");
        Style? bodyStyle = SettingsVisualHelpers.ResolveStyle("BodyTextStyle");
        Style? captionStyle = SettingsVisualHelpers.ResolveStyle("CaptionTextStyle");
        Style? subtleIconBtnStyle = SettingsVisualHelpers.ResolveStyle("SubtleIconButtonStyle");

        for (int i = 0; i < rules.Count; i++)
        {
            string rule = rules[i];
            (string displayName, string subtext, string exePath) = FormatExcludedRule(rule);

            Grid rowGrid = new()
            {
                ColumnSpacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            AppTileControl tile = new()
            {
                TileSize = 28,
                AppName = displayName,
                BundleId = rule,
                ExecutablePath = exePath,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tile, 0);
            rowGrid.Children.Add(tile);

            StackPanel textStack = new()
            {
                VerticalAlignment = VerticalAlignment.Center,
            };

            TextBlock nameBlock = new()
            {
                Text = displayName,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (bodyStyle is not null)
            {
                nameBlock.Style = bodyStyle;
            }

            TextBlock subBlock = new()
            {
                Text = subtext,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            if (captionStyle is not null)
            {
                subBlock.Style = captionStyle;
            }

            textStack.Children.Add(nameBlock);
            textStack.Children.Add(subBlock);
            Grid.SetColumn(textStack, 1);
            rowGrid.Children.Add(textStack);

            string capturedRule = rule;
            Button removeBtn = new()
            {
                Content = FluentIcons.CreateScaledIcon(FluentIcons.Dismiss16Regular, size: 12),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (subtleIconBtnStyle is not null)
            {
                removeBtn.Style = subtleIconBtnStyle;
            }

            AutomationProperties.SetName(removeBtn, $"移除 {displayName}");
            ToolTipService.SetToolTip(removeBtn, "移除");
            removeBtn.Click += (_, _) => RemoveExcludedRule(capturedRule);

            Grid.SetColumn(removeBtn, 2);
            rowGrid.Children.Add(removeBtn);

            Border rowBorder = new()
            {
                MinHeight = 52,
                Padding = new Thickness(54, 8, 16, 8),
                BorderBrush = dividerBrush,
                BorderThickness = i == 0 ? new Thickness(0) : new Thickness(0, 1, 0, 0),
                Child = rowGrid,
            };

            ExcludedAppsRowsPanel.Children.Add(rowBorder);
        }
    }

    private (string DisplayName, string Subtext, string ExecutablePath) FormatExcludedRule(string rule)
    {
        if (ViewModel is not null)
        {
            RunningAppInfo? runningMatch = ViewModel.RunningApps.FirstOrDefault(
                a => string.Equals(a.BundleId, rule, StringComparison.OrdinalIgnoreCase));
            if (runningMatch is not null)
            {
                return (runningMatch.AppName, rule, runningMatch.ExecutablePath);
            }
        }

        if (KnownAppDisplayNames.TryGetValue(rule, out string? knownName))
        {
            string? resolvedPath = AppTileHelper.ResolveExecutablePath(null, rule, knownName);
            return (knownName, rule, resolvedPath ?? string.Empty);
        }

        if (rule.EndsWith('*'))
        {
            // Series rule (e.g., "JetBrains\*") uses full-width ideographic space U+3000 per spec §3.4.2.
            string prefix = rule.TrimEnd('*').TrimEnd('\\');
            string display = string.IsNullOrWhiteSpace(prefix) ? rule : prefix;
            return (display, $"{rule}\u3000这个系列的所有应用", string.Empty);
        }

        string? fallbackPath = AppTileHelper.ResolveExecutablePath(null, rule, null);
        return (rule, "程序名", fallbackPath ?? string.Empty);
    }

    private void AddExcludedRule(string rawRule)
    {
        string trimmed = rawRule?.Trim() ?? string.Empty;
        CloseInlineExeEditor(restoreFocus: false);

        if (string.IsNullOrEmpty(trimmed) || ViewModel is null)
        {
            return;
        }

        ViewModel.UpdateSettings(s =>
        {
            if (s.ImeExcludedBundleIDs.Any(existing => string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return s;
            }

            return s with { ImeExcludedBundleIDs = [.. s.ImeExcludedBundleIDs, trimmed] };
        });
    }

    private void RemoveExcludedRule(string rule)
    {
        if (ViewModel is null) return;
        ViewModel.UpdateSettings(s => s with
        {
            ImeExcludedBundleIDs = s.ImeExcludedBundleIDs
                .Where(existing => !string.Equals(existing, rule, StringComparison.OrdinalIgnoreCase))
                .ToArray(),
        });
    }

    private void OpenInlineExeEditor()
    {
        _isInlineExeEditorOpen = true;
        InlineExeTextBox.Text = string.Empty;
        InlineExeConfirmButton.IsEnabled = false;
        AddExcludedAppButton.Visibility = Visibility.Collapsed;
        InlineExeEditorGrid.Visibility = Visibility.Visible;

        DispatcherQueue.TryEnqueue(() => InlineExeTextBox.Focus(FocusState.Programmatic));
    }

    private void CloseInlineExeEditor(bool restoreFocus)
    {
        if (!_isInlineExeEditorOpen && string.IsNullOrEmpty(InlineExeTextBox.Text))
        {
            return;
        }

        _isInlineExeEditorOpen = false;
        InlineExeTextBox.Text = string.Empty;
        InlineExeConfirmButton.IsEnabled = false;
        InlineExeEditorGrid.Visibility = Visibility.Collapsed;
        AddExcludedAppButton.Visibility = Visibility.Visible;

        if (restoreFocus)
        {
            DispatcherQueue.TryEnqueue(() => AddExcludedAppButton.Focus(FocusState.Programmatic));
        }
    }

    private void CloseActiveFlyout()
    {
        if (_activeFlyout is not null)
        {
            _activeFlyout.Hide();
            _activeFlyout = null;
        }
    }

    #region Event Handlers

    private void OnLiveCursorDraftToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = LiveCursorDraftToggle.IsOn;
        LiveCursorDraftStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnableLiveCursorDraft = isOn });
    }

    private async void OnImeActionClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;

        if (ViewModel.ImeState == ImeRegistrationState.None)
        {
            ImeActionButton.IsEnabled = false;
            try
            {
                await ViewModel.InstallImeAsync();
            }
            finally
            {
                ImeActionButton.IsEnabled = true;
                SyncFromViewModel();
            }
        }
        else if (ViewModel.ImeState == ImeRegistrationState.Installed)
        {
            ViewModel.OpenLanguageSettings();
        }
    }

    private void OnExcludedAppsExpanderCollapsed(object sender, object e)
    {
        // Spec §3.4.2: Collapsing cancels inline "byId" input mode and clears draft text.
        CloseInlineExeEditor(restoreFocus: false);
    }

    private void OnAddExcludedAppClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        CloseActiveFlyout();

        ViewModel.RefreshRunningApps();
        HashSet<string> excluded = new(ViewModel.Settings.ImeExcludedBundleIDs, StringComparer.OrdinalIgnoreCase);

        List<RunningAppInfo> candidates = ViewModel.RunningApps
            .Where(a => !string.IsNullOrWhiteSpace(a.BundleId) && !excluded.Contains(a.BundleId))
            .GroupBy(static a => a.BundleId, StringComparer.OrdinalIgnoreCase)
            .Select(static g => g.First())
            .OrderBy(static a => a.AppName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        MenuFlyout flyout = new();
        foreach (RunningAppInfo app in candidates)
        {
            string bundleId = app.BundleId;
            MenuFlyoutItem item = new()
            {
                Text = app.AppName,
                Icon = FluentIcons.CreatePathIcon(FluentIcons.Window20Regular, displaySize: 16),
            };
            item.Click += (_, _) => AddExcludedRule(bundleId);
            flyout.Items.Add(item);
        }

        if (candidates.Count > 0)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        MenuFlyoutItem customItem = new()
        {
            Text = "输入程序名…",
            Icon = FluentIcons.CreatePathIcon(FluentIcons.Edit20Regular, displaySize: 16),
        };
        customItem.Click += (_, _) => OpenInlineExeEditor();
        flyout.Items.Add(customItem);

        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeFlyout, flyout))
            {
                _activeFlyout = null;
            }
        };

        _activeFlyout = flyout;
        flyout.ShowAt(AddExcludedAppButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    private void OnInlineExeTextChanged(object sender, TextChangedEventArgs e)
    {
        InlineExeConfirmButton.IsEnabled = !string.IsNullOrWhiteSpace(InlineExeTextBox.Text);
    }

    private void OnInlineExePreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            if (!string.IsNullOrWhiteSpace(InlineExeTextBox.Text))
            {
                AddExcludedRule(InlineExeTextBox.Text);
            }

            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            CloseInlineExeEditor(restoreFocus: true);
            e.Handled = true;
        }
    }

    private void OnInlineExeConfirmClick(object sender, RoutedEventArgs e)
    {
        AddExcludedRule(InlineExeTextBox.Text);
    }

    private void OnInlineExeCancelClick(object sender, RoutedEventArgs e)
    {
        CloseInlineExeEditor(restoreFocus: true);
    }

    private void OnStreamingVadToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = StreamingVadToggle.IsOn;
        StreamingVadStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnableStreamingVAD = isOn });
    }

    private void OnSelectionEditToggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        bool isOn = SelectionEditToggle.IsOn;
        SelectionEditStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnableSelectionEdit = isOn });
    }

    #endregion
}
