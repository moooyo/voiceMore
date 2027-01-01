using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using VoiceMore.App.Helpers;

namespace VoiceMore.App.Controls;

/// <summary>
/// Floating green success toast banner with optional 5-second Undo button (main-window.md Section 5).
/// Automatically centers inside the History right detail pane when <see cref="IsHistoryDetailPositioned"/> is true,
/// or at bottom-center of the content area on all other pages.
/// </summary>
public sealed partial class ToastHostControl : UserControl
{
    public static readonly DependencyProperty IsToastVisibleProperty = DependencyProperty.Register(
        nameof(IsToastVisible),
        typeof(bool),
        typeof(ToastHostControl),
        new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty ToastTextProperty = DependencyProperty.Register(
        nameof(ToastText),
        typeof(string),
        typeof(ToastHostControl),
        new PropertyMetadata(string.Empty, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty HasUndoProperty = DependencyProperty.Register(
        nameof(HasUndo),
        typeof(bool),
        typeof(ToastHostControl),
        new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public static readonly DependencyProperty IsHistoryDetailPositionedProperty = DependencyProperty.Register(
        nameof(IsHistoryDetailPositioned),
        typeof(bool),
        typeof(ToastHostControl),
        new PropertyMetadata(false, OnVisualStatePropertyChanged));

    public event Action? UndoRequested;

    public ToastHostControl()
    {
        InitializeComponent();
        UndoButton.Content = UiStrings.Get("Toast_Undo");
        UpdateVisuals();
    }

    public bool IsToastVisible
    {
        get => (bool)GetValue(IsToastVisibleProperty);
        set => SetValue(IsToastVisibleProperty, value);
    }

    public string ToastText
    {
        get => (string)GetValue(ToastTextProperty);
        set => SetValue(ToastTextProperty, value);
    }

    public bool HasUndo
    {
        get => (bool)GetValue(HasUndoProperty);
        set => SetValue(HasUndoProperty, value);
    }

    public bool IsHistoryDetailPositioned
    {
        get => (bool)GetValue(IsHistoryDetailPositionedProperty);
        set => SetValue(IsHistoryDetailPositionedProperty, value);
    }

    private static void OnVisualStatePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ToastHostControl control)
        {
            control.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        PositionHost.Margin = IsHistoryDetailPositioned
            ? new Thickness(316, 0, 32, 118)
            : new Thickness(0, 0, 0, 20);

        MessageTextBlock.Text = ToastText ?? string.Empty;
        UndoButton.Visibility = HasUndo ? Visibility.Visible : Visibility.Collapsed;
        ToastBorder.Padding = HasUndo
            ? new Thickness(15, 3, 6, 3)
            : new Thickness(15, 3, 16, 3);
        bool showToast = IsToastVisible && !string.IsNullOrEmpty(ToastText);
        bool wasVisible = ToastBorder.Visibility == Visibility.Visible;
        string prevName = AutomationProperties.GetName(ToastBorder);
        string nextName = ToastText ?? string.Empty;

        ToastBorder.Visibility = showToast
            ? Visibility.Visible
            : Visibility.Collapsed;

        AutomationProperties.SetName(ToastBorder, nextName);

        if (showToast && (!wasVisible || !string.Equals(prevName, nextName, StringComparison.Ordinal)))
        {
            AutomationPeer? peer = FrameworkElementAutomationPeer.FromElement(ToastBorder);
            peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        UndoRequested?.Invoke();
    }
}
