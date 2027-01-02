using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using Windows.System;
using WinRT.Interop;

namespace VoiceMore.App.Views;

/// <summary>
/// Personal Dictionary page implementing the 6-column replacement/hotword table,
/// source SelectorBar, empty states, row context menu and keyboard shortcuts,
/// Add/Edit ContentDialog, and RFC-4180 CSV import/export.
/// </summary>
public sealed partial class DictionaryPage : Page
{
    private readonly ObservableCollection<DictionaryRowItem> _rows = [];

    private bool _syncingSourceFilter;
    private bool _syncingSelection;
    private bool _isDialogOpen;
    private bool _isPickerOpen;

    public AppViewModel? ViewModel { get; private set; }
    public bool IsExportEnabled => ExportButton.IsEnabled;
    public bool IsTotalEmptyStateVisible => TotalEmptyStatePanel.Visibility == Visibility.Visible;
    public IReadOnlyList<DictionaryRowItem> VisibleRows => _rows;

    /// <summary>
    /// Exercises the exact Add/Edit ContentDialog validation logic inside a live <see cref="ContentDialog"/>
    /// (empty WrittenForm disables Save; non-empty enables Save; saving inserts at top or updates in-place)
    /// cleanly for <c>--ui-walkthrough</c>.
    /// </summary>
    public async Task<(bool EmptyWrittenBlocked, bool ValidWrittenEnabled, DictionaryEntry? SavedEntry)> RunWalkthroughEntryDialogFlowAsync(
        DictionaryEntry? existingEntry,
        string spoken,
        string written,
        string category,
        string notes)
    {
        if (_isDialogOpen || ViewModel is null || XamlRoot is null)
        {
            return (false, false, null);
        }

        _isDialogOpen = true;
        ClearRowHoverStates();
        try
        {
            bool isEdit = existingEntry is not null;
            Style? bodyStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bs) ? bs as Style : null;

            TextBox spokenBox = CreateDialogTextBox("可选，如 voice more", existingEntry?.SpokenForm ?? string.Empty, "听到");
            TextBox writtenBox = CreateDialogTextBox("如 Voice More", existingEntry?.WrittenForm ?? string.Empty, "写成");
            TextBox categoryBox = CreateDialogTextBox("可选", existingEntry?.Category ?? string.Empty, "分类");
            TextBox notesBox = CreateDialogTextBox("可选", existingEntry?.Notes ?? string.Empty, "备注");

            Grid formGrid = new()
            {
                ColumnSpacing = 12,
                RowSpacing = 16,
                Margin = new Thickness(0, 4, 0, 0),
            };
            formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            formGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            formGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            AddLabeledField(formGrid, 0, 0, "听到", spokenBox, bodyStyle);
            AddLabeledField(formGrid, 0, 1, "写成", writtenBox, bodyStyle);
            AddLabeledField(formGrid, 1, 0, "分类", categoryBox, bodyStyle);
            AddLabeledField(formGrid, 1, 1, "备注", notesBox, bodyStyle);

            ContentDialog dialog = new()
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Title = isEdit ? "编辑词条" : "添加词条",
                Content = formGrid,
                PrimaryButtonText = "保存",
                SecondaryButtonText = isEdit ? "删除" : string.Empty,
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(writtenBox.Text),
            };
            dialog.Resources["ContentDialogMinWidth"] = 420.0;
            dialog.Resources["ContentDialogMaxWidth"] = 420.0;

            TaskCompletionSource<bool>? pendingTextChanged = null;
            writtenBox.TextChanged += (_, _) =>
            {
                dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(writtenBox.Text);
                pendingTextChanged?.TrySetResult(true);
            };

            async Task SetWrittenTextAndWaitAsync(string value)
            {
                TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingTextChanged = tcs;
                writtenBox.Text = value;
                _ = await Task.WhenAny(tcs.Task, Task.Delay(500));
                pendingTextChanged = null;
                await YieldUiTurnAsync();
            }

