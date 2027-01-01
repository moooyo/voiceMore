using System.ComponentModel;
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
using VoiceMore.Core.Personalization;
using Windows.Foundation;
using Windows.System;

namespace VoiceMore.App.Views;

/// <summary>
/// Writing Style page implementing the "按应用" (5-scene selector, spoken/written comparison card,
/// per-app instruction &amp; scene rules, running app MenuFlyout, General fallback row) and
/// "我的习惯" (64px match ProgressRing, auto-learning ToggleSwitch, expression tendency ProgressBars,
/// polish guidelines summary &amp; trait tags, reanalyze &amp; reset confirmation dialog) sub-tabs.
/// </summary>
public sealed partial class WritingStylePage : Page
{
    private static readonly WritingScene[] OrderedScenes =
    [
        WritingScene.General,
        WritingScene.Chat,
        WritingScene.Email,
        WritingScene.Code,
        WritingScene.Document,
    ];

    private sealed record AppRuleRowControls(
        string BundleId,
        string AppName,
        WritingScene Scene,
        TextBox InstructionBox,
        ComboBox SceneCombo);

    private readonly List<AppRuleRowControls> _activeRuleControls = [];

    private bool _syncingSubTab;
    private bool _syncingSceneCards;
    private bool _syncingAutoLearnToggle;
    private bool _isDialogOpen;

    public AppViewModel? ViewModel { get; private set; }
    public string ExampleWrittenDisplay => ExampleWrittenText.Text;
    public bool IsGeneralFallbackVisible => GeneralFallbackRow.Visibility == Visibility.Visible;
    public bool IsHabitDetailsVisible => HabitDetailsPanel.Visibility == Visibility.Visible;
    public double StyleMatchRingValue => StyleMatchRing.Value;
    public string StyleMatchTitle => StyleMatchTitleText.Text;
    public string StyleMatchCaption => StyleMatchCaptionText.Text;
    public int RenderedTraitCount => StyleTraitsRepeater.ItemsSource is IReadOnlyCollection<string> c ? c.Count : 0;

    public void SelectSceneCardForWalkthrough(WritingScene scene)
    {
        ToggleButton target = scene switch
        {
            WritingScene.General => SceneGeneralCard,
            WritingScene.Chat => SceneChatCard,
            WritingScene.Email => SceneEmailCard,
            WritingScene.Code => SceneCodeCard,
            WritingScene.Document => SceneDocumentCard,
            _ => SceneChatCard,
        };
        OnSceneCardClick(target, new RoutedEventArgs());
    }

    public void SetAutoLearnForWalkthrough(bool isOn)
    {
        AutoLearnStyleToggle.IsOn = isOn;
    }

