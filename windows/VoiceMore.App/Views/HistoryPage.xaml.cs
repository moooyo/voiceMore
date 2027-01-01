using System.ComponentModel;
using System.Text;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.Controls;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Models;
using Windows.System;
using Windows.UI.Text;

namespace VoiceMore.App.Views;

/// <summary>
/// History page (main-window.md Section 7): Incognito toggle, Clear All dialog, mode SelectorBar,
/// 272px grouped Master list with Up/Down navigation and context menu, and Detail card with
/// Segmented view switch, Selection-Edit 3-part layout, Failed recording recovery banner,
/// selectable TranscriptDiff body, 56-bar audio waveform player, and latency status footer.
/// </summary>
public sealed partial class HistoryPage : Page
{
    // Fluent System Icons checkmark_20_regular (20x20 viewBox) for 1.2s copy confirmation feedback.
    private const string Checkmark20RegularPath =
        "M 7.03 13.9 L 3.85 10.72 a 0.5 0.5 0 0 0 -0.7 0.7 l 3.53 3.54 c 0.2 0.2 0.5 0.2 0.7 0 l 9.47 -9.46 a 0.5 0.5 0 0 0 -0.7 -0.71 z";

    private readonly List<MasterRowVisual> _masterRows = [];
    private readonly Dictionary<long, MasterRowVisual> _masterRowsById = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _copyFeedbackTimer;
    private bool _syncingModeSelector;
    private bool _syncingDetailViewSegmented;
    private bool _syncingIncognitoToggle;
    private int _currentSegmentedOptionCount = -1;
    private long? _loadedWaveformRecordId;
    private string? _loadedWaveformAudioFile;
    private int _waveformLoadGeneration;
    private ContentDialog? _activeClearAllDialog;

    public AppViewModel? ViewModel { get; private set; }

    public HistoryPage()
    {
        InitializeComponent();
        InitializeStaticMenuIcons();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        ActualThemeChanged += OnPageActualThemeChanged;
    }

    #region Public Walkthrough / Automation Helpers

    public void SetModeFilter(HistoryModeFilter mode)
    {
        ViewModel?.SetHistoryFilterMode(mode);
        SyncModeSelectorBar();
    }

    public void SetDetailViewMode(HistoryViewMode viewMode)
    {
        ViewModel?.SetHistoryViewMode(viewMode);
        UpdateDetailViewSegmented();
        RenderDetailBody();
    }

    public void SelectRecord(long recordId)
    {
        ViewModel?.SelectHistoryRecord(recordId);
        UpdateMasterSelectionVisuals();
        UpdateDetailCard();
    }

    public Task ShowClearAllDialogAsync() => OpenClearAllConfirmationDialogAsync();

    public void DismissClearAllDialog()
    {
        _activeClearAllDialog?.Hide();
    }

    public ContentDialog? ActiveClearAllDialog => _activeClearAllDialog;
    public bool IsAudioPlaybackRowVisible => AudioPlaybackRow.Visibility == Visibility.Visible;
    public bool IsFailedBannerVisible => FailedRecordBanner.Visibility == Visibility.Visible;
    public bool IsIncognitoBannerVisible => IncognitoBannerBorder.Visibility == Visibility.Visible;
    public bool IsIncognitoToggleChecked => IncognitoToggleButton.IsChecked == true;
    public bool IsSelectionEditHeaderVisible => SelectionEditHeaderPanel.Visibility == Visibility.Visible;
    public bool IsDetailViewSegmentedVisible => DetailViewSegmented.Visibility == Visibility.Visible;
    public int DetailViewSegmentedCount => DetailViewSegmented.Items.Count;
    public bool IsFullEmptyStateVisible => FullEmptyStatePanel.Visibility == Visibility.Visible;
    public bool IsDetailCopyEnabled => DetailCopyButton.IsEnabled;
    public bool IsFailedRetryEnabled => FailedRetryButton.IsEnabled;
    public string EditSelectedText => EditSelectedTextBlock.Text;
    public string EditInstructionText => EditInstructionTextBlock.Text;
    public string DetailBodyPlainText => string.Concat(DetailBodyTextBlock.Inlines.OfType<Run>().Select(static r => r.Text));

    public IReadOnlyList<string> GetDetailViewSegmentedLabels() =>
        DetailViewSegmented.Items
            .OfType<SegmentedItem>()
            .Select(static i => i.Content?.ToString() ?? string.Empty)
            .ToArray();

    public async Task ConfirmClearAllForWalkthroughAsync()
    {
        _activeClearAllDialog?.Hide();
        if (ViewModel is not null)
        {
            await ViewModel.ClearAllHistoryAsync();
        }
    }

    public void ShowDetailRetryFlyout()
    {
        if (DetailRetryButton.IsEnabled)
        {
            UpdateDetailHeaderButtons();
            DetailRetryFlyout.ShowAt(DetailRetryButton);
        }
    }

    public void ShowDetailMoreFlyout()
    {
        if (ViewModel?.SelectedHistoryRecord is not null)
        {
            UpdateDetailHeaderButtons();
            DetailMoreFlyout.ShowAt(DetailMoreButton);
        }
    }

    public void ShowAllMoreFlyout()
    {
        UpdateHeaderAndBanners();
        HistoryAllMoreFlyout.ShowAt(HistoryAllMoreButton);
    }

