using System.Globalization;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Input;

public enum HotkeyValidationStatus
{
    Pending,
    Accepted,
    AcceptedNoOp,
    Rejected,
    Cancelled,
}

public sealed record HotkeyValidationResult(
    HotkeyValidationStatus Status,
    ShortcutBinding? Binding = null,
    string? DisplayName = null,
    string? ErrorMessage = null)
{
    public bool IsAccepted => Status is HotkeyValidationStatus.Accepted or HotkeyValidationStatus.AcceptedNoOp;
    public bool IsNoOp => Status == HotkeyValidationStatus.AcceptedNoOp;
    public bool IsRejected => Status == HotkeyValidationStatus.Rejected;
    public bool IsCancelled => Status == HotkeyValidationStatus.Cancelled;

    public static HotkeyValidationResult Pending { get; } = new(HotkeyValidationStatus.Pending);

    public static HotkeyValidationResult Cancelled { get; } = new(HotkeyValidationStatus.Cancelled);

    public static HotkeyValidationResult Accepted(ShortcutBinding binding) =>
        new(HotkeyValidationStatus.Accepted, binding, binding.DisplayName, null);

    public static HotkeyValidationResult AcceptedNoOp(ShortcutBinding binding) =>
        new(HotkeyValidationStatus.AcceptedNoOp, binding, binding.DisplayName, null);

    public static HotkeyValidationResult Rejected(string errorMessage, string? displayName = null) =>
        new(HotkeyValidationStatus.Rejected, null, displayName, errorMessage);
}

/// <summary>
/// Implements all 11 Windows hotkey recorder validation rules with exact specification
/// feedback strings (settings-onboarding-tray.md Section 3.3.3).
/// </summary>
public static class HotkeyRecorderValidator
{
    private static readonly HashSet<string> ReservedSystemShortcuts = new(StringComparer.Ordinal)
    {
        "Ctrl + C",
        "Ctrl + V",
        "Ctrl + X",
        "Ctrl + Z",
        "Ctrl + A",
        "Ctrl + S",
        "Win + L",
        "Win + D",
        "Alt + F4",
    };

    public static IReadOnlySet<string> ReservedShortcuts => ReservedSystemShortcuts;

    /// <summary>
    /// Validates a candidate <see cref="ShortcutBinding"/> against all 11 recorder rules.
    /// </summary>
    public static HotkeyValidationResult Validate(
        ShortcutBinding candidate,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding>? dictationBindings = null,
        IReadOnlyList<ShortcutBinding>? translationBindings = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        IReadOnlyList<ShortcutBinding> dictation = dictationBindings ?? [];
        IReadOnlyList<ShortcutBinding> translation = translationBindings ?? [];

        if (candidate.IsModifierOnly)
        {
            return ValidateModifierOnlyBinding(candidate, targetAction, dictation, translation);
        }

        return ValidateNonModifierBinding(candidate, targetAction, dictation, translation);
    }

    /// <summary>
    /// Validates a modifier-only chord released without pressing any non-modifier key.
    /// </summary>
    public static HotkeyValidationResult ValidateModifierChord(
        ModifierFlags pressedModifiers,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding>? dictationBindings = null,
        IReadOnlyList<ShortcutBinding>? translationBindings = null,
        ushort? learnedFnScanCode = null,
        bool isExtendedFnScanCode = false)
    {
        ModifierFlags relevant = pressedModifiers & ModifierFlags.RelevantMask;
        if (relevant == ModifierFlags.None)
        {
            return HotkeyValidationResult.Cancelled;
        }

        ShortcutBinding candidate = CreateCanonicalModifierBinding(relevant, learnedFnScanCode, isExtendedFnScanCode);
        return Validate(candidate, targetAction, dictationBindings, translationBindings);
    }

