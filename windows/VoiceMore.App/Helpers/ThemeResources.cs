using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace VoiceMore.App.Helpers;

/// <summary>
/// Resolves WinUI 3 <c>ThemeResource</c> brushes and styles respecting a specific
/// <see cref="FrameworkElement"/>'s <see cref="FrameworkElement.ActualTheme"/> (Light, Dark,
/// or High Contrast), avoiding the <c>Application.Current.Resources.TryGetValue</c> pitfall
/// that always returns OS-default Light-theme brushes when an app window switches to Dark theme.
/// </summary>
public static class ThemeResources
{
    private static readonly UISettings UiSettings = new();
    private static readonly AccessibilitySettings AccessibilitySettings = new();

    public static Style? GetStyle(string key) =>
        Application.Current?.Resources.TryGetValue(key, out object? value) == true
            ? value as Style
            : null;

    public static Brush GetBrush(FrameworkElement? scope, string key, Brush? fallback = null)
    {
        bool highContrast = AccessibilitySettings.HighContrast;
        ElementTheme effectiveTheme = ResolveEffectiveTheme(scope);
        string themeKey = highContrast
            ? "HighContrast"
            : (effectiveTheme == ElementTheme.Dark ? "Dark" : "Light");

        // 1. Search element-local resources & theme dictionaries first.
        if (scope?.Resources is not null && TryLookupInDictionary(scope.Resources, themeKey, key, out Brush? scopedBrush))
        {
            return scopedBrush!;
        }

        // 2. Search Application.Current.Resources theme dictionaries (including AppStyles.xaml & MergedDictionaries).
        if (Application.Current?.Resources is { } appResources)
        {
            if (TryLookupThemeDictionary(appResources, themeKey, key, out Brush? appThemeBrush))
            {
                return appThemeBrush!;
            }
        }

        // 3. When the effective element theme differs from Application.Current.RequestedTheme
        //    (e.g., Dark app window on a Light Windows OS), XamlControlsResources keeps system
        //    brushes in WinUI's internal binary theme table rather than C# ThemeDictionaries.
        //    Return the exact Fluent 2 Dark/Light semantic brush matching WinUI 3 XamlControlsResources.
        if (!highContrast)
        {
            ApplicationTheme appTheme = Application.Current?.RequestedTheme ?? ApplicationTheme.Light;
            bool themeMatchesApp = (effectiveTheme == ElementTheme.Dark && appTheme == ApplicationTheme.Dark)
                || (effectiveTheme != ElementTheme.Dark && appTheme == ApplicationTheme.Light);

            if (!themeMatchesApp && TryResolveFluentSystemBrush(key, effectiveTheme == ElementTheme.Dark, out Brush? fluentBrush))
            {
                return fluentBrush!;
            }
        }

        // 4. Direct Application.Current.Resources lookup (matches app theme & HighContrast system resources).
        if (Application.Current?.Resources.TryGetValue(key, out object? directVal) == true && directVal is Brush directBrush)
        {
            return directBrush;
        }

        if (!highContrast && TryResolveFluentSystemBrush(key, effectiveTheme == ElementTheme.Dark, out Brush? fallbackFluent))
        {
            return fallbackFluent!;
        }

        return fallback ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private static ElementTheme ResolveEffectiveTheme(FrameworkElement? scope)
    {
        if (scope is not null)
        {
            if (scope.RequestedTheme != ElementTheme.Default)
            {
                return scope.RequestedTheme;
            }

            if (scope.ActualTheme != ElementTheme.Default)
            {
                return scope.ActualTheme;
            }
        }

        return Application.Current?.RequestedTheme == ApplicationTheme.Dark
            ? ElementTheme.Dark
            : ElementTheme.Light;
    }

    private static bool TryLookupInDictionary(ResourceDictionary dict, string themeKey, string key, out Brush? brush)
    {
        if (TryLookupThemeDictionary(dict, themeKey, key, out brush))
        {
            return true;
        }

        if (dict.TryGetValue(key, out object? val) && val is Brush direct)
        {
            brush = direct;
            return true;
        }

        brush = null;
        return false;
    }

    private static bool TryLookupThemeDictionary(ResourceDictionary dict, string themeKey, string key, out Brush? brush)
    {
        if (dict.ThemeDictionaries.TryGetValue(themeKey, out object? themeObj)
            && themeObj is ResourceDictionary themeDict
            && themeDict.TryGetValue(key, out object? val))
        {
            if (val is Brush foundBrush)
            {
                brush = foundBrush;
                return true;
            }

            if (val is Color foundColor)
            {
                brush = new SolidColorBrush(foundColor);
                return true;
            }
        }

        // Walk merged dictionaries in reverse (last-merged wins, matching XAML lookup order).
        for (int i = dict.MergedDictionaries.Count - 1; i >= 0; i--)
        {
            if (TryLookupThemeDictionary(dict.MergedDictionaries[i], themeKey, key, out brush))
            {
                return true;
            }
        }

        brush = null;
        return false;
    }

    private static bool TryResolveFluentSystemBrush(string key, bool isDark, out Brush? brush)
    {
        Color? color = key switch
        {
            "TextFillColorPrimaryBrush" => isDark ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xE4, 0x00, 0x00, 0x00),
            "TextFillColorSecondaryBrush" => isDark ? Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x9E, 0x00, 0x00, 0x00),
            "TextFillColorTertiaryBrush" => isDark ? Color.FromArgb(0x87, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x72, 0x00, 0x00, 0x00),
            "TextFillColorDisabledBrush" => isDark ? Color.FromArgb(0x5D, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x5C, 0x00, 0x00, 0x00),
            "TextOnAccentFillColorPrimaryBrush" => isDark ? Color.FromArgb(0xFF, 0x00, 0x00, 0x00) : Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
            "AccentFillColorDefaultBrush" => TryGetAccentColor(isDark ? UIColorType.AccentLight2 : UIColorType.AccentDark1, isDark ? Color.FromArgb(0xFF, 0x60, 0xCD, 0xFF) : Color.FromArgb(0xFF, 0x00, 0x5F, 0xB8)),
            "AccentTextFillColorPrimaryBrush" => TryGetAccentColor(isDark ? UIColorType.AccentLight3 : UIColorType.AccentDark2, isDark ? Color.FromArgb(0xFF, 0x99, 0xEB, 0xFF) : Color.FromArgb(0xFF, 0x00, 0x3E, 0x92)),
            "ControlStrongFillColorDefaultBrush" => isDark ? Color.FromArgb(0x8B, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x72, 0x00, 0x00, 0x00),
            "ControlFillColorDefaultBrush" => isDark ? Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF),
            "ControlStrokeColorDefaultBrush" => isDark ? Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x00, 0x00, 0x00),
            "SubtleFillColorSecondaryBrush" => isDark ? Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x09, 0x00, 0x00, 0x00),
            "DividerStrokeColorDefaultBrush" => isDark ? Color.FromArgb(0x15, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0F, 0x00, 0x00, 0x00),
            "SystemFillColorSuccessBrush" => isDark ? Color.FromArgb(0xFF, 0x6C, 0xCB, 0x5F) : Color.FromArgb(0xFF, 0x0F, 0x7B, 0x0F),
            "SystemFillColorCautionBrush" => isDark ? Color.FromArgb(0xFF, 0xFC, 0xE1, 0x00) : Color.FromArgb(0xFF, 0x9D, 0x5D, 0x00),
            "SystemFillColorCriticalBrush" => isDark ? Color.FromArgb(0xFF, 0xFF, 0x99, 0xA4) : Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C),
            "SystemFillColorSuccessBackgroundBrush" => isDark ? Color.FromArgb(0xFF, 0x39, 0x3D, 0x1B) : Color.FromArgb(0xFF, 0xDF, 0xF6, 0xDD),
            "SystemFillColorAttentionBackgroundBrush" => isDark ? Color.FromArgb(0x08, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x80, 0xF6, 0xF6, 0xF6),
            "CardBackgroundFillColorDefaultBrush" => isDark ? Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF),
            _ => null,
        };

        if (color.HasValue)
        {
            brush = new SolidColorBrush(color.Value);
            return true;
        }

        brush = null;
        return false;
    }

    private static Color TryGetAccentColor(UIColorType colorType, Color fallback)
    {
        try
        {
            return UiSettings.GetColorValue(colorType);
        }
        catch
        {
            return fallback;
        }
    }
}
