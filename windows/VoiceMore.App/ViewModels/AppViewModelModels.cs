using System.Globalization;
using System.Text.RegularExpressions;
using VoiceMore.App.Helpers;
using VoiceMore.Core.Models;

namespace VoiceMore.App.ViewModels;

public enum AppTab
{
    Overview,
    History,
    Dictionary,
    WritingStyle,
    Settings,
}

public enum SettingsPane
{
    Home,
    General,
    Audio,
    Keys,
    Input,
    Models,
}

public static class SettingsPaneExtensions
{
    public static string ToWireId(this SettingsPane pane) => pane switch
    {
        SettingsPane.Home => "home",
        SettingsPane.General => "general",
        SettingsPane.Audio => "audio",
        SettingsPane.Keys => "keys",
        SettingsPane.Input => "input",
        SettingsPane.Models => "models",
        _ => "home",
    };

    public static SettingsPane FromWireId(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "general" => SettingsPane.General,
        "audio" => SettingsPane.Audio,
        "keys" => SettingsPane.Keys,
        "input" => SettingsPane.Input,
        "models" => SettingsPane.Models,
        _ => SettingsPane.Home,
    };

    public static string GetDisplayTitle(this SettingsPane pane) => pane switch
    {
        SettingsPane.Home => UiStrings.Get("Settings_Home"),
        SettingsPane.General => UiStrings.Get("Settings_General"),
        SettingsPane.Audio => UiStrings.Get("Settings_Audio"),
        SettingsPane.Keys => UiStrings.Get("Settings_Keys"),
        SettingsPane.Input => UiStrings.Get("Settings_Input"),
        SettingsPane.Models => UiStrings.Get("Settings_Models"),
        _ => UiStrings.Get("Settings_Home"),
    };
}

public enum HistoryViewMode
{
    Final,
    Diff,
    Raw,
}

public enum HistoryModeFilter
{
    All,
    Dictation,
    Translation,
    SelectionEdit,
}

public enum DictionarySourceFilter
{
    All,
    Manual,
    AutoLearned,
}

public enum WritingStyleSubTab
{
    Scene,
    Habit,
}

public enum OverviewRangeDays
{
    Seven = 7,
    Thirty = 30,
}

public enum SearchSuggestionKind
{
    History,
    Dictionary,
    Settings,
    Empty,
}

public sealed record SearchableSettingItem(
    string Label,
    SettingsPane Pane,
    string PaneDisplayName);

public sealed record SearchSuggestionItem(
    SearchSuggestionKind Kind,
    string Title,
    string Subtitle,
    string IconKey,
    long? HistoryRecordId = null,
    long? DictionaryEntryId = null,
    SettingsPane? TargetSettingsPane = null);

public sealed record SearchSuggestionGroup(
    string Header,
    IReadOnlyList<SearchSuggestionItem> Items);

public sealed record HistoryDayGroup(
    string DayLabel,
    DateOnly Date,
    IReadOnlyList<DictationRecord> Records);

public sealed record OverviewTopAppItem(
    string AppName,
    string BundleId,
    string ExecutablePath,
    int Count,
    double PercentOfTop);

/// <summary>
/// Canonical searchable settings index (32 exact entries matching main-window.md Section 4.2)
/// and pure display formatting helpers shared by pages and ViewModels.
/// </summary>
public static partial class MainWindowFormatters
{
    [GeneratedRegex(@"([：。，！？；])\s*\n+\s*", RegexOptions.CultureInvariant)]
    private static partial Regex CjkPunctNewlineRegex();

    [GeneratedRegex(@"\s*\n+\s*", RegexOptions.CultureInvariant)]
    private static partial Regex GeneralNewlineRegex();

