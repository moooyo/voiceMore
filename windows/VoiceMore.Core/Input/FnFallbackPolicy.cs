using VoiceMore.Core.Models;

namespace VoiceMore.Core.Input;

/// <summary>
/// Layout-aware fallback shortcut recommendation when hardware Right Fn is unreachable on Windows
/// (visual-dictation.md Section 2.4).
/// </summary>
public sealed record FnFallbackRecommendation(
    bool IsAltGrLayout,
    ShortcutBinding DictationShortcut,
    ShortcutBinding TranslationShortcut,
    string KeyDisplayName,
    string BannerTitle,
    string BannerDescription,
    string ActionButtonLabel,
    string OnboardingSwitchButtonLabel,
    string OnboardingSwitchedTitle,
    string SwitchedToastMessage);

/// <summary>
/// Tracks hardware Right Fn reachability and computes layout-aware fallback bindings:
/// recommends <c>右 Alt</c> (<c>右 Alt + Shift</c>) on standard keyboard layouts, or
/// <c>右 Ctrl</c> (<c>右 Ctrl + Shift</c>) on AltGr keyboard layouts (German, French, etc.).
/// </summary>
public sealed class FnFallbackPolicy
{
    private readonly ISystemServices? _systemServices;

    public FnFallbackPolicy(ISystemServices? systemServices = null)
    {
        _systemServices = systemServices;
    }

    /// <summary>
    /// Returns true if any active dictation or translation shortcut uses <c>右 Fn</c>.
    /// </summary>
    public static bool UsesRightFn(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.DictationShortcuts.Any(static s => s.UsesRightFn)
            || settings.TranslationShortcuts.Any(static s => s.UsesRightFn);
    }

    /// <summary>
    /// Returns true when the user has bound <c>右 Fn</c> and Windows has never yet received a Right Fn event.
    /// </summary>
    public static bool IsRightFnUnverified(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return !settings.HasReceivedRightFn && UsesRightFn(settings);
    }

    /// <summary>
    /// Returns true when the Overview <c>NeedKey</c> InfoBar should be displayed
    /// (unverified Right Fn and not permanently dismissed by the user).
    /// </summary>
    public static bool ShouldShowOverviewBanner(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return IsRightFnUnverified(settings) && !settings.HideGlobeKeyNotice;
    }

    /// <summary>
    /// Returns true when Settings › Shortcuts &amp; Translation and the Settings Home cue should warn about Right Fn.
    /// </summary>
    public static bool ShouldShowSettingsWarning(AppSettings settings) =>
        IsRightFnUnverified(settings);

    /// <summary>
    /// Computes the layout-aware fallback recommendation using the injected <see cref="ISystemServices"/>.
    /// </summary>
    public FnFallbackRecommendation GetRecommendation() =>
        GetRecommendation(_systemServices?.IsAltGrKeyboardLayout() ?? false);

    /// <summary>
    /// Computes the layout-aware fallback recommendation for an explicit AltGr flag.
    /// </summary>
    public static FnFallbackRecommendation GetRecommendation(bool isAltGrKeyboardLayout)
    {
        if (isAltGrKeyboardLayout)
        {
            const string keyName = "右 Ctrl";
            return new FnFallbackRecommendation(
                IsAltGrLayout: true,
                DictationShortcut: ShortcutBinding.RightCtrl,
                TranslationShortcut: ShortcutBinding.RightCtrlShift,
                KeyDisplayName: keyName,
                BannerTitle: "还没收到过右 Fn",
                BannerDescription: $"有些键盘不会把 Fn 告诉 Windows。按一下试试，没反应就改用{keyName}。",
                ActionButtonLabel: $"改用{keyName}",
                OnboardingSwitchButtonLabel: $"没反应，改用{keyName}",
                OnboardingSwitchedTitle: $"已改用{keyName}",
                SwitchedToastMessage: $"听写快捷键已改成{keyName}");
        }

        const string standardKeyName = "右 Alt";
        return new FnFallbackRecommendation(
            IsAltGrLayout: false,
            DictationShortcut: ShortcutBinding.RightAlt,
            TranslationShortcut: ShortcutBinding.RightAltShift,
            KeyDisplayName: standardKeyName,
            BannerTitle: "还没收到过右 Fn",
            BannerDescription: $"有些键盘不会把 Fn 告诉 Windows。按一下试试，没反应就改用{standardKeyName}。",
            ActionButtonLabel: $"改用{standardKeyName}",
            OnboardingSwitchButtonLabel: $"没反应，改用{standardKeyName}",
            OnboardingSwitchedTitle: $"已改用{standardKeyName}",
            SwitchedToastMessage: $"听写快捷键已改成{standardKeyName}");
    }

    /// <summary>
    /// Applies the fallback rebinding (Right Alt or Right Ctrl) to <paramref name="settings"/>
    /// and returns the updated settings alongside the recommendation metadata (including toast text).
    /// </summary>
    public (AppSettings UpdatedSettings, FnFallbackRecommendation Recommendation) ApplyFallback(AppSettings settings) =>
        ApplyFallback(settings, _systemServices?.IsAltGrKeyboardLayout() ?? false);

    /// <summary>
    /// Applies the fallback rebinding for an explicit AltGr flag.
    /// </summary>
    public static (AppSettings UpdatedSettings, FnFallbackRecommendation Recommendation) ApplyFallback(
        AppSettings settings,
        bool isAltGrKeyboardLayout)
    {
        ArgumentNullException.ThrowIfNull(settings);

        FnFallbackRecommendation recommendation = GetRecommendation(isAltGrKeyboardLayout);
        AppSettings updated = settings with
        {
            DictationShortcuts = [recommendation.DictationShortcut],
            TranslationShortcuts = [recommendation.TranslationShortcut],
        };
        return (updated, recommendation);
    }

    /// <summary>
    /// Persistently records that hardware Right Fn has been received at least once so all
    /// Right Fn banners disappear permanently, and optionally attaches the learned hardware scancode
    /// to existing Right Fn bindings.
    /// </summary>
    public static AppSettings MarkRightFnReceived(
        AppSettings settings,
        ushort? learnedScanCode = null,
        bool isExtendedScanCode = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!learnedScanCode.HasValue)
        {
            return settings.HasReceivedRightFn
                ? settings
                : settings with { HasReceivedRightFn = true };
        }

        ushort code = learnedScanCode.Value;
        ShortcutBinding[] updatedDictation = settings.DictationShortcuts
            .Select(s => s.UsesRightFn ? s.WithLearnedScanCode(code, isExtendedScanCode) : s)
            .ToArray();
        ShortcutBinding[] updatedTranslation = settings.TranslationShortcuts
            .Select(s => s.UsesRightFn ? s.WithLearnedScanCode(code, isExtendedScanCode) : s)
            .ToArray();

        return settings with
        {
            HasReceivedRightFn = true,
            DictationShortcuts = updatedDictation,
            TranslationShortcuts = updatedTranslation,
        };
    }

    /// <summary>
    /// Restores the default Right Fn dictation and translation shortcuts (used by Onboarding Step 4 "再试右 Fn").
    /// </summary>
    public static AppSettings RestoreRightFnDefaults(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings with
        {
            DictationShortcuts = [ShortcutBinding.RightFn],
            TranslationShortcuts = [ShortcutBinding.RightFnShift],
        };
    }
}
