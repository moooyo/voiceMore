using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Models;

#region Core Enums & Wire Extensions

[JsonConverter(typeof(WireEnumJsonConverter<WritingScene>))]
public enum WritingScene
{
    General,
    Chat,
    Email,
    Code,
    Document,
}

public static class WritingSceneExtensions
{
    public static string ToWireValue(this WritingScene scene) => scene switch
    {
        WritingScene.General => "general",
        WritingScene.Chat => "chat",
        WritingScene.Email => "email",
        WritingScene.Code => "code",
        WritingScene.Document => "document",
        _ => "general",
    };

    public static bool TryParseWire(string? value, out WritingScene scene)
    {
        switch (value?.Trim())
        {
            case "general":
            case "General":
                scene = WritingScene.General;
                return true;
            case "chat":
            case "Chat":
                scene = WritingScene.Chat;
                return true;
            case "email":
            case "Email":
                scene = WritingScene.Email;
                return true;
            case "code":
            case "Code":
                scene = WritingScene.Code;
                return true;
            case "document":
            case "Document":
                scene = WritingScene.Document;
                return true;
            default:
                scene = WritingScene.General;
                return false;
        }
    }

    public static WritingScene ParseWireOrDefault(string? value) =>
        TryParseWire(value, out WritingScene parsed) ? parsed : WritingScene.General;

    public static WritingSceneSpec GetSpec(this WritingScene scene)
    {
        string id = scene.ToWireValue();
        foreach (WritingSceneSpec spec in SharedSpecLoader.Catalogs.WritingScenes)
        {
            if (string.Equals(spec.Id, id, StringComparison.Ordinal))
            {
                return spec;
            }
        }

        return SharedSpecLoader.Catalogs.WritingScenes[0];
    }

    /// <summary>Invariant English scene name sent to the local LLM system prompt.</summary>
    public static string GetPromptName(this WritingScene scene) => scene.GetSpec().PromptName;

    /// <summary>Invariant English style guideline sent to the local LLM system prompt (never translated).</summary>
    public static string GetDefaultStyleInstruction(this WritingScene scene) => scene.GetSpec().DefaultStyleInstruction;

    public static string GetZhDisplayName(this WritingScene scene) => scene.GetSpec().ZhDisplayName;

    public static string GetZhExampleSpoken(this WritingScene scene) => scene.GetSpec().ZhExampleSpoken;

    public static string GetZhExampleWritten(this WritingScene scene) => scene.GetSpec().ZhExampleWritten;
}

[JsonConverter(typeof(WireEnumJsonConverter<DictationMode>))]
public enum DictationMode
{
    Dictation,
    SelectionEdit,
    Translation,
}

public static class DictationModeExtensions
{
    public static string ToWireValue(this DictationMode mode) => mode switch
    {
        DictationMode.Dictation => "dictation",
        DictationMode.SelectionEdit => "selectionEdit",
        DictationMode.Translation => "translation",
        _ => "dictation",
    };

    public static bool TryParseWire(string? value, out DictationMode mode)
    {
        switch (value?.Trim())
        {
            case "dictation":
            case "Dictation":
                mode = DictationMode.Dictation;
                return true;
            case "selectionEdit":
            case "SelectionEdit":
                mode = DictationMode.SelectionEdit;
                return true;
            case "translation":
            case "Translation":
                mode = DictationMode.Translation;
                return true;
            default:
                mode = DictationMode.Dictation;
                return false;
        }
    }

    public static DictationMode ParseWireOrDefault(string? value) =>
        TryParseWire(value, out DictationMode parsed) ? parsed : DictationMode.Dictation;
}

[JsonConverter(typeof(WireEnumJsonConverter<DictionaryEntrySource>))]
public enum DictionaryEntrySource
{
    Manual,
    AutoLearned,
}

public static class DictionaryEntrySourceExtensions
{
    public static string ToWireValue(this DictionaryEntrySource source) => source switch
    {
        DictionaryEntrySource.Manual => "manual",
        DictionaryEntrySource.AutoLearned => "autoLearned",
        _ => "manual",
    };

    public static bool TryParseWire(string? value, out DictionaryEntrySource source)
    {
        switch (value?.Trim())
        {
            case "manual":
            case "Manual":
                source = DictionaryEntrySource.Manual;
                return true;
            case "autoLearned":
            case "AutoLearned":
                source = DictionaryEntrySource.AutoLearned;
                return true;
            default:
                source = DictionaryEntrySource.Manual;
                return false;
        }
    }

    public static DictionaryEntrySource ParseWireOrDefault(string? value) =>
        TryParseWire(value, out DictionaryEntrySource parsed) ? parsed : DictionaryEntrySource.Manual;

    public static string GetZhDisplayName(this DictionaryEntrySource source) => source switch
    {
        DictionaryEntrySource.Manual => "手动",
        DictionaryEntrySource.AutoLearned => "自动学习",
        _ => "手动",
    };
}

[JsonConverter(typeof(WireEnumJsonConverter<HistoryRetentionPolicy>))]
public enum HistoryRetentionPolicy
{
    Forever,
    OneYear,
    OneMonth,
    OneWeek,
    OneDay,
    Never,
}

public static class HistoryRetentionPolicyExtensions
{
    public static string ToWireValue(this HistoryRetentionPolicy policy) => policy switch
    {
        HistoryRetentionPolicy.Forever => "forever",
        HistoryRetentionPolicy.OneYear => "oneYear",
        HistoryRetentionPolicy.OneMonth => "oneMonth",
        HistoryRetentionPolicy.OneWeek => "oneWeek",
        HistoryRetentionPolicy.OneDay => "oneDay",
        HistoryRetentionPolicy.Never => "never",
        _ => "forever",
    };

    public static bool TryParseWire(string? value, out HistoryRetentionPolicy policy)
    {
        switch (value?.Trim())
        {
            case "forever":
            case "Forever":
                policy = HistoryRetentionPolicy.Forever;
                return true;
            case "oneYear":
            case "OneYear":
                policy = HistoryRetentionPolicy.OneYear;
                return true;
            case "oneMonth":
            case "OneMonth":
                policy = HistoryRetentionPolicy.OneMonth;
                return true;
            case "oneWeek":
            case "OneWeek":
                policy = HistoryRetentionPolicy.OneWeek;
                return true;
            case "oneDay":
            case "OneDay":
                policy = HistoryRetentionPolicy.OneDay;
                return true;
            case "never":
            case "Never":
                policy = HistoryRetentionPolicy.Never;
                return true;
            default:
                policy = HistoryRetentionPolicy.Forever;
                return false;
        }
    }

    public static HistoryRetentionPolicySpec GetSpec(this HistoryRetentionPolicy policy)
    {
        string id = policy.ToWireValue();
        foreach (HistoryRetentionPolicySpec spec in SharedSpecLoader.Catalogs.HistoryRetentionPolicies)
        {
            if (string.Equals(spec.Id, id, StringComparison.Ordinal))
            {
                return spec;
            }
        }

        return SharedSpecLoader.Catalogs.HistoryRetentionPolicies[0];
    }

    public static int? GetRetentionDays(this HistoryRetentionPolicy policy) => policy.GetSpec().Days;

    public static string GetZhDisplayName(this HistoryRetentionPolicy policy) => policy.GetSpec().ZhDisplayName;

    public static DateTimeOffset? GetCutoffDate(this HistoryRetentionPolicy policy, DateTimeOffset? now = null)
    {
        int? days = policy.GetRetentionDays();
        if (days is null)
        {
            return null;
        }

        DateTimeOffset reference = now ?? DateTimeOffset.UtcNow;
        return reference.AddDays(-days.Value);
    }
}

[JsonConverter(typeof(WireEnumJsonConverter<BackgroundAudioProcessingMode>))]
public enum BackgroundAudioProcessingMode
{
    HybridAEC,
    Raw,
}

public static class BackgroundAudioProcessingModeExtensions
{
    public static string ToWireValue(this BackgroundAudioProcessingMode mode) => mode switch
    {
        BackgroundAudioProcessingMode.HybridAEC => "hybridAEC",
        BackgroundAudioProcessingMode.Raw => "raw",
        _ => "hybridAEC",
    };

    public static bool TryParseWire(string? value, out BackgroundAudioProcessingMode mode)
    {
        switch (value?.Trim())
        {
            case "hybridAEC":
            case "HybridAEC":
            case "hybridAec":
                mode = BackgroundAudioProcessingMode.HybridAEC;
                return true;
            case "raw":
            case "Raw":
                mode = BackgroundAudioProcessingMode.Raw;
                return true;
            default:
                mode = BackgroundAudioProcessingMode.HybridAEC;
                return false;
        }
    }

    public static string GetZhDisplayName(this BackgroundAudioProcessingMode mode) => mode switch
    {
        BackgroundAudioProcessingMode.HybridAEC => "消除外放回声（推荐）",
        BackgroundAudioProcessingMode.Raw => "不处理",
        _ => "消除外放回声（推荐）",
    };

    public static string GetZhCaption(this BackgroundAudioProcessingMode mode) => mode switch
    {
        BackgroundAudioProcessingMode.HybridAEC => "外放视频时去掉里面的人声，戴耳机时不处理",
        BackgroundAudioProcessingMode.Raw => "始终使用原始麦克风声音",
        _ => "外放视频时去掉里面的人声，戴耳机时不处理",
    };
}

[JsonConverter(typeof(WireEnumJsonConverter<AppAppearance>))]
public enum AppAppearance
{
    System,
    Light,
    Dark,
}

public static class AppAppearanceExtensions
{
    public static string ToWireValue(this AppAppearance appearance) => appearance switch
    {
        AppAppearance.System => "system",
        AppAppearance.Light => "light",
        AppAppearance.Dark => "dark",
        _ => "system",
    };