    /// <summary>
    /// Validates a non-modifier key press combined with currently held modifiers.
    /// </summary>
    public static HotkeyValidationResult ValidateKeyDown(
        int virtualKey,
        ModifierFlags activeModifiers,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding>? dictationBindings = null,
        IReadOnlyList<ShortcutBinding>? translationBindings = null,
        ushort? learnedFnScanCode = null,
        bool isExtendedFnScanCode = false)
    {
        if (virtualKey == ShortcutBinding.VkEscape && (activeModifiers & ModifierFlags.RelevantMask) == ModifierFlags.None)
        {
            return HotkeyValidationResult.Cancelled;
        }

        if (ShortcutBinding.IsModifierVirtualKey(virtualKey))
        {
            ModifierFlags modFlag = ShortcutBinding.ModifierFlagForVirtualKey(virtualKey);
            if (modFlag != ModifierFlags.None)
            {
                return ValidateModifierChord(
                    activeModifiers | modFlag,
                    targetAction,
                    dictationBindings,
                    translationBindings,
                    learnedFnScanCode,
                    isExtendedFnScanCode);
            }
        }

        ShortcutBinding candidate = CreateCanonicalNonModifierBinding(
            virtualKey,
            activeModifiers,
            learnedFnScanCode,
            isExtendedFnScanCode);

        return Validate(candidate, targetAction, dictationBindings, translationBindings);
    }

    /// <summary>
    /// Rule 11: Accepts an unknown vendor hardware Fn scancode (from Raw Input / LL hook) as "右 Fn".
    /// </summary>
    public static HotkeyValidationResult ValidateUnknownFnScanCode(
        ushort scanCode,
        bool isExtended,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding>? dictationBindings = null,
        IReadOnlyList<ShortcutBinding>? translationBindings = null)
    {
        ShortcutBinding fnBinding = ShortcutBinding.RightFn.WithLearnedScanCode(scanCode, isExtended);
        return Validate(fnBinding, targetAction, dictationBindings, translationBindings);
    }

    /// <summary>
    /// Parses a human-readable shortcut specification (such as "右 Alt", "Ctrl", "Shift + A",
    /// "Win + Shift + F23", "Ctrl + C", "右 Fn") and validates it against all 11 rules.
    /// </summary>
    public static HotkeyValidationResult ValidateDisplayInput(
        string displayInput,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding>? dictationBindings = null,
        IReadOnlyList<ShortcutBinding>? translationBindings = null)
    {
        if (!TryParseDisplayInput(displayInput, out ShortcutBinding? parsed) || parsed is null)
        {
            return HotkeyValidationResult.Rejected("单独一个键会影响打字，加上 Ctrl 或 Alt", displayInput);
        }

        return Validate(parsed, targetAction, dictationBindings, translationBindings);
    }

    /// <summary>
    /// Parses a shortcut display string into a canonical <see cref="ShortcutBinding"/>.
    /// </summary>
    public static bool TryParseDisplayInput(string? displayInput, out ShortcutBinding? binding)
    {
        binding = null;
        if (string.IsNullOrWhiteSpace(displayInput))
        {
            return false;
        }

        string trimmed = displayInput.Trim();
        if (string.Equals(trimmed, "Copilot 键", StringComparison.Ordinal))
        {
            binding = ShortcutBinding.Copilot;
            return true;
        }

        string[] rawParts = trimmed.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (rawParts.Length == 0)
        {
            return false;
        }

        ModifierFlags modifiers = ModifierFlags.None;
        int? nonModifierVk = null;

        foreach (string part in rawParts)
        {
            if (TryParseModifierToken(part, out ModifierFlags modFlag))
            {
                modifiers |= modFlag;
                continue;
            }

            if (nonModifierVk.HasValue || !TryParseNonModifierToken(part, out int vk))
            {
                return false;
            }

            nonModifierVk = vk;
        }

        if (nonModifierVk.HasValue)
        {
            binding = CreateCanonicalNonModifierBinding(nonModifierVk.Value, modifiers);
            return true;
        }

        if (modifiers == ModifierFlags.None)
        {
            return false;
        }

        binding = CreateCanonicalModifierBinding(modifiers);
        return true;
    }

    private static HotkeyValidationResult ValidateModifierOnlyBinding(
        ShortcutBinding candidate,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding> dictation,
        IReadOnlyList<ShortcutBinding> translation)
    {
        ModifierFlags relevant = candidate.Modifiers & ModifierFlags.RelevantMask;
        if (relevant == ModifierFlags.None)
        {
            return HotkeyValidationResult.Rejected("单独一个键会影响打字，加上 Ctrl 或 Alt");
        }

        ShortcutBinding canonical = CreateCanonicalModifierBinding(
            relevant,
            candidate.ScanCode,
            candidate.IsExtendedScanCode);

        // Rule 3: Single left-side modifier -> Reject with exact Chinese feedback.
        if (canonical.IsSingleModifier && (canonical.Modifiers & ModifierFlags.RightSideMask) == 0)
        {
            string modName = GetLeftModifierDisplayName(canonical.Modifiers);
            return HotkeyValidationResult.Rejected($"左侧的 {modName} 平时要用，换成右侧的", modName);
        }

        // Rules 1 & 2 (single right modifier or multi-modifier chord) -> proceed to reserved/conflict/duplicate checks.
        return ValidateAgainstReservedAndAssignments(canonical, targetAction, dictation, translation);
    }