            bool emptyBlocked = false;
            bool validEnabled = false;
            TaskCompletionSource<bool> openedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Opened += (_, _) => openedTcs.TrySetResult(true);

            Task<ContentDialogResult> showTask = dialog.ShowAsync().AsTask();
            await openedTcs.Task;

            // Step 1: whitespace-only WrittenForm MUST disable Primary Save button.
            await SetWrittenTextAndWaitAsync("   ");
            emptyBlocked = !dialog.IsPrimaryButtonEnabled;

            // Step 2: valid WrittenForm MUST enable Primary Save button.
            spokenBox.Text = spoken;
            categoryBox.Text = category;
            notesBox.Text = notes;
            await SetWrittenTextAndWaitAsync(written);
            validEnabled = dialog.IsPrimaryButtonEnabled;

            dialog.Hide();
            await showTask;

            DictionaryEntry? saved = null;
            if (validEnabled)
            {
                if (existingEntry is null)
                {
                    saved = ViewModel.AddDictionaryEntry(spokenBox.Text.Trim(), writtenBox.Text.Trim(), categoryBox.Text.Trim(), notesBox.Text.Trim());
                }
                else
                {
                    saved = existingEntry with
                    {
                        SpokenForm = spokenBox.Text.Trim(),
                        WrittenForm = writtenBox.Text.Trim(),
                        Category = categoryBox.Text.Trim(),
                        Notes = notesBox.Text.Trim(),
                    };
                    ViewModel.UpdateDictionaryEntry(saved);
                }
            }

