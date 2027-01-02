using System.ComponentModel;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using Windows.System;
using Windows.UI.Core;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Settings › 快捷键与翻译 subpage implementing the conditional Right Fn warning InfoBar (AltGr-aware),
/// activation mode Segmented control, multi-binding shortcut chips with live recorder validation
/// (wired to both <see cref="Win32HotkeyMonitor"/> and in-window KeyDown fallback), and the
/// 14-language target language radio list with reorder/remove/add menus.
/// </summary>
public sealed partial class SettingsKeysPage : Page, ISettingsSubpage
{
    private readonly HotkeyRecorderSession _localRecorderSession = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _uiDispatcher;
    private HotkeyMode? _listeningMode;
    private string? _recorderErrorMessage;
    private bool _subscribedRawFnCapture;
    private bool _suppressLostFocus;
    private bool _isSyncing;
    private FlyoutBase? _activeFlyout;

    public AppViewModel? ViewModel { get; private set; }
    public bool IsRightFnWarningVisible => RightFnWarningInfoBar.Visibility == Visibility.Visible;
    public bool IsListening => _listeningMode.HasValue;
    public string DictationNoteText => DictationStatusNote.Text;
    public bool IsResetKeysEnabled => ResetKeysButton.IsEnabled;

    public void BeginWalkthroughRecorder(HotkeyMode mode)
    {
        Button target = mode == HotkeyMode.Translation ? TranslationAddButton : DictationAddButton;
        ToggleHotkeyRecorder(mode, target);
    }

    public HotkeyValidationResult FeedWalkthroughRecorderKey(RawKeyInputEvent raw)
    {
        if (!_listeningMode.HasValue || ViewModel is null)
        {
            return new HotkeyValidationResult(HotkeyValidationStatus.Pending, null, null);
        }

        HotkeyValidationResult result = _localRecorderSession.HandleRawKey(
            raw,
            ViewModel.Settings.DictationShortcuts,
            ViewModel.Settings.TranslationShortcuts);

        if (result.Status != HotkeyValidationStatus.Pending)
        {
            ApplyValidationResult(result);
        }

        return result;
    }

    public void CancelWalkthroughRecorder() => CancelHotkeyRecorder();
    public void RemoveShortcutForWalkthrough(ShortcutBinding binding, bool isTranslation) => RemoveShortcutBinding(binding, isTranslation);
    public void ResetKeysForWalkthrough() => OnResetKeysClick(ResetKeysButton, new RoutedEventArgs());
    public void MoveTargetLanguageForWalkthrough(int index, int delta) => MoveTargetLanguage(index, delta);
    public void RemoveTargetLanguageForWalkthrough(string code) => RemoveTargetLanguage(code);

    public void AddTargetLanguageForWalkthrough(string codeToAdd)
    {
        ViewModel?.UpdateSettings(s =>
        {
            List<string> codes = TranslationCatalog.LanguagesForCodes(s.TranslationTargetLanguages)
                .Select(static l => l.Code)
                .ToList();
            if (!codes.Any(c => string.Equals(c, codeToAdd, StringComparison.OrdinalIgnoreCase)))
            {
                codes.Add(codeToAdd);
            }

            return s with { TranslationTargetLanguages = codes };
        });
    }

    public SettingsKeysPage()
    {
        InitializeComponent();
        _uiDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() ?? DispatcherQueue;
        ActualThemeChanged += OnActualThemeChanged;
    }