    private static HotkeyValidationResult ValidateNonModifierBinding(
        ShortcutBinding candidate,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding> dictation,
        IReadOnlyList<ShortcutBinding> translation)
    {
        if (candidate.VirtualKey == 0)
        {
            return HotkeyValidationResult.Rejected("单独一个键会影响打字，加上 Ctrl 或 Alt");
        }

        // Rule 7: Copilot key (Win + Shift + F23) -> canonicalize as "Copilot 键".
        if (candidate.IsCopilotKey)
        {
            ShortcutBinding copilot = ShortcutBinding.Copilot;
            return ValidateAgainstReservedAndAssignments(copilot, targetAction, dictation, translation);
        }

        ModifierFlags relevant = candidate.Modifiers & ModifierFlags.RelevantMask;
        bool isFunctionKey = ShortcutBinding.IsFunctionKey(candidate.VirtualKey);
        bool hasPrimaryModifier = (relevant & (ModifierFlags.AnyCtrl | ModifierFlags.AnyAlt | ModifierFlags.AnyWin | ModifierFlags.RightFn)) != 0;

        // Rules 4, 5, 6:
        // - Bare letter/digit/space/punct or Shift+bare without Ctrl/Alt/Win/RightFn -> Reject.
        // - F1-F24 (bare or with modifiers) -> Accept (subject to reserved/conflict checks).
        // - Ctrl/Alt/Win + key -> Accept (subject to reserved/conflict checks).
        if (!isFunctionKey && !hasPrimaryModifier)
        {
            return HotkeyValidationResult.Rejected(
                "单独一个键会影响打字，加上 Ctrl 或 Alt",
                candidate.DisplayName);
        }

        ShortcutBinding canonical = CreateCanonicalNonModifierBinding(
            candidate.VirtualKey,
            relevant,
            candidate.ScanCode,
            candidate.IsExtendedScanCode);

        return ValidateAgainstReservedAndAssignments(canonical, targetAction, dictation, translation);
    }

    private static HotkeyValidationResult ValidateAgainstReservedAndAssignments(
        ShortcutBinding canonical,
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding> dictation,
        IReadOnlyList<ShortcutBinding> translation)
    {
        string combo = canonical.DisplayName;

        // Rule 8: Reserved system shortcuts.
        if (ReservedSystemShortcuts.Contains(combo))
        {
            return HotkeyValidationResult.Rejected($"{combo} 是系统常用的快捷键，换一个", combo);
        }

        IReadOnlyList<ShortcutBinding> sameActionBindings = targetAction == HotkeyMode.Dictation ? dictation : translation;
        IReadOnlyList<ShortcutBinding> otherActionBindings = targetAction == HotkeyMode.Dictation ? translation : dictation;
        string otherActionLabel = targetAction == HotkeyMode.Dictation ? "翻译" : "听写";

        // Rule 9: Already assigned to the opposite action.
        if (otherActionBindings.Any(existing => existing.IsEquivalentTo(canonical)))
        {
            return HotkeyValidationResult.Rejected($"{combo} 已经用于{otherActionLabel}", combo);
        }

        // Rule 10: Duplicate in the same action -> accept as no-op.
        if (sameActionBindings.Any(existing => existing.IsEquivalentTo(canonical)))
        {
            return HotkeyValidationResult.AcceptedNoOp(canonical);
        }

        return HotkeyValidationResult.Accepted(canonical);
    }