    public static bool TryParseWire(string? value, out AppAppearance appearance)
    {
        switch (value?.Trim())
        {
            case "system":
            case "System":
                appearance = AppAppearance.System;
                return true;
            case "light":
            case "Light":
                appearance = AppAppearance.Light;
                return true;
            case "dark":
            case "Dark":
                appearance = AppAppearance.Dark;
                return true;
            default:
                appearance = AppAppearance.System;
                return false;
        }
    }

    public static string GetZhDisplayName(this AppAppearance appearance) => appearance switch
    {
        AppAppearance.System => "使用系统设置",
        AppAppearance.Light => "浅色",
        AppAppearance.Dark => "深色",
        _ => "使用系统设置",
    };
}

[JsonConverter(typeof(WireEnumJsonConverter<HotkeyMode>))]
public enum HotkeyMode
{
    Dictation,
    Translation,
}

[JsonConverter(typeof(WireEnumJsonConverter<HotkeyActivationMode>))]
public enum HotkeyActivationMode
{
    HoldAndDoubleTapLock,
    SingleTapToggle,
}

public static class HotkeyActivationModeExtensions
{
    public static string ToWireValue(this HotkeyActivationMode mode) => mode switch
    {
        HotkeyActivationMode.HoldAndDoubleTapLock => "holdAndDoubleTapLock",
        HotkeyActivationMode.SingleTapToggle => "singleTapToggle",
        _ => "holdAndDoubleTapLock",
    };

    public static bool TryParseWire(string? value, out HotkeyActivationMode mode)
    {
        switch (value?.Trim())
        {
            case "holdAndDoubleTapLock":
            case "HoldAndDoubleTapLock":
                mode = HotkeyActivationMode.HoldAndDoubleTapLock;
                return true;
            case "singleTapToggle":
            case "SingleTapToggle":
                mode = HotkeyActivationMode.SingleTapToggle;
                return true;
            default:
                mode = HotkeyActivationMode.HoldAndDoubleTapLock;
                return false;
        }
    }

    public static string GetZhDisplayName(this HotkeyActivationMode mode) => mode switch
    {
        HotkeyActivationMode.HoldAndDoubleTapLock => "按住说话",
        HotkeyActivationMode.SingleTapToggle => "单击切换",
        _ => "按住说话",
    };

    public static string GetZhCaption(this HotkeyActivationMode mode) => mode switch
    {
        HotkeyActivationMode.HoldAndDoubleTapLock => "松开就上屏，双击可以锁定",
        HotkeyActivationMode.SingleTapToggle => "按一次开始，再按一次结束",
        _ => "松开就上屏，双击可以锁定",
    };
}

public enum SoundFeedbackEvent
{
    RecordingStart = 0,
    RecordingLocked = 1,
    RecordingCommit = 2,
    RecordingCancel = 3,
    Error = 4,
}

public enum LiveDraftCommitOutcome
{
    CommittedInPlace,
    SkippedByUser,
    FallbackToPaste,
    FallbackToClipboard,
}

/// <summary>
/// Serializes and deserializes canonical camelCase wire enum strings matching the shared JSON specs.
/// </summary>
public sealed class WireEnumJsonConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? raw = reader.GetString();
            if (TryParse(raw, out TEnum parsed))
            {
                return parsed;
            }
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            TEnum candidate = (TEnum)Enum.ToObject(typeof(TEnum), num);
            if (Enum.IsDefined(candidate))
            {
                return candidate;
            }
        }

        throw new JsonException($"Invalid value for enum '{typeof(TEnum).Name}'.");
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(ToWire(value));
    }

    private static string ToWire(TEnum value) => value switch
    {
        WritingScene v => v.ToWireValue(),
        DictationMode v => v.ToWireValue(),
        DictionaryEntrySource v => v.ToWireValue(),
        HistoryRetentionPolicy v => v.ToWireValue(),
        BackgroundAudioProcessingMode v => v.ToWireValue(),
        AppAppearance v => v.ToWireValue(),
        HotkeyActivationMode v => v.ToWireValue(),
        HotkeyMode v => v == HotkeyMode.Translation ? "translation" : "dictation",
        _ => JsonNamingPolicy.CamelCase.ConvertName(value.ToString()),
    };

    private static bool TryParse(string? raw, out TEnum result)
    {
        if (typeof(TEnum) == typeof(WritingScene) && WritingSceneExtensions.TryParseWire(raw, out WritingScene ws))
        {
            result = (TEnum)(object)ws;
            return true;
        }

        if (typeof(TEnum) == typeof(DictationMode) && DictationModeExtensions.TryParseWire(raw, out DictationMode dm))
        {
            result = (TEnum)(object)dm;
            return true;
        }

        if (typeof(TEnum) == typeof(DictionaryEntrySource) && DictionaryEntrySourceExtensions.TryParseWire(raw, out DictionaryEntrySource des))
        {
            result = (TEnum)(object)des;
            return true;
        }

        if (typeof(TEnum) == typeof(HistoryRetentionPolicy) && HistoryRetentionPolicyExtensions.TryParseWire(raw, out HistoryRetentionPolicy hrp))
        {
            result = (TEnum)(object)hrp;
            return true;
        }

        if (typeof(TEnum) == typeof(BackgroundAudioProcessingMode) && BackgroundAudioProcessingModeExtensions.TryParseWire(raw, out BackgroundAudioProcessingMode bap))
        {
            result = (TEnum)(object)bap;
            return true;
        }

        if (typeof(TEnum) == typeof(AppAppearance) && AppAppearanceExtensions.TryParseWire(raw, out AppAppearance aa))
        {
            result = (TEnum)(object)aa;
            return true;
        }

        if (typeof(TEnum) == typeof(HotkeyActivationMode) && HotkeyActivationModeExtensions.TryParseWire(raw, out HotkeyActivationMode ham))
        {
            result = (TEnum)(object)ham;
            return true;
        }

        if (Enum.TryParse(raw, ignoreCase: true, out TEnum parsed) && Enum.IsDefined(parsed))
        {
            result = parsed;
            return true;
        }

        result = default;
        return false;
    }
}

#endregion

#region ShortcutBinding

/// <summary>
/// Modifier key bitmask supporting both side-agnostic chord modifiers (Ctrl/Alt/Shift/Win)
/// and side-specific Windows modifiers (Right Alt, Right Ctrl, Right Shift, Right Win, Right Fn, Left*).
/// </summary>
[Flags]
public enum ModifierFlags : uint
{
    None = 0,

    // Side-agnostic modifiers (match either left or right physical key)
    Ctrl = 1u << 0,
    Alt = 1u << 1,
    Shift = 1u << 2,
    Win = 1u << 3,

    // Right-side specific modifiers
    RightCtrl = 1u << 4,
    RightAlt = 1u << 5,
    RightShift = 1u << 6,
    RightWin = 1u << 7,
    RightFn = 1u << 8,

    // Left-side specific modifiers (used by live hook tracking & recorder validation)
    LeftCtrl = 1u << 9,
    LeftAlt = 1u << 10,
    LeftShift = 1u << 11,
    LeftWin = 1u << 12,

    AnyCtrl = Ctrl | LeftCtrl | RightCtrl,
    AnyAlt = Alt | LeftAlt | RightAlt,
    AnyShift = Shift | LeftShift | RightShift,
    AnyWin = Win | LeftWin | RightWin,
    RightSideMask = RightFn | RightWin | RightCtrl | RightAlt | RightShift,
    LeftSideMask = LeftWin | LeftCtrl | LeftAlt | LeftShift,
    RelevantMask = Ctrl | Alt | Shift | Win | RightSideMask | LeftSideMask,
}

/// <summary>
/// Represents a Windows keyboard shortcut binding for Dictation or Translation,
/// including right-side modifier-only triggers, Copilot (<c>Win+Shift+F23</c>),
/// and hardware-learned unknown Right Fn scancodes from Raw Input.
/// </summary>
public sealed record ShortcutBinding
{
    // Standard Windows Virtual-Key (VK_*) constants (UI-free, zero Win32 P/Invoke dependency)
    public const int VkBack = 0x08;
    public const int VkTab = 0x09;
    public const int VkReturn = 0x0D;
    public const int VkShift = 0x10;
    public const int VkControl = 0x11;
    public const int VkMenu = 0x12;
    public const int VkCapital = 0x14;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;
    public const int VkPrior = 0x21;
    public const int VkNext = 0x22;
    public const int VkEnd = 0x23;
    public const int VkHome = 0x24;
    public const int VkLeft = 0x25;
    public const int VkUp = 0x26;
    public const int VkRight = 0x27;
    public const int VkDown = 0x28;
    public const int VkInsert = 0x2D;
    public const int VkDelete = 0x2E;
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;
    public const int VkF1 = 0x70;
    public const int VkF23 = 0x86;
    public const int VkF24 = 0x87;
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;
    public const int VkLControl = 0xA2;
    public const int VkRControl = 0xA3;
    public const int VkLMenu = 0xA4;
    public const int VkRMenu = 0xA5;
    public const int VkOem1 = 0xBA;      // ;:
    public const int VkOemPlus = 0xBB;   // =+
    public const int VkOemComma = 0xBC;  // ,<
    public const int VkOemMinus = 0xBD;  // -_
    public const int VkOemPeriod = 0xBE; // .>
    public const int VkOem2 = 0xBF;      // /?
    public const int VkOem3 = 0xC0;      // `~
    public const int VkOem4 = 0xDB;      // [{
    public const int VkOem5 = 0xDC;      // \|
    public const int VkOem6 = 0xDD;      // ]}
    public const int VkOem7 = 0xDE;      // '"

    [JsonPropertyName("id")]
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Windows VK_* code for non-modifier keys or primary right-side modifier; 0 for Right Fn.</summary>
    [JsonPropertyName("virtualKey")]
    public int VirtualKey { get; init; }

    [JsonPropertyName("modifiers")]
    public ModifierFlags Modifiers { get; init; }