    public bool EditRuleInstructionForWalkthrough(string bundleId, string instruction)
    {
        AppRuleRowControls? row = _activeRuleControls.FirstOrDefault(
            r => string.Equals(r.BundleId, bundleId, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return false;
        }

        row.InstructionBox.Text = instruction;
        ViewModel?.UpdateAppStyleRuleInstruction(bundleId, instruction);
        return true;
    }

    public bool ChangeRuleSceneForWalkthrough(string bundleId, WritingScene targetScene)
    {
        AppRuleRowControls? row = _activeRuleControls.FirstOrDefault(
            r => string.Equals(r.BundleId, bundleId, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return false;
        }

        int idx = Array.IndexOf(OrderedScenes, targetScene);
        if (idx < 0)
        {
            return false;
        }

        row.SceneCombo.SelectedIndex = idx;
        return true;
    }

    public WritingStylePage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        }

        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;
        ViewModel.RefreshRunningApps();

        SyncAllFromViewModel();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        CommitPendingInstructionEdits();
        base.OnNavigatedFrom(e);
        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        }
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.ActiveWritingStyleSubTab):
                SyncSubTabFromViewModel();
                break;

            case nameof(AppViewModel.ActiveWritingScene):
                SyncSceneSelectionAndExample();
                SyncAppRulesPanel();
                break;

            case nameof(AppViewModel.ActiveSceneAppRules):
            case nameof(AppViewModel.AllAppStyleRules):
                SyncAppRulesPanel();
                break;

            case nameof(AppViewModel.StyleProfile):
            case nameof(AppViewModel.Settings):
            case nameof(AppViewModel.IsAnalyzingStyle):
                SyncHabitsPanel();
                break;
        }
    }

    private void SyncAllFromViewModel()
    {
        SyncSubTabFromViewModel();
        SyncSceneSelectionAndExample();
        SyncAppRulesPanel();
        SyncHabitsPanel();
    }

    #region Sub-Tab Navigation

    private void SyncSubTabFromViewModel()
    {
        if (ViewModel is null)
        {
            return;
        }

        WritingStyleSubTab activeSubTab = ViewModel.ActiveWritingStyleSubTab;
        SelectorBarItem target = activeSubTab == WritingStyleSubTab.Habit ? HabitSubTabItem : SceneSubTabItem;

        if (!ReferenceEquals(StyleSubTabSelectorBar.SelectedItem, target))
        {
            _syncingSubTab = true;
            try
            {
                StyleSubTabSelectorBar.SelectedItem = target;
            }
            finally
            {
                _syncingSubTab = false;
            }
        }

        bool showHabit = activeSubTab == WritingStyleSubTab.Habit;
        SceneSubTabPanel.Visibility = showHabit ? Visibility.Collapsed : Visibility.Visible;
        HabitSubTabPanel.Visibility = showHabit ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnStyleSubTabSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSubTab || ViewModel is null || sender.SelectedItem is not SelectorBarItem item)
        {
            return;
        }

        CommitPendingInstructionEdits();

        WritingStyleSubTab target = string.Equals(item.Tag as string, "Habit", StringComparison.Ordinal)
            ? WritingStyleSubTab.Habit
            : WritingStyleSubTab.Scene;

        ViewModel.SetWritingStyleSubTab(target);
    }

    #endregion

    #region Sub-Tab 1: Per-App Scenes

    private void OnSceneCardClick(object sender, RoutedEventArgs e)
    {
        if (_syncingSceneCards || ViewModel is null || sender is not ToggleButton button)
        {
            return;
        }

        if (button.Tag is string tag && Enum.TryParse(tag, out WritingScene scene))
        {
            if (scene == ViewModel.ActiveWritingScene)
            {
                // Keep active scene card pressed (radio-button semantics).
                _syncingSceneCards = true;
                try
                {
                    button.IsChecked = true;
                }
                finally
                {
                    _syncingSceneCards = false;
                }

                return;
            }

            CommitPendingInstructionEdits();
            ViewModel.SetActiveWritingScene(scene);
        }
    }

    private void SyncSceneSelectionAndExample()
    {
        if (ViewModel is null)
        {
            return;
        }

        WritingScene active = ViewModel.ActiveWritingScene;

        _syncingSceneCards = true;
        try
        {
            ApplySceneCardVisualState(SceneGeneralCard, SceneGeneralIcon, SceneGeneralLabel, active == WritingScene.General);
            ApplySceneCardVisualState(SceneChatCard, SceneChatIcon, SceneChatLabel, active == WritingScene.Chat);
            ApplySceneCardVisualState(SceneEmailCard, SceneEmailIcon, SceneEmailLabel, active == WritingScene.Email);
            ApplySceneCardVisualState(SceneCodeCard, SceneCodeIcon, SceneCodeLabel, active == WritingScene.Code);
            ApplySceneCardVisualState(SceneDocumentCard, SceneDocumentIcon, SceneDocumentLabel, active == WritingScene.Document);
        }
        finally
        {
            _syncingSceneCards = false;
        }

        ExampleSpokenText.Text = active.GetZhExampleSpoken();
        ExampleWrittenText.Text = active.GetZhExampleWritten();
        SceneAppsHeaderText.Text = $"使用“{active.GetZhDisplayName()}”的应用";
        GeneralFallbackRow.Visibility = active == WritingScene.General ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplySceneCardVisualState(ToggleButton card, Microsoft.UI.Xaml.Shapes.Path iconPath, TextBlock label, bool isSelected)
    {
        card.IsChecked = isSelected;
        iconPath.Style = (Style)Resources[isSelected ? "SceneCardSelectedIconStyle" : "SceneCardIconStyle"];
        label.Style = (Style)Resources[isSelected ? "SceneCardSelectedLabelStyle" : "SceneCardLabelStyle"];
    }

    private void SyncAppRulesPanel()
    {
        if (ViewModel is null)
        {
            return;
        }

        IReadOnlyList<AppStyleRule> rules = ViewModel.ActiveSceneAppRules;
        GeneralFallbackRow.Visibility = ViewModel.ActiveWritingScene == WritingScene.General
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Avoid tearing down live TextBox/ComboBox controls if only an instruction saved on LostFocus.
        if (HasMatchingRuleStructure(rules))
        {
            for (int i = 0; i < rules.Count; i++)
            {
                AppStyleRule rule = rules[i];
                AppRuleRowControls row = _activeRuleControls[i];

                if (row.InstructionBox.FocusState == FocusState.Unfocused
                    && !string.Equals(row.InstructionBox.Text, rule.CustomInstruction, StringComparison.Ordinal))
                {
                    row.InstructionBox.Text = rule.CustomInstruction;
                }
            }

            AppRulesPanel.Visibility = rules.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        AppRulesPanel.Children.Clear();
        _activeRuleControls.Clear();

        Style? surfaceCardStyle = Application.Current.Resources.TryGetValue("SurfaceCardStyle", out object? scs) ? scs as Style : null;
        Style? bodyTextStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bts) ? bts as Style : null;

        foreach (AppStyleRule rule in rules)
        {
            Border rowBorder = new()
            {
                MinHeight = 56,
                Padding = new Thickness(16, 7, 16, 7),
            };
            if (surfaceCardStyle is not null)
            {
                rowBorder.Style = surfaceCardStyle;
            }

            Grid rowGrid = new()
            {
                ColumnSpacing = 16,
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            string resolvedExe = AppTileHelper.ResolveExecutablePath(null, rule.BundleId, rule.AppName) ?? string.Empty;
            AppTileControl tile = new()
            {
                TileSize = 28,
                AppName = rule.AppName,
                BundleId = rule.BundleId,
                ExecutablePath = resolvedExe,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tile, 0);
            rowGrid.Children.Add(tile);

            TextBlock nameBlock = new()
            {
                Text = rule.AppName,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (bodyTextStyle is not null)
            {
                nameBlock.Style = bodyTextStyle;
            }

            Grid.SetColumn(nameBlock, 1);
            rowGrid.Children.Add(nameBlock);

            TextBox instructionBox = new()
            {
                Height = 32,
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                PlaceholderText = "补充要求",
                Text = rule.CustomInstruction,
            };
            AutomationProperties.SetName(instructionBox, $"{rule.AppName} 的补充要求");

            string capturedBundleId = rule.BundleId;
            instructionBox.LostFocus += (s, _) =>
            {
                if (s is TextBox tb)
                {
                    ViewModel?.UpdateAppStyleRuleInstruction(capturedBundleId, tb.Text);
                }
            };
            instructionBox.KeyDown += (s, args) =>
            {
                if (args.Key == VirtualKey.Enter && s is TextBox tb)
                {
                    ViewModel?.UpdateAppStyleRuleInstruction(capturedBundleId, tb.Text);
                    args.Handled = true;
                }
            };

            Grid.SetColumn(instructionBox, 2);
            rowGrid.Children.Add(instructionBox);

            ComboBox sceneCombo = new()
            {
                MinWidth = 104,
                Height = 32,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(sceneCombo, "更换场景");

            foreach (WritingScene candidate in OrderedScenes)
            {
                sceneCombo.Items.Add(new ComboBoxItem
                {
                    Content = candidate.GetZhDisplayName(),
                    Tag = candidate,
                });
            }

            int initialIndex = Array.IndexOf(OrderedScenes, rule.Scene);
            sceneCombo.SelectedIndex = initialIndex >= 0 ? initialIndex : 0;

            WritingScene currentScene = rule.Scene;
            sceneCombo.SelectionChanged += (s, _) =>
            {
                if (ViewModel is null || s is not ComboBox cb)
                {
                    return;
                }

                if (cb.SelectedItem is ComboBoxItem { Tag: WritingScene chosen } && chosen != currentScene)
                {
                    // Save any pending instruction edits before relocating the row to the target scene.
                    ViewModel.UpdateAppStyleRuleInstruction(capturedBundleId, instructionBox.Text);
                    currentScene = chosen;
                    ViewModel.UpdateAppStyleRuleScene(capturedBundleId, chosen);
                }
            };

            Grid.SetColumn(sceneCombo, 3);
            rowGrid.Children.Add(sceneCombo);

            rowBorder.Child = rowGrid;
            AppRulesPanel.Children.Add(rowBorder);
            _activeRuleControls.Add(new AppRuleRowControls(rule.BundleId, rule.AppName, rule.Scene, instructionBox, sceneCombo));
        }

        AppRulesPanel.Visibility = rules.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool HasMatchingRuleStructure(IReadOnlyList<AppStyleRule> rules)
    {
        if (rules.Count != _activeRuleControls.Count)
        {
            return false;
        }

        for (int i = 0; i < rules.Count; i++)
        {
            AppStyleRule rule = rules[i];
            AppRuleRowControls existing = _activeRuleControls[i];
            if (!string.Equals(rule.BundleId, existing.BundleId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(rule.AppName, existing.AppName, StringComparison.Ordinal)
                || rule.Scene != existing.Scene)
            {
                return false;
            }
        }

        return true;
    }

    private void CommitPendingInstructionEdits()
    {
        if (ViewModel is null || _activeRuleControls.Count == 0)
        {
            return;
        }

        foreach (AppRuleRowControls row in _activeRuleControls.ToArray())
        {
            ViewModel.UpdateAppStyleRuleInstruction(row.BundleId, row.InstructionBox.Text);
        }
    }

    private void OnAddAppButtonClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.RefreshRunningApps();
        IReadOnlyList<RunningAppInfo> addable = ViewModel.AddableRunningApps;

        MenuFlyout flyout = new()
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
        };

        if (addable.Count == 0)
        {
            flyout.Items.Add(new MenuFlyoutItem
            {
                Text = "没有其他正在运行的应用",
                IsEnabled = false,
            });
        }
        else
        {
            WritingScene targetScene = ViewModel.ActiveWritingScene;
            foreach (RunningAppInfo app in addable)
            {
                RunningAppInfo captured = app;
                MenuFlyoutItem item = new()
                {
                    Text = captured.AppName,
                    Icon = FluentIcons.CreatePathIcon(FluentIcons.Window20Regular, displaySize: 16),
                };
                item.Click += (_, _) => ViewModel?.AddAppStyleRule(captured.BundleId, captured.AppName, targetScene);
                flyout.Items.Add(item);
            }
        }

        flyout.ShowAt(AddAppButton);
    }

    #endregion

    #region Sub-Tab 2: My Habits (Style Learning)

    private void SyncHabitsPanel()
    {
        if (ViewModel is null)
        {
            return;
        }

        PersonalStyleProfile profile = ViewModel.StyleProfile;
        bool autoLearn = ViewModel.Settings.EnablePersonalStyleLearning;
        bool isBlank = profile.IsEmpty;

        // Top summary card: 64x64 determinate ProgressRing
        int matchPct = isBlank ? 0 : profile.MatchPercentage;
        StyleMatchRing.Value = matchPct;
        AutomationProperties.SetName(
            StyleMatchRing,
            isBlank ? "还没有风格数据" : $"风格匹配度 {matchPct}%");

        StyleMatchTitleText.Text = isBlank
            ? "还不了解您的写法"
            : $"{matchPct}% 匹配您的写法";

        if (!autoLearn)
        {
            StyleMatchCaptionText.Text = "已暂停学习";
        }
        else if (isBlank)
        {
            StyleMatchCaptionText.Text = "照常听写就好，用一段时间后这里会有总结";
        }
        else
        {
            StyleMatchCaptionText.Text = $"已分析 {profile.AnalyzedRecordCount} 条听写";
        }

        _syncingAutoLearnToggle = true;
        try
        {
            AutoLearnStyleToggle.IsOn = autoLearn;
            AutoLearnStateText.Text = autoLearn ? "开" : "关";
        }
        finally
        {
            _syncingAutoLearnToggle = false;
        }

        // Hide all lower sections when blank.
        HabitDetailsPanel.Visibility = isBlank ? Visibility.Collapsed : Visibility.Visible;
        if (isBlank)
        {
            return;
        }

        // Section 1: Expression tendencies
        int formalityPct = (int)Math.Round(Math.Clamp(profile.FormalityScore, 0.0, 1.0) * 100.0, MidpointRounding.AwayFromZero);
        FormalityLabelText.Text = StyleLearner.FormatFormalityLabelZh(profile.FormalityScore);
        FormalityProgressBar.Value = formalityPct;
        AutomationProperties.SetName(FormalityProgressBar, $"正式程度 {formalityPct}%");

        int concisenessPct = (int)Math.Round(Math.Clamp(profile.ConcisenessScore, 0.0, 1.0) * 100.0, MidpointRounding.AwayFromZero);
        ConcisenessLabelText.Text = StyleLearner.FormatConcisenessLabelZh(profile.ConcisenessScore);
        ConcisenessProgressBar.Value = concisenessPct;
        AutomationProperties.SetName(ConcisenessProgressBar, $"简洁程度 {concisenessPct}%");

        // Section 2: Polish guidelines summary & trait tags
        string summary = !string.IsNullOrWhiteSpace(profile.LocalizedSummary)
            ? profile.LocalizedSummary
            : profile.StyleSummary;

        string[] localizedTraits = profile.Traits
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(StyleLearner.LocalizedTrait)
            .ToArray();

        bool hasSummary = !string.IsNullOrWhiteSpace(summary);
        bool hasTraits = localizedTraits.Length > 0;

        StyleSummaryText.Text = summary;
        StyleSummaryText.Visibility = hasSummary ? Visibility.Visible : Visibility.Collapsed;

        StyleTraitsRepeater.ItemsSource = localizedTraits;
        StyleTraitsRepeater.Visibility = hasTraits ? Visibility.Visible : Visibility.Collapsed;

        StyleGuidelinesSection.Visibility = (hasSummary || hasTraits) ? Visibility.Visible : Visibility.Collapsed;

        // Section 3: Reanalyze button state
        bool analyzing = ViewModel.IsAnalyzingStyle;
        ReanalyzeButton.IsEnabled = !analyzing;
        ReanalyzeButtonText.Text = analyzing ? "正在分析…" : "重新分析";
        ReanalyzeButtonIconPath.Style = (Style)Resources[analyzing ? "DisabledButtonIconPathStyle" : "ButtonIconPathStyle"];
    }

    private void OnAutoLearnStyleToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingAutoLearnToggle || ViewModel is null)
        {
            return;
        }

        bool isOn = AutoLearnStyleToggle.IsOn;
        AutoLearnStateText.Text = isOn ? "开" : "关";
        ViewModel.UpdateSettings(s => s with { EnablePersonalStyleLearning = isOn });
    }

    private async void OnReanalyzeButtonClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null || ViewModel.IsAnalyzingStyle)
        {
            return;
        }

        await ViewModel.ReanalyzePersonalStyleAsync();
    }

    private void OnResetStyleButtonClick(object sender, RoutedEventArgs e)
    {
        _ = ShowResetConfirmationDialogAsync();
    }

    private async Task ShowResetConfirmationDialogAsync()
    {
        if (_isDialogOpen || ViewModel is null || XamlRoot is null)
        {
            return;
        }

        _isDialogOpen = true;
        try
        {
            Style? bodyStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bs) ? bs as Style : null;
            TextBlock bodyText = new()
            {
                Text = "已学到的偏好会清除，之后重新积累。",
                TextWrapping = TextWrapping.Wrap,
            };
            if (bodyStyle is not null)
            {
                bodyText.Style = bodyStyle;
            }

            // Destructive confirmation: left non-accent "重置", right default-focused primary "取消".
            ContentDialog dialog = new()
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Title = "重置写作习惯？",
                Content = bodyText,
                PrimaryButtonText = "重置",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
            };

            dialog.Resources["ContentDialogMinWidth"] = 420.0;
            dialog.Resources["ContentDialogMaxWidth"] = 420.0;

            ContentDialogResult result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                ViewModel.ResetPersonalStyle(showToast: true);
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    #endregion
}