    internal static ShortcutBinding CreateCanonicalModifierBinding(
        ModifierFlags rawModifiers,
        ushort? learnedFnScanCode = null,
        bool isExtendedFnScanCode = false)
    {
        ModifierFlags relevant = rawModifiers & ModifierFlags.RelevantMask;

        // Preserve right-side specificity; collapse left/generic modifiers to canonical generic flags
        // for chords (e.g., RightAlt + LeftShift -> RightAlt | Shift -> "右 Alt + Shift"),
        // while keeping single left modifiers clearly identifiable.
        ModifierFlags normalized = relevant & ModifierFlags.RightSideMask;
        bool hasNonRightWin = (relevant & (ModifierFlags.Win | ModifierFlags.LeftWin)) != 0;
        bool hasNonRightCtrl = (relevant & (ModifierFlags.Ctrl | ModifierFlags.LeftCtrl)) != 0;
        bool hasNonRightAlt = (relevant & (ModifierFlags.Alt | ModifierFlags.LeftAlt)) != 0;
        bool hasNonRightShift = (relevant & (ModifierFlags.Shift | ModifierFlags.LeftShift)) != 0;

        if (hasNonRightWin) normalized |= ModifierFlags.Win;
        if (hasNonRightCtrl) normalized |= ModifierFlags.Ctrl;
        if (hasNonRightAlt) normalized |= ModifierFlags.Alt;
        if (hasNonRightShift) normalized |= ModifierFlags.Shift;

        int vk = ResolveSingleModifierVirtualKey(normalized);
        bool usesRightFn = (normalized & ModifierFlags.RightFn) != 0;

        return new ShortcutBinding
        {
            Id = Guid.NewGuid(),
            VirtualKey = vk,
            Modifiers = normalized,
            IsModifierOnly = true,
            ScanCode = usesRightFn ? learnedFnScanCode : null,
            IsExtendedScanCode = usesRightFn && learnedFnScanCode.HasValue && isExtendedFnScanCode,
        };
    }

    internal static ShortcutBinding CreateCanonicalNonModifierBinding(
        int virtualKey,
        ModifierFlags rawModifiers,
        ushort? learnedFnScanCode = null,
        bool isExtendedFnScanCode = false)
    {
        ModifierFlags relevant = rawModifiers & ModifierFlags.RelevantMask;
        ModifierFlags normalized = ModifierFlags.None;
        if ((relevant & ModifierFlags.RightFn) != 0) normalized |= ModifierFlags.RightFn;
        if ((relevant & ModifierFlags.AnyWin) != 0) normalized |= ModifierFlags.Win;
        if ((relevant & ModifierFlags.AnyCtrl) != 0) normalized |= ModifierFlags.Ctrl;
        if ((relevant & ModifierFlags.AnyAlt) != 0) normalized |= ModifierFlags.Alt;
        if ((relevant & ModifierFlags.AnyShift) != 0) normalized |= ModifierFlags.Shift;

        bool usesRightFn = (normalized & ModifierFlags.RightFn) != 0;
        ShortcutBinding candidate = new()
        {
            Id = Guid.NewGuid(),
            VirtualKey = virtualKey,
            Modifiers = normalized,
            IsModifierOnly = false,
            ScanCode = usesRightFn ? learnedFnScanCode : null,
            IsExtendedScanCode = usesRightFn && learnedFnScanCode.HasValue && isExtendedFnScanCode,
        };

        return candidate.IsCopilotKey ? ShortcutBinding.Copilot : candidate;
    }

    private static int ResolveSingleModifierVirtualKey(ModifierFlags normalized) => normalized switch
    {
        ModifierFlags.RightAlt => ShortcutBinding.VkRMenu,
        ModifierFlags.RightCtrl => ShortcutBinding.VkRControl,
        ModifierFlags.RightShift => ShortcutBinding.VkRShift,
        ModifierFlags.RightWin => ShortcutBinding.VkRWin,
        ModifierFlags.RightFn => 0,
        ModifierFlags.Alt or ModifierFlags.LeftAlt => ShortcutBinding.VkLMenu,
        ModifierFlags.Ctrl or ModifierFlags.LeftCtrl => ShortcutBinding.VkLControl,
        ModifierFlags.Shift or ModifierFlags.LeftShift => ShortcutBinding.VkLShift,
        ModifierFlags.Win or ModifierFlags.LeftWin => ShortcutBinding.VkLWin,
        _ => 0,
    };

    private static string GetLeftModifierDisplayName(ModifierFlags flags)
    {
        if ((flags & (ModifierFlags.Ctrl | ModifierFlags.LeftCtrl)) != 0) return "Ctrl";
        if ((flags & (ModifierFlags.Alt | ModifierFlags.LeftAlt)) != 0) return "Alt";
        if ((flags & (ModifierFlags.Shift | ModifierFlags.LeftShift)) != 0) return "Shift";
        if ((flags & (ModifierFlags.Win | ModifierFlags.LeftWin)) != 0) return "Win";
        return "Ctrl";
    }