    public void ShowRowContextFlyout(long recordId)
    {
        if (_masterRowsById.TryGetValue(recordId, out MasterRowVisual? visual))
        {
            ViewModel?.SelectHistoryRecord(recordId);
            visual.ContextFlyout.ShowAt(visual.RowButton);
        }
    }

    #endregion

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        AttachViewModel(e.Parameter as AppViewModel ?? App.Current.ViewModel);
        RefreshEverything();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel?.StopAudioPlayback();
        ClearCopyFeedbackTimer();
        DetachViewModel();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            AttachViewModel(App.Current.ViewModel);
            RefreshEverything();
        }
        else
        {
            // Re-render diff body after visual tree theme probes have materialized.
            RenderDetailBody();
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        ClearCopyFeedbackTimer();
    }

    private void OnPageActualThemeChanged(FrameworkElement sender, object args)
    {
        // Re-resolve ThemeResource brushes from live probes for Runs and TextHighlighters.
        RenderDetailBody();
    }

    private void InitializeStaticMenuIcons()
    {
        DetailCopiedCheckPathIcon.Data = FluentIcons.ToGeometry(Checkmark20RegularPath);
        ClearAllMenuItem.Icon = FluentIcons.CreatePathIcon(FluentIcons.Delete20Regular, displaySize: 16);
        RepolishMenuItem.Icon = FluentIcons.CreatePathIcon(FluentIcons.Sparkle20Regular, displaySize: 16);
        RetranscribeMenuItem.Icon = FluentIcons.CreatePathIcon(FluentIcons.Mic20Regular, displaySize: 16);
        DetailExportAudioMenuItem.Icon = FluentIcons.CreatePathIcon(FluentIcons.ArrowExport20Regular, displaySize: 16);
        DetailDeleteMenuItem.Icon = FluentIcons.CreatePathIcon(FluentIcons.Delete20Regular, displaySize: 16);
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
        ViewModel.HistoryCopyFeedbackRequested += HandleHistoryCopyFeedbackRequested;
    }

    private void DetachViewModel()
    {
        if (ViewModel is not null)
        {
            ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
            ViewModel.HistoryCopyFeedbackRequested -= HandleHistoryCopyFeedbackRequested;
            ViewModel = null;
        }
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
            case nameof(AppViewModel.EmptyHistoryHintText):
                UpdateHeaderAndBanners();
                UpdateEmptyStates();
                break;

            case nameof(AppViewModel.AllHistoryRecords):
                UpdateHeaderAndBanners();
                UpdateEmptyStates();
                break;

            case nameof(AppViewModel.HistoryFilterMode):
                SyncModeSelectorBar();
                break;

            case nameof(AppViewModel.GroupedHistory):
            case nameof(AppViewModel.FilteredHistoryRecords):
                UpdateEmptyStates();
                RebuildMasterList();
                UpdateDetailCard();
                break;

            case nameof(AppViewModel.SelectedHistoryRecord):
                UpdateMasterSelectionVisuals();
                UpdateDetailCard();
                break;

            case nameof(AppViewModel.SelectedHistoryViewMode):
            case nameof(AppViewModel.SelectedHistoryDiffPieces):
                UpdateDetailViewSegmented();
                RenderDetailBody();
                break;

            case nameof(AppViewModel.ReprocessingHistoryId):
            case nameof(AppViewModel.ReprocessingStatusText):
            case nameof(AppViewModel.ServerState):
                UpdateDetailHeaderButtons();
                UpdateFailedBanner();
                UpdateReprocessingVisuals();
                UpdateTimingStatusLine();
                break;

            case nameof(AppViewModel.IsPlayingSelectedHistoryAudio):
            case nameof(AppViewModel.PlayingAudioRecordId):
            case nameof(AppViewModel.AudioPlaybackProgress):
                UpdateAudioPlaybackVisuals();
                break;
        }
    }

    private void HandleHistoryCopyFeedbackRequested(bool copied)
    {
        if (copied)
        {
            ShowDetailCopyCheckmark();
        }
    }

    private void RefreshEverything()
    {
        UpdateHeaderAndBanners();
        SyncModeSelectorBar();
        UpdateEmptyStates();
        RebuildMasterList();
        UpdateDetailCard();
    }

    #region Header, Incognito, Mode SelectorBar & Empty States

    private void UpdateHeaderAndBanners()
    {
        if (ViewModel is null)
        {
            return;
        }

        bool incog = ViewModel.Settings.IncognitoMode;
        if (IncognitoToggleButton.IsChecked != incog)
        {
            _syncingIncognitoToggle = true;
            try
            {
                IncognitoToggleButton.IsChecked = incog;
            }
            finally
            {
                _syncingIncognitoToggle = false;
            }
        }

        IncognitoBannerBorder.Visibility = incog ? Visibility.Visible : Visibility.Collapsed;
        ClearAllMenuItem.IsEnabled = ViewModel.AllHistoryRecords.Count > 0;
    }

    private void SyncModeSelectorBar()
    {
        if (ViewModel is null)
        {
            return;
        }

        SelectorBarItem target = ViewModel.HistoryFilterMode switch
        {
            HistoryModeFilter.Dictation => ModeDictItem,
            HistoryModeFilter.Translation => ModeTransItem,
            HistoryModeFilter.SelectionEdit => ModeEditItem,
            _ => ModeAllItem,
        };

        if (ReferenceEquals(ModeSelectorBar.SelectedItem, target))
        {
            return;
        }

        _syncingModeSelector = true;
        try
        {
            ModeSelectorBar.SelectedItem = target;
        }
        finally
        {
            _syncingModeSelector = false;
        }
    }

    private void UpdateEmptyStates()
    {
        if (ViewModel is null)
        {
            return;
        }

        bool hasAnyHistory = ViewModel.AllHistoryRecords.Count > 0;
        ModeSelectorBar.Visibility = hasAnyHistory ? Visibility.Visible : Visibility.Collapsed;
        FullEmptyStatePanel.Visibility = hasAnyHistory ? Visibility.Collapsed : Visibility.Visible;
        MasterDetailGrid.Visibility = hasAnyHistory ? Visibility.Visible : Visibility.Collapsed;

        if (!hasAnyHistory)
        {
            FullEmptyHintText.Text = ViewModel.EmptyHistoryHintText;
        }
    }

    private void OnIncognitoToggleClick(object sender, RoutedEventArgs e)
    {
        if (_syncingIncognitoToggle || ViewModel is null)
        {
            return;
        }

        ViewModel.ToggleIncognitoMode();
    }

    private void OnModeSelectorSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingModeSelector || ViewModel is null)
        {
            return;
        }

        if (sender.SelectedItem is SelectorBarItem { Tag: string tag }
            && Enum.TryParse(tag, out HistoryModeFilter filter))
        {
            ViewModel.SetHistoryFilterMode(filter);
        }
    }

    private async void OnClearAllMenuItemClick(object sender, RoutedEventArgs e)
    {
        await OpenClearAllConfirmationDialogAsync();
    }

    private async Task OpenClearAllConfirmationDialogAsync()
    {
        if (ViewModel is null || XamlRoot is null || _activeClearAllDialog is not null)
        {
            return;
        }

        // Spec §7.4: 420px confirmation dialog; left "清空" (non-accent), right "取消" (accent + default focus).
        Style? bodyStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bs) ? bs as Style : null;
        TextBlock bodyText = new()
        {
            Text = "文本和录音都会删除，统计和写作习惯也会重置，无法恢复。",
            TextWrapping = TextWrapping.Wrap,
        };
        if (bodyStyle is not null)
        {
            bodyText.Style = bodyStyle;
        }

        ContentDialog dialog = new()
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "清空全部历史？",
            Content = bodyText,
            PrimaryButtonText = "清空",
            CloseButtonText = UiStrings.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMinWidth"] = 420.0;
        dialog.Resources["ContentDialogMaxWidth"] = 420.0;

        _activeClearAllDialog = dialog;
        try
        {
            ContentDialogResult result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                await ViewModel.ClearAllHistoryAsync();
            }
        }
        finally
        {
            if (ReferenceEquals(_activeClearAllDialog, dialog))
            {
                _activeClearAllDialog = null;
            }
        }
    }

    #endregion

    #region Master Grouped List (272px, Day Groups, Up/Down Nav, Context Menu)

    private void RebuildMasterList()
    {
        HistoryListPanel.Children.Clear();
        _masterRows.Clear();
        _masterRowsById.Clear();

        if (ViewModel is null || ViewModel.AllHistoryRecords.Count == 0)
        {
            return;
        }

        IReadOnlyList<HistoryDayGroup> groups = ViewModel.GroupedHistory;
        Style? captionStyle = Application.Current.Resources.TryGetValue("CaptionTextStyle", out object? cs) ? cs as Style : null;
        Style? bodyStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bs) ? bs as Style : null;
        Style? neutralTagBorderStyle = Application.Current.Resources.TryGetValue("NeutralTagBorderStyle", out object? ntb) ? ntb as Style : null;
        Style? neutralTagTextStyle = Application.Current.Resources.TryGetValue("NeutralTagTextStyle", out object? ntt) ? ntt as Style : null;

        if (groups.Count == 0)
        {
            TextBlock noMatchText = new()
            {
                Text = "没有匹配的记录",
                Style = (Style)Resources["FilteredEmptyTextStyle"],
            };
            HistoryListPanel.Children.Add(noMatchText);
            return;
        }

        Style itemButtonStyle = (Style)Resources["HistoryListItemButtonStyle"];
        Style normalBorderStyle = (Style)Resources["HistoryRowNormalBorderStyle"];
        Style activeBorderStyle = (Style)Resources["HistoryRowActiveBorderStyle"];
        Style pillStyle = (Style)Resources["HistorySelectionPillStyle"];
        long? selectedId = ViewModel.SelectedHistoryRecord?.Id;

        foreach (HistoryDayGroup group in groups)
        {
            TextBlock groupHeader = new()
            {
                Text = group.DayLabel,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(12, 8, 12, 6),
            };
            if (captionStyle is not null)
            {
                groupHeader.Style = captionStyle;
            }

            HistoryListPanel.Children.Add(groupHeader);

            foreach (DictationRecord record in group.Records)
            {
                MasterRowVisual visual = BuildMasterRow(
                    record,
                    isSelected: selectedId.HasValue && selectedId.Value == record.Id,
                    itemButtonStyle,
                    normalBorderStyle,
                    activeBorderStyle,
                    pillStyle,
                    bodyStyle,
                    captionStyle,
                    neutralTagBorderStyle,
                    neutralTagTextStyle);

                _masterRows.Add(visual);
                _masterRowsById[record.Id] = visual;
                HistoryListPanel.Children.Add(visual.OuterBorder);
            }
        }
    }

    private MasterRowVisual BuildMasterRow(
        DictationRecord record,
        bool isSelected,
        Style itemButtonStyle,
        Style normalBorderStyle,
        Style activeBorderStyle,
        Style pillStyle,
        Style? bodyStyle,
        Style? captionStyle,
        Style? neutralTagBorderStyle,
        Style? neutralTagTextStyle)
    {
        Grid innerContainer = new();

        Border selectionPill = new()
        {
            Style = pillStyle,
            Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed,
        };
        innerContainer.Children.Add(selectionPill);

        Grid contentGrid = new()
        {
            Padding = new Thickness(12, 9, 12, 9),
            ColumnSpacing = 12,
        };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        AppTileControl tile = new()
        {
            AppName = record.AppName,
            BundleId = record.BundleId,
            ExecutablePath = AppTileHelper.ResolveExecutablePath(null, record.BundleId, record.AppName) ?? string.Empty,
            TileSize = 28,
            Margin = new Thickness(0, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        Grid.SetColumn(tile, 0);
        contentGrid.Children.Add(tile);

        StackPanel textColumn = new()
        {
            Spacing = 2,
        };

        // Line 1: App name + optional mode badge ("改写" / "译 EN") + time
        Grid headerLine = new()
        {
            ColumnSpacing = 6,
        };
        headerLine.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        TextBlock appNameText = new()
        {
            Text = record.AppName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (bodyStyle is not null)
        {
            appNameText.Style = bodyStyle;
        }

        Grid.SetColumn(appNameText, 0);
        headerLine.Children.Add(appNameText);

        string badge = MainWindowFormatters.FormatListModeTag(record);
        if (!string.IsNullOrEmpty(badge))
        {
            TextBlock tagText = new()
            {
                Text = badge,
                TextWrapping = TextWrapping.NoWrap,
            };
            if (neutralTagTextStyle is not null)
            {
                tagText.Style = neutralTagTextStyle;
            }

            Border tagBorder = new()
            {
                Child = tagText,
                IsHitTestVisible = false,
            };
            if (neutralTagBorderStyle is not null)
            {
                tagBorder.Style = neutralTagBorderStyle;
            }

            Grid.SetColumn(tagBorder, 1);
            headerLine.Children.Add(tagBorder);
        }

        TextBlock timeText = new()
        {
            Text = MainWindowFormatters.FormatTime(record.CreatedAt),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (captionStyle is not null)
        {
            timeText.Style = captionStyle;
        }

        Typography.SetNumeralAlignment(timeText, FontNumeralAlignment.Tabular);
        Grid.SetColumn(timeText, 2);
        headerLine.Children.Add(timeText);

        textColumn.Children.Add(headerLine);

        // Line 2: collapsed single-line preview (or "还没有识别，录音已保留" when failed)
        string preview = MainWindowFormatters.FormatRecordSingleLinePreview(record);
        TextBlock previewText = new()
        {
            Text = preview,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        if (captionStyle is not null)
        {
            previewText.Style = captionStyle;
        }

        textColumn.Children.Add(previewText);

        Grid.SetColumn(textColumn, 1);
        contentGrid.Children.Add(textColumn);

        innerContainer.Children.Add(contentGrid);

        // Right-click context MenuFlyout: Copy, Export Audio, Separator, Delete
        MenuFlyout contextFlyout = BuildRowContextFlyout(record);

        Button rowButton = new()
        {
            Style = itemButtonStyle,
            Content = innerContainer,
            Tag = record.Id,
            ContextFlyout = contextFlyout,
        };
        AutomationProperties.SetName(rowButton, $"{record.AppName}，{MainWindowFormatters.FormatTime(record.CreatedAt)}，{preview}");
        rowButton.Click += OnMasterRowClick;

        Border outerBorder = new()
        {
            Style = isSelected ? activeBorderStyle : normalBorderStyle,
            Child = rowButton,
        };

        MasterRowVisual visual = new(
            record.Id,
            outerBorder,
            rowButton,
            selectionPill,
            contextFlyout,
            normalBorderStyle,
            activeBorderStyle)
        {
            IsSelected = isSelected,
        };

        outerBorder.PointerEntered += (_, _) =>
        {
            visual.IsPointerOver = true;
            ApplyMasterRowVisual(visual);
        };
        outerBorder.PointerExited += (_, _) =>
        {
            visual.IsPointerOver = false;
            ApplyMasterRowVisual(visual);
        };

        return visual;
    }

    private MenuFlyout BuildRowContextFlyout(DictationRecord record)
    {
        MenuFlyout flyout = new();
        flyout.Opening += (_, _) =>
        {
            // Spec §7.2: Right-clicking selects the row before acting.
            ViewModel?.SelectHistoryRecord(record.Id);
        };

        MenuFlyoutItem copyItem = new()
        {
            Text = UiStrings.Get("Common_Copy"),
            Icon = FluentIcons.CreatePathIcon(FluentIcons.Copy20Regular, displaySize: 16),
            KeyboardAcceleratorTextOverride = "Ctrl+C",
            IsEnabled = !record.IsFailed,
        };
        copyItem.Click += (_, _) =>
        {
            if (ViewModel?.CopyHistoryRecordText(record) == true)
            {
                ShowDetailCopyCheckmark();
            }
        };

        MenuFlyoutItem exportItem = new()
        {
            Text = "导出录音…",
            Icon = FluentIcons.CreatePathIcon(FluentIcons.ArrowExport20Regular, displaySize: 16),
            IsEnabled = !string.IsNullOrEmpty(record.AudioFile),
        };
        exportItem.Click += async (_, _) => await ExportRecordAudioAsync(record);

        MenuFlyoutItem deleteItem = new()
        {
            Text = UiStrings.Get("Common_Delete"),
            Icon = FluentIcons.CreatePathIcon(FluentIcons.Delete20Regular, displaySize: 16),
            KeyboardAcceleratorTextOverride = "Delete",
        };
        deleteItem.Click += (_, _) => ViewModel?.DeleteHistoryRecord(record.Id);

        flyout.Items.Add(copyItem);
        flyout.Items.Add(exportItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(deleteItem);
        return flyout;
    }

    private void UpdateMasterSelectionVisuals()
    {
        long? selectedId = ViewModel?.SelectedHistoryRecord?.Id;
        foreach (MasterRowVisual visual in _masterRows)
        {
            visual.IsSelected = selectedId.HasValue && selectedId.Value == visual.RecordId;
            ApplyMasterRowVisual(visual);
        }
    }

    private static void ApplyMasterRowVisual(MasterRowVisual visual)
    {
        visual.OuterBorder.Style = (visual.IsSelected || visual.IsPointerOver)
            ? visual.ActiveStyle
            : visual.NormalStyle;
        visual.SelectionPill.Visibility = visual.IsSelected ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnMasterRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: long recordId })
        {
            ViewModel?.SelectHistoryRecord(recordId);
        }
    }

    private void OnHistoryListPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if ((e.Key != VirtualKey.Down && e.Key != VirtualKey.Up) || _masterRows.Count == 0 || XamlRoot is null)
        {
            return;
        }

        object? focused = FocusManager.GetFocusedElement(XamlRoot);
        int currentIndex = _masterRows.FindIndex(r => ReferenceEquals(r.RowButton, focused));
        if (currentIndex < 0)
        {
            long? selectedId = ViewModel?.SelectedHistoryRecord?.Id;
            if (selectedId.HasValue)
            {
                currentIndex = _masterRows.FindIndex(r => r.RecordId == selectedId.Value);
            }
        }

        int delta = e.Key == VirtualKey.Down ? 1 : -1;
        int nextIndex = currentIndex + delta;
        if (nextIndex >= 0 && nextIndex < _masterRows.Count)
        {
            MasterRowVisual target = _masterRows[nextIndex];
            target.RowButton.Focus(FocusState.Keyboard);
            target.OuterBorder.StartBringIntoView();
            ViewModel?.SelectHistoryRecord(target.RecordId);
            e.Handled = true;
        }
    }

    #endregion

    #region Right Detail Card

    private void UpdateDetailCard()
    {
        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        if (record is null || ViewModel is null)
        {
            DetailCard.Visibility = Visibility.Collapsed;
            _loadedWaveformRecordId = null;
            _loadedWaveformAudioFile = null;
            return;
        }

        DetailCard.Visibility = Visibility.Visible;

        // Header: 36x36 tile + app name + meta line
        DetailAppTile.AppName = record.AppName;
        DetailAppTile.BundleId = record.BundleId;
        DetailAppTile.ExecutablePath = AppTileHelper.ResolveExecutablePath(null, record.BundleId, record.AppName) ?? string.Empty;
        DetailAppNameText.Text = record.AppName;
        DetailMetaText.Text = MainWindowFormatters.FormatDetailMetaLine(record);

        UpdateDetailHeaderButtons();
        UpdateDetailViewSegmented();
        UpdateSelectionEditHeader();
        UpdateFailedBanner();
        RenderDetailBody();
        UpdateReprocessingVisuals();
        UpdateDetailFooter(record);
    }

    private void UpdateDetailHeaderButtons()
    {
        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        if (record is null || ViewModel is null)
        {
            return;
        }

        bool isFailed = record.IsFailed;
        bool isReprocessing = ViewModel.ReprocessingHistoryId.HasValue;
        bool serverOnline = ViewModel.ServerState == ServerConnectionState.On;
        bool hasAudio = !string.IsNullOrEmpty(record.AudioFile);

        DetailCopyButton.IsEnabled = !isFailed;
        DetailRetryButton.IsEnabled = !isFailed && !isReprocessing;
        RepolishMenuItem.IsEnabled = serverOnline && !isReprocessing && !isFailed;
        RetranscribeMenuItem.IsEnabled = serverOnline && !isReprocessing && hasAudio;
        DetailExportAudioMenuItem.IsEnabled = hasAudio;
    }

    private void UpdateDetailViewSegmented()
    {
        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        if (record is null || ViewModel is null || record.IsFailed || record.Mode == DictationMode.SelectionEdit)
        {
            DetailViewSegmented.Visibility = Visibility.Collapsed;
            return;
        }

        DetailViewSegmented.Visibility = Visibility.Visible;
        bool includeDiff = record.Mode == DictationMode.Dictation;
        int desiredOptionCount = includeDiff ? 3 : 2;

        _syncingDetailViewSegmented = true;
        try
        {
            if (_currentSegmentedOptionCount != desiredOptionCount)
            {
                DetailViewSegmented.Items.Clear();
                DetailViewSegmented.Items.Add(new SegmentedItem
                {
                    Content = UiStrings.Get("View_Final"),
                    Tag = HistoryViewMode.Final,
                });

                if (includeDiff)
                {
                    DetailViewSegmented.Items.Add(new SegmentedItem
                    {
                        Content = UiStrings.Get("View_Diff"),
                        Tag = HistoryViewMode.Diff,
                    });
                }

                DetailViewSegmented.Items.Add(new SegmentedItem
                {
                    Content = UiStrings.Get("View_Raw"),
                    Tag = HistoryViewMode.Raw,
                });

                _currentSegmentedOptionCount = desiredOptionCount;
            }

            HistoryViewMode activeMode = ViewModel.SelectedHistoryViewMode;
            if (!includeDiff && activeMode == HistoryViewMode.Diff)
            {
                activeMode = HistoryViewMode.Final;
            }

            int targetIndex = includeDiff
                ? activeMode switch
                {
                    HistoryViewMode.Diff => 1,
                    HistoryViewMode.Raw => 2,
                    _ => 0,
                }
                : (activeMode == HistoryViewMode.Raw ? 1 : 0);

            if (DetailViewSegmented.SelectedIndex != targetIndex)
            {
                DetailViewSegmented.SelectedIndex = targetIndex;
            }
        }
        finally
        {
            _syncingDetailViewSegmented = false;
        }
    }

    private void OnDetailViewSegmentedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingDetailViewSegmented || ViewModel is null)
        {
            return;
        }

        if (DetailViewSegmented.SelectedItem is SegmentedItem { Tag: HistoryViewMode mode })
        {
            ViewModel.SetHistoryViewMode(mode);
        }
    }

    private void UpdateSelectionEditHeader()
    {
        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        bool isEdit = record is { Mode: DictationMode.SelectionEdit, IsFailed: false };
        SelectionEditHeaderPanel.Visibility = isEdit ? Visibility.Visible : Visibility.Collapsed;

        if (isEdit && record is not null)
        {
            EditSelectedTextBlock.Text = record.SelectedText;
            EditInstructionTextBlock.Text = record.RawTranscript;
        }
    }

    private void UpdateFailedBanner()
    {
        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        if (record is null || ViewModel is null || !record.IsFailed)
        {
            FailedRecordBanner.Visibility = Visibility.Collapsed;
            return;
        }

        bool serverOnline = ViewModel.ServerState == ServerConnectionState.On;
        bool isRetranscribingThis = ViewModel.ReprocessingHistoryId == record.Id;

        FailedBannerDescriptionText.Text = serverOnline
            ? "当时连不上 llama.cpp。"
            : "连上 llama.cpp 后就能识别。";
        FailedRetryButton.Content = isRetranscribingThis ? "正在识别…" : "重新识别";
        FailedRetryButton.IsEnabled = serverOnline && !isRetranscribingThis && !string.IsNullOrEmpty(record.AudioFile);

        AutomationProperties.SetName(FailedRecordBanner, $"还没有识别，{FailedBannerDescriptionText.Text}");
        FailedRecordBanner.Visibility = Visibility.Visible;
    }

    private void RenderDetailBody()
    {
        DetailBodyTextBlock.Inlines.Clear();
        DetailBodyTextBlock.TextHighlighters.Clear();

        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        if (record is null || ViewModel is null || record.IsFailed)
        {
            DetailBodyTextBlock.Visibility = Visibility.Collapsed;
            return;
        }

        DetailBodyTextBlock.Visibility = Visibility.Visible;

        if (record.Mode == DictationMode.Dictation && ViewModel.SelectedHistoryViewMode == HistoryViewMode.Diff)
        {
            RenderDiffPieces(ViewModel.SelectedHistoryDiffPieces);
            return;
        }

        string plainText = (ViewModel.SelectedHistoryViewMode == HistoryViewMode.Raw && record.Mode != DictationMode.SelectionEdit)
            ? record.RawTranscript
            : (!string.IsNullOrEmpty(record.FinalText) ? record.FinalText : record.RawTranscript);

        DetailBodyTextBlock.Inlines.Add(new Run { Text = NormalizeNewlines(plainText) });
    }

    private void RenderDiffPieces(IReadOnlyList<DiffPiece> pieces)
    {
        Brush? removedForeground = DiffRemovedFgProbe.Foreground;
        Brush? addedForeground = DiffAddedFgProbe.Foreground;
        Brush? addedBackground = DiffAddedBgProbe.Background;

        int charOffset = 0;
        List<TextRange> addedRanges = [];

        foreach (DiffPiece piece in pieces)
        {
            if (string.IsNullOrEmpty(piece.Text))
            {
                continue;
            }

            string text = NormalizeNewlines(piece.Text);
            switch (piece.Kind)
            {
                case DiffPieceKind.Same:
                    DetailBodyTextBlock.Inlines.Add(new Run { Text = text });
                    charOffset += text.Length;
                    break;

                case DiffPieceKind.Removed:
                    Run removedRun = new()
                    {
                        Text = text,
                        TextDecorations = TextDecorations.Strikethrough,
                    };
                    if (removedForeground is not null)
                    {
                        removedRun.Foreground = removedForeground;
                    }

                    DetailBodyTextBlock.Inlines.Add(removedRun);
                    charOffset += text.Length;
                    break;

                case DiffPieceKind.Added:
                    // Spec §7.3 boundary: split pure newline runs so blank lines NEVER carry accent background highlight.
                    foreach ((string segment, bool isPureNewline) in SplitAddedNewlineSegments(text))
                    {
                        if (isPureNewline)
                        {
                            DetailBodyTextBlock.Inlines.Add(new Run { Text = segment });
                        }
                        else
                        {
                            Run addedRun = new() { Text = segment };
                            if (addedForeground is not null)
                            {
                                addedRun.Foreground = addedForeground;
                            }

                            DetailBodyTextBlock.Inlines.Add(addedRun);
                            addedRanges.Add(new TextRange
                            {
                                StartIndex = charOffset,
                                Length = segment.Length,
                            });
                        }

                        charOffset += segment.Length;
                    }

                    break;
            }
        }

        if (addedRanges.Count > 0 && addedBackground is not null)
        {
            TextHighlighter highlighter = new()
            {
                Background = addedBackground,
                Foreground = addedForeground,
            };
            foreach (TextRange range in addedRanges)
            {
                highlighter.Ranges.Add(range);
            }

            DetailBodyTextBlock.TextHighlighters.Add(highlighter);
        }
    }

    private void UpdateReprocessingVisuals()
    {
        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        bool isReprocessingCurrent = record is not null
            && ViewModel?.ReprocessingHistoryId == record.Id;
        DetailBodyTextBlock.Opacity = isReprocessingCurrent ? 0.62 : 1.0;
    }

    private void UpdateDetailFooter(DictationRecord record)
    {
        bool hasAudio = !string.IsNullOrEmpty(record.AudioFile);
        bool showTiming = !record.IsFailed;

        // Spec §7.3 boundary: entire audio playback row is hidden when audioFile is empty.
        AudioPlaybackRow.Visibility = hasAudio ? Visibility.Visible : Visibility.Collapsed;
        TimingStatusText.Visibility = showTiming ? Visibility.Visible : Visibility.Collapsed;
        TimingStatusText.Padding = hasAudio
            ? new Thickness(44, 4, 0, 0)
            : new Thickness(6, 0, 0, 0);
        DetailFooterBorder.Visibility = (hasAudio || showTiming) ? Visibility.Visible : Visibility.Collapsed;

        if (hasAudio)
        {
            AudioDurationText.Text = MainWindowFormatters.FormatDuration(record.AudioDurationSeconds);
            EnsureWaveformLoaded(record);
            UpdateAudioPlaybackVisuals();
        }

        UpdateTimingStatusLine();
    }

    private void EnsureWaveformLoaded(DictationRecord record)
    {
        if (_loadedWaveformRecordId == record.Id
            && string.Equals(_loadedWaveformAudioFile, record.AudioFile, StringComparison.Ordinal))
        {
            return;
        }

        _loadedWaveformRecordId = record.Id;
        _loadedWaveformAudioFile = record.AudioFile;

        // Immediately show deterministic seeded waveform bars so switching records never flashes empty.
        DetailWaveform.Seed = record.Id * 7L;
        DetailWaveform.Bars = null;

        int generation = ++_waveformLoadGeneration;
        string audioFile = record.AudioFile;
        _ = LoadRealWaveformBarsAsync(audioFile, generation);
    }

    private async Task LoadRealWaveformBarsAsync(string audioFile, int generation)
    {
        if (ViewModel is null || string.IsNullOrEmpty(audioFile))
        {
            return;
        }

        try
        {
            IReadOnlyList<float> bars = await ViewModel.ComputeWaveformBarsAsync(audioFile, AudioWaveformControl.BarCount);
            if (generation != _waveformLoadGeneration || bars.Count == 0)
            {
                return;
            }

            // Ignore silent all-zero arrays (e.g. missing placeholder file in walkthrough mode) to preserve visual fallback.
            bool hasSignal = false;
            for (int i = 0; i < bars.Count; i++)
            {
                if (bars[i] > 0.001f)
                {
                    hasSignal = true;
                    break;
                }
            }

            if (hasSignal)
            {
                DetailWaveform.Bars = bars;
            }
        }
        catch
        {
            // Keep seeded fallback waveform if audio file is unavailable on disk.
        }
    }

    private void UpdateAudioPlaybackVisuals()
    {
        if (ViewModel is null)
        {
            return;
        }

        bool isPlaying = ViewModel.IsPlayingSelectedHistoryAudio;
        string playLabel = isPlaying ? "停止" : "播放录音";

        PlayIconView.Visibility = isPlaying ? Visibility.Collapsed : Visibility.Visible;
        StopIconView.Visibility = isPlaying ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(PlayStopAudioButton, playLabel);
        ToolTipService.SetToolTip(PlayStopAudioButton, playLabel);

        DetailWaveform.IsPlaying = isPlaying;
        DetailWaveform.Progress = isPlaying ? ViewModel.AudioPlaybackProgress : 0.0;
    }

    private void UpdateTimingStatusLine()
    {
        DictationRecord? record = ViewModel?.SelectedHistoryRecord;
        if (record is null || ViewModel is null || record.IsFailed)
        {
            TimingStatusText.Visibility = Visibility.Collapsed;
            return;
        }

        TimingStatusText.Visibility = Visibility.Visible;
        bool isReprocessingCurrent = ViewModel.ReprocessingHistoryId == record.Id;
        TimingStatusText.Text = isReprocessingCurrent && !string.IsNullOrEmpty(ViewModel.ReprocessingStatusText)
            ? ViewModel.ReprocessingStatusText
            : MainWindowFormatters.FormatLatencyLine(record);
    }

    #endregion

    #region Detail Actions (Copy, Retry, Export, Delete, Audio Playback)

    private void OnDetailCopyClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.CopyHistoryRecordText() == true)
        {
            ShowDetailCopyCheckmark();
        }
    }

    private void ShowDetailCopyCheckmark()
    {
        ClearCopyFeedbackTimer();
        DetailCopyIconView.Visibility = Visibility.Collapsed;
        DetailCopiedCheckIconView.Visibility = Visibility.Visible;

        _copyFeedbackTimer = DispatcherQueue.CreateTimer();
        _copyFeedbackTimer.Interval = TimeSpan.FromMilliseconds(1200);
        _copyFeedbackTimer.IsRepeating = false;
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            DetailCopyIconView.Visibility = Visibility.Visible;
            DetailCopiedCheckIconView.Visibility = Visibility.Collapsed;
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

        DetailCopyIconView.Visibility = Visibility.Visible;
        DetailCopiedCheckIconView.Visibility = Visibility.Collapsed;
    }

    private async void OnRepolishMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedHistoryRecord is { } record)
        {
            await ViewModel.RepolishHistoryRecordAsync(record.Id);
        }
    }

    private async void OnRetranscribeMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedHistoryRecord is { } record)
        {
            await ViewModel.RetranscribeHistoryRecordAsync(record.Id);
        }
    }

    private async void OnFailedRetryButtonClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedHistoryRecord is { } record)
        {
            await ViewModel.RetranscribeHistoryRecordAsync(record.Id);
        }
    }

    private async void OnDetailExportAudioClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedHistoryRecord is { } record)
        {
            await ExportRecordAudioAsync(record);
        }
    }

    private void OnDetailDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedHistoryRecord is { } record)
        {
            ViewModel.DeleteHistoryRecord(record.Id);
        }
    }

    private async void OnPlayStopAudioClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.SelectedHistoryRecord is { } record)
        {
            await ViewModel.TogglePlayHistoryAudioAsync(record.Id);
        }
    }

    private async Task ExportRecordAudioAsync(DictationRecord record)
    {
        if (ViewModel is null || string.IsNullOrEmpty(record.AudioFile))
        {
            return;
        }

        try
        {
            string? resolvedSource = ViewModel.GetResolvedAudioFilePath(record.AudioFile);
            string ext = Path.GetExtension(resolvedSource ?? record.AudioFile);
            if (string.IsNullOrWhiteSpace(ext))
            {
                ext = ".m4a";
            }

            bool isWav = ext.Equals(".wav", StringComparison.OrdinalIgnoreCase);
            string filter = isWav ? "WAV 音频 (*.wav)\0*.wav\0\0" : "M4A 音频 (*.m4a)\0*.m4a\0\0";
            string suggestedName = $"VoiceMore_{record.CreatedAt.ToLocalTime():yyyyMMdd_HHmmss}{ext}";
            string initialDir = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            nint ownerHwnd = App.Current.MainWindow?.WindowHandle ?? 0;

            string? targetPath = Win32FileDialogHelper.ShowSaveFileDialog(
                ownerHwnd: ownerHwnd,
                filter: filter,
                defaultExtension: ext,
                suggestedFileName: suggestedName,
                initialDirectory: initialDir,
                title: "导出录音");

            if (!string.IsNullOrEmpty(targetPath))
            {
                await ViewModel.ExportHistoryAudioAsync(record.Id, targetPath);
            }
        }
        catch
        {
            // Ignore picker cancellation or unavailable shell window in automated runs.
        }
    }

    #endregion

    #region Pure Formatting & Diff Helpers

    private static string NormalizeNewlines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    private static List<(string Segment, bool IsPureNewline)> SplitAddedNewlineSegments(string text)
    {
        List<(string, bool)> segments = [];
        StringBuilder buffer = new();
        bool? currentIsNewline = null;

        foreach (char ch in text)
        {
            bool isNl = ch == '\n';
            if (currentIsNewline.HasValue && currentIsNewline.Value != isNl)
            {
                if (buffer.Length > 0)
                {
                    segments.Add((buffer.ToString(), currentIsNewline.Value));
                    buffer.Clear();
                }
            }

            buffer.Append(ch);
            currentIsNewline = isNl;
        }

        if (buffer.Length > 0 && currentIsNewline.HasValue)
        {
            segments.Add((buffer.ToString(), currentIsNewline.Value));
        }

        return segments;
    }

    private sealed class MasterRowVisual(
        long recordId,
        Border outerBorder,
        Button rowButton,
        Border selectionPill,
        MenuFlyout contextFlyout,
        Style normalStyle,
        Style activeStyle)
    {
        public long RecordId { get; } = recordId;
        public Border OuterBorder { get; } = outerBorder;
        public Button RowButton { get; } = rowButton;
        public Border SelectionPill { get; } = selectionPill;
        public MenuFlyout ContextFlyout { get; } = contextFlyout;
        public Style NormalStyle { get; } = normalStyle;
        public Style ActiveStyle { get; } = activeStyle;
        public bool IsSelected { get; set; }
        public bool IsPointerOver { get; set; }
    }

    #endregion
}