/// <summary>
/// Intrinsic-width horizontal wrapping layout for <see cref="ItemsRepeater"/> trait tags.
/// </summary>
public sealed class FlowWrapLayout : NonVirtualizingLayout
{
    public double HorizontalSpacing { get; set; } = 6.0;
    public double VerticalSpacing { get; set; } = 6.0;

    protected override Size MeasureOverride(NonVirtualizingLayoutContext context, Size availableSize)
    {
        double maxWidth = double.IsNaN(availableSize.Width) || double.IsInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : availableSize.Width;

        double x = 0.0;
        double y = 0.0;
        double rowHeight = 0.0;
        double maxRowWidth = 0.0;

        foreach (UIElement child in context.Children)
        {
            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            Size desired = child.DesiredSize;

            if (x > 0.0 && x + desired.Width > maxWidth)
            {
                maxRowWidth = Math.Max(maxRowWidth, x - HorizontalSpacing);
                x = 0.0;
                y += rowHeight + VerticalSpacing;
                rowHeight = 0.0;
            }

            x += desired.Width + HorizontalSpacing;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        if (x > 0.0)
        {
            maxRowWidth = Math.Max(maxRowWidth, x - HorizontalSpacing);
        }

        double totalHeight = rowHeight > 0.0 ? y + rowHeight : 0.0;
        double finalWidth = double.IsInfinity(maxWidth) ? maxRowWidth : Math.Min(maxRowWidth, maxWidth);
        return new Size(Math.Max(0.0, finalWidth), Math.Max(0.0, totalHeight));
    }

    protected override Size ArrangeOverride(NonVirtualizingLayoutContext context, Size finalSize)
    {
        double maxWidth = double.IsNaN(finalSize.Width) || double.IsInfinity(finalSize.Width)
            ? double.PositiveInfinity
            : finalSize.Width;

        double x = 0.0;
        double y = 0.0;
        double rowHeight = 0.0;

        foreach (UIElement child in context.Children)
        {
            Size desired = child.DesiredSize;

            if (x > 0.0 && x + desired.Width > maxWidth)
            {
                x = 0.0;
                y += rowHeight + VerticalSpacing;
                rowHeight = 0.0;
            }

            child.Arrange(new Rect(x, y, desired.Width, desired.Height));
            x += desired.Width + HorizontalSpacing;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        return finalSize;
    }
}