    private static bool TryParseModifierToken(string token, out ModifierFlags flag)
    {
        switch (token)
        {
            case "右 Fn":
            case "RightFn":
                flag = ModifierFlags.RightFn;
                return true;
            case "右 Alt":
            case "RightAlt":
                flag = ModifierFlags.RightAlt;
                return true;
            case "右 Ctrl":
            case "RightCtrl":
                flag = ModifierFlags.RightCtrl;
                return true;
            case "右 Shift":
            case "RightShift":
                flag = ModifierFlags.RightShift;
                return true;
            case "右 Win":
            case "RightWin":
                flag = ModifierFlags.RightWin;
                return true;
            case "Ctrl":
            case "LeftCtrl":
                flag = ModifierFlags.LeftCtrl;
                return true;
            case "Alt":
            case "LeftAlt":
                flag = ModifierFlags.LeftAlt;
                return true;
            case "Shift":
            case "LeftShift":
                flag = ModifierFlags.LeftShift;
                return true;
            case "Win":
            case "LeftWin":
                flag = ModifierFlags.LeftWin;
                return true;
            default:
                flag = ModifierFlags.None;
                return false;
        }
    }

    private static bool TryParseNonModifierToken(string token, out int vk)
    {
        if (token.Length == 1)
        {
            char ch = char.ToUpperInvariant(token[0]);
            if (ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                vk = ch;
                return true;
            }

            vk = ch switch
            {
                ';' => ShortcutBinding.VkOem1,
                '=' => ShortcutBinding.VkOemPlus,
                ',' => ShortcutBinding.VkOemComma,
                '-' => ShortcutBinding.VkOemMinus,
                '.' => ShortcutBinding.VkOemPeriod,
                '/' => ShortcutBinding.VkOem2,
                '`' => ShortcutBinding.VkOem3,
                '[' => ShortcutBinding.VkOem4,
                '\\' => ShortcutBinding.VkOem5,
                ']' => ShortcutBinding.VkOem6,
                '\'' => ShortcutBinding.VkOem7,
                '←' => ShortcutBinding.VkLeft,
                '→' => ShortcutBinding.VkRight,
                '↑' => ShortcutBinding.VkUp,
                '↓' => ShortcutBinding.VkDown,
                _ => 0,
            };
            return vk != 0;
        }

        if ((token[0] == 'F' || token[0] == 'f')
            && int.TryParse(token.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fNum)
            && fNum is >= 1 and <= 24)
        {
            vk = ShortcutBinding.VkF1 + (fNum - 1);
            return true;
        }

        vk = token.ToUpperInvariant() switch
        {
            "空格" or "SPACE" => ShortcutBinding.VkSpace,
            "ENTER" or "RETURN" => ShortcutBinding.VkReturn,
            "TAB" => ShortcutBinding.VkTab,
            "BACKSPACE" => ShortcutBinding.VkBack,
            "DELETE" => ShortcutBinding.VkDelete,
            "INSERT" => ShortcutBinding.VkInsert,
            "ESC" or "ESCAPE" => ShortcutBinding.VkEscape,
            "HOME" => ShortcutBinding.VkHome,
            "END" => ShortcutBinding.VkEnd,
            "PAGEUP" => ShortcutBinding.VkPrior,
            "PAGEDOWN" => ShortcutBinding.VkNext,
            "CAPSLOCK" => ShortcutBinding.VkCapital,
            _ => 0,
        };
        return vk != 0;
    }
}

/// <summary>
/// Stateful hotkey recording session for Settings › Shortcuts &amp; Translation.
/// Tracks modifier-only chords across keyDown/keyUp, unknown vendor Fn scancodes,
/// Escape/focus-blur cancellation, and remains listening on rejection with inline error feedback.
/// </summary>
public sealed class HotkeyRecorderSession
{
    private ModifierFlags _pendingModifiers = ModifierFlags.None;
    private ushort? _pendingFnScanCode;
    private bool _pendingFnIsExtended;

    public bool IsListening { get; private set; }
    public HotkeyMode? TargetAction { get; private set; }
    public string? LastErrorMessage { get; private set; }

    public string StatusNote =>
        !string.IsNullOrEmpty(LastErrorMessage)
            ? LastErrorMessage
            : (IsListening ? "按 Esc 取消" : string.Empty);