            return (emptyBlocked, validEnabled, saved);
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private Task YieldUiTurnAsync()
    {
        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => tcs.TrySetResult(true));
        return tcs.Task;
    }

    public DictionaryPage()
    {
        InitializeComponent();
        DictionaryListView.ItemsSource = _rows;
        Loaded += OnPageLoaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        if (DictionaryListView.SelectedItem is not null)
        {
            DictionaryListView.ScrollIntoView(DictionaryListView.SelectedItem);
        }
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

        SyncAllFromViewModel();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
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
            case nameof(AppViewModel.AllDictionaryEntries):
            case nameof(AppViewModel.FilteredDictionaryEntries):
                RebuildRowsAndVisibility();
                break;

            case nameof(AppViewModel.DictionaryFilterSource):
                SyncSourceSelectorFromViewModel();
                break;

            case nameof(AppViewModel.SelectedDictionaryEntry):
                SyncSelectionFromViewModel(scrollIntoView: true);
                break;

            case nameof(AppViewModel.Settings):
                UpdateEmptyStateCaption();
                break;
        }
    }

    private void SyncAllFromViewModel()
    {
        SyncSourceSelectorFromViewModel();
        UpdateEmptyStateCaption();
        RebuildRowsAndVisibility();
    }

    private void UpdateEmptyStateCaption()
    {
        bool autoLearnEnabled = ViewModel?.Settings.EnableAutoDictionaryLearning ?? true;
        EmptyStateCaptionText.Text = autoLearnEnabled
            ? "您改过的拼写会自动学到这里，也可以自己添加"
            : "点右上角的“添加词条”，专有名词就不会听错";
    }

    private void SyncSourceSelectorFromViewModel()
    {
        if (ViewModel is null)
        {
            return;
        }

        SelectorBarItem targetItem = ViewModel.DictionaryFilterSource switch
        {
            DictionarySourceFilter.Manual => SourceManualItem,
            DictionarySourceFilter.AutoLearned => SourceAutoItem,
            _ => SourceAllItem,
        };

        if (!ReferenceEquals(SourceSelectorBar.SelectedItem, targetItem))
        {
            _syncingSourceFilter = true;
            try
            {
                SourceSelectorBar.SelectedItem = targetItem;
            }
            finally
            {
                _syncingSourceFilter = false;
            }
        }
    }

    private void RebuildRowsAndVisibility()
    {
        if (ViewModel is null)
        {
            return;
        }

        bool hasAnyEntries = ViewModel.AllDictionaryEntries.Count > 0;
        ExportButton.IsEnabled = hasAnyEntries;
        ExportButtonIconPath.Style = (Style)Resources[hasAnyEntries ? "ButtonIconPathStyle" : "DisabledButtonIconPathStyle"];

        TotalEmptyStatePanel.Visibility = hasAnyEntries ? Visibility.Collapsed : Visibility.Visible;
        SourceSelectorBar.Visibility = hasAnyEntries ? Visibility.Visible : Visibility.Collapsed;
        TableContainerGrid.Visibility = hasAnyEntries ? Visibility.Visible : Visibility.Collapsed;

        _syncingSelection = true;
        try
        {
            _rows.Clear();
            long? selectedId = ViewModel.SelectedDictionaryEntry?.Id;

            if (hasAnyEntries)
            {
                foreach (DictionaryEntry entry in ViewModel.FilteredDictionaryEntries)
                {
                    DictionaryRowItem row = new(entry)
                    {
                        IsSelected = selectedId.HasValue && entry.Id == selectedId.Value,
                    };
                    _rows.Add(row);
                }
            }

            DictionaryListView.SelectedItem = selectedId.HasValue
                ? _rows.FirstOrDefault(r => r.Id == selectedId.Value)
                : null;
        }
        finally
        {
            _syncingSelection = false;
        }

        bool isFilteredEmpty = hasAnyEntries && _rows.Count == 0;
        FilteredEmptyStateText.Visibility = isFilteredEmpty ? Visibility.Visible : Visibility.Collapsed;
        DictionaryListView.Visibility = isFilteredEmpty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SyncSelectionFromViewModel(bool scrollIntoView)
    {
        if (ViewModel is null)
        {
            return;
        }

        long? selectedId = ViewModel.SelectedDictionaryEntry?.Id;
        DictionaryRowItem? matched = null;

        foreach (DictionaryRowItem row in _rows)
        {
            bool isSelected = selectedId.HasValue && row.Id == selectedId.Value;
            row.IsSelected = isSelected;
            if (isSelected)
            {
                matched = row;
            }
        }

        if (!ReferenceEquals(DictionaryListView.SelectedItem, matched))
        {
            _syncingSelection = true;
            try
            {
                DictionaryListView.SelectedItem = matched;
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        if (scrollIntoView && matched is not null)
        {
            DictionaryListView.ScrollIntoView(matched);
        }
    }

    private void ClearRowHoverStates()
    {
        foreach (DictionaryRowItem row in _rows)
        {
            row.IsHovered = false;
        }
    }

    private void OnSourceSelectorBarSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSourceFilter || ViewModel is null || sender.SelectedItem is not SelectorBarItem item)
        {
            return;
        }

        DictionarySourceFilter filter = (item.Tag as string) switch
        {
            "Manual" => DictionarySourceFilter.Manual,
            "AutoLearned" => DictionarySourceFilter.AutoLearned,
            _ => DictionarySourceFilter.All,
        };

        ViewModel.SetDictionaryFilterSource(filter);
    }

    private void OnDictionaryListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || ViewModel is null)
        {
            return;
        }

        DictionaryRowItem? selectedRow = DictionaryListView.SelectedItem as DictionaryRowItem;
        foreach (DictionaryRowItem row in _rows)
        {
            row.IsSelected = ReferenceEquals(row, selectedRow);
        }

        ViewModel.SelectDictionaryEntry(selectedRow?.Id);
    }

    private void OnDictionaryListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || _isDialogOpen || ViewModel is null)
        {
            return;
        }

        if (e.Key == VirtualKey.Delete && ViewModel.SelectedDictionaryEntry is { } selected)
        {
            ViewModel.DeleteDictionaryEntry(selected.Id);
            e.Handled = true;
        }
    }

    private void OnRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DictionaryRowItem row })
        {
            row.IsHovered = true;
        }
    }

    private void OnRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DictionaryRowItem row })
        {
            row.IsHovered = false;
        }
    }

    private void OnRowActionGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DictionaryRowItem row })
        {
            row.IsActionsFocused = true;
        }
    }

    private void OnRowActionLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DictionaryRowItem row })
        {
            row.IsActionsFocused = false;
        }
    }

    private void OnRowDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (sender is FrameworkElement { DataContext: DictionaryRowItem row } && ViewModel is not null)
        {
            ViewModel.SelectDictionaryEntry(row.Id);
            _ = ShowEntryDialogAsync(row.Entry);
            e.Handled = true;
        }
    }

    private void OnRowRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DictionaryRowItem row } element || ViewModel is null)
        {
            return;
        }

        ViewModel.SelectDictionaryEntry(row.Id);
        SyncSelectionFromViewModel(scrollIntoView: false);

        MenuFlyout flyout = new();

        MenuFlyoutItem editItem = new()
        {
            Text = "编辑…",
            Icon = FluentIcons.CreatePathIcon(FluentIcons.Edit20Regular, displaySize: 16),
        };
        editItem.Click += (_, _) => _ = ShowEntryDialogAsync(row.Entry);

        MenuFlyoutItem deleteItem = new()
        {
            Text = "删除",
            Icon = FluentIcons.CreatePathIcon(FluentIcons.Delete20Regular, displaySize: 16),
            KeyboardAcceleratorTextOverride = "Delete",
        };
        deleteItem.Click += (_, _) => ViewModel?.DeleteDictionaryEntry(row.Id);

        flyout.Items.Add(editItem);
        flyout.Items.Add(deleteItem);

        flyout.ShowAt(element, new FlyoutShowOptions
        {
            Position = e.GetPosition(element),
        });
        e.Handled = true;
    }

    private void OnRowEditButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DictionaryRowItem row } && ViewModel is not null)
        {
            ViewModel.SelectDictionaryEntry(row.Id);
            _ = ShowEntryDialogAsync(row.Entry);
        }
    }

    private void OnRowDeleteButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DictionaryRowItem row } && ViewModel is not null)
        {
            ViewModel.DeleteDictionaryEntry(row.Id);
        }
    }

    private void OnAddEntryButtonClick(object sender, RoutedEventArgs e)
    {
        _ = ShowEntryDialogAsync(existingEntry: null);
    }

    private async Task ShowEntryDialogAsync(DictionaryEntry? existingEntry)
    {
        if (_isDialogOpen || ViewModel is null || XamlRoot is null)
        {
            return;
        }

        _isDialogOpen = true;
        ClearRowHoverStates();

        try
        {
            bool isEdit = existingEntry is not null;

            Style? bodyStyle = Application.Current.Resources.TryGetValue("BodyTextStyle", out object? bs) ? bs as Style : null;

            TextBox spokenBox = CreateDialogTextBox("可选，如 voice more", existingEntry?.SpokenForm ?? string.Empty, "听到");
            TextBox writtenBox = CreateDialogTextBox("如 Voice More", existingEntry?.WrittenForm ?? string.Empty, "写成");
            TextBox categoryBox = CreateDialogTextBox("可选", existingEntry?.Category ?? string.Empty, "分类");
            TextBox notesBox = CreateDialogTextBox("可选", existingEntry?.Notes ?? string.Empty, "备注");

            Grid formGrid = new()
            {
                ColumnSpacing = 12,
                RowSpacing = 16,
                Margin = new Thickness(0, 4, 0, 0),
            };
            formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            formGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            formGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            formGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            AddLabeledField(formGrid, 0, 0, "听到", spokenBox, bodyStyle);
            AddLabeledField(formGrid, 0, 1, "写成", writtenBox, bodyStyle);
            AddLabeledField(formGrid, 1, 0, "分类", categoryBox, bodyStyle);
            AddLabeledField(formGrid, 1, 1, "备注", notesBox, bodyStyle);

            ContentDialog dialog = new()
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme,
                Title = isEdit ? "编辑词条" : "添加词条",
                Content = formGrid,
                PrimaryButtonText = "保存",
                SecondaryButtonText = isEdit ? "删除" : string.Empty,
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(writtenBox.Text),
            };

            // Lock ContentDialog width to exact 420px per specification.
            dialog.Resources["ContentDialogMinWidth"] = 420.0;
            dialog.Resources["ContentDialogMaxWidth"] = 420.0;

            bool submittedViaEnter = false;

            writtenBox.TextChanged += (_, _) =>
            {
                dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(writtenBox.Text);
            };

            void HandleInputKeyDown(object _, KeyRoutedEventArgs args)
            {
                if (args.Key == VirtualKey.Enter)
                {
                    args.Handled = true;
                    if (!string.IsNullOrWhiteSpace(writtenBox.Text))
                    {
                        submittedViaEnter = true;
                        dialog.Hide();
                    }
                }
            }

            spokenBox.KeyDown += HandleInputKeyDown;
            writtenBox.KeyDown += HandleInputKeyDown;
            categoryBox.KeyDown += HandleInputKeyDown;
            notesBox.KeyDown += HandleInputKeyDown;

            dialog.Opened += (_, _) =>
            {
                spokenBox.Focus(FocusState.Programmatic);
                spokenBox.SelectionStart = spokenBox.Text.Length;
            };

            ContentDialogResult result = await dialog.ShowAsync();

            if (result == ContentDialogResult.Primary || submittedViaEnter)
            {
                string written = writtenBox.Text.Trim();
                if (string.IsNullOrEmpty(written))
                {
                    return;
                }

                string spoken = spokenBox.Text.Trim();
                string category = categoryBox.Text.Trim();
                string notes = notesBox.Text.Trim();

                if (existingEntry is null)
                {
                    ViewModel.AddDictionaryEntry(spoken, written, category, notes);
                }
                else
                {
                    ViewModel.UpdateDictionaryEntry(existingEntry with
                    {
                        SpokenForm = spoken,
                        WrittenForm = written,
                        Category = category,
                        Notes = notes,
                    });
                }
            }
            else if (result == ContentDialogResult.Secondary && existingEntry is not null)
            {
                ViewModel.DeleteDictionaryEntry(existingEntry.Id);
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async void OnImportButtonClick(object sender, RoutedEventArgs e)
    {
        if (_isPickerOpen || ViewModel is null)
        {
            return;
        }

        nint hwnd = ResolveWindowHandle();
        if (hwnd == 0)
        {
            return;
        }

        _isPickerOpen = true;
        try
        {
            string? selectedPath = Win32FileDialogHelper.ShowOpenFileDialog(
                ownerHwnd: hwnd,
                filter: "CSV / 文本文件 (*.csv;*.txt)\0*.csv;*.txt\0所有文件 (*.*)\0*.*\0\0",
                initialDirectory: Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                title: "导入词典");
            if (string.IsNullOrEmpty(selectedPath))
            {
                return;
            }

            string csvContent = await File.ReadAllTextAsync(selectedPath, Encoding.UTF8);
            ViewModel.ImportDictionaryCsv(csvContent);
        }
        catch
        {
            // Ignore user cancellation or transient picker errors.
        }
        finally
        {
            _isPickerOpen = false;
        }
    }

    private async void OnExportButtonClick(object sender, RoutedEventArgs e)
    {
        if (_isPickerOpen || ViewModel is null)
        {
            return;
        }

        IReadOnlyList<DictionaryEntry> entries = ViewModel.AllDictionaryEntries;
        if (entries.Count == 0)
        {
            return;
        }

        nint hwnd = ResolveWindowHandle();
        if (hwnd == 0)
        {
            return;
        }

        _isPickerOpen = true;
        try
        {
            string? targetPath = Win32FileDialogHelper.ShowSaveFileDialog(
                ownerHwnd: hwnd,
                filter: "CSV 文件 (*.csv)\0*.csv\0\0",
                defaultExtension: ".csv",
                suggestedFileName: "voice-more-dictionary.csv",
                initialDirectory: Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                title: "导出词典");
            if (string.IsNullOrEmpty(targetPath))
            {
                return;
            }

            string csv = DictionaryCSV.Export(entries);
            await File.WriteAllTextAsync(targetPath, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            ViewModel.ShowToast($"已导出 {entries.Count} 条");
        }
        catch
        {
            // Ignore user cancellation or transient picker errors.
        }
        finally
        {
            _isPickerOpen = false;
        }
    }

    private static nint ResolveWindowHandle()
    {
        MainWindow? mainWindow = App.Current.MainWindow;
        if (mainWindow is null)
        {
            return 0;
        }

        return mainWindow.WindowHandle != 0
            ? mainWindow.WindowHandle
            : WindowNative.GetWindowHandle(mainWindow);
    }

    private static TextBox CreateDialogTextBox(string placeholder, string initialValue, string automationName)
    {
        TextBox textBox = new()
        {
            Height = 32,
            PlaceholderText = placeholder,
            Text = initialValue,
        };
        AutomationProperties.SetName(textBox, automationName);
        return textBox;
    }

    private static void AddLabeledField(
        Grid grid,
        int row,
        int column,
        string label,
        TextBox input,
        Style? labelStyle)
    {
        StackPanel container = new()
        {
            Spacing = 8,
        };

        TextBlock labelBlock = new()
        {
            Text = label,
        };
        if (labelStyle is not null)
        {
            labelBlock.Style = labelStyle;
        }

        container.Children.Add(labelBlock);
        container.Children.Add(input);

        Grid.SetRow(container, row);
        Grid.SetColumn(container, column);
        grid.Children.Add(container);
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        DependencyObject? current = source;
        while (current is not null)
        {
            if (current is ButtonBase)
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}

/// <summary>
/// Presentation row model for <see cref="DictionaryPage"/> supporting live hover, selection,
/// and keyboard focus-within visibility for inline Edit and Delete action buttons.
/// </summary>
public sealed class DictionaryRowItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _isHovered;
    private bool _isActionsFocused;

    public DictionaryRowItem(DictionaryEntry entry)
    {
        Entry = entry;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DictionaryEntry Entry { get; }
    public long Id => Entry.Id;
    public string SpokenDisplay => string.IsNullOrWhiteSpace(Entry.SpokenForm) ? "—" : Entry.SpokenForm;
    public string WrittenForm => Entry.WrittenForm;
    public string Category => Entry.Category;
    public string Notes => Entry.Notes;
    public bool IsAutoLearned => Entry.Source == DictionaryEntrySource.AutoLearned;
    public Visibility AutoTagVisibility => IsAutoLearned ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ManualTextVisibility => IsAutoLearned ? Visibility.Collapsed : Visibility.Visible;
    public string EditAutomationName => $"编辑 {Entry.WrittenForm}";
    public string DeleteAutomationName => $"删除 {Entry.WrittenForm}";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                NotifyInteractionState();
            }
        }
    }

    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_isHovered != value)
            {
                _isHovered = value;
                NotifyInteractionState();
            }
        }
    }

    public bool IsActionsFocused
    {
        get => _isActionsFocused;
        set
        {
            if (_isActionsFocused != value)
            {
                _isActionsFocused = value;
                NotifyInteractionState();
            }
        }
    }

    public Visibility SelectionBarVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;
    public double RowHighlightOpacity => (_isSelected || _isHovered) ? 1.0 : 0.0;
    public double ActionsOpacity => (_isSelected || _isHovered || _isActionsFocused) ? 1.0 : 0.0;

    private void NotifyInteractionState()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHovered)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActionsFocused)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionBarVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowHighlightOpacity)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionsOpacity)));
    }
}
