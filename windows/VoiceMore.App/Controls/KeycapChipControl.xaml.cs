using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using VoiceMore.Core.Models;

namespace VoiceMore.App.Controls;

/// <summary>
/// Renders a keyboard shortcut as one or more styled keycap chips separated by <c>"+"</c>
/// (e.g., <c>[右 Fn]</c>, <c>[右 Fn] + [Shift]</c>, <c>[Copilot 键]</c>, <c>[Ctrl] + [F8]</c>).
/// </summary>
public sealed partial class KeycapChipControl : UserControl
{
    public static readonly DependencyProperty ShortcutProperty = DependencyProperty.Register(
        nameof(Shortcut),
        typeof(ShortcutBinding),
        typeof(KeycapChipControl),
        new PropertyMetadata(null, OnBindingChanged));

    public static readonly DependencyProperty DisplayTextProperty = DependencyProperty.Register(
        nameof(DisplayText),
        typeof(string),
        typeof(KeycapChipControl),
        new PropertyMetadata(string.Empty, OnBindingChanged));

    public static readonly DependencyProperty IsCompactProperty = DependencyProperty.Register(
        nameof(IsCompact),
        typeof(bool),
        typeof(KeycapChipControl),
        new PropertyMetadata(false, OnBindingChanged));

    public KeycapChipControl()
    {
        InitializeComponent();
    }

    public ShortcutBinding? Shortcut
    {
        get => (ShortcutBinding?)GetValue(ShortcutProperty);
        set => SetValue(ShortcutProperty, value);
    }

    public string DisplayText
    {
        get => (string)GetValue(DisplayTextProperty);
        set => SetValue(DisplayTextProperty, value);
    }

    public bool IsCompact
    {
        get => (bool)GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    private static void OnBindingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is KeycapChipControl control)
        {
            control.RebuildKeycaps();
        }
    }

    private void RebuildKeycaps()
    {
        KeycapPanel.Children.Clear();

        IReadOnlyList<string> parts = ResolveParts();
        if (parts.Count == 0)
        {
            return;
        }

        Style? borderStyle = Application.Current?.Resources.TryGetValue("KeycapBorderStyle", out object? bs) == true ? bs as Style : null;
        Style? textStyle = Application.Current?.Resources.TryGetValue("KeycapTextStyle", out object? ts) == true ? ts as Style : null;
        Style? captionStyle = Application.Current?.Resources.TryGetValue("CaptionTextStyle", out object? cs) == true ? cs as Style : null;

        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                TextBlock plus = new()
                {
                    Text = "+",
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(1, 0, 1, 0),
                };
                if (captionStyle is not null)
                {
                    plus.Style = captionStyle;
                }

                KeycapPanel.Children.Add(plus);
            }

            TextBlock label = new()
            {
                Text = parts[i],
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (textStyle is not null)
            {
                label.Style = textStyle;
            }

            if (IsCompact)
            {
                label.FontSize = 11;
                label.LineHeight = 14;
            }

            Border chip = new()
            {
                Child = label,
            };
            if (borderStyle is not null)
            {
                chip.Style = borderStyle;
            }

            if (IsCompact)
            {
                chip.MinHeight = 18;
                chip.Padding = new Thickness(5, 0, 5, 0);
            }

            KeycapPanel.Children.Add(chip);
        }
    }

    private IReadOnlyList<string> ResolveParts()
    {
        if (Shortcut is { } binding)
        {
            return binding.KeycapParts;
        }

        if (string.IsNullOrWhiteSpace(DisplayText))
        {
            return [];
        }

        return DisplayText
            .Split(" + ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