    public void BeginListening(HotkeyMode targetAction)
    {
        IsListening = true;
        TargetAction = targetAction;
        LastErrorMessage = null;
        ClearPendingModifiers();
    }

    public void Cancel()
    {
        IsListening = false;
        TargetAction = null;
        LastErrorMessage = null;
        ClearPendingModifiers();
    }

    public HotkeyValidationResult HandleRawKey(
        RawKeyInputEvent keyEvent,
        IReadOnlyList<ShortcutBinding>? dictationBindings = null,
        IReadOnlyList<ShortcutBinding>? translationBindings = null)
    {
        ArgumentNullException.ThrowIfNull(keyEvent);

        if (!IsListening || TargetAction is null)
        {
            return HotkeyValidationResult.Pending;
        }

        HotkeyMode targetAction = TargetAction.Value;

        if (keyEvent.IsKeyDown)
        {
            if (keyEvent.VirtualKey == ShortcutBinding.VkEscape && !keyEvent.IsUnknownFnScanCode)
            {
                Cancel();
                return HotkeyValidationResult.Cancelled;
            }

            if (keyEvent.IsUnknownFnScanCode)
            {
                _pendingModifiers |= ModifierFlags.RightFn | (keyEvent.ActiveModifiers & ModifierFlags.RelevantMask);
                _pendingFnScanCode = keyEvent.ScanCode;
                _pendingFnIsExtended = keyEvent.IsExtended;
                return HotkeyValidationResult.Pending;
            }

            if (ShortcutBinding.IsModifierVirtualKey(keyEvent.VirtualKey))
            {
                ModifierFlags flag = ShortcutBinding.ModifierFlagForVirtualKey(keyEvent.VirtualKey);
                if (flag != ModifierFlags.None)
                {
                    _pendingModifiers |= flag | (keyEvent.ActiveModifiers & ModifierFlags.RelevantMask);
                    return HotkeyValidationResult.Pending;
                }
            }

            // Non-modifier key pressed: commit immediately against active + pending modifiers.
            ModifierFlags effectiveModifiers = (keyEvent.ActiveModifiers & ModifierFlags.RelevantMask);
            if ((_pendingModifiers & ModifierFlags.RightFn) != 0)
            {
                effectiveModifiers |= ModifierFlags.RightFn;
            }

            ushort? fnScan = _pendingFnScanCode;
            bool fnExt = _pendingFnIsExtended;
            ClearPendingModifiers();

            HotkeyValidationResult result = HotkeyRecorderValidator.ValidateKeyDown(
                keyEvent.VirtualKey,
                effectiveModifiers,
                targetAction,
                dictationBindings,
                translationBindings,
                fnScan,
                fnExt);

            ApplyResultToSessionState(result);
            return result;
        }

        // Key-up: if we accumulated modifier-only keys, commit the chord on first modifier release.
        if (_pendingModifiers == ModifierFlags.None)
        {
            return HotkeyValidationResult.Pending;
        }

        bool isRelevantModifierUp = keyEvent.IsUnknownFnScanCode
            || ShortcutBinding.ModifierFlagForVirtualKey(keyEvent.VirtualKey) != ModifierFlags.None;
        if (!isRelevantModifierUp)
        {
            return HotkeyValidationResult.Pending;
        }

        ModifierFlags chord = _pendingModifiers;
        ushort? learnedScan = _pendingFnScanCode;
        bool learnedExt = _pendingFnIsExtended;
        ClearPendingModifiers();

        HotkeyValidationResult chordResult = HotkeyRecorderValidator.ValidateModifierChord(
            chord,
            targetAction,
            dictationBindings,
            translationBindings,
            learnedScan,
            learnedExt);

        ApplyResultToSessionState(chordResult);
        return chordResult;
    }

    private void ApplyResultToSessionState(HotkeyValidationResult result)
    {
        if (result.IsAccepted || result.IsCancelled)
        {
            IsListening = false;
            TargetAction = null;
            LastErrorMessage = null;
        }
        else if (result.IsRejected)
        {
            // Spec §3.3.3: On rejection, recorder stays in listening mode and shows inline warning.
            LastErrorMessage = result.ErrorMessage;
        }
    }

    private void ClearPendingModifiers()
    {
        _pendingModifiers = ModifierFlags.None;
        _pendingFnScanCode = null;
        _pendingFnIsExtended = false;
    }
}
