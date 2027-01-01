using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VoiceMore.App.Helpers;
using Windows.Foundation;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Lightweight horizontal wrap panel supporting left-aligned and right-aligned wrapping
/// (used for multi-hotkey chips and offline install command chips on narrow 720px windows).
/// </summary>
public sealed class SettingsWrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing),
        typeof(double),
        typeof(SettingsWrapPanel),
        new PropertyMetadata(6.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing),
        typeof(double),
        typeof(SettingsWrapPanel),
        new PropertyMetadata(6.0, OnLayoutPropertyChanged));

    public static readonly DependencyProperty AlignRightProperty = DependencyProperty.Register(
        nameof(AlignRight),
        typeof(bool),
        typeof(SettingsWrapPanel),
        new PropertyMetadata(false, OnLayoutPropertyChanged));

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    public bool AlignRight
    {
        get => (bool)GetValue(AlignRightProperty);
        set => SetValue(AlignRightProperty, value);
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingsWrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxWidth = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : availableSize.Width;
        double wrapLimit = double.IsInfinity(maxWidth) ? double.PositiveInfinity : maxWidth + 0.5;
        double hGap = HorizontalSpacing;
        double vGap = VerticalSpacing;

        double lineWidth = 0;
        double lineHeight = 0;
        double totalWidth = 0;
        double totalHeight = 0;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            Size desired = child.DesiredSize;

            double nextWidth = lineWidth > 0 ? lineWidth + hGap + desired.Width : desired.Width;
            if (lineWidth > 0 && nextWidth > wrapLimit)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight + vGap;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth = nextWidth;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        totalWidth = Math.Max(totalWidth, lineWidth);
        totalHeight += lineHeight;

        double ceiledWidth = Math.Ceiling(totalWidth);
        return new Size(
            double.IsInfinity(maxWidth) ? ceiledWidth : Math.Min(ceiledWidth, maxWidth),
            Math.Ceiling(totalHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double maxWidth = finalSize.Width;
        double wrapLimit = maxWidth + 0.5;
        double hGap = HorizontalSpacing;
        double vGap = VerticalSpacing;

        List<(List<UIElement> Items, double Width, double Height)> lines = [];
        List<UIElement> currentLine = [];
        double lineWidth = 0;
        double lineHeight = 0;

        foreach (UIElement child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            Size desired = child.DesiredSize;
            double nextWidth = lineWidth > 0 ? lineWidth + hGap + desired.Width : desired.Width;
            if (currentLine.Count > 0 && nextWidth > wrapLimit)
            {
                lines.Add((currentLine, lineWidth, lineHeight));
                currentLine = [child];
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                currentLine.Add(child);
                lineWidth = nextWidth;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        if (currentLine.Count > 0)
        {
            lines.Add((currentLine, lineWidth, lineHeight));
        }

        double y = 0;
        foreach ((List<UIElement> items, double width, double height) in lines)
        {
            double x = AlignRight ? Math.Max(0, maxWidth - width) : 0;
            foreach (UIElement item in items)
            {
                Size desired = item.DesiredSize;
                double itemY = y + (height - desired.Height) * 0.5;
                item.Arrange(new Rect(x, itemY, desired.Width, desired.Height));
                x += desired.Width + hGap;
            }

            y += height + vGap;
        }

        return finalSize;
    }
}

/// <summary>
/// Shared lifecycle contract implemented by Settings Home and all 5 Settings subpages
/// so <see cref="SettingsShellPage"/> can enforce scroll reset and exit cleanup deterministically.
/// </summary>
internal interface ISettingsSubpage
{
    void ResetScrollToTop();
    void CleanupOnLeave();
    void DetachFromViewModel();
}

/// <summary>
/// Breadcrumb display model for <see cref="SettingsShellPage"/>.
/// </summary>
public sealed record SettingsBreadcrumbItem(
    string Title,
    bool IsRoot)
{
    public string? ToolTipText => IsRoot ? "返回设置（Alt+←）" : null;
    public string AutomationName => IsRoot ? "返回设置" : Title;

    public override string ToString() => Title;
}

internal static class SettingsVisualHelpers
{
    public static Brush ResolveThemeBrush(string key, Brush? fallback = null) =>
        ThemeResources.GetBrush(null, key, fallback);

    public static Brush ResolveThemeBrush(FrameworkElement scope, string key, Brush? fallback = null) =>
        ThemeResources.GetBrush(scope, key, fallback);

    public static Style? ResolveStyle(string key) => ThemeResources.GetStyle(key);

    public static T? FindFirstDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null)
        {
            return null;
        }

        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T matched)
            {
                return matched;
            }

            T? nested = FindFirstDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    public static void CloseComboBoxes(params ComboBox[] comboBoxes)
    {
        foreach (ComboBox comboBox in comboBoxes)
        {
            if (comboBox.IsDropDownOpen)
            {
                comboBox.IsDropDownOpen = false;
            }
        }
    }
}