    [JsonPropertyName("isModifierOnly")]
    public bool IsModifierOnly { get; init; }

    /// <summary>Optional Raw Input hardware scancode learned for vendor Right Fn keys that emit no standard VK.</summary>
    [JsonPropertyName("scanCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ushort? ScanCode { get; init; }

    /// <summary>True when the learned hardware scancode carries the E0 extended prefix.</summary>
    [JsonPropertyName("isExtendedScanCode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsExtendedScanCode { get; init; }

    // Deterministic built-in presets so default AppSettings value-equality is stable across instances.
    public static ShortcutBinding RightFn { get; } = new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111101"),
        VirtualKey = 0,
        Modifiers = ModifierFlags.RightFn,
        IsModifierOnly = true,
    };

    public static ShortcutBinding RightFnShift { get; } = new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111102"),
        VirtualKey = 0,
        Modifiers = ModifierFlags.RightFn | ModifierFlags.Shift,
        IsModifierOnly = true,
    };

    public static ShortcutBinding RightAlt { get; } = new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111103"),
        VirtualKey = VkRMenu,
        Modifiers = ModifierFlags.RightAlt,
        IsModifierOnly = true,
    };

    public static ShortcutBinding RightAltShift { get; } = new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111104"),
        VirtualKey = 0,
        Modifiers = ModifierFlags.RightAlt | ModifierFlags.Shift,
        IsModifierOnly = true,
    };