    public void ResetScrollToTop()
    {
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    public void CleanupOnLeave()
    {
        CancelHotkeyRecorder();
        CloseActiveFlyout();
    }

    public void DetachFromViewModel() => DetachViewModel();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachViewModel();
        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;

        ResetScrollToTop();
        SyncAllFromViewModel();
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
        SyncAllFromViewModel();
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
            case nameof(AppViewModel.IsAltGrLayout):
            case nameof(AppViewModel.HasReceivedRightFn):
            case nameof(AppViewModel.IsRightFnUnverified):
                SyncAllFromViewModel();
                break;
        }
    }

    private void SyncAllFromViewModel()
    {
        if (ViewModel is null)
        {
            return;
        }

        AppSettings s = ViewModel.Settings;
        _isSyncing = true;
        try
        {
            SyncRightFnBanner(s);
            SyncActivationMode(s);
            RebuildShortcutChips(DictationChipsPanel, DictationAddButton, s.DictationShortcuts, isTranslation: false);
            RebuildShortcutChips(TranslationChipsPanel, TranslationAddButton, s.TranslationShortcuts, isTranslation: true);
            SyncRecorderUi();
            SyncResetKeysButton(s);
            RebuildTargetLanguagesList(s);
        }
        finally
        {
            _isSyncing = false;
        }
    }

    #region Right Fn InfoBar & Activation Mode

    private void SyncRightFnBanner(AppSettings settings)
    {
        bool showWarning = ViewModel is not null && FnFallbackPolicy.ShouldShowSettingsWarning(settings);
        if (!showWarning)
        {
            RightFnWarningInfoBar.IsOpen = false;
            RightFnWarningInfoBar.Visibility = Visibility.Collapsed;
            return;
        }

        FnFallbackRecommendation rec = FnFallbackPolicy.GetRecommendation(ViewModel!.IsAltGrLayout);
        RightFnWarningInfoBar.Title = rec.BannerTitle;
        RightFnWarningInfoBar.Message = rec.BannerDescription;
        SwapRightFnButton.Content = rec.ActionButtonLabel;
        RightFnWarningInfoBar.Visibility = Visibility.Visible;
        RightFnWarningInfoBar.IsOpen = true;
    }

    private void SyncActivationMode(AppSettings settings)
    {
        ActivationModeCard.Description = settings.HotkeyActivationMode.GetZhCaption();
        int targetIndex = settings.HotkeyActivationMode == HotkeyActivationMode.SingleTapToggle ? 1 : 0;
        if (ActivationModeSegmented.SelectedIndex != targetIndex)
        {
            ActivationModeSegmented.SelectedIndex = targetIndex;
        }
    }

    private void OnSwapRightFnClick(object sender, RoutedEventArgs e)
    {
        CancelHotkeyRecorder();
        ViewModel?.ApplyRightFnFallback();
    }

    private void OnActivationModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || ViewModel is null) return;
        if (ActivationModeSegmented.SelectedItem is SegmentedItem { Tag: string tag }
            && HotkeyActivationModeExtensions.TryParseWire(tag, out HotkeyActivationMode mode))
        {
            ActivationModeCard.Description = mode.GetZhCaption();
            ViewModel.UpdateSettings(s => s with { HotkeyActivationMode = mode });
        }
    }

    #endregion

    #region Shortcut Chips, Recorder & Reset Defaults

    private void RebuildShortcutChips(
        Panel container,
        Button trailingAddButton,
        IReadOnlyList<ShortcutBinding> bindings,
        bool isTranslation)
    {
        // Keep the trailing Add button in-place so focus is never disrupted while recording.
        for (int i = container.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(container.Children[i], trailingAddButton))
            {
                container.Children.RemoveAt(i);
            }
        }

        Brush accentBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "AppAccentVisualBrush");
        Brush onAccentBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "AppAccentTextOnVisualBrush");

        // Spec §3.3.2: Dictation must keep >= 1 binding; Translation may have 0 bindings.
        bool canRemove = isTranslation || bindings.Count > 1;

        int insertIndex = 0;
        foreach (ShortcutBinding binding in bindings)
        {
            StackPanel content = new()
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            TextBlock label = new()
            {
                Text = binding.DisplayName,
                FontSize = 14,
                LineHeight = 20,
                Foreground = onAccentBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(label);

            if (canRemove)
            {
                ShortcutBinding captured = binding;
                Button removeBtn = new()
                {
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(0),
                    Margin = new Thickness(2, 0, 0, 0),
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Content = FluentIcons.CreateScaledIcon(FluentIcons.Dismiss16Regular, size: 12, foreground: onAccentBrush),
                };
                AutomationProperties.SetName(removeBtn, $"移除 {captured.DisplayName}");
                ToolTipService.SetToolTip(removeBtn, "移除");
                removeBtn.Click += (_, _) => RemoveShortcutBinding(captured, isTranslation);
                content.Children.Add(removeBtn);
            }

            Border chip = new()
            {
                Height = 32,
                CornerRadius = new CornerRadius(4),
                Background = accentBrush,
                Padding = canRemove ? new Thickness(11, 0, 3, 0) : new Thickness(11, 0, 11, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = content,
            };

            container.Children.Insert(insertIndex++, chip);
        }
    }

    private void RemoveShortcutBinding(ShortcutBinding toRemove, bool isTranslation)
    {
        if (ViewModel is null) return;
        CancelHotkeyRecorder();

        ViewModel.UpdateSettings(s =>
        {
            if (isTranslation)
            {
                ShortcutBinding[] remaining = s.TranslationShortcuts
                    .Where(b => !b.IsEquivalentTo(toRemove))
                    .ToArray();
                return s with { TranslationShortcuts = remaining };
            }
            else
            {
                if (s.DictationShortcuts.Count <= 1)
                {
                    return s;
                }

                ShortcutBinding[] remaining = s.DictationShortcuts
                    .Where(b => !b.IsEquivalentTo(toRemove))
                    .ToArray();
                return remaining.Length > 0 ? s with { DictationShortcuts = remaining } : s;
            }
        });
    }

    private void SyncRecorderUi()
    {
        Brush secondaryBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "TextFillColorSecondaryBrush");
        Brush warnBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "SystemFillColorCautionBrush");

        ApplyRecorderRowUi(
            mode: HotkeyMode.Dictation,
            button: DictationAddButton,
            noteText: DictationStatusNote,
            secondaryBrush: secondaryBrush,
            warnBrush: warnBrush);

        ApplyRecorderRowUi(
            mode: HotkeyMode.Translation,
            button: TranslationAddButton,
            noteText: TranslationStatusNote,
            secondaryBrush: secondaryBrush,
            warnBrush: warnBrush);
    }

    private void ApplyRecorderRowUi(
        HotkeyMode mode,
        Button button,
        TextBlock noteText,
        Brush secondaryBrush,
        Brush warnBrush)
    {
        bool isListeningHere = _listeningMode == mode;
        Style? targetStyle = isListeningHere ? SettingsVisualHelpers.ResolveStyle("AccentButtonStyle") : null;

        if (!ReferenceEquals(button.Style, targetStyle))
        {
            _suppressLostFocus = true;
            try
            {
                button.Style = targetStyle;
            }
            finally
            {
                if (isListeningHere)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_listeningMode == mode)
                        {
                            button.Focus(FocusState.Programmatic);
                        }

                        _suppressLostFocus = false;
                    });
                }
                else
                {
                    _suppressLostFocus = false;
                }
            }
        }

        button.Content = isListeningHere ? "按下快捷键…" : "添加";
        (mode == HotkeyMode.Dictation ? DictationChipsPanel : TranslationChipsPanel).InvalidateMeasure();

        if (isListeningHere)
        {
            if (!string.IsNullOrEmpty(_recorderErrorMessage))
            {
                noteText.Text = _recorderErrorMessage;
                noteText.Foreground = warnBrush;
                noteText.Visibility = Visibility.Visible;
            }
            else
            {
                noteText.Text = "按 Esc 取消";
                noteText.Foreground = secondaryBrush;
                noteText.Visibility = Visibility.Visible;
            }
        }
        else
        {
            noteText.Text = string.Empty;
            noteText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnDictationAddClick(object sender, RoutedEventArgs e) =>
        ToggleHotkeyRecorder(HotkeyMode.Dictation, DictationAddButton);

    private void OnTranslationAddClick(object sender, RoutedEventArgs e) =>
        ToggleHotkeyRecorder(HotkeyMode.Translation, TranslationAddButton);

    private void ToggleHotkeyRecorder(HotkeyMode targetMode, Button triggerButton)
    {
        if (ViewModel is null) return;

        if (_listeningMode == targetMode)
        {
            CancelHotkeyRecorder();
            return;
        }

        CancelHotkeyRecorder();

        _listeningMode = targetMode;
        _recorderErrorMessage = null;
        _localRecorderSession.BeginListening(targetMode);

        // Suspend global dictation triggers while recording shortcuts.
        // Standard keys and modifiers are captured reliably in-window via PreviewKeyDown/PreviewKeyUp
        // (immune to Windows 11 CoreInput/WinUI same-process WH_KEYBOARD_LL bypass), while hardware vendor
        // unknown Right Fn scancodes arrive via Raw Input (RawKeyCaptured).
        ViewModel.IsRecordingHotkey = true;
        ViewModel.HotkeyMonitor.IsSuspended = true;
        if (!_subscribedRawFnCapture)
        {
            ViewModel.HotkeyMonitor.RawKeyCaptured += HandleMonitorRawKeyCaptured;
            _subscribedRawFnCapture = true;
        }

        SyncRecorderUi();
        triggerButton.Focus(FocusState.Programmatic);
    }

    internal void HandleInterceptedAltF4()
    {
        if (!_listeningMode.HasValue || ViewModel is null)
        {
            return;
        }

        // Feed Alt + F4 into the active recorder session so Spec Rule 8 displays its inline
        // rejection warning without closing MainWindow.
        RawKeyInputEvent raw = new(
            VirtualKey: (int)VirtualKey.F4,
            ScanCode: 0x3E,
            IsExtended: false,
            IsKeyDown: true,
            ActiveModifiers: ModifierFlags.LeftAlt,
            IsUnknownFnScanCode: false);

        HotkeyValidationResult result = _localRecorderSession.HandleRawKey(
            raw,
            ViewModel.Settings.DictationShortcuts,
            ViewModel.Settings.TranslationShortcuts);

        if (result.Status != HotkeyValidationStatus.Pending)
        {
            ApplyValidationResult(result);
        }
    }

    private void CancelHotkeyRecorder()
    {
        bool wasListening = _listeningMode.HasValue || _recorderErrorMessage is not null;
        _listeningMode = null;
        _recorderErrorMessage = null;
        _localRecorderSession.Cancel();

        if (ViewModel is not null)
        {
            if (_subscribedRawFnCapture)
            {
                ViewModel.HotkeyMonitor.RawKeyCaptured -= HandleMonitorRawKeyCaptured;
                _subscribedRawFnCapture = false;
            }

            if (wasListening)
            {
                ViewModel.HotkeyMonitor.IsSuspended = false;
            }

            ViewModel.IsRecordingHotkey = false;
        }

        if (wasListening)
        {
            SyncRecorderUi();
        }
    }

    private void HandleMonitorRawKeyCaptured(RawKeyInputEvent raw)
    {
        if (!raw.IsUnknownFnScanCode)
        {
            return;
        }

        _uiDispatcher.TryEnqueue(() =>
        {
            if (!_listeningMode.HasValue || ViewModel is null)
            {
                return;
            }

            HotkeyValidationResult result = _localRecorderSession.HandleRawKey(
                raw,
                ViewModel.Settings.DictationShortcuts,
                ViewModel.Settings.TranslationShortcuts);

            if (result.Status != HotkeyValidationStatus.Pending)
            {
                ApplyValidationResult(result);
            }
        });
    }

    private void ApplyValidationResult(HotkeyValidationResult result)
    {
        if (!_listeningMode.HasValue || ViewModel is null)
        {
            return;
        }

        HotkeyMode targetMode = _listeningMode.Value;
        switch (result.Status)
        {
            case HotkeyValidationStatus.Accepted when result.Binding is not null:
                ShortcutBinding accepted = result.Binding;
                CancelHotkeyRecorder();

                ViewModel.UpdateSettings(s =>
                {
                    if (targetMode == HotkeyMode.Dictation)
                    {
                        if (s.DictationShortcuts.Any(existing => existing.IsEquivalentTo(accepted)))
                        {
                            return s;
                        }

                        return s with { DictationShortcuts = [.. s.DictationShortcuts, accepted] };
                    }
                    else
                    {
                        if (s.TranslationShortcuts.Any(existing => existing.IsEquivalentTo(accepted)))
                        {
                            return s;
                        }

                        return s with { TranslationShortcuts = [.. s.TranslationShortcuts, accepted] };
                    }
                });

                if (accepted.UsesRightFn && accepted.ScanCode.HasValue)
                {
                    ViewModel.RecordRightFnReceived(accepted.ScanCode, accepted.IsExtendedScanCode);
                }

                break;

            case HotkeyValidationStatus.AcceptedNoOp:
            case HotkeyValidationStatus.Cancelled:
                CancelHotkeyRecorder();
                break;

            case HotkeyValidationStatus.Rejected:
                // Spec §3.3.3: Stay in listening mode and display inline warning message.
                _recorderErrorMessage = result.ErrorMessage;
                SyncRecorderUi();
                break;
        }
    }

    private void OnRecorderButtonPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_listeningMode.HasValue || ViewModel is null)
        {
            return;
        }

        // Always prevent focused Button from handling Space/Enter/Tab/Alt/Esc normally while recording.
        e.Handled = true;

        if (e.KeyStatus.WasKeyDown)
        {
            return;
        }

        int vk = NormalizeWinUiVirtualKey(e.Key, e.KeyStatus);
        ModifierFlags activeModifiers = ProbeWinUiActiveModifiers();
        ModifierFlags modFlag = ShortcutBinding.ModifierFlagForVirtualKey(vk);
        if (modFlag != ModifierFlags.None)
        {
            activeModifiers |= modFlag;
        }

        RawKeyInputEvent raw = new(
            VirtualKey: vk,
            ScanCode: (ushort)(e.KeyStatus.ScanCode & 0xFFFFu),
            IsExtended: e.KeyStatus.IsExtendedKey,
            IsKeyDown: true,
            ActiveModifiers: activeModifiers,
            IsUnknownFnScanCode: false);

        HotkeyValidationResult result = _localRecorderSession.HandleRawKey(
            raw,
            ViewModel.Settings.DictationShortcuts,
            ViewModel.Settings.TranslationShortcuts);

        if (result.Status != HotkeyValidationStatus.Pending)
        {
            ApplyValidationResult(result);
        }
    }

    private void OnRecorderButtonPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!_listeningMode.HasValue || ViewModel is null)
        {
            return;
        }

        e.Handled = true;

        int vk = NormalizeWinUiVirtualKey(e.Key, e.KeyStatus);
        ModifierFlags modFlag = ShortcutBinding.ModifierFlagForVirtualKey(vk);
        ModifierFlags activeModifiers = ProbeWinUiActiveModifiers() & ~modFlag;

        RawKeyInputEvent raw = new(
            VirtualKey: vk,
            ScanCode: (ushort)(e.KeyStatus.ScanCode & 0xFFFFu),
            IsExtended: e.KeyStatus.IsExtendedKey,
            IsKeyDown: false,
            ActiveModifiers: activeModifiers,
            IsUnknownFnScanCode: false);

        HotkeyValidationResult result = _localRecorderSession.HandleRawKey(
            raw,
            ViewModel.Settings.DictationShortcuts,
            ViewModel.Settings.TranslationShortcuts);

        if (result.Status != HotkeyValidationStatus.Pending)
        {
            ApplyValidationResult(result);
        }
    }

    private void OnRecorderButtonLostFocus(object sender, RoutedEventArgs e)
    {
        if (_suppressLostFocus || !_listeningMode.HasValue)
        {
            return;
        }

        bool isActiveTrigger = (_listeningMode == HotkeyMode.Dictation && ReferenceEquals(sender, DictationAddButton))
            || (_listeningMode == HotkeyMode.Translation && ReferenceEquals(sender, TranslationAddButton));

        if (isActiveTrigger)
        {
            CancelHotkeyRecorder();
        }
    }

    private static int NormalizeWinUiVirtualKey(VirtualKey key, CorePhysicalKeyStatus status) => key switch
    {
        VirtualKey.Control => status.IsExtendedKey ? ShortcutBinding.VkRControl : ShortcutBinding.VkLControl,
        VirtualKey.Menu => status.IsExtendedKey ? ShortcutBinding.VkRMenu : ShortcutBinding.VkLMenu,
        VirtualKey.Shift => status.ScanCode == 0x36u ? ShortcutBinding.VkRShift : ShortcutBinding.VkLShift,
        _ => (int)key,
    };

    private static ModifierFlags ProbeWinUiActiveModifiers()
    {
        ModifierFlags flags = ModifierFlags.None;
        if (IsKeyDown(VirtualKey.LeftControl)) flags |= ModifierFlags.LeftCtrl;
        if (IsKeyDown(VirtualKey.RightControl)) flags |= ModifierFlags.RightCtrl;
        if (IsKeyDown(VirtualKey.LeftMenu)) flags |= ModifierFlags.LeftAlt;
        if (IsKeyDown(VirtualKey.RightMenu)) flags |= ModifierFlags.RightAlt;
        if (IsKeyDown(VirtualKey.LeftShift)) flags |= ModifierFlags.LeftShift;
        if (IsKeyDown(VirtualKey.RightShift)) flags |= ModifierFlags.RightShift;
        if (IsKeyDown(VirtualKey.LeftWindows)) flags |= ModifierFlags.LeftWin;
        if (IsKeyDown(VirtualKey.RightWindows)) flags |= ModifierFlags.RightWin;
        if ((flags & ModifierFlags.AnyCtrl) == 0 && IsKeyDown(VirtualKey.Control)) flags |= ModifierFlags.LeftCtrl;
        if ((flags & ModifierFlags.AnyAlt) == 0 && IsKeyDown(VirtualKey.Menu)) flags |= ModifierFlags.LeftAlt;
        if ((flags & ModifierFlags.AnyShift) == 0 && IsKeyDown(VirtualKey.Shift)) flags |= ModifierFlags.LeftShift;
        return flags;
    }

    private static bool IsKeyDown(VirtualKey vk) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(vk) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

    private void SyncResetKeysButton(AppSettings s)
    {
        bool isDefault = s.HotkeyActivationMode == HotkeyActivationMode.HoldAndDoubleTapLock
            && s.DictationShortcuts.Count == 1
            && s.DictationShortcuts[0].IsEquivalentTo(ShortcutBinding.RightFn)
            && s.TranslationShortcuts.Count == 1
            && s.TranslationShortcuts[0].IsEquivalentTo(ShortcutBinding.RightFnShift);

        ResetKeysButton.IsEnabled = !isDefault;
    }

    private void OnResetKeysClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        CancelHotkeyRecorder();

        ViewModel.UpdateSettings(s => s with
        {
            HotkeyActivationMode = HotkeyActivationMode.HoldAndDoubleTapLock,
            DictationShortcuts = [ShortcutBinding.RightFn],
            TranslationShortcuts = [ShortcutBinding.RightFnShift],
        });
    }

    #endregion

    #region Target Languages Radio List & Menus

    private void RebuildTargetLanguagesList(AppSettings s)
    {
        TargetLanguagesPanel.Children.Clear();

        IReadOnlyList<TranslationLanguage> languages = TranslationCatalog.LanguagesForCodes(s.TranslationTargetLanguages);
        string activeCode = s.ActiveTranslationLanguage.Code;

        Brush dividerBrush = SettingsVisualHelpers.ResolveThemeBrush(this, "DividerStrokeColorDefaultBrush");
        Style? bodyStyle = SettingsVisualHelpers.ResolveStyle("BodyTextStyle");
        Style? captionStyle = SettingsVisualHelpers.ResolveStyle("CaptionTextStyle");
        Style? subtleIconBtnStyle = SettingsVisualHelpers.ResolveStyle("SubtleIconButtonStyle");

        for (int i = 0; i < languages.Count; i++)
        {
            TranslationLanguage lang = languages[i];
            int index = i;
            int totalCount = languages.Count;

            if (i > 0)
            {
                TargetLanguagesPanel.Children.Add(new Border
                {
                    Height = 1,
                    Background = dividerBrush,
                });
            }

            Grid rowGrid = new()
            {
                MinHeight = 48,
                Padding = new Thickness(18, 0, 12, 0),
                ColumnSpacing = 12,
            };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel radioLabelPanel = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };

            TextBlock nameBlock = new()
            {
                Text = lang.ZhDisplayName,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (bodyStyle is not null)
            {
                nameBlock.Style = bodyStyle;
            }

            TextBlock badgeBlock = new()
            {
                Text = lang.ShortBadge,
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (captionStyle is not null)
            {
                badgeBlock.Style = captionStyle;
            }

            radioLabelPanel.Children.Add(nameBlock);
            radioLabelPanel.Children.Add(badgeBlock);

            RadioButton radio = new()
            {
                GroupName = "SettingsTranslationTargetLanguages",
                Content = radioLabelPanel,
                IsChecked = string.Equals(lang.Code, activeCode, StringComparison.OrdinalIgnoreCase),
                MinWidth = 0,
                Height = 40,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(radio, $"{lang.ZhDisplayName} ({lang.ShortBadge})");

            string capturedCode = lang.Code;
            radio.Checked += (_, _) =>
            {
                if (_isSyncing || ViewModel is null) return;
                ViewModel.SetActiveTranslationLanguage(capturedCode);
            };

            Grid.SetColumn(radio, 0);
            rowGrid.Children.Add(radio);

            Button moreButton = new()
            {
                Content = FluentIcons.CreateScaledIcon(FluentIcons.MoreHorizontal20Regular, size: 16),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (subtleIconBtnStyle is not null)
            {
                moreButton.Style = subtleIconBtnStyle;
            }

            AutomationProperties.SetName(moreButton, $"{lang.ZhDisplayName}的更多操作");
            ToolTipService.SetToolTip(moreButton, "更多");
            moreButton.Click += (btnSender, _) =>
            {
                if (btnSender is FrameworkElement anchor)
                {
                    ShowLanguageMoreFlyout(anchor, capturedCode, index, totalCount);
                }
            };

            Grid.SetColumn(moreButton, 1);
            rowGrid.Children.Add(moreButton);

            TargetLanguagesPanel.Children.Add(rowGrid);
        }

        TargetLanguageFooterCaption.Text = languages.Count > 1
            ? "选中的是当前语言，翻译时点一下 Shift 换下一种"
            : "再添加一种，翻译时就能用 Shift 切换";

        AddLanguageButton.IsEnabled = languages.Count < TranslationCatalog.AllLanguages.Count;
    }

    private void ShowLanguageMoreFlyout(FrameworkElement anchor, string langCode, int index, int totalCount)
    {
        CloseActiveFlyout();

        MenuFlyout flyout = new();

        MenuFlyoutItem moveUpItem = new()
        {
            Text = "上移",
            Icon = FluentIcons.CreatePathIcon(FluentIcons.ArrowUp20Regular, displaySize: 16),
            IsEnabled = index > 0,
        };
        moveUpItem.Click += (_, _) => MoveTargetLanguage(index, -1);
        flyout.Items.Add(moveUpItem);

        MenuFlyoutItem moveDownItem = new()
        {
            Text = "下移",
            Icon = FluentIcons.CreatePathIcon(FluentIcons.ArrowDown20Regular, displaySize: 16),
            IsEnabled = index < totalCount - 1,
        };
        moveDownItem.Click += (_, _) => MoveTargetLanguage(index, 1);
        flyout.Items.Add(moveDownItem);

        flyout.Items.Add(new MenuFlyoutSeparator());

        MenuFlyoutItem removeItem = new()
        {
            Text = "移除",
            Icon = FluentIcons.CreatePathIcon(FluentIcons.Delete20Regular, displaySize: 16),
            IsEnabled = totalCount >= 2,
        };
        removeItem.Click += (_, _) => RemoveTargetLanguage(langCode);
        flyout.Items.Add(removeItem);

        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeFlyout, flyout))
            {
                _activeFlyout = null;
            }
        };

        _activeFlyout = flyout;
        flyout.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private void MoveTargetLanguage(int index, int delta)
    {
        if (ViewModel is null) return;
        ViewModel.UpdateSettings(s =>
        {
            List<string> codes = TranslationCatalog.LanguagesForCodes(s.TranslationTargetLanguages)
                .Select(static l => l.Code)
                .ToList();
            int targetIndex = index + delta;
            if (index < 0 || index >= codes.Count || targetIndex < 0 || targetIndex >= codes.Count)
            {
                return s;
            }

            string item = codes[index];
            codes.RemoveAt(index);
            codes.Insert(targetIndex, item);
            return s with { TranslationTargetLanguages = codes };
        });
    }

    private void RemoveTargetLanguage(string code)
    {
        if (ViewModel is null) return;
        ViewModel.UpdateSettings(s =>
        {
            List<string> codes = TranslationCatalog.LanguagesForCodes(s.TranslationTargetLanguages)
                .Select(static l => l.Code)
                .ToList();
            if (codes.Count < 2)
            {
                return s;
            }

            codes.RemoveAll(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase));
            if (codes.Count == 0)
            {
                return s;
            }

            string active = string.Equals(s.ActiveTranslationLanguageCode, code, StringComparison.OrdinalIgnoreCase)
                ? codes[0]
                : s.ActiveTranslationLanguageCode;

            return s with
            {
                TranslationTargetLanguages = codes,
                ActiveTranslationLanguageCode = active,
            };
        });
    }

    private void OnAddLanguageClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null) return;
        CloseActiveFlyout();

        HashSet<string> existing = new(
            TranslationCatalog.LanguagesForCodes(ViewModel.Settings.TranslationTargetLanguages).Select(static l => l.Code),
            StringComparer.OrdinalIgnoreCase);

        List<TranslationLanguage> remaining = TranslationCatalog.AllLanguages
            .Where(l => !existing.Contains(l.Code))
            .ToList();

        if (remaining.Count == 0)
        {
            return;
        }

        MenuFlyout flyout = new();
        foreach (TranslationLanguage lang in remaining)
        {
            string codeToAdd = lang.Code;
            MenuFlyoutItem item = new()
            {
                Text = lang.ZhDisplayName,
            };
            item.Click += (_, _) =>
            {
                ViewModel?.UpdateSettings(s =>
                {
                    List<string> codes = TranslationCatalog.LanguagesForCodes(s.TranslationTargetLanguages)
                        .Select(static l => l.Code)
                        .ToList();
                    if (!codes.Any(c => string.Equals(c, codeToAdd, StringComparison.OrdinalIgnoreCase)))
                    {
                        codes.Add(codeToAdd);
                    }

                    return s with { TranslationTargetLanguages = codes };
                });
            };
            flyout.Items.Add(item);
        }

        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeFlyout, flyout))
            {
                _activeFlyout = null;
            }
        };

        _activeFlyout = flyout;
        flyout.ShowAt(AddLanguageButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private void CloseActiveFlyout()
    {
        if (_activeFlyout is not null)
        {
            _activeFlyout.Hide();
            _activeFlyout = null;
        }
    }

    #endregion
}