    public static IReadOnlyList<SearchableSettingItem> SearchableSettings { get; } =
    [
        // general (10)
        new("开机时启动", SettingsPane.General, "常规"),
        new("关闭窗口后继续运行", SettingsPane.General, "常规"),
        new("应用主题", SettingsPane.General, "常规"),
        new("无痕模式", SettingsPane.General, "常规"),
        new("保留历史", SettingsPane.General, "常规"),
        new("录音空间上限", SettingsPane.General, "常规"),
        new("从修改中学习新词", SettingsPane.General, "常规"),
        new("学习写作习惯", SettingsPane.General, "常规"),
        new("在管理员窗口里输入", SettingsPane.General, "常规"),
        new("麦克风权限", SettingsPane.General, "常规"),

        // home / About (2)
        new("上手引导", SettingsPane.Home, "关于"),
        new("版本", SettingsPane.Home, "关于"),

        // audio (4)
        new("麦克风", SettingsPane.Audio, "音频"),
        new("轻声模式", SettingsPane.Audio, "音频"),
        new("背景音", SettingsPane.Audio, "音频"),
        new("提示音", SettingsPane.Audio, "音频"),

        // keys (4)
        new("听写快捷键", SettingsPane.Keys, "快捷键与翻译"),
        new("翻译快捷键", SettingsPane.Keys, "快捷键与翻译"),
        new("触发方式", SettingsPane.Keys, "快捷键与翻译"),
        new("翻译目标语言", SettingsPane.Keys, "快捷键与翻译"),

        // input (5)
        new("边说边上屏", SettingsPane.Input, "输入"),
        new("Voice More 输入法", SettingsPane.Input, "输入"),
        new("例外应用", SettingsPane.Input, "输入"),
        new("长语音分段识别", SettingsPane.Input, "输入"),
        new("选区改写", SettingsPane.Input, "输入"),

        // models (7)
        new("llama.cpp 地址", SettingsPane.Models, "AI 模型"),
        new("识别模型", SettingsPane.Models, "AI 模型"),
        new("识别语言", SettingsPane.Models, "AI 模型"),
        new("AI 润色", SettingsPane.Models, "AI 模型"),
        new("润色模型", SettingsPane.Models, "AI 模型"),
        new("统一要求", SettingsPane.Models, "AI 模型"),
        new("启动时载入模型", SettingsPane.Models, "AI 模型"),
    ];

    public static string CollapseNewlinesToSingleLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string step1 = CjkPunctNewlineRegex().Replace(text, "$1");
        return GeneralNewlineRegex().Replace(step1, " ").Trim();
    }

    public static string FormatRecordSingleLinePreview(DictationRecord record)
    {
        if (record.IsFailed)
        {
            return UiStrings.Get("History_FailedPreview");
        }

        string primary = !string.IsNullOrEmpty(record.FinalText) ? record.FinalText : record.RawTranscript;
        return CollapseNewlinesToSingleLine(primary);
    }

    public static string FormatTime(DateTimeOffset timestamp) =>
        timestamp.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string FormatDayLabel(DateTimeOffset timestamp, DateOnly? todayOverride = null)
    {
        DateOnly today = todayOverride ?? DateOnly.FromDateTime(DateTime.Now);
        DateOnly localDate = DateOnly.FromDateTime(timestamp.ToLocalTime().DateTime);

        if (localDate == today)
        {
            return UiStrings.Get("History_Today");
        }

        if (localDate == today.AddDays(-1))
        {
            return UiStrings.Get("History_Yesterday");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{localDate.Month}月{localDate.Day}日");
    }

    public static string FormatListModeTag(DictationRecord record) => record.Mode switch
    {
        DictationMode.SelectionEdit => UiStrings.Get("Mode_SelectionEdit"),
        DictationMode.Translation => $"译 {TranslationCatalog.LanguageForCode(record.TargetLanguage).ShortBadge}",
        _ => string.Empty,
    };

    public static string FormatDetailMetaLine(DictationRecord record, DateOnly? todayOverride = null)
    {
        string day = FormatDayLabel(record.CreatedAt, todayOverride);
        string time = FormatTime(record.CreatedAt);
        string modeLabel = record.Mode switch
        {
            DictationMode.Translation => $"翻译为{TranslationCatalog.LanguageForCode(record.TargetLanguage).ZhDisplayName}",
            DictationMode.SelectionEdit => UiStrings.Get("Mode_SelectionEditFull"),
            _ => UiStrings.Get("Mode_Dictation"),
        };

        return $"{day} {time} · {modeLabel}";
    }

    public static string FormatDuration(double seconds)
    {
        int totalSec = Math.Max(0, (int)Math.Round(seconds, MidpointRounding.AwayFromZero));
        int mins = totalSec / 60;
        int secs = totalSec % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{mins}:{secs:00}");
    }

    public static string FormatLatencyLine(DictationRecord record)
    {
        double asrSec = Math.Max(0.0, record.AsrMs / 1000.0);
        double llmSec = Math.Max(0.0, record.LlmMs / 1000.0);
        return string.Create(CultureInfo.InvariantCulture, $"识别 {asrSec:0.00} 秒\u3000润色 {llmSec:0.00} 秒");
    }

    public static string FormatEmptyHistoryHint(AppSettings settings)
    {
        if (settings.IncognitoMode)
        {
            return UiStrings.Get("History_IncognitoEmptyHint");
        }

        string hotkey = settings.PrimaryDictationShortcutDisplay;
        return settings.HotkeyActivationMode == HotkeyActivationMode.SingleTapToggle
            ? ShortcutBinding.FormatInChineseSentence("按一下", hotkey, "开始说话，每次听写都会出现在这里")
            : ShortcutBinding.FormatInChineseSentence("按住", hotkey, "说话，每次听写都会出现在这里");
    }

    public static string FormatNumberWithCommas(int value) =>
        value.ToString("N0", CultureInfo.InvariantCulture);
}