    public static ShortcutBinding RightCtrl { get; } = new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111105"),
        VirtualKey = VkRControl,
        Modifiers = ModifierFlags.RightCtrl,
        IsModifierOnly = true,
    };

    public static ShortcutBinding RightCtrlShift { get; } = new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111106"),
        VirtualKey = 0,
        Modifiers = ModifierFlags.RightCtrl | ModifierFlags.Shift,
        IsModifierOnly = true,
    };

    /// <summary>Windows Copilot hardware key, which Windows reports as <c>Win + Shift + F23</c>.</summary>
    public static ShortcutBinding Copilot { get; } = new()
    {
        Id = new Guid("11111111-1111-1111-1111-111111111107"),
        VirtualKey = VkF23,
        Modifiers = ModifierFlags.Win | ModifierFlags.Shift,
        IsModifierOnly = false,
    };

    [JsonIgnore]
    public bool UsesRightFn => (Modifiers & ModifierFlags.RightFn) != 0;

    [JsonIgnore]
    public bool IsCopilotKey =>
        !IsModifierOnly
        && VirtualKey == VkF23
        && (Modifiers & ModifierFlags.AnyWin) != 0
        && (Modifiers & ModifierFlags.AnyShift) != 0
        && (Modifiers & (ModifierFlags.AnyCtrl | ModifierFlags.AnyAlt | ModifierFlags.RightFn)) == 0;

    [JsonIgnore]
    public bool HasShiftModifier => (Modifiers & ModifierFlags.AnyShift) != 0;

    [JsonIgnore]
    public int ModifierCount => CountDistinctModifiers(Modifiers);

    [JsonIgnore]
    public bool IsSingleModifier => IsModifierOnly && ModifierCount == 1;

    /// <summary>
    /// Individual keycap labels for visual rendering (e.g. <c>["右 Fn"]</c>,
    /// <c>["右 Fn", "Shift"]</c>, <c>["Copilot 键"]</c>, <c>["Ctrl", "F8"]</c>).
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string> KeycapParts => BuildKeycapParts();

    /// <summary>Formatted shortcut label (e.g. <c>"右 Fn"</c>, <c>"右 Fn + Shift"</c>, <c>"Copilot 键"</c>).</summary>
    [JsonIgnore]
    public string DisplayName => string.Join(" + ", BuildKeycapParts());

    /// <summary>Returns a copy of this binding storing the learned unknown Right Fn scancode.</summary>
    public ShortcutBinding WithLearnedScanCode(ushort scanCode, bool isExtended) =>
        this with { ScanCode = scanCode, IsExtendedScanCode = isExtended };

    /// <summary>
    /// Logical equivalence ignoring random <see cref="Id"/> and hardware-learned <see cref="ScanCode"/>,
    /// so duplicate bindings are cleanly detected across Dictation and Translation.
    /// </summary>
    public bool IsEquivalentTo(ShortcutBinding other)
    {
        if (other is null)
        {
            return false;
        }

        if (IsCopilotKey && other.IsCopilotKey)
        {
            return true;
        }

        if (IsModifierOnly != other.IsModifierOnly)
        {
            return false;
        }

        ModifierFlags leftMods = NormalizeModifiersForComparison(Modifiers, IsModifierOnly);
        ModifierFlags rightMods = NormalizeModifiersForComparison(other.Modifiers, other.IsModifierOnly);
        if (leftMods != rightMods)
        {
            return false;
        }

        return IsModifierOnly || VirtualKey == other.VirtualKey;
    }

    /// <summary>
    /// Returns true if the supplied live modifier state satisfies this binding's required modifiers exactly.
    /// </summary>
    public bool MatchesActiveModifiers(ModifierFlags activeModifiers)
    {
        ModifierFlags relevant = activeModifiers & ModifierFlags.RelevantMask;
        if (!IsSupersetOfRequiredModifiers(relevant))
        {
            return false;
        }

        // Ensure no extra unrequested modifier family is held.
        if ((Modifiers & ModifierFlags.AnyCtrl) == 0 && (relevant & ModifierFlags.AnyCtrl) != 0)
        {
            return false;
        }

        if ((Modifiers & ModifierFlags.AnyAlt) == 0 && (relevant & ModifierFlags.AnyAlt) != 0)
        {
            return false;
        }

        if ((Modifiers & ModifierFlags.AnyShift) == 0 && (relevant & ModifierFlags.AnyShift) != 0)
        {
            return false;
        }

        if ((Modifiers & ModifierFlags.AnyWin) == 0 && (relevant & ModifierFlags.AnyWin) != 0)
        {
            return false;
        }

        if ((Modifiers & ModifierFlags.RightFn) == 0 && (relevant & ModifierFlags.RightFn) != 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Returns true if all modifiers required by this binding are currently held in <paramref name="activeModifiers"/>.
    /// </summary>
    public bool IsHeld(ModifierFlags activeModifiers)
    {
        if (!IsModifierOnly || Modifiers == ModifierFlags.None)
        {
            return false;
        }

        return IsSupersetOfRequiredModifiers(activeModifiers & ModifierFlags.RelevantMask);
    }

    public bool MatchesKeyDown(int virtualKey, ModifierFlags activeModifiers)
    {
        if (IsModifierOnly)
        {
            return false;
        }

        return virtualKey == VirtualKey && MatchesActiveModifiers(activeModifiers);
    }

    public bool MatchesUnknownFnScanCode(ushort scanCode, bool isExtended) =>
        UsesRightFn && ScanCode.HasValue && ScanCode.Value == scanCode && IsExtendedScanCode == isExtended;

    /// <summary>
    /// Formats a Chinese sentence around a shortcut display name following the handoff spacing rule:
    /// inserts a space before the key if it starts with <c>[A-Za-z]</c> and after the key if it ends with <c>[A-Za-z0-9]</c>.
    /// </summary>
    public static string FormatInChineseSentence(string prefix, string shortcutDisplay, string suffix)
    {
        if (string.IsNullOrEmpty(shortcutDisplay))
        {
            return prefix + suffix;
        }

        char first = shortcutDisplay[0];
        char last = shortcutDisplay[^1];
        bool padBefore = !string.IsNullOrEmpty(prefix) && !char.IsWhiteSpace(prefix[^1]) && IsAsciiLetter(first);
        bool padAfter = !string.IsNullOrEmpty(suffix) && !char.IsWhiteSpace(suffix[0]) && IsAsciiLetterOrDigit(last);

        return string.Concat(
            prefix,
            padBefore ? " " : string.Empty,
            shortcutDisplay,
            padAfter ? " " : string.Empty,
            suffix);
    }

    public static bool IsModifierVirtualKey(int vk) => vk is
        VkShift or VkLShift or VkRShift or
        VkControl or VkLControl or VkRControl or
        VkMenu or VkLMenu or VkRMenu or
        VkLWin or VkRWin or VkCapital;

    public static ModifierFlags ModifierFlagForVirtualKey(int vk) => vk switch
    {
        VkLControl => ModifierFlags.LeftCtrl,
        VkRControl => ModifierFlags.RightCtrl,
        VkControl => ModifierFlags.Ctrl,
        VkLMenu => ModifierFlags.LeftAlt,
        VkRMenu => ModifierFlags.RightAlt,
        VkMenu => ModifierFlags.Alt,
        VkLShift => ModifierFlags.LeftShift,
        VkRShift => ModifierFlags.RightShift,
        VkShift => ModifierFlags.Shift,
        VkLWin => ModifierFlags.LeftWin,
        VkRWin => ModifierFlags.RightWin,
        _ => ModifierFlags.None,
    };

    public static bool IsFunctionKey(int vk) => vk is >= VkF1 and <= VkF24;

    public static string GetVirtualKeyDisplayName(int vk)
    {
        if (vk is >= 'A' and <= 'Z')
        {
            return ((char)vk).ToString();
        }

        if (vk is >= '0' and <= '9')
        {
            return ((char)vk).ToString();
        }

        if (vk is >= VkF1 and <= VkF24)
        {
            return $"F{vk - VkF1 + 1}";
        }

        return vk switch
        {
            VkSpace => "空格",
            VkReturn => "Enter",
            VkTab => "Tab",
            VkBack => "Backspace",
            VkDelete => "Delete",
            VkInsert => "Insert",
            VkEscape => "Esc",
            VkHome => "Home",
            VkEnd => "End",
            VkPrior => "PageUp",
            VkNext => "PageDown",
            VkLeft => "←",
            VkRight => "→",
            VkUp => "↑",
            VkDown => "↓",
            VkCapital => "CapsLock",
            VkOem1 => ";",
            VkOemPlus => "=",
            VkOemComma => ",",
            VkOemMinus => "-",
            VkOemPeriod => ".",
            VkOem2 => "/",
            VkOem3 => "`",
            VkOem4 => "[",
            VkOem5 => "\\",
            VkOem6 => "]",
            VkOem7 => "'",
            VkRMenu => "右 Alt",
            VkLMenu or VkMenu => "Alt",
            VkRControl => "右 Ctrl",
            VkLControl or VkControl => "Ctrl",
            VkRShift => "右 Shift",
            VkLShift or VkShift => "Shift",
            VkRWin => "右 Win",
            VkLWin => "Win",
            _ => $"Key(0x{vk:X2})",
        };
    }

    private bool IsSupersetOfRequiredModifiers(ModifierFlags active)
    {
        if ((Modifiers & ModifierFlags.RightFn) != 0 && (active & ModifierFlags.RightFn) == 0)
        {
            return false;
        }

        if (!MatchesModifierFamily(Modifiers, active, ModifierFlags.Ctrl, ModifierFlags.LeftCtrl, ModifierFlags.RightCtrl))
        {
            return false;
        }

        if (!MatchesModifierFamily(Modifiers, active, ModifierFlags.Alt, ModifierFlags.LeftAlt, ModifierFlags.RightAlt))
        {
            return false;
        }

        if (!MatchesModifierFamily(Modifiers, active, ModifierFlags.Shift, ModifierFlags.LeftShift, ModifierFlags.RightShift))
        {
            return false;
        }

        if (!MatchesModifierFamily(Modifiers, active, ModifierFlags.Win, ModifierFlags.LeftWin, ModifierFlags.RightWin))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesModifierFamily(
        ModifierFlags required,
        ModifierFlags active,
        ModifierFlags genericFlag,
        ModifierFlags leftFlag,
        ModifierFlags rightFlag)
    {
        ModifierFlags familyAny = genericFlag | leftFlag | rightFlag;
        bool reqGeneric = (required & genericFlag) != 0;
        bool reqLeft = (required & leftFlag) != 0;
        bool reqRight = (required & rightFlag) != 0;

        if (!reqGeneric && !reqLeft && !reqRight)
        {
            return true;
        }

        if (reqLeft && (active & (leftFlag | genericFlag)) == 0)
        {
            return false;
        }

        if (reqRight && (active & rightFlag) == 0)
        {
            return false;
        }

        if (reqGeneric && (active & familyAny) == 0)
        {
            return false;
        }

        return true;
    }

    private IReadOnlyList<string> BuildKeycapParts()
    {
        if (IsCopilotKey)
        {
            return ["Copilot 键"];
        }

        List<string> parts = [];
        if (IsModifierOnly)
        {
            // Spec §3.3.3: Right-side modifiers appear first, followed by standard/left modifiers.
            if ((Modifiers & ModifierFlags.RightFn) != 0) parts.Add("右 Fn");
            if ((Modifiers & ModifierFlags.RightWin) != 0) parts.Add("右 Win");
            if ((Modifiers & ModifierFlags.RightCtrl) != 0) parts.Add("右 Ctrl");
            if ((Modifiers & ModifierFlags.RightAlt) != 0) parts.Add("右 Alt");
            if ((Modifiers & ModifierFlags.RightShift) != 0) parts.Add("右 Shift");

            if ((Modifiers & (ModifierFlags.Win | ModifierFlags.LeftWin)) != 0) parts.Add("Win");
            if ((Modifiers & (ModifierFlags.Ctrl | ModifierFlags.LeftCtrl)) != 0) parts.Add("Ctrl");
            if ((Modifiers & (ModifierFlags.Alt | ModifierFlags.LeftAlt)) != 0) parts.Add("Alt");
            if ((Modifiers & (ModifierFlags.Shift | ModifierFlags.LeftShift)) != 0) parts.Add("Shift");

            if (parts.Count == 0 && VirtualKey != 0)
            {
                parts.Add(GetVirtualKeyDisplayName(VirtualKey));
            }

            return parts;
        }

        // Spec §3.3.3: Non-modifier order is Win, Ctrl, Alt, Shift, <Key> (plus 右 Fn if present).
        if ((Modifiers & ModifierFlags.RightFn) != 0) parts.Add("右 Fn");
        if ((Modifiers & ModifierFlags.AnyWin) != 0) parts.Add("Win");
        if ((Modifiers & ModifierFlags.AnyCtrl) != 0) parts.Add("Ctrl");
        if ((Modifiers & ModifierFlags.AnyAlt) != 0) parts.Add("Alt");
        if ((Modifiers & ModifierFlags.AnyShift) != 0) parts.Add("Shift");
        if (VirtualKey != 0)
        {
            parts.Add(GetVirtualKeyDisplayName(VirtualKey));
        }

        return parts;
    }

    private static int CountDistinctModifiers(ModifierFlags flags)
    {
        int count = 0;
        if ((flags & ModifierFlags.RightFn) != 0) count++;
        if ((flags & ModifierFlags.RightWin) != 0) count++;
        if ((flags & ModifierFlags.RightCtrl) != 0) count++;
        if ((flags & ModifierFlags.RightAlt) != 0) count++;
        if ((flags & ModifierFlags.RightShift) != 0) count++;
        if ((flags & (ModifierFlags.Win | ModifierFlags.LeftWin)) != 0) count++;
        if ((flags & (ModifierFlags.Ctrl | ModifierFlags.LeftCtrl)) != 0) count++;
        if ((flags & (ModifierFlags.Alt | ModifierFlags.LeftAlt)) != 0) count++;
        if ((flags & (ModifierFlags.Shift | ModifierFlags.LeftShift)) != 0) count++;
        return count;
    }

    private static ModifierFlags NormalizeModifiersForComparison(ModifierFlags flags, bool isModifierOnly)
    {
        if (!isModifierOnly)
        {
            ModifierFlags normalized = ModifierFlags.None;
            if ((flags & ModifierFlags.RightFn) != 0) normalized |= ModifierFlags.RightFn;
            if ((flags & ModifierFlags.AnyWin) != 0) normalized |= ModifierFlags.Win;
            if ((flags & ModifierFlags.AnyCtrl) != 0) normalized |= ModifierFlags.Ctrl;
            if ((flags & ModifierFlags.AnyAlt) != 0) normalized |= ModifierFlags.Alt;
            if ((flags & ModifierFlags.AnyShift) != 0) normalized |= ModifierFlags.Shift;
            return normalized;
        }

        ModifierFlags result = flags & ModifierFlags.RightSideMask;
        if ((flags & (ModifierFlags.Win | ModifierFlags.LeftWin)) != 0) result |= ModifierFlags.Win;
        if ((flags & (ModifierFlags.Ctrl | ModifierFlags.LeftCtrl)) != 0) result |= ModifierFlags.Ctrl;
        if ((flags & (ModifierFlags.Alt | ModifierFlags.LeftAlt)) != 0) result |= ModifierFlags.Alt;
        if ((flags & (ModifierFlags.Shift | ModifierFlags.LeftShift)) != 0) result |= ModifierFlags.Shift;
        return result;
    }

    private static bool IsAsciiLetter(char ch) =>
        (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z');

    private static bool IsAsciiLetterOrDigit(char ch) =>
        IsAsciiLetter(ch) || (ch >= '0' && ch <= '9');
}

#endregion

#region Translation Catalog

public sealed record TranslationLanguage(
    string Code,
    string PromptName,
    string NativeName,
    string ShortBadge,
    string ZhDisplayName)
{
    public string Id => Code;
    public string DisplayName => ZhDisplayName;
}

/// <summary>
/// Canonical 14-language translation catalog backed by embedded <c>shared/specs/catalogs.json</c>.
/// </summary>
public static class TranslationCatalog
{
    private static readonly Lazy<IReadOnlyList<TranslationLanguage>> LazyAll = new(
        () => SharedSpecLoader.Catalogs.TranslationLanguages.All
            .Select(static s => new TranslationLanguage(s.Code, s.PromptName, s.NativeName, s.ShortBadge, s.ZhDisplayName))
            .ToArray(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<string> DefaultTargetCodes =>
        SharedSpecLoader.Catalogs.TranslationLanguages.DefaultCodes;

    public static string DefaultActiveCode =>
        SharedSpecLoader.Catalogs.TranslationLanguages.DefaultActiveCode;

    public static IReadOnlyList<TranslationLanguage> AllLanguages => LazyAll.Value;

    public static TranslationLanguage? FindByCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return null;
        }

        foreach (TranslationLanguage lang in AllLanguages)
        {
            if (string.Equals(lang.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                return lang;
            }
        }

        return null;
    }

    public static TranslationLanguage? FindByShortBadge(string? badge)
    {
        if (string.IsNullOrWhiteSpace(badge))
        {
            return null;
        }

        foreach (TranslationLanguage lang in AllLanguages)
        {
            if (string.Equals(lang.ShortBadge, badge, StringComparison.OrdinalIgnoreCase))
            {
                return lang;
            }
        }

        return null;
    }

    public static TranslationLanguage LanguageForCode(string? code) =>
        FindByCode(code) ?? AllLanguages[0];

    public static IReadOnlyList<TranslationLanguage> LanguagesForCodes(IEnumerable<string>? codes)
    {
        if (codes is null)
        {
            return [AllLanguages[0]];
        }

        List<TranslationLanguage> resolved = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string code in codes)
        {
            TranslationLanguage? match = FindByCode(code);
            if (match is not null && seen.Add(match.Code))
            {
                resolved.Add(match);
            }
        }

        return resolved.Count > 0 ? resolved : [AllLanguages[0]];
    }
}

#endregion

#region Storage Domain Models

public sealed record DictionaryEntry(
    long Id,
    string SpokenForm,
    string WrittenForm,
    string Notes,
    DateTimeOffset CreatedAt,
    DictionaryEntrySource Source = DictionaryEntrySource.Manual,
    string Category = "")
{
    public bool IsReplacementRule => !string.IsNullOrWhiteSpace(SpokenForm);
}

public sealed record AppStyleRule(
    string BundleId,
    string AppName,
    WritingScene Scene,
    string CustomInstruction = "")
{
    public string Id => BundleId;
}

public sealed record DictationRecord(
    long Id,
    DateTimeOffset CreatedAt,
    string AppName,
    string BundleId,
    DictationMode Mode,
    string RawTranscript,
    string FinalText,
    string SelectedText,
    int AsrMs,
    int LlmMs,
    double AudioDurationSeconds,
    string AudioFile = "",
    string TargetLanguage = "",
    int WordCount = -1)
{
    public bool IsUnrecognized =>
        string.IsNullOrEmpty(RawTranscript)
        && string.IsNullOrEmpty(FinalText)
        && !string.IsNullOrEmpty(AudioFile);

    public bool IsFailed => IsUnrecognized;
}

#endregion

#region AppSettings (30 Canonical Windows JSON Keys)

/// <summary>
/// Persisted application settings matching all 30 canonical JSON keys from the Windows specification.
/// Deserialization falls back per-field to defaults when any key is missing or malformed.
/// </summary>
public sealed record AppSettings
{
    public const int MinAudioArchiveMaxMB = 50;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
    };

    [JsonPropertyName("keepRunningOnClose")]
    public bool KeepRunningOnClose { get; init; } = true;

    [JsonPropertyName("appearance")]
    public AppAppearance Appearance { get; init; } = AppAppearance.System;

    [JsonPropertyName("incognitoMode")]
    public bool IncognitoMode { get; init; }

    [JsonPropertyName("historyRetention")]
    public HistoryRetentionPolicy HistoryRetention { get; init; } = HistoryRetentionPolicy.Forever;

    [JsonPropertyName("audioArchiveMaxMB")]
    public int AudioArchiveMaxMB { get; init; } = 500;

    [JsonPropertyName("enableAutoDictionaryLearning")]
    public bool EnableAutoDictionaryLearning { get; init; } = true;

    [JsonPropertyName("enablePersonalStyleLearning")]
    public bool EnablePersonalStyleLearning { get; init; } = true;

    [JsonPropertyName("selectedMicrophoneUID")]
    public string SelectedMicrophoneUID { get; init; } = string.Empty;

    [JsonPropertyName("enableWhisperMode")]
    public bool EnableWhisperMode { get; init; }

    [JsonPropertyName("backgroundAudioMode")]
    public BackgroundAudioProcessingMode BackgroundAudioMode { get; init; } = BackgroundAudioProcessingMode.HybridAEC;

    [JsonPropertyName("enableInteractionSounds")]
    public bool EnableInteractionSounds { get; init; } = true;

    [JsonPropertyName("hotkeyActivationMode")]
    public HotkeyActivationMode HotkeyActivationMode { get; init; } = HotkeyActivationMode.HoldAndDoubleTapLock;

    [JsonPropertyName("dictationShortcuts")]
    public IReadOnlyList<ShortcutBinding> DictationShortcuts { get; init; } = [ShortcutBinding.RightFn];

    [JsonPropertyName("translationShortcuts")]
    public IReadOnlyList<ShortcutBinding> TranslationShortcuts { get; init; } = [ShortcutBinding.RightFnShift];

    [JsonPropertyName("translationTargetLanguages")]
    public IReadOnlyList<string> TranslationTargetLanguages { get; init; } = TranslationCatalog.DefaultTargetCodes.ToArray();

    [JsonPropertyName("activeTranslationLanguageCode")]
    public string ActiveTranslationLanguageCode { get; init; } = TranslationCatalog.DefaultActiveCode;

    [JsonPropertyName("enableLiveCursorDraft")]
    public bool EnableLiveCursorDraft { get; init; } = true;

    [JsonPropertyName("imeExcludedBundleIDs")]
    public IReadOnlyList<string> ImeExcludedBundleIDs { get; init; } = SharedSpecLoader.Catalogs.WindowsDefaultImeExcluded.ToArray();

    [JsonPropertyName("enableStreamingVAD")]
    public bool EnableStreamingVAD { get; init; } = true;

    [JsonPropertyName("enableSelectionEdit")]
    public bool EnableSelectionEdit { get; init; } = true;

    [JsonPropertyName("llamaBaseURL")]
    public string LlamaBaseURL { get; init; } = SharedSpecLoader.Catalogs.WindowsLlamaPresets.DefaultBaseURL;

    [JsonPropertyName("asrModelID")]
    public string AsrModelID { get; init; } = SharedSpecLoader.Catalogs.WindowsLlamaPresets.DefaultASRModelID;

    [JsonPropertyName("forcedLanguage")]
    public string ForcedLanguage { get; init; } = string.Empty;

    [JsonPropertyName("enableLLMRewrite")]
    public bool EnableLLMRewrite { get; init; } = true;

    [JsonPropertyName("llmModelID")]
    public string LlmModelID { get; init; } = SharedSpecLoader.Catalogs.WindowsLlamaPresets.DefaultLLMModelID;

    [JsonPropertyName("customGlobalInstruction")]
    public string CustomGlobalInstruction { get; init; } = string.Empty;

    [JsonPropertyName("enableAutoPreload")]
    public bool EnableAutoPreload { get; init; } = true;

    [JsonPropertyName("hasCompletedOnboarding")]
    public bool HasCompletedOnboarding { get; init; }

    [JsonPropertyName("hideIMENotice")]
    public bool HideIMENotice { get; init; }

    [JsonPropertyName("hideGlobeKeyNotice")]
    public bool HideGlobeKeyNotice { get; init; }

    /// <summary>
    /// Tracks whether the hardware Right Fn key has ever been observed on Windows.
    /// Omitted from default JSON so default serialization contains strictly the 30 canonical keys.
    /// </summary>
    [JsonPropertyName("hasReceivedRightFn")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasReceivedRightFn { get; init; }

    [JsonIgnore]
    public bool ShouldSaveHistory => !IncognitoMode && HistoryRetention != HistoryRetentionPolicy.Never;

    [JsonIgnore]
    public string PrimaryDictationShortcutDisplay =>
        DictationShortcuts.Count > 0 ? DictationShortcuts[0].DisplayName : ShortcutBinding.RightFn.DisplayName;

    [JsonIgnore]
    public string? PrimaryTranslationShortcutDisplay =>
        TranslationShortcuts.Count > 0 ? TranslationShortcuts[0].DisplayName : null;

    [JsonIgnore]
    public TranslationLanguage ActiveTranslationLanguage
    {
        get
        {
            IReadOnlyList<TranslationLanguage> configured = TranslationCatalog.LanguagesForCodes(TranslationTargetLanguages);
            foreach (TranslationLanguage lang in configured)
            {
                if (string.Equals(lang.Code, ActiveTranslationLanguageCode, StringComparison.OrdinalIgnoreCase))
                {
                    return lang;
                }
            }

            return configured[0];
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    /// <summary>
    /// Parses settings JSON with strict per-field fallback to defaults so partial corruption
    /// or missing fields never discard the rest of the user's configuration.
    /// </summary>
    public static AppSettings DeserializeResilient(string? json)
    {
        AppSettings defaults = new();
        if (string.IsNullOrWhiteSpace(json))
        {
            return defaults;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return defaults;
            }

            JsonElement root = doc.RootElement;

            IReadOnlyList<ShortcutBinding> dictationShortcuts = ReadShortcutList(root, "dictationShortcuts", defaults.DictationShortcuts, allowEmpty: false);
            IReadOnlyList<ShortcutBinding> translationShortcuts = ReadShortcutList(root, "translationShortcuts", defaults.TranslationShortcuts, allowEmpty: true);

            IReadOnlyList<string> rawTargets = ReadStringList(root, "translationTargetLanguages", defaults.TranslationTargetLanguages);
            IReadOnlyList<TranslationLanguage> validLanguages = TranslationCatalog.LanguagesForCodes(rawTargets);
            string[] normalizedTargets = validLanguages.Select(static l => l.Code).ToArray();

            string rawActiveLang = ReadString(root, "activeTranslationLanguageCode", normalizedTargets[0]);
            string activeLang = normalizedTargets.Any(c => string.Equals(c, rawActiveLang, StringComparison.OrdinalIgnoreCase))
                ? normalizedTargets.First(c => string.Equals(c, rawActiveLang, StringComparison.OrdinalIgnoreCase))
                : normalizedTargets[0];

            int archiveMaxMB = Math.Max(MinAudioArchiveMaxMB, ReadInt32(root, "audioArchiveMaxMB", defaults.AudioArchiveMaxMB));

            return new AppSettings
            {
                KeepRunningOnClose = ReadBool(root, "keepRunningOnClose", defaults.KeepRunningOnClose),
                Appearance = ReadWireEnum(root, "appearance", defaults.Appearance, AppAppearanceExtensions.TryParseWire),
                IncognitoMode = ReadBool(root, "incognitoMode", defaults.IncognitoMode),
                HistoryRetention = ReadWireEnum(root, "historyRetention", defaults.HistoryRetention, HistoryRetentionPolicyExtensions.TryParseWire),
                AudioArchiveMaxMB = archiveMaxMB,
                EnableAutoDictionaryLearning = ReadBool(root, "enableAutoDictionaryLearning", defaults.EnableAutoDictionaryLearning),
                EnablePersonalStyleLearning = ReadBool(root, "enablePersonalStyleLearning", defaults.EnablePersonalStyleLearning),
                SelectedMicrophoneUID = ReadString(root, "selectedMicrophoneUID", defaults.SelectedMicrophoneUID),
                EnableWhisperMode = ReadBool(root, "enableWhisperMode", defaults.EnableWhisperMode),
                BackgroundAudioMode = ReadWireEnum(root, "backgroundAudioMode", defaults.BackgroundAudioMode, BackgroundAudioProcessingModeExtensions.TryParseWire),
                EnableInteractionSounds = ReadBool(root, "enableInteractionSounds", defaults.EnableInteractionSounds),
                HotkeyActivationMode = ReadWireEnum(root, "hotkeyActivationMode", defaults.HotkeyActivationMode, HotkeyActivationModeExtensions.TryParseWire),
                DictationShortcuts = dictationShortcuts,
                TranslationShortcuts = translationShortcuts,
                TranslationTargetLanguages = normalizedTargets,
                ActiveTranslationLanguageCode = activeLang,
                EnableLiveCursorDraft = ReadBool(root, "enableLiveCursorDraft", defaults.EnableLiveCursorDraft),
                ImeExcludedBundleIDs = ReadStringList(root, "imeExcludedBundleIDs", defaults.ImeExcludedBundleIDs),
                EnableStreamingVAD = ReadBool(root, "enableStreamingVAD", defaults.EnableStreamingVAD),
                EnableSelectionEdit = ReadBool(root, "enableSelectionEdit", defaults.EnableSelectionEdit),
                LlamaBaseURL = ReadString(root, "llamaBaseURL", defaults.LlamaBaseURL),
                AsrModelID = ReadString(root, "asrModelID", defaults.AsrModelID),
                ForcedLanguage = ReadString(root, "forcedLanguage", defaults.ForcedLanguage),
                EnableLLMRewrite = ReadBool(root, "enableLLMRewrite", defaults.EnableLLMRewrite),
                LlmModelID = ReadString(root, "llmModelID", defaults.LlmModelID),
                CustomGlobalInstruction = ReadString(root, "customGlobalInstruction", defaults.CustomGlobalInstruction),
                EnableAutoPreload = ReadBool(root, "enableAutoPreload", defaults.EnableAutoPreload),
                HasCompletedOnboarding = ReadBool(root, "hasCompletedOnboarding", defaults.HasCompletedOnboarding),
                HideIMENotice = ReadBool(root, "hideIMENotice", defaults.HideIMENotice),
                HideGlobeKeyNotice = ReadBool(root, "hideGlobeKeyNotice", defaults.HideGlobeKeyNotice),
                HasReceivedRightFn = ReadBool(root, "hasReceivedRightFn", defaults.HasReceivedRightFn),
            };
        }
        catch (JsonException)
        {
            return defaults;
        }
    }

    public bool Equals(AppSettings? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;

        return KeepRunningOnClose == other.KeepRunningOnClose
            && Appearance == other.Appearance
            && IncognitoMode == other.IncognitoMode
            && HistoryRetention == other.HistoryRetention
            && AudioArchiveMaxMB == other.AudioArchiveMaxMB
            && EnableAutoDictionaryLearning == other.EnableAutoDictionaryLearning
            && EnablePersonalStyleLearning == other.EnablePersonalStyleLearning
            && string.Equals(SelectedMicrophoneUID, other.SelectedMicrophoneUID, StringComparison.Ordinal)
            && EnableWhisperMode == other.EnableWhisperMode
            && BackgroundAudioMode == other.BackgroundAudioMode
            && EnableInteractionSounds == other.EnableInteractionSounds
            && HotkeyActivationMode == other.HotkeyActivationMode
            && DictationShortcuts.SequenceEqual(other.DictationShortcuts)
            && TranslationShortcuts.SequenceEqual(other.TranslationShortcuts)
            && TranslationTargetLanguages.SequenceEqual(other.TranslationTargetLanguages, StringComparer.Ordinal)
            && string.Equals(ActiveTranslationLanguageCode, other.ActiveTranslationLanguageCode, StringComparison.Ordinal)
            && EnableLiveCursorDraft == other.EnableLiveCursorDraft
            && ImeExcludedBundleIDs.SequenceEqual(other.ImeExcludedBundleIDs, StringComparer.Ordinal)
            && EnableStreamingVAD == other.EnableStreamingVAD
            && EnableSelectionEdit == other.EnableSelectionEdit
            && string.Equals(LlamaBaseURL, other.LlamaBaseURL, StringComparison.Ordinal)
            && string.Equals(AsrModelID, other.AsrModelID, StringComparison.Ordinal)
            && string.Equals(ForcedLanguage, other.ForcedLanguage, StringComparison.Ordinal)
            && EnableLLMRewrite == other.EnableLLMRewrite
            && string.Equals(LlmModelID, other.LlmModelID, StringComparison.Ordinal)
            && string.Equals(CustomGlobalInstruction, other.CustomGlobalInstruction, StringComparison.Ordinal)
            && EnableAutoPreload == other.EnableAutoPreload
            && HasCompletedOnboarding == other.HasCompletedOnboarding
            && HideIMENotice == other.HideIMENotice
            && HideGlobeKeyNotice == other.HideGlobeKeyNotice
            && HasReceivedRightFn == other.HasReceivedRightFn;
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(KeepRunningOnClose);
        hash.Add(Appearance);
        hash.Add(IncognitoMode);
        hash.Add(HistoryRetention);
        hash.Add(AudioArchiveMaxMB);
        hash.Add(EnableAutoDictionaryLearning);
        hash.Add(EnablePersonalStyleLearning);
        hash.Add(SelectedMicrophoneUID, StringComparer.Ordinal);
        hash.Add(EnableWhisperMode);
        hash.Add(BackgroundAudioMode);
        hash.Add(EnableInteractionSounds);
        hash.Add(HotkeyActivationMode);
        hash.Add(DictationShortcuts.Count);
        hash.Add(TranslationShortcuts.Count);
        hash.Add(ActiveTranslationLanguageCode, StringComparer.Ordinal);
        hash.Add(EnableLiveCursorDraft);
        hash.Add(EnableStreamingVAD);
        hash.Add(EnableSelectionEdit);
        hash.Add(LlamaBaseURL, StringComparer.Ordinal);
        hash.Add(AsrModelID, StringComparer.Ordinal);
        hash.Add(LlmModelID, StringComparer.Ordinal);
        hash.Add(EnableLLMRewrite);
        hash.Add(EnableAutoPreload);
        hash.Add(HasCompletedOnboarding);
        hash.Add(HideIMENotice);
        hash.Add(HideGlobeKeyNotice);
        hash.Add(HasReceivedRightFn);
        return hash.ToHashCode();
    }

    private delegate bool TryParseWireDelegate<TEnum>(string? value, out TEnum parsed);

    private static bool ReadBool(JsonElement root, string key, bool fallback) =>
        root.TryGetProperty(key, out JsonElement el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    private static int ReadInt32(JsonElement root, string key, int fallback) =>
        root.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int val)
            ? val
            : fallback;

    private static string ReadString(JsonElement root, string key, string fallback) =>
        root.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? fallback
            : fallback;

    private static TEnum ReadWireEnum<TEnum>(JsonElement root, string key, TEnum fallback, TryParseWireDelegate<TEnum> parser)
        where TEnum : struct, Enum
    {
        if (root.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.String && parser(el.GetString(), out TEnum parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static IReadOnlyList<string> ReadStringList(JsonElement root, string key, IReadOnlyList<string> fallback)
    {
        if (!root.TryGetProperty(key, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return fallback;
        }

        List<string> list = [];
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? value = item.GetString();
                if (value is not null)
                {
                    list.Add(value);
                }
            }
        }

        return list;
    }

    private static IReadOnlyList<ShortcutBinding> ReadShortcutList(
        JsonElement root,
        string key,
        IReadOnlyList<ShortcutBinding> fallback,
        bool allowEmpty)
    {
        if (!root.TryGetProperty(key, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return fallback;
        }

        List<ShortcutBinding> list = [];
        foreach (JsonElement item in el.EnumerateArray())
        {
            try
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    ShortcutBinding? parsed = item.Deserialize<ShortcutBinding>(SerializerOptions);
                    if (parsed is not null && (parsed.Modifiers != ModifierFlags.None || parsed.VirtualKey != 0))
                    {
                        list.Add(parsed);
                    }
                }
            }
            catch (JsonException)
            {
                // Skip malformed entry while preserving remaining valid bindings.
            }
        }

        if (list.Count == 0 && !allowEmpty)
        {
            return fallback;
        }

        return list;
    }
}

#endregion

#region Context & Selection Edit Workflow

public readonly record struct TextSpanRange(int Location, int Length);

public sealed record CapturedContext
{
    public required string BundleId { get; init; }
    public required string AppName { get; init; }
    public string ExecutablePath { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
    public WritingScene Scene { get; init; } = WritingScene.General;
    public string CustomInstruction { get; init; } = string.Empty;
    public string SelectedText { get; init; } = string.Empty;
    public int TargetProcessId { get; init; }
    public int FocusedProcessId { get; init; }
    public nint TargetWindowHandle { get; init; }
    public bool IsFloatingOverlay { get; init; }
    public bool IsElevatedTarget { get; init; }
    public bool IsPasswordField { get; init; }
    public TextSpanRange? PreexistingMarkedRange { get; init; }
    public DictationMode? RequestedMode { get; init; }
    public TranslationLanguage? TranslationTargetLanguage { get; init; }

    public DictationMode EffectiveMode
    {
        get
        {
            if (RequestedMode == DictationMode.Translation)
            {
                return DictationMode.Translation;
            }

            return string.IsNullOrWhiteSpace(SelectedText)
                ? DictationMode.Dictation
                : DictationMode.SelectionEdit;
        }
    }
}

public sealed record SelectionEditTurn(
    Guid Id,
    string Instruction,
    string Result,
    int AsrMs,
    int LlmMs,
    double AudioDurationSeconds)
{
    public static SelectionEditTurn Create(
        string instruction,
        string result,
        int asrMs,
        int llmMs,
        double audioDurationSeconds) =>
        new(Guid.NewGuid(), instruction, result, asrMs, llmMs, audioDurationSeconds);
}

public sealed record SelectionEditSession(
    int TargetProcessId,
    CapturedContext Context,
    string OriginalSelection,
    IReadOnlyList<SelectionEditTurn> Turns,
    nint TargetWindowHandle = 0)
{
    public string CurrentDraft => Turns.Count > 0 ? Turns[^1].Result : OriginalSelection;

    public string LatestInstruction => Turns.Count > 0 ? Turns[^1].Instruction : string.Empty;

    public int RoundCount => Turns.Count;

    public bool CanUndo => Turns.Count > 1;

    public int TotalAsrMs => Turns.Sum(static t => t.AsrMs);

    public int TotalLlmMs => Turns.Sum(static t => t.LlmMs);

    public double TotalAudioDuration => Turns.Sum(static t => t.AudioDurationSeconds);

    /// <summary>Full instruction chain stored in History records (macOS parity).</summary>
    public string CombinedInstructions => string.Join(" → ", Turns.Select(static t => t.Instruction));

    /// <summary>Up to the last 3 instructions joined by Chinese comma for the VoiceBar rewrite card header.</summary>
    public string RecentCardInstructions
    {
        get
        {
            int start = Math.Max(0, Turns.Count - 3);
            return string.Join("，", Turns.Skip(start).Select(static t => t.Instruction));
        }
    }

    public SelectionEditSession WithAddedTurn(SelectionEditTurn turn) =>
        this with { Turns = [.. Turns, turn] };

    public SelectionEditSession WithUndoTurn() =>
        Turns.Count > 1 ? this with { Turns = Turns.Take(Turns.Count - 1).ToArray() } : this;
}

#endregion

#region Personalization & Analytics Models

public sealed record PersonalStyleProfile
{
    [JsonPropertyName("analyzedRecordCount")]
    public int AnalyzedRecordCount { get; init; }

    [JsonPropertyName("lastDistilledRecordCount")]
    public int LastDistilledRecordCount { get; init; }

    [JsonPropertyName("lastDistilledHistoryID")]
    public long LastDistilledHistoryId { get; init; }

    [JsonPropertyName("lastUpdatedAt")]
    public DateTimeOffset? LastUpdatedAt { get; init; }

    /// <summary>0.0 (casual) ... 1.0 (formal).</summary>
    [JsonPropertyName("formalityScore")]
    public double FormalityScore { get; init; } = 0.5;

    /// <summary>0.0 (detailed) ... 1.0 (concise).</summary>
    [JsonPropertyName("concisenessScore")]
    public double ConcisenessScore { get; init; } = 0.5;

    /// <summary>0.0 ... 1.0 progress indicating how strongly personalized the style model is.</summary>
    [JsonPropertyName("matchProgress")]
    public double MatchProgress { get; init; }

    /// <summary>Abstract English style directive injected into the local LLM rewrite prompt.</summary>
    [JsonPropertyName("styleSummary")]
    public string StyleSummary { get; init; } = string.Empty;

    /// <summary>User-facing summary shown in Writing Style › My Habits.</summary>
    [JsonPropertyName("localizedSummary")]
    public string LocalizedSummary { get; init; } = string.Empty;

    [JsonPropertyName("traits")]
    public IReadOnlyList<string> Traits { get; init; } = [];

    [JsonPropertyName("sceneCounts")]
    public IReadOnlyDictionary<string, int> SceneCounts { get; init; } = new Dictionary<string, int>();

    [JsonIgnore]
    public int MatchPercentage =>
        (int)Math.Round(Math.Clamp(MatchProgress, 0.0, 1.0) * 100.0, MidpointRounding.AwayFromZero);

    [JsonIgnore]
    public bool IsEmpty =>
        AnalyzedRecordCount == 0 && string.IsNullOrWhiteSpace(StyleSummary) && Traits.Count == 0;
}

public enum DiffPieceKind
{
    Same,
    Removed,
    Added,
}

public sealed record DiffPiece(DiffPieceKind Kind, string Text)
{
    public static DiffPiece Same(string text) => new(DiffPieceKind.Same, text);
    public static DiffPiece Removed(string text) => new(DiffPieceKind.Removed, text);
    public static DiffPiece Added(string text) => new(DiffPieceKind.Added, text);
}

public sealed record DailyWordCount(DateOnly Date, int Words);

public sealed record AppUsageSummary(string AppName, string BundleId, int Count);

public sealed record UsageStatistics(
    int TotalDictations,
    int TotalWords,
    int TodayWords,
    double TotalAudioSeconds,
    int AverageWpm,
    double EstimatedTimeSavedSeconds,
    int CurrentStreakDays,
    IReadOnlyList<AppUsageSummary> TopApps,
    IReadOnlyList<DailyWordCount> DailyWords30)
{
    public static UsageStatistics Empty { get; } = new(
        TotalDictations: 0,
        TotalWords: 0,
        TodayWords: 0,
        TotalAudioSeconds: 0.0,
        AverageWpm: 0,
        EstimatedTimeSavedSeconds: 0.0,
        CurrentStreakDays: 0,
        TopApps: [],
        DailyWords30: []);

    /// <summary>
    /// Formats estimated time saved for the Windows Overview KPI card:
    /// <c>—</c> (no words), <c>不到 1 分钟</c>, <c>{M} 分钟</c>, or <c>{H} 小时 {M} 分</c>.
    /// </summary>
    public static string FormatTimeSavedZh(double seconds, bool hasWords)
    {
        if (!hasWords)
        {
            return "—";
        }

        int totalMinutes = (int)Math.Round(Math.Max(0.0, seconds) / 60.0, MidpointRounding.AwayFromZero);
        if (totalMinutes < 1)
        {
            return "不到 1 分钟";
        }

        if (totalMinutes < 60)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{totalMinutes} 分钟");
        }

        int hours = totalMinutes / 60;
        int remMinutes = totalMinutes % 60;
        return string.Create(CultureInfo.InvariantCulture, $"{hours} 小时 {remMinutes} 分");
    }
}

public sealed record LearnedCorrection(string SpokenForm, string WrittenForm);

public sealed record DictionaryImportItem(
    string SpokenForm,
    string WrittenForm,
    string Notes = "",
    string Category = "");

#endregion

#region llama.cpp Models, Connection & IME Registration States

public enum ModelPackKind
{
    Full,
    Lite,
}

public sealed record ModelPresetInfo(
    string ShortName,
    string FullModelId,
    double SizeGB,
    ModelPackKind? Pack,
    bool IsAsr)
{
    private static readonly Lazy<IReadOnlyList<ModelPresetInfo>> LazyAsr = new(
        () => SharedSpecLoader.Catalogs.WindowsLlamaPresets.AsrModels
            .Select(static m => FromSpec(m, isAsr: true))
            .ToArray(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<IReadOnlyList<ModelPresetInfo>> LazyLlm = new(
        () => SharedSpecLoader.Catalogs.WindowsLlamaPresets.LlmModels
            .Select(static m => FromSpec(m, isAsr: false))
            .ToArray(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static IReadOnlyList<ModelPresetInfo> AsrPresets => LazyAsr.Value;
    public static IReadOnlyList<ModelPresetInfo> LlmPresets => LazyLlm.Value;

    public static ModelPresetInfo? FindByShortOrFullId(string? id, bool isAsr)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        IReadOnlyList<ModelPresetInfo> list = isAsr ? AsrPresets : LlmPresets;
        foreach (ModelPresetInfo preset in list)
        {
            if (string.Equals(preset.ShortName, id, StringComparison.OrdinalIgnoreCase)
                || string.Equals(preset.FullModelId, id, StringComparison.OrdinalIgnoreCase))
            {
                return preset;
            }
        }

        return null;
    }

    public static string ResolveFullModelId(string shortOrFullId, bool isAsr) =>
        FindByShortOrFullId(shortOrFullId, isAsr)?.FullModelId ?? shortOrFullId;

    public static double GetPackTotalSizeGB(ModelPackKind pack)
    {
        string key = pack == ModelPackKind.Lite ? "lite" : "recommended";
        if (SharedSpecLoader.Catalogs.WindowsLlamaPresets.Packs.TryGetValue(key, out LlamaModelPackSpec? spec))
        {
            return spec.TotalSizeGB;
        }

        return pack == ModelPackKind.Lite ? 2.2 : 5.3;
    }

    private static ModelPresetInfo FromSpec(LlamaModelPresetSpec spec, bool isAsr) => new(
        spec.ShortName,
        spec.FullModelId,
        spec.SizeGB,
        spec.Pack switch
        {
            "recommended" => ModelPackKind.Full,
            "lite" => ModelPackKind.Lite,
            _ => null,
        },
        isAsr);
}

public enum ServerConnectionState
{
    On,
    Wait,
    Off,
}

public enum ModelCollectionState
{
    Ready,
    None,
    Run,
    Stop,
    Cut,
}

public enum ImeRegistrationState
{
    None,
    Installed,
    Enabled,
}

public enum LlamaModelStatus
{
    Unloaded,
    Loading,
    Loaded,
    Sleeping,
    Downloading,
    Incomplete,
    Unknown,
}

public sealed record LlamaModelInfo(
    string Id,
    LlamaModelStatus Status,
    string ModelType = "",
    long DownloadedBytes = 0,
    long TotalBytes = 0)
{
    public double DownloadProgress =>
        TotalBytes > 0 ? Math.Clamp((double)DownloadedBytes / TotalBytes, 0.0, 1.0) : (Status == LlamaModelStatus.Loaded || Status == LlamaModelStatus.Unloaded ? 1.0 : 0.0);

    public bool IsVad => Id.Contains("vad", StringComparison.OrdinalIgnoreCase);

    public bool IsAsr
    {
        get
        {
            if (IsVad)
            {
                return false;
            }

            string type = ModelType.Trim().ToLowerInvariant();
            if (type is "audio_stt" or "stt" or "asr")
            {
                return true;
            }

            string lower = Id.ToLowerInvariant();
            return lower.Contains("-asr", StringComparison.Ordinal)
                || lower.Contains("whisper", StringComparison.Ordinal)
                || lower.Contains("parakeet", StringComparison.Ordinal)
                || lower.Contains("transcribe", StringComparison.Ordinal)
                || lower.Contains("sensevoice", StringComparison.Ordinal)
                || lower.Contains("voxtral", StringComparison.Ordinal);
        }
    }

    public bool IsChatLlm
    {
        get
        {
            if (IsAsr || IsVad)
            {
                return false;
            }

            string type = ModelType.Trim().ToLowerInvariant();
            return type is not ("decision" or "embedding" or "rerank" or "audio_tts" or "audio_stt" or "stt" or "asr" or "tts");
        }
    }
}

#endregion

#region PipelinePhase, VoiceBarState, AppStatus & OverviewBanners

public enum PipelinePhaseKind
{
    Idle,
    LoadingModels,
    Recording,
    Transcribing,
    Rewriting,
    SelectionPreview,
    Completed,
    Copied,
    AdminCopied,
    KeptRaw,
    Error,
}

public sealed record PipelinePhase(
    PipelinePhaseKind Kind,
    bool IsLocked = false,
    string Message = "",
    string? FinalText = null,
    string? FixSettingsPane = null)
{
    public bool IsBusy => Kind is PipelinePhaseKind.Recording or PipelinePhaseKind.Transcribing or PipelinePhaseKind.Rewriting;

    public static PipelinePhase Idle { get; } = new(PipelinePhaseKind.Idle);
    public static PipelinePhase Transcribing { get; } = new(PipelinePhaseKind.Transcribing);
    public static PipelinePhase Rewriting { get; } = new(PipelinePhaseKind.Rewriting);
    public static PipelinePhase SelectionPreview { get; } = new(PipelinePhaseKind.SelectionPreview);

    public static PipelinePhase LoadingModels(string message) => new(PipelinePhaseKind.LoadingModels, Message: message);
    public static PipelinePhase Recording(bool locked) => new(PipelinePhaseKind.Recording, IsLocked: locked);
    public static PipelinePhase Completed(string text) => new(PipelinePhaseKind.Completed, Message: text);
    public static PipelinePhase Copied(string message = "已复制，按 Ctrl+V 粘贴") => new(PipelinePhaseKind.Copied, Message: message);
    public static PipelinePhase AdminCopied(string message = "管理员窗口不能直接写入，已复制") => new(PipelinePhaseKind.AdminCopied, Message: message);
    public static PipelinePhase KeptRaw(string finalText) => new(PipelinePhaseKind.KeptRaw, Message: "已保留原话", FinalText: finalText);
    public static PipelinePhase Error(string message, string? fixSettingsPane = null) => new(PipelinePhaseKind.Error, Message: message, FixSettingsPane: fixSettingsPane);
}

/// <summary>
/// All VoiceBar presentation states specified in Section 7.2 of the Windows Visual &amp; Dictation specification.
/// </summary>
public enum VoiceBarStateKind
{
    Hidden,
    Recording,
    LockedRecording,
    WhisperRecording,
    TranslationRecording,
    FallbackDraftRecording,
    SelectionEditRecording,
    Processing,
    Done,
    Copied,
    AdminWindowCopied,
    KeptRaw,
    PreparingModels,
    ModelsDownloading,
    ErrorNoMicPermission,
    ErrorNoModels,
    ErrorDownloadIncomplete,
    ErrorServerUnreachable,
    SelectionEditPreview,
}

public sealed record VoiceBarState
{
    public required VoiceBarStateKind Kind { get; init; }
    public DictationMode Mode { get; init; } = DictationMode.Dictation;
    public bool IsLocked { get; init; }
    public bool IsWhisper { get; init; }
    public bool IsPolishingStage { get; init; }
    public bool ShowSlowProcessingLabel { get; init; }
    public bool ShowLockHint { get; init; }
    public bool ShowShiftLanguageTip { get; init; }
    public string DraftText { get; init; } = string.Empty;
    public string StatusText { get; init; } = string.Empty;
    public string? TargetLanguageBadge { get; init; }
    public string? ActionButtonText { get; init; }
    public string? ActionTargetSettingsPane { get; init; }
    public string? PolishedTextForCopy { get; init; }
    public int? DownloadPercent { get; init; }
    public string HotkeyDisplay { get; init; } = ShortcutBinding.RightFn.DisplayName;
    public HotkeyActivationMode ActivationMode { get; init; } = HotkeyActivationMode.HoldAndDoubleTapLock;
    public string SelectionEditInstructions { get; init; } = string.Empty;
    public string SelectionEditResult { get; init; } = string.Empty;
    public bool CanUndoSelectionEdit { get; init; }
    public int QueuedSentenceCount { get; init; }
    public TimeSpan? AutoDismissDuration { get; init; }
    public bool HoverPausesDismiss { get; init; }
    public IReadOnlyList<float> WaveformLevels { get; init; } = [];

    public static VoiceBarState Hidden { get; } = new() { Kind = VoiceBarStateKind.Hidden };

    /// <summary>
    /// Truncates live draft text to its trailing 44 visual units (CJK/non-ASCII = 2.0, ASCII = 1.1),
    /// prepending <c>…</c> when leading text is clipped, matching <c>VoiceBar.dc.html</c> <c>tail()</c>.
    /// </summary>
    public static string TruncateDraftTail(string? text, double maxUnits = 44.0)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        double units = 0.0;
        int index = text.Length;
        while (index > 0 && units < maxUnits)
        {
            index--;
            char ch = text[index];
            if (index > 0 && char.IsLowSurrogate(ch) && char.IsHighSurrogate(text[index - 1]))
            {
                index--;
                units += 2.0;
            }
            else
            {
                units += ch > 255 ? 2.0 : 1.1;
            }
        }

        return index > 0 ? "…" + text[index..] : text;
    }
}

/// <summary>
/// Strict 8-level priority application status shared across the NavigationView footer,
/// Tray Panel footer, and Tray icon tooltip.
/// </summary>
public enum AppStatusLevel
{
    NoMicPermission = 1,
    ServerOffline = 2,
    ServerConnecting = 3,
    ModelsDownloading = 4,
    ModelsDownloadIncomplete = 5,
    ModelsMissing = 6,
    ReadyLocal = 7,
    ReadyRemote = 8,
}

public enum AppStatusTone
{
    Ok,
    Warning,
    Accent,
    Neutral,
}

public sealed record AppStatusInfo(
    AppStatusLevel Level,
    AppStatusTone Tone,
    string Text,
    int? DownloadPercent = null)
{
    public string TrayTooltip => $"Voice More · {Text}";
}

/// <summary>
/// Strict 8-level priority Overview InfoBar banner kinds (at most one shown at a time).
/// </summary>
public enum OverviewBannerKind
{
    NeedMic = 1,
    NeedServer = 2,
    NeedModel = 3,
    NeedModelRun = 4,
    NeedModelPaused = 5,
    NeedModelCut = 6,
    NeedKey = 7,
    NeedIme = 8,
}

public enum BannerSeverity
{
    Warning,
    Informational,
    Success,
}

public sealed record OverviewBannerInfo(
    OverviewBannerKind Kind,
    BannerSeverity Severity,
    string Title,
    string Description,
    string PrimaryActionLabel,
    string? SecondaryActionLabel = null,
    bool IsDismissible = false,
    double? ProgressRatio = null,
    double? DownloadedGB = null,
    double? TotalGB = null,
    int? EstimatedMinutesRemaining = null);

#endregion

#region Supporting Platform & Transport Models

public sealed record AudioInputDevice(
    string Uid,
    string Name,
    bool IsDefault);

public sealed record AudioCaptureConfig(
    string DeviceUid = "",
    BackgroundAudioProcessingMode BackgroundAudioMode = BackgroundAudioProcessingMode.HybridAEC,
    bool WhisperMode = false);

public enum HotkeyAction
{
    StartRecording,
    LockRecording,
    StopAndCommit,
    CancelRecording,
}

public enum HotkeyEventKind
{
    StartRecording,
    SwitchMode,
    LockRecording,
    StopAndCommit,
    CancelRecording,
    EscapePressed,
}

public sealed record HotkeyEvent(
    HotkeyEventKind Kind,
    HotkeyMode Mode = HotkeyMode.Dictation,
    bool Locked = false);

public sealed record RawKeyInputEvent(
    int VirtualKey,
    ushort ScanCode,
    bool IsExtended,
    bool IsKeyDown,
    ModifierFlags ActiveModifiers,
    bool IsUnknownFnScanCode = false);

public sealed record RunningAppInfo(
    string BundleId,
    string AppName,
    string ExecutablePath = "");

public sealed record AudioArchiveSaveResult(
    string Filename,
    IReadOnlyList<string> EvictedFilenames);

public enum LlamaHealthState
{
    Ready,
    Loading,
    Offline,
}

public sealed record LlamaHealthResult(
    LlamaHealthState State,
    string? ServerVersion = null,
    DateOnly? ServerBuildDate = null,
    bool IsOutdatedServer = false,
    string? ErrorMessage = null);

public enum LlamaSseEventKind
{
    DownloadProgress,
    DownloadFinished,
    DownloadFailed,
    ModelStatus,
    Unknown,
}

public sealed record LlamaSseEvent(
    LlamaSseEventKind Kind,
    string ModelId,
    LlamaModelStatus? Status = null,
    long DownloadedBytes = 0,
    long TotalBytes = 0,
    string? ErrorMessage = null);

public sealed record LlamaTranscriptionResult(
    string Text,
    int ElapsedMs);

public sealed record LlamaChatCompletionResult(
    string Text,
    int ElapsedMs);

#endregion
