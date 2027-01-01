using System.Runtime.CompilerServices;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using VoiceMore.App.Controls;
using VoiceMore.Platform.Interop;

namespace VoiceMore.App.Walkthrough;

public sealed record VisualAuditResult(
    IReadOnlyList<string> LayoutIssues,
    IReadOnlyList<string> A11yIssues,
    bool ForegroundHijacked,
    nint CurrentForegroundHwnd)
{
    public bool Passed => LayoutIssues.Count == 0 && A11yIssues.Count == 0 && !ForegroundHijacked;
}

/// <summary>
/// Recursively audits live WinUI 3 visual trees during <c>--ui-walkthrough</c> for:
/// (a) icon-only Button/ToggleButton missing AutomationProperties.Name or ToolTipService.ToolTip,
/// (b) visible interactive controls with non-positive ActualWidth or ActualHeight,
/// (c) unexpected TextBlock.IsTextTrimmed on buttons, headers, KPIs, or settings titles, and
/// (d) foreground HWND hijacking by any window owned by the walkthrough process.
/// </summary>
public static class VisualTreeAuditor
{
    private static readonly HashSet<string> AllowedEllipsizedNames = new(StringComparer.Ordinal)
    {
        "StatusCaptionText",
        "LastResultText",
        "FooterStatusText",
        "DetailAppNameText",
        "DetailMetaText",
    };

    private static readonly HashSet<string> InternalTemplateButtonNames = new(StringComparer.Ordinal)
    {
        "DeleteButton",
        "QueryButton",
        "TogglePaneButton",
        "NavigationViewBackButton",
        "NavigationViewCloseButton",
        "CloseButton",
        "ExpanderHeader",
        "PART_EllipsisButton",
        "PART_ItemButton",
        "HeaderButton",
        "SmallDecrease",
        "SmallIncrease",
        "LargeDecrease",
        "LargeIncrease",
        "HorizontalSmallDecrease",
        "HorizontalSmallIncrease",
        "HorizontalLargeDecrease",
        "HorizontalLargeIncrease",
        "VerticalSmallDecrease",
        "VerticalSmallIncrease",
        "VerticalLargeDecrease",
        "VerticalLargeIncrease",
    };

    public static bool CheckForegroundHijacked(
        IReadOnlyCollection<nint> walkthroughHwnds,
        out nint currentForegroundHwnd)
    {
        currentForegroundHwnd = Win32Native.GetForegroundWindow();
        if (currentForegroundHwnd == 0)
        {
            return false;
        }

        if (walkthroughHwnds.Contains(currentForegroundHwnd))
        {
            return true;
        }

        _ = Win32Native.GetWindowThreadProcessId(currentForegroundHwnd, out uint fgPid);
        return fgPid != 0 && fgPid == (uint)Environment.ProcessId;
    }

    public static VisualAuditResult Audit(
        UIElement root,
        IReadOnlyCollection<nint> walkthroughHwnds,
        bool includeOpenPopups = true)
    {
        List<string> layoutIssues = [];
        List<string> a11yIssues = [];
        HashSet<object> visited = new(ReferenceEqualityComparer.Instance);

        WalkElement(root, isInsideInternalChrome: false, layoutIssues, a11yIssues, visited);

        if (includeOpenPopups && root.XamlRoot is { } xamlRoot)
        {
            foreach (Popup popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot))
            {
                if (popup.IsOpen && popup.Child is UIElement popupChild)
                {
                    WalkElement(popupChild, isInsideInternalChrome: false, layoutIssues, a11yIssues, visited);
                }
            }
        }

        bool hijacked = CheckForegroundHijacked(walkthroughHwnds, out nint currentFg);
        if (hijacked)
        {
            layoutIssues.Add($"Foreground HWND hijacked by walkthrough process (HWND=0x{currentFg:X}).");
        }

        return new VisualAuditResult(layoutIssues, a11yIssues, hijacked, currentFg);
    }

    private static void WalkElement(
        DependencyObject node,
        bool isInsideInternalChrome,
        List<string> layoutIssues,
        List<string> a11yIssues,
        HashSet<object> visited)
    {
        if (!visited.Add(node))
        {
            return;
        }

        if (node is UIElement ui)
        {
            if (ui.Visibility != Visibility.Visible)
            {
                return;
            }

            // Skip intentional zero-size live theme probe grids (e.g. HistoryPage Diff*Probe).
            if (ui is FrameworkElement probeFe
                && probeFe.Opacity == 0.0
                && probeFe.Width == 0.0
                && probeFe.Height == 0.0
                && AutomationProperties.GetAccessibilityView(probeFe) == AccessibilityView.Raw)
            {
                return;
            }
        }

        bool enteringInternalChrome = isInsideInternalChrome || IsSystemChromeHost(node);

        if (!isInsideInternalChrome && node is FrameworkElement fe)
        {
            // Check (b): Visible interactive controls must have positive laid-out bounds.
            if (IsAuditedInteractiveControl(fe))
            {
                if (fe.ActualWidth <= 0.0 || fe.ActualHeight <= 0.0)
                {
                    layoutIssues.Add(
                        $"Interactive control {DescribeElement(fe)} has zero size ({fe.ActualWidth:0.#}x{fe.ActualHeight:0.#}).");
                }
            }

            // Check (a): Icon-only Button / ToggleButton must have BOTH AutomationProperties.Name and ToolTipService.ToolTip.
            if (fe is Button or ToggleButton
                && fe is not RadioButton
                && fe is not CheckBox
                && fe is not SettingsCard
                && !IsInternalTemplateButton(fe)
                && !IsInsideOverviewChartBar(fe))
            {
                AuditIconOnlyButton(fe, a11yIssues);
            }

            // Check (c): Unexpected TextBlock.IsTextTrimmed on buttons, headers, titles, and settings labels.
            if (fe is TextBlock tb && tb.IsTextTrimmed && !IsExpectedTruncatedTextBlock(tb))
            {
                layoutIssues.Add(
                    $"Unexpected TextBlock truncation on {DescribeElement(tb)}: \"{TruncateForLog(tb.Text)}\" (width={tb.ActualWidth:0.#}).");
            }
        }

        int childCount = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < childCount; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(node, i);
            WalkElement(child, enteringInternalChrome, layoutIssues, a11yIssues, visited);
        }
    }

    private static bool IsSystemChromeHost(DependencyObject node) =>
        node is ScrollBar
            or ToggleSwitch
            or ComboBox
            or TextBox
            or AutoSuggestBox
            or ProgressBar
            or ProgressRing;

    private static bool IsAuditedInteractiveControl(FrameworkElement fe)
    {
        if (fe is SettingsCard)
        {
            return true;
        }

        if (IsInternalTemplateButton(fe))
        {
            return false;
        }

        // Skip chart bar hit buttons when a bar has 0 words if button itself has height, wait: chart bar buttons stretch full plot height.
        return fe is Button
            or ToggleButton
            or ToggleSwitch
            or ComboBox
            or TextBox
            or AutoSuggestBox
            or HyperlinkButton;
    }

    private static bool IsInternalTemplateButton(FrameworkElement fe)
    {
        if (!string.IsNullOrEmpty(fe.Name) && InternalTemplateButtonNames.Contains(fe.Name))
        {
            return true;
        }

        // Skip internal buttons inside NavigationView pane chrome, InfoBar close chrome, Expander header, or BreadcrumbBarItem.
        DependencyObject? parent = VisualTreeHelper.GetParent(fe);
        int depth = 0;
        while (parent is not null && depth < 6)
        {
            if (parent is ScrollBar
                or InfoBar
                or BreadcrumbBarItem
                or SettingsExpander
                or Expander
                or NavigationViewItem
                or SelectorBarItem
                or SegmentedItem)
            {
                // Keep explicit user ActionButtons placed inside InfoBar or SettingsExpander.ItemsFooter!
                if (parent is InfoBar ib && ReferenceEquals(ib.ActionButton, fe))
                {
                    return false;
                }

                if (parent is SettingsExpander && !string.Equals(fe.Name, "ExpanderHeader", StringComparison.Ordinal))
                {
                    return false;
                }

                if (parent is Expander && !string.Equals(fe.Name, "ExpanderHeader", StringComparison.Ordinal))
                {
                    return false;
                }

                return true;
            }

            parent = VisualTreeHelper.GetParent(parent);
            depth++;
        }

        return false;
    }

    private static bool IsInsideOverviewChartBar(FrameworkElement fe)
    {
        DependencyObject? parent = VisualTreeHelper.GetParent(fe);
        while (parent is not null)
        {
            if (parent is OverviewChartControl)
            {
                return true;
            }

            parent = VisualTreeHelper.GetParent(parent);
        }

        return false;
    }

    private static void AuditIconOnlyButton(FrameworkElement button, List<string> a11yIssues)
    {
        if (HasVisibleNonEmptyTextDescendant(button))
        {
            return;
        }

        // Only audit buttons that actually render a visible graphic/icon (or are empty action buttons).
        bool hasGraphic = HasVisibleGraphicDescendant(button);
        if (!hasGraphic && button is ContentControl cc && cc.Content is string s && !string.IsNullOrWhiteSpace(s))
        {
            return;
        }

        string? autoName = AutomationProperties.GetName(button);
        object? tooltip = ToolTipService.GetToolTip(button);
        bool hasTooltip = tooltip switch
        {
            string str => !string.IsNullOrWhiteSpace(str),
            ToolTip tt => tt.Content is not null,
            not null => true,
            _ => false,
        };

        if (string.IsNullOrWhiteSpace(autoName))
        {
            a11yIssues.Add($"Icon-only {DescribeElement(button)} is missing AutomationProperties.Name.");
        }

        if (!hasTooltip)
        {
            a11yIssues.Add($"Icon-only {DescribeElement(button)} is missing ToolTipService.ToolTip.");
        }
    }

    private static bool HasVisibleNonEmptyTextDescendant(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                continue;
            }

            if (child is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
            {
                return true;
            }

            if (HasVisibleNonEmptyTextDescendant(child))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasVisibleGraphicDescendant(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                continue;
            }

            if (child is IconElement or Microsoft.UI.Xaml.Shapes.Path or Viewbox or Image)
            {
                return true;
            }

            if (HasVisibleGraphicDescendant(child))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExpectedTruncatedTextBlock(TextBlock tb)
    {
        if (tb.TextTrimming == TextTrimming.None)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(tb.Name) && AllowedEllipsizedNames.Contains(tb.Name))
        {
            return true;
        }

        // Explicitly ellipsized single-line list previews, table cells, search suggestions, and rule rows.
        if (tb.MaxLines == 1 && tb.TextTrimming == TextTrimming.CharacterEllipsis)
        {
            DependencyObject? parent = VisualTreeHelper.GetParent(tb);
            while (parent is not null)
            {
                if (parent is ListViewItem)
                {
                    return true;
                }

                if (parent is FrameworkElement fe && fe.Name is
                    "RecentRowsPanel"
                    or "TopAppsRowsPanel"
                    or "HistoryListPanel"
                    or "SearchSuggestionsListPanel"
                    or "AppRulesPanel"
                    or "ExcludedAppsRowsPanel")
                {
                    return true;
                }

                parent = VisualTreeHelper.GetParent(parent);
            }
        }

        // Excluded rule rows in SettingsInputPage (2 lines with CharacterEllipsis)
        DependencyObject? cur = VisualTreeHelper.GetParent(tb);
        while (cur is not null)
        {
            if (cur is FrameworkElement fe && fe.Name == "ExcludedAppsRowsPanel")
            {
                return true;
            }

            cur = VisualTreeHelper.GetParent(cur);
        }

        return false;
    }

    private static string DescribeElement(FrameworkElement fe)
    {
        string typeName = fe.GetType().Name;
        if (!string.IsNullOrEmpty(fe.Name))
        {
            return $"{typeName}#{fe.Name}";
        }

        string? autoName = AutomationProperties.GetName(fe);
        if (!string.IsNullOrWhiteSpace(autoName))
        {
            return $"{typeName}[Name=\"{autoName}\"]";
        }

        if (fe is ContentControl { Content: string contentStr } && !string.IsNullOrWhiteSpace(contentStr))
        {
            return $"{typeName}[Content=\"{TruncateForLog(contentStr)}\"]";
        }

        return $"{typeName}@{RuntimeHelpers.GetHashCode(fe):X}";
    }

    private static string TruncateForLog(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string oneLine = text.Replace('\r', ' ').Replace('\n', ' ');
        return oneLine.Length <= 40 ? oneLine : oneLine[..40] + "…";
    }
}
