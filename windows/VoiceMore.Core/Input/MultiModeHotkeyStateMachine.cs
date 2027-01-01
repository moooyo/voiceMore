using VoiceMore.Core.Models;

namespace VoiceMore.Core.Input;

/// <summary>
/// Legacy single-key push-to-talk + double-tap lock state machine preserved for
/// cross-platform unit test parity with macOS <c>HotkeyStateMachine</c>.
/// </summary>
public sealed class HotkeyStateMachine
{
    public enum PhaseKind
    {
        Idle,
        Holding,
        Locked,
    }

    public readonly record struct StatePhase(PhaseKind Kind, double StartedAt = 0.0, bool SawOtherKey = false)
    {
        public static StatePhase Idle { get; } = new(PhaseKind.Idle);
        public static StatePhase Locked { get; } = new(PhaseKind.Locked);
        public static StatePhase Holding(double startedAt, bool sawOtherKey) => new(PhaseKind.Holding, startedAt, sawOtherKey);
    }

    private double? _lastQuickTapReleaseAt;

    public double DoubleTapWindow { get; }
    public double QuickTapMaxDuration { get; }
    public int EscapeKeyCode { get; }
    public StatePhase Phase { get; private set; } = StatePhase.Idle;

    public HotkeyStateMachine(
        double doubleTapWindow = 0.35,
        double quickTapMaxDuration = 0.28,
        int escapeKeyCode = ShortcutBinding.VkEscape)
    {
        DoubleTapWindow = doubleTapWindow;
        QuickTapMaxDuration = quickTapMaxDuration;
        EscapeKeyCode = escapeKeyCode;
    }

    public HotkeyAction? HandleTriggerDown(double now)
    {
        switch (Phase.Kind)
        {
            case PhaseKind.Idle:
                if (_lastQuickTapReleaseAt.HasValue && (now - _lastQuickTapReleaseAt.Value) <= DoubleTapWindow)
                {
                    _lastQuickTapReleaseAt = null;
                    Phase = StatePhase.Locked;
                    return HotkeyAction.LockRecording;
                }

                Phase = StatePhase.Holding(now, sawOtherKey: false);
                return HotkeyAction.StartRecording;

            case PhaseKind.Holding:
                return null;

            case PhaseKind.Locked:
                Phase = StatePhase.Idle;
                _lastQuickTapReleaseAt = null;
                return HotkeyAction.StopAndCommit;

            default:
                return null;
        }
    }

    public HotkeyAction? HandleTriggerUp(double now)
    {
        if (Phase.Kind != PhaseKind.Holding)
        {
            return null;
        }

        double startedAt = Phase.StartedAt;
        bool sawOtherKey = Phase.SawOtherKey;
        Phase = StatePhase.Idle;

        if (sawOtherKey)
        {
            _lastQuickTapReleaseAt = null;
            return HotkeyAction.CancelRecording;
        }

        double duration = now - startedAt;
        if (duration < QuickTapMaxDuration)
        {
            _lastQuickTapReleaseAt = now;
            return HotkeyAction.CancelRecording;
        }

        _lastQuickTapReleaseAt = null;
        return HotkeyAction.StopAndCommit;
    }

    public HotkeyAction? HandleOtherKeyDown(int keyCode)
    {
        if (keyCode == EscapeKeyCode)
        {
            if (Phase.Kind is PhaseKind.Holding or PhaseKind.Locked)
            {
                Phase = StatePhase.Idle;
                _lastQuickTapReleaseAt = null;
                return HotkeyAction.CancelRecording;
            }

            return null;
        }

        if (Phase.Kind == PhaseKind.Holding && !Phase.SawOtherKey)
        {
            Phase = StatePhase.Holding(Phase.StartedAt, sawOtherKey: true);
            return HotkeyAction.CancelRecording;
        }

        return null;
    }

    public void Reset()
    {
        Phase = StatePhase.Idle;
        _lastQuickTapReleaseAt = null;
    }
}

public enum HotkeyDispatchActionKind
{
    None,
    StartRecording,
    SwitchMode,
    LockRecording,
    StopAndCommit,
    CancelRecording,
    EscapePressed,
    CycleTranslationLanguage,
    ConfirmSelectionEdit,
}

public sealed record HotkeyDispatchAction(
    HotkeyDispatchActionKind Kind,
    HotkeyMode Mode = HotkeyMode.Dictation,
    bool Locked = false,
    bool ShouldConsume = false)
{
    public static HotkeyDispatchAction None { get; } = new(HotkeyDispatchActionKind.None);

    public HotkeyEvent? ToHotkeyEvent() => Kind switch
    {
        HotkeyDispatchActionKind.StartRecording => new HotkeyEvent(HotkeyEventKind.StartRecording, Mode, Locked),
        HotkeyDispatchActionKind.SwitchMode => new HotkeyEvent(HotkeyEventKind.SwitchMode, Mode, Locked),
        HotkeyDispatchActionKind.LockRecording => new HotkeyEvent(HotkeyEventKind.LockRecording, Mode, Locked: true),
        HotkeyDispatchActionKind.StopAndCommit => new HotkeyEvent(HotkeyEventKind.StopAndCommit, Mode, Locked: false),
        HotkeyDispatchActionKind.CancelRecording => new HotkeyEvent(HotkeyEventKind.CancelRecording, Mode, Locked: false),
        HotkeyDispatchActionKind.EscapePressed => new HotkeyEvent(HotkeyEventKind.EscapePressed),
        _ => null,
    };
}

public enum IdleEscapeAction
{
    Ignore,
    CancelSelectionPreview,
    CommitExistingDraft,
    CancelPendingCommit,
}

public enum AuxiliaryKeyAction
{
    PassThrough,
    CancelRecording,
    CancelProcessing,
    CancelSelectionPreview,
    ConfirmSelectionEdit,
    CycleTranslationLanguage,
}

public readonly record struct AuxiliaryKeyRoutingResult(AuxiliaryKeyAction Action, bool ShouldConsume);

/// <summary>
/// Multi-mode global shortcut state machine ported from macOS <c>MultiModeHotkeyStateMachine</c>
/// with Windows handoff additions:
/// <list type="bullet">
/// <item>0.25 s post-stop debounce in <see cref="HotkeyActivationMode.SingleTapToggle"/> mode</item>
/// <item>Standalone Shift detection during Translation recording to emit <see cref="HotkeyDispatchActionKind.CycleTranslationLanguage"/> (never firing on the initial chord Shift)</item>
/// <item>Esc routing in recording / processing / selectionPreview states and Enter routing in selectionPreview</item>
/// </list>
/// </summary>
public sealed class MultiModeHotkeyStateMachine
{
    public const double DefaultDoubleTapWindowSeconds = 0.35;
    public const double DefaultQuickTapMaxDurationSeconds = 0.28;
    public const double DefaultChordUpgradeWindowSeconds = 0.45;
    public const double DefaultTapToggleStopDebounceSeconds = 0.25;

    public enum PhaseKind
    {
        Idle,
        Holding,
        Locked,
    }

    public sealed record StatePhase(
        PhaseKind Kind,
        HotkeyMode Mode = HotkeyMode.Dictation,
        ShortcutBinding? Binding = null,
        double StartedAt = 0.0,
        bool SawOtherKey = false)
    {
        public static StatePhase Idle { get; } = new(PhaseKind.Idle);

        public static StatePhase Holding(HotkeyMode mode, ShortcutBinding binding, double startedAt, bool sawOtherKey) =>
            new(PhaseKind.Holding, mode, binding, startedAt, sawOtherKey);

        public static StatePhase Locked(HotkeyMode mode) =>
            new(PhaseKind.Locked, mode);
    }

    private readonly record struct QuickTapRecord(HotkeyMode Mode, ShortcutBinding Binding, double ReleasedAt);
    private readonly record struct ToggleUpgradeCandidate(HotkeyMode Mode, ShortcutBinding Binding, double StartedAt);

    private QuickTapRecord? _lastQuickTap;
    private ToggleUpgradeCandidate? _toggleUpgradeCandidate;
    private bool _awaitingModifiersClear;
    private double? _lastTapToggleStopAt;
    private bool _suppressInitialTranslationShift;
    private bool _standaloneShiftPending;

    public HotkeyActivationMode ActivationMode { get; set; }
    public IReadOnlyList<ShortcutBinding> DictationShortcuts { get; set; }
    public IReadOnlyList<ShortcutBinding> TranslationShortcuts { get; set; }

    public double DoubleTapWindow { get; }
    public double QuickTapMaxDuration { get; }
    public double ChordUpgradeWindow { get; }
    public double TapToggleStopDebounce { get; }
    public int EscapeKeyCode { get; }

    /// <summary>
    /// Enables standalone Shift cycling during Translation recording (set to <c>targetLanguages.Count &gt; 1</c>).
    /// </summary>
    public bool CanCycleTranslationLanguage { get; set; } = true;

    public StatePhase Phase { get; private set; } = StatePhase.Idle;

    public bool IsRecordingTranslation =>
        Phase.Kind is PhaseKind.Holding or PhaseKind.Locked && Phase.Mode == HotkeyMode.Translation;

    public bool ShouldInterceptStandaloneShift =>
        IsRecordingTranslation && CanCycleTranslationLanguage && !_suppressInitialTranslationShift;

    public MultiModeHotkeyStateMachine(
        HotkeyActivationMode activationMode = HotkeyActivationMode.HoldAndDoubleTapLock,
        IReadOnlyList<ShortcutBinding>? dictationShortcuts = null,
        IReadOnlyList<ShortcutBinding>? translationShortcuts = null,
        double doubleTapWindow = DefaultDoubleTapWindowSeconds,
        double quickTapMaxDuration = DefaultQuickTapMaxDurationSeconds,
        double chordUpgradeWindow = DefaultChordUpgradeWindowSeconds,
        double tapToggleStopDebounce = DefaultTapToggleStopDebounceSeconds,
        int escapeKeyCode = ShortcutBinding.VkEscape)
    {
        ActivationMode = activationMode;
        DictationShortcuts = dictationShortcuts ?? [ShortcutBinding.RightFn];
        TranslationShortcuts = translationShortcuts ?? [ShortcutBinding.RightFnShift];
        DoubleTapWindow = doubleTapWindow;
        QuickTapMaxDuration = quickTapMaxDuration;
        ChordUpgradeWindow = chordUpgradeWindow;
        TapToggleStopDebounce = tapToggleStopDebounce;
        EscapeKeyCode = escapeKeyCode;
    }

    public void Reset()
    {
        Phase = StatePhase.Idle;
        _lastQuickTap = null;
        _toggleUpgradeCandidate = null;
        _awaitingModifiersClear = false;
        _lastTapToggleStopAt = null;
        _suppressInitialTranslationShift = false;
        _standaloneShiftPending = false;
    }

    /// <summary>Synchronizes state machine back to idle when recording ends externally.</summary>
    public void ForceIdle()
    {
        Phase = StatePhase.Idle;
        _lastQuickTap = null;
        _toggleUpgradeCandidate = null;
        _awaitingModifiersClear = false;
        _lastTapToggleStopAt = null;
        _suppressInitialTranslationShift = false;
        _standaloneShiftPending = false;
    }

    /// <summary>
    /// Synchronizes state machine into locked recording when started from UI (e.g. Selection Edit follow-up).
    /// </summary>
    public void ForceLocked(HotkeyMode mode)
    {
        Phase = StatePhase.Locked(mode);
        _lastQuickTap = null;
        _toggleUpgradeCandidate = null;
        _awaitingModifiersClear = false;
        _lastTapToggleStopAt = null;
        _suppressInitialTranslationShift = false;
        _standaloneShiftPending = false;
    }

    /// <summary>
    /// Processes a modifier change event and returns the canonical <see cref="HotkeyEvent"/> (macOS parity API).
    /// </summary>
    public HotkeyEvent? HandleFlagsChanged(
        int keyCode,
        ModifierFlags flags,
        double now,
        bool isUnknownFnScanCode = false,
        ushort scanCode = 0,
        bool isExtended = false)
    {
        HotkeyDispatchAction action = ProcessFlagsChanged(keyCode, flags, now, isUnknownFnScanCode, scanCode, isExtended);
        return action.ToHotkeyEvent();
    }

    /// <summary>
    /// Processes a modifier change event and returns a rich Windows <see cref="HotkeyDispatchAction"/>,
    /// including <see cref="HotkeyDispatchActionKind.CycleTranslationLanguage"/> for standalone Shift presses.
    /// </summary>
    public HotkeyDispatchAction ProcessFlagsChanged(
        int keyCode,
        ModifierFlags flags,
        double now,
        bool isUnknownFnScanCode = false,
        ushort scanCode = 0,
        bool isExtended = false)
    {
        ModifierFlags normalized = flags & ModifierFlags.RelevantMask;
        bool shiftIsDown = (normalized & ModifierFlags.AnyShift) != 0;

        if (!shiftIsDown)
        {
            _suppressInitialTranslationShift = false;
        }

        if (_awaitingModifiersClear)
        {
            if (normalized == ModifierFlags.None)
            {
                _awaitingModifiersClear = false;
            }

            _standaloneShiftPending = false;
            return HotkeyDispatchAction.None;
        }

        switch (Phase.Kind)
        {
            case PhaseKind.Idle:
            {
                _standaloneShiftPending = false;
                if (!TryMatchModifierShortcut(keyCode, normalized, isUnknownFnScanCode, scanCode, isExtended, out HotkeyMode mode, out ShortcutBinding binding))
                {
                    return HotkeyDispatchAction.None;
                }

                if (ActivationMode == HotkeyActivationMode.SingleTapToggle)
                {
                    if (IsWithinTapToggleStopDebounce(now))
                    {
                        _awaitingModifiersClear = normalized != ModifierFlags.None;
                        return HotkeyDispatchAction.None;
                    }

                    Phase = StatePhase.Locked(mode);
                    _lastQuickTap = null;
                    _suppressInitialTranslationShift = mode == HotkeyMode.Translation && (shiftIsDown || binding.HasShiftModifier);
                    if (binding.IsSingleModifier)
                    {
                        // Keep upgrade window open while initial single modifier stays held so
                        // Fn -> Fn+Shift (Translation), Fn+T, and Fn+Delete all work in toggle mode.
                        _toggleUpgradeCandidate = new ToggleUpgradeCandidate(mode, binding, now);
                        _awaitingModifiersClear = false;
                    }
                    else
                    {
                        _toggleUpgradeCandidate = null;
                        _awaitingModifiersClear = true;
                    }

                    return new HotkeyDispatchAction(HotkeyDispatchActionKind.StartRecording, mode, Locked: true);
                }

                if (binding.IsSingleModifier
                    && _lastQuickTap is { } prev
                    && prev.Mode == mode
                    && prev.Binding.IsEquivalentTo(binding)
                    && (now - prev.ReleasedAt) <= DoubleTapWindow)
                {
                    _lastQuickTap = null;
                    Phase = StatePhase.Locked(mode);
                    _awaitingModifiersClear = true;
                    _suppressInitialTranslationShift = mode == HotkeyMode.Translation && (shiftIsDown || binding.HasShiftModifier);
                    return new HotkeyDispatchAction(HotkeyDispatchActionKind.LockRecording, mode, Locked: true);
                }

                Phase = StatePhase.Holding(mode, binding, now, sawOtherKey: false);
                _suppressInitialTranslationShift = mode == HotkeyMode.Translation && (shiftIsDown || binding.HasShiftModifier);
                return new HotkeyDispatchAction(HotkeyDispatchActionKind.StartRecording, mode, Locked: false);
            }

            case PhaseKind.Holding:
            {
                HotkeyMode mode = Phase.Mode;
                ShortcutBinding binding = Phase.Binding!;
                double startedAt = Phase.StartedAt;
                bool sawOtherKey = Phase.SawOtherKey;

                // Seamless chord upgrade (e.g., Right Fn held, Shift pressed <= 0.45 s later -> Translation).
                if (binding.IsSingleModifier
                    && !sawOtherKey
                    && (now - startedAt) <= ChordUpgradeWindow
                    && TryMatchMultiModifierShortcut(keyCode, normalized, isUnknownFnScanCode, scanCode, isExtended, out HotkeyMode upgradedMode, out ShortcutBinding upgradedBinding))
                {
                    Phase = StatePhase.Holding(upgradedMode, upgradedBinding, startedAt, sawOtherKey: false);
                    _standaloneShiftPending = false;
                    _suppressInitialTranslationShift = upgradedMode == HotkeyMode.Translation && (shiftIsDown || upgradedBinding.HasShiftModifier);
                    return new HotkeyDispatchAction(HotkeyDispatchActionKind.SwitchMode, upgradedMode, Locked: false);
                }

                // Still holding all required modifiers of the active binding.
                if (binding.IsHeld(normalized))
                {
                    // Support standalone Shift tap while holding a non-Shift translation binding (e.g. Right Ctrl).
                    if (mode == HotkeyMode.Translation && !binding.HasShiftModifier && CanCycleTranslationLanguage)
                    {
                        ModifierFlags extra = RemoveBindingModifiers(normalized, binding);
                        if (TryProcessStandaloneShiftTransition(keyCode, extra))
                        {
                            return new HotkeyDispatchAction(HotkeyDispatchActionKind.CycleTranslationLanguage, HotkeyMode.Translation, Locked: false);
                        }
                    }

                    return HotkeyDispatchAction.None;
                }

                // Active binding released.
                _standaloneShiftPending = false;
                if (sawOtherKey)
                {
                    Phase = StatePhase.Idle;
                    _lastQuickTap = null;
                    _suppressInitialTranslationShift = false;
                    _awaitingModifiersClear = normalized != ModifierFlags.None;
                    return new HotkeyDispatchAction(HotkeyDispatchActionKind.CancelRecording);
                }

                double duration = now - startedAt;
                if (binding.IsSingleModifier)
                {
                    Phase = StatePhase.Idle;
                    _suppressInitialTranslationShift = false;
                    if (duration < QuickTapMaxDuration)
                    {
                        _lastQuickTap = new QuickTapRecord(mode, binding, now);
                        return new HotkeyDispatchAction(HotkeyDispatchActionKind.CancelRecording);
                    }

                    _lastQuickTap = null;
                    return new HotkeyDispatchAction(HotkeyDispatchActionKind.StopAndCommit);
                }
                else
                {
                    // Multi-modifier chord (e.g., Right Fn + Shift):
                    // Quick tap (< 0.28 s) auto-locks hands-free; longer hold commits on release.
                    if (duration < QuickTapMaxDuration)
                    {
                        Phase = StatePhase.Locked(mode);
                        _lastQuickTap = null;
                        _awaitingModifiersClear = normalized != ModifierFlags.None;
                        _suppressInitialTranslationShift = mode == HotkeyMode.Translation && shiftIsDown;
                        return new HotkeyDispatchAction(HotkeyDispatchActionKind.LockRecording, mode, Locked: true);
                    }

                    Phase = StatePhase.Idle;
                    _lastQuickTap = null;
                    _suppressInitialTranslationShift = false;
                    _awaitingModifiersClear = normalized != ModifierFlags.None;
                    return new HotkeyDispatchAction(HotkeyDispatchActionKind.StopAndCommit);
                }
            }

            case PhaseKind.Locked:
            {
                HotkeyMode activeMode = Phase.Mode;
                if (_toggleUpgradeCandidate is { } candidate)
                {
                    if (candidate.Binding.IsHeld(normalized))
                    {
                        if ((now - candidate.StartedAt) <= ChordUpgradeWindow
                            && TryMatchMultiModifierShortcut(keyCode, normalized, isUnknownFnScanCode, scanCode, isExtended, out HotkeyMode upgradedMode, out ShortcutBinding upgradedBinding))
                        {
                            _toggleUpgradeCandidate = null;
                            Phase = StatePhase.Locked(upgradedMode);
                            _awaitingModifiersClear = true;
                            _standaloneShiftPending = false;
                            _suppressInitialTranslationShift = upgradedMode == HotkeyMode.Translation && (shiftIsDown || upgradedBinding.HasShiftModifier);
                            return new HotkeyDispatchAction(HotkeyDispatchActionKind.SwitchMode, upgradedMode, Locked: true);
                        }

                        return HotkeyDispatchAction.None;
                    }
                    else
                    {
                        // Initial single-tap modifier released cleanly; stay locked until next press.
                        _toggleUpgradeCandidate = null;
                        return HotkeyDispatchAction.None;
                    }
                }

                if (TryMatchModifierShortcut(keyCode, normalized, isUnknownFnScanCode, scanCode, isExtended, out HotkeyMode matchedMode, out _))
                {
                    _standaloneShiftPending = false;
                    // Any dictation shortcut or the active mode's shortcut commits the locked session.
                    if (matchedMode == HotkeyMode.Dictation || matchedMode == activeMode)
                    {
                        Phase = StatePhase.Idle;
                        _lastQuickTap = null;
                        _toggleUpgradeCandidate = null;
                        _suppressInitialTranslationShift = false;
                        _awaitingModifiersClear = normalized != ModifierFlags.None;
                        RecordTapToggleStopIfApplicable(now);
                        return new HotkeyDispatchAction(HotkeyDispatchActionKind.StopAndCommit);
                    }

                    return HotkeyDispatchAction.None;
                }

                // Standalone Shift tap while locked in Translation mode cycles the target language.
                if (activeMode == HotkeyMode.Translation && CanCycleTranslationLanguage)
                {
                    if (TryProcessStandaloneShiftTransition(keyCode, normalized))
                    {
                        return new HotkeyDispatchAction(HotkeyDispatchActionKind.CycleTranslationLanguage, HotkeyMode.Translation, Locked: true);
                    }
                }

                return HotkeyDispatchAction.None;
            }

            default:
                return HotkeyDispatchAction.None;
        }
    }

    /// <summary>
    /// Processes a non-modifier keyDown event and returns the canonical <see cref="HotkeyEvent"/> (macOS parity API).
    /// </summary>
    public HotkeyEvent? HandleKeyDown(int keyCode, ModifierFlags flags, double now)
    {
        HotkeyDispatchAction action = ProcessKeyDown(keyCode, flags, now);
        return action.ToHotkeyEvent();
    }

    /// <summary>
    /// Processes a non-modifier keyDown event with optional pipeline phase context for auxiliary
    /// <c>Esc</c> and <c>Enter</c> routing (visual-dictation.md Section 2.3).
    /// </summary>
    public HotkeyDispatchAction ProcessKeyDown(
        int keyCode,
        ModifierFlags flags,
        double now,
        PipelinePhaseKind pipelinePhase = PipelinePhaseKind.Idle,
        bool hasQueuedSentences = false)
    {
        ModifierFlags normalized = flags & ModifierFlags.RelevantMask;
        _standaloneShiftPending = false;

        if (keyCode == EscapeKeyCode)
        {
            if (Phase.Kind is PhaseKind.Holding or PhaseKind.Locked)
            {
                Phase = StatePhase.Idle;
                _lastQuickTap = null;
                _toggleUpgradeCandidate = null;
                _suppressInitialTranslationShift = false;
                _awaitingModifiersClear = normalized != ModifierFlags.None;
                return new HotkeyDispatchAction(HotkeyDispatchActionKind.CancelRecording, ShouldConsume: true);
            }

            bool consumeIdleEsc = ShouldInterceptEscape(pipelinePhase, hasQueuedSentences);
            return new HotkeyDispatchAction(HotkeyDispatchActionKind.EscapePressed, ShouldConsume: consumeIdleEsc);
        }

        // Auxiliary Enter confirms replacement when the Selection-Edit preview card is open.
        if (Phase.Kind == PhaseKind.Idle
            && keyCode == ShortcutBinding.VkReturn
            && normalized == ModifierFlags.None
            && ShouldInterceptEnter(pipelinePhase))
        {
            return new HotkeyDispatchAction(HotkeyDispatchActionKind.ConfirmSelectionEdit, ShouldConsume: true);
        }

        // Check non-modifier shortcuts (e.g., F8, Copilot key, Ctrl + Space, Alt + T).
        if (TryMatchKeyDownShortcut(keyCode, normalized, out HotkeyMode matchedMode, out ShortcutBinding matchedBinding))
        {
            bool shiftDown = (normalized & ModifierFlags.AnyShift) != 0;
            switch (Phase.Kind)
            {
                case PhaseKind.Idle:
                    if (ActivationMode == HotkeyActivationMode.SingleTapToggle && IsWithinTapToggleStopDebounce(now))
                    {
                        return HotkeyDispatchAction.None;
                    }

                    Phase = StatePhase.Locked(matchedMode);
                    _lastQuickTap = null;
                    _toggleUpgradeCandidate = null;
                    _awaitingModifiersClear = normalized != ModifierFlags.None;
                    _suppressInitialTranslationShift = matchedMode == HotkeyMode.Translation && (shiftDown || matchedBinding.HasShiftModifier);
                    return new HotkeyDispatchAction(HotkeyDispatchActionKind.StartRecording, matchedMode, Locked: true, ShouldConsume: true);

                case PhaseKind.Holding:
                    if (Phase.Binding is { IsSingleModifier: true }
                        && !Phase.SawOtherKey
                        && (now - Phase.StartedAt) <= ChordUpgradeWindow)
                    {
                        Phase = StatePhase.Locked(matchedMode);
                        _lastQuickTap = null;
                        _toggleUpgradeCandidate = null;
                        _awaitingModifiersClear = normalized != ModifierFlags.None;
                        _suppressInitialTranslationShift = matchedMode == HotkeyMode.Translation && (shiftDown || matchedBinding.HasShiftModifier);
                        return new HotkeyDispatchAction(HotkeyDispatchActionKind.SwitchMode, matchedMode, Locked: true, ShouldConsume: true);
                    }

                    return HotkeyDispatchAction.None;

                case PhaseKind.Locked:
                    if (_toggleUpgradeCandidate is { } candidate
                        && candidate.Binding.IsHeld(normalized)
                        && (now - candidate.StartedAt) <= ChordUpgradeWindow)
                    {
                        _toggleUpgradeCandidate = null;
                        Phase = StatePhase.Locked(matchedMode);
                        _lastQuickTap = null;
                        _awaitingModifiersClear = normalized != ModifierFlags.None;
                        _suppressInitialTranslationShift = matchedMode == HotkeyMode.Translation && (shiftDown || matchedBinding.HasShiftModifier);
                        return new HotkeyDispatchAction(HotkeyDispatchActionKind.SwitchMode, matchedMode, Locked: true, ShouldConsume: true);
                    }

                    if (matchedMode == HotkeyMode.Dictation || matchedMode == Phase.Mode)
                    {
                        Phase = StatePhase.Idle;
                        _lastQuickTap = null;
                        _toggleUpgradeCandidate = null;
                        _suppressInitialTranslationShift = false;
                        _awaitingModifiersClear = normalized != ModifierFlags.None;
                        RecordTapToggleStopIfApplicable(now);
                        return new HotkeyDispatchAction(HotkeyDispatchActionKind.StopAndCommit, ShouldConsume: true);
                    }

                    return HotkeyDispatchAction.None;
            }
        }

        // Unrelated key pressed while holding a modifier (e.g., Fn + Delete / Fn + Arrow) -> combo guard cancels
        // and does NOT consume the user's key.
        if (Phase.Kind == PhaseKind.Holding && !Phase.SawOtherKey)
        {
            Phase = StatePhase.Holding(Phase.Mode, Phase.Binding!, Phase.StartedAt, sawOtherKey: true);
            _suppressInitialTranslationShift = false;
            return new HotkeyDispatchAction(HotkeyDispatchActionKind.CancelRecording, ShouldConsume: false);
        }

        if (Phase.Kind == PhaseKind.Locked
            && _toggleUpgradeCandidate is { } activeCandidate
            && activeCandidate.Binding.IsHeld(normalized))
        {
            _toggleUpgradeCandidate = null;
            Phase = StatePhase.Idle;
            _lastQuickTap = null;
            _suppressInitialTranslationShift = false;
            _awaitingModifiersClear = normalized != ModifierFlags.None;
            return new HotkeyDispatchAction(HotkeyDispatchActionKind.CancelRecording, ShouldConsume: false);
        }

        return HotkeyDispatchAction.None;
    }

    /// <summary>
    /// Consumes Esc cancel and bound non-modifier shortcut triggers, while letting OS combo keys
    /// (which emit <see cref="HotkeyEventKind.CancelRecording"/> with a non-Escape keyCode) pass through.
    /// </summary>
    public static bool ShouldConsumeKeyDown(
        HotkeyEvent hotkeyEvent,
        int keyCode,
        int escapeKeyCode = ShortcutBinding.VkEscape)
    {
        ArgumentNullException.ThrowIfNull(hotkeyEvent);
        return hotkeyEvent.Kind switch
        {
            HotkeyEventKind.StartRecording
            or HotkeyEventKind.SwitchMode
            or HotkeyEventKind.LockRecording
            or HotkeyEventKind.StopAndCommit => true,
            HotkeyEventKind.CancelRecording => keyCode == escapeKeyCode,
            HotkeyEventKind.EscapePressed => false,
            _ => false,
        };
    }

    /// <summary>
    /// Pure policy matching macOS <c>AppState.shouldConsumeIdleEscape</c>:
    /// idle Esc is consumed only during Transcribing, Rewriting, or SelectionPreview.
    /// </summary>
    public static bool ShouldConsumeIdleEscape(PipelinePhase phase)
    {
        ArgumentNullException.ThrowIfNull(phase);
        return phase.Kind is PipelinePhaseKind.Transcribing
            or PipelinePhaseKind.Rewriting
            or PipelinePhaseKind.SelectionPreview;
    }

    /// <summary>
    /// Pure policy matching macOS <c>AppState.resolveIdleEscapeAction</c>.
    /// </summary>
    public static IdleEscapeAction ResolveIdleEscapeAction(PipelinePhase phase, bool hasPendingDraftWithText)
    {
        ArgumentNullException.ThrowIfNull(phase);
        return phase.Kind switch
        {
            PipelinePhaseKind.SelectionPreview => IdleEscapeAction.CancelSelectionPreview,
            PipelinePhaseKind.Transcribing or PipelinePhaseKind.Rewriting =>
                hasPendingDraftWithText ? IdleEscapeAction.CommitExistingDraft : IdleEscapeAction.CancelPendingCommit,
            _ => IdleEscapeAction.Ignore,
        };
    }

    /// <summary>
    /// Pure policy matching macOS <c>AppState.canInterruptPhaseForNewRecording</c>.
    /// </summary>
    public static bool CanInterruptPhaseForNewRecording(PipelinePhase phase, bool hasUserIntervenedOnPendingDraft)
    {
        ArgumentNullException.ThrowIfNull(phase);
        return phase.Kind switch
        {
            PipelinePhaseKind.Recording => false,
            PipelinePhaseKind.Transcribing or PipelinePhaseKind.Rewriting => hasUserIntervenedOnPendingDraft,
            _ => true,
        };
    }

    /// <summary>
    /// Returns true if <c>Esc</c> should be intercepted for the given Windows pipeline phase.
    /// </summary>
    public static bool ShouldInterceptEscape(PipelinePhaseKind phaseKind, bool hasQueuedSentences = false) =>
        hasQueuedSentences
        || phaseKind is PipelinePhaseKind.Recording
            or PipelinePhaseKind.Transcribing
            or PipelinePhaseKind.Rewriting
            or PipelinePhaseKind.SelectionPreview;

    /// <summary>
    /// Returns true if <c>Enter</c> should be intercepted (only while Selection-Edit preview card is open).
    /// </summary>
    public static bool ShouldInterceptEnter(PipelinePhaseKind phaseKind) =>
        phaseKind == PipelinePhaseKind.SelectionPreview;

    /// <summary>
    /// Routes Windows auxiliary keys (Esc, Enter, Shift) strictly in their valid states and passes
    /// them through to the foreground application otherwise (visual-dictation.md Section 2.3).
    /// </summary>
    public static AuxiliaryKeyRoutingResult RouteAuxiliaryKey(
        int virtualKey,
        ModifierFlags activeModifiers,
        PipelinePhaseKind phaseKind,
        bool isRecordingTranslation = false,
        bool canCycleTranslationLanguage = false,
        bool isInitialTranslationShiftHeld = false,
        bool hasQueuedSentences = false,
        int escapeKeyCode = ShortcutBinding.VkEscape)
    {
        if (virtualKey == escapeKeyCode)
        {
            return phaseKind switch
            {
                PipelinePhaseKind.Recording => new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.CancelRecording, ShouldConsume: true),
                PipelinePhaseKind.Transcribing or PipelinePhaseKind.Rewriting =>
                    new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.CancelProcessing, ShouldConsume: true),
                PipelinePhaseKind.SelectionPreview =>
                    new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.CancelSelectionPreview, ShouldConsume: true),
                _ when hasQueuedSentences =>
                    new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.CancelProcessing, ShouldConsume: true),
                _ => new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.PassThrough, ShouldConsume: false),
            };
        }

        ModifierFlags relevant = activeModifiers & ModifierFlags.RelevantMask;
        if (virtualKey == ShortcutBinding.VkReturn && relevant == ModifierFlags.None && phaseKind == PipelinePhaseKind.SelectionPreview)
        {
            return new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.ConfirmSelectionEdit, ShouldConsume: true);
        }

        if (IsShiftVirtualKey(virtualKey)
            && phaseKind == PipelinePhaseKind.Recording
            && isRecordingTranslation
            && canCycleTranslationLanguage
            && !isInitialTranslationShiftHeld
            && (relevant & ~ModifierFlags.AnyShift) == ModifierFlags.None)
        {
            return new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.CycleTranslationLanguage, ShouldConsume: true);
        }

        return new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.PassThrough, ShouldConsume: false);
    }

    private bool IsWithinTapToggleStopDebounce(double now) =>
        _lastTapToggleStopAt.HasValue && (now - _lastTapToggleStopAt.Value) < TapToggleStopDebounce;

    private void RecordTapToggleStopIfApplicable(double now)
    {
        if (ActivationMode == HotkeyActivationMode.SingleTapToggle)
        {
            _lastTapToggleStopAt = now;
        }
    }

    private bool TryProcessStandaloneShiftTransition(int keyCode, ModifierFlags remainingModifiers)
    {
        if (!IsShiftVirtualKey(keyCode))
        {
            _standaloneShiftPending = false;
            return false;
        }

        bool shiftDown = (remainingModifiers & ModifierFlags.AnyShift) != 0;
        bool otherModsDown = (remainingModifiers & ~ModifierFlags.AnyShift) != 0;

        if (_suppressInitialTranslationShift)
        {
            if (!shiftDown)
            {
                _suppressInitialTranslationShift = false;
            }

            _standaloneShiftPending = false;
            return false;
        }

        if (otherModsDown)
        {
            _standaloneShiftPending = false;
            return false;
        }

        if (shiftDown)
        {
            _standaloneShiftPending = true;
            return false;
        }

        // Shift released cleanly with no other modifiers or keys pressed in between.
        if (_standaloneShiftPending)
        {
            _standaloneShiftPending = false;
            return true;
        }

        return false;
    }

    private static ModifierFlags RemoveBindingModifiers(ModifierFlags active, ShortcutBinding binding)
    {
        ModifierFlags remaining = active;
        if ((binding.Modifiers & ModifierFlags.RightFn) != 0) remaining &= ~ModifierFlags.RightFn;
        if ((binding.Modifiers & ModifierFlags.AnyCtrl) != 0) remaining &= ~ModifierFlags.AnyCtrl;
        if ((binding.Modifiers & ModifierFlags.AnyAlt) != 0) remaining &= ~ModifierFlags.AnyAlt;
        if ((binding.Modifiers & ModifierFlags.AnyShift) != 0) remaining &= ~ModifierFlags.AnyShift;
        if ((binding.Modifiers & ModifierFlags.AnyWin) != 0) remaining &= ~ModifierFlags.AnyWin;
        return remaining;
    }

    private bool TryMatchModifierShortcut(
        int keyCode,
        ModifierFlags flags,
        bool isUnknownFnScanCode,
        ushort scanCode,
        bool isExtended,
        out HotkeyMode mode,
        out ShortcutBinding binding)
    {
        // Multi-modifier chords always have priority over single modifiers (translation before dictation).
        if (TryMatchMultiModifierShortcut(keyCode, flags, isUnknownFnScanCode, scanCode, isExtended, out mode, out binding))
        {
            return true;
        }

        foreach (ShortcutBinding candidate in TranslationShortcuts)
        {
            if (candidate.IsSingleModifier && MatchesFlagsChanged(candidate, keyCode, flags, isUnknownFnScanCode, scanCode, isExtended))
            {
                mode = HotkeyMode.Translation;
                binding = candidate;
                return true;
            }
        }

        foreach (ShortcutBinding candidate in DictationShortcuts)
        {
            if (candidate.IsSingleModifier && MatchesFlagsChanged(candidate, keyCode, flags, isUnknownFnScanCode, scanCode, isExtended))
            {
                mode = HotkeyMode.Dictation;
                binding = candidate;
                return true;
            }
        }

        mode = HotkeyMode.Dictation;
        binding = ShortcutBinding.RightFn;
        return false;
    }

    private bool TryMatchMultiModifierShortcut(
        int keyCode,
        ModifierFlags flags,
        bool isUnknownFnScanCode,
        ushort scanCode,
        bool isExtended,
        out HotkeyMode mode,
        out ShortcutBinding binding)
    {
        foreach (ShortcutBinding candidate in TranslationShortcuts)
        {
            if (candidate.IsModifierOnly
                && !candidate.IsSingleModifier
                && MatchesFlagsChanged(candidate, keyCode, flags, isUnknownFnScanCode, scanCode, isExtended))
            {
                mode = HotkeyMode.Translation;
                binding = candidate;
                return true;
            }
        }

        foreach (ShortcutBinding candidate in DictationShortcuts)
        {
            if (candidate.IsModifierOnly
                && !candidate.IsSingleModifier
                && MatchesFlagsChanged(candidate, keyCode, flags, isUnknownFnScanCode, scanCode, isExtended))
            {
                mode = HotkeyMode.Dictation;
                binding = candidate;
                return true;
            }
        }

        mode = HotkeyMode.Dictation;
        binding = ShortcutBinding.RightFn;
        return false;
    }

    private bool TryMatchKeyDownShortcut(
        int keyCode,
        ModifierFlags flags,
        out HotkeyMode mode,
        out ShortcutBinding binding)
    {
        foreach (ShortcutBinding candidate in TranslationShortcuts)
        {
            if (candidate.MatchesKeyDown(keyCode, flags))
            {
                mode = HotkeyMode.Translation;
                binding = candidate;
                return true;
            }
        }

        foreach (ShortcutBinding candidate in DictationShortcuts)
        {
            if (candidate.MatchesKeyDown(keyCode, flags))
            {
                mode = HotkeyMode.Dictation;
                binding = candidate;
                return true;
            }
        }

        mode = HotkeyMode.Dictation;
        binding = ShortcutBinding.RightFn;
        return false;
    }

    private static bool MatchesFlagsChanged(
        ShortcutBinding candidate,
        int keyCode,
        ModifierFlags flags,
        bool isUnknownFnScanCode,
        ushort scanCode,
        bool isExtended)
    {
        if (!candidate.IsModifierOnly || !candidate.MatchesActiveModifiers(flags))
        {
            return false;
        }

        if (candidate.IsSingleModifier)
        {
            if (candidate.UsesRightFn)
            {
                if (isUnknownFnScanCode)
                {
                    return !candidate.ScanCode.HasValue || candidate.MatchesUnknownFnScanCode(scanCode, isExtended);
                }

                // Allow either virtualKey == 0 or candidate.VirtualKey (for synthetic/cross-platform tests).
                return keyCode == 0 || keyCode == candidate.VirtualKey;
            }

            if (candidate.VirtualKey != 0)
            {
                return keyCode == candidate.VirtualKey;
            }

            ModifierFlags eventFlag = ShortcutBinding.ModifierFlagForVirtualKey(keyCode);
            return eventFlag != ModifierFlags.None && KeyBelongsToBinding(eventFlag, candidate.Modifiers);
        }

        // Multi-modifier chord: allow pressing the chord's modifiers in any order as long as
        // the changing key belongs to one of the binding's required modifiers.
        if (isUnknownFnScanCode || (keyCode == 0 && (flags & ModifierFlags.RightFn) != 0))
        {
            return candidate.UsesRightFn
                && (!isUnknownFnScanCode || !candidate.ScanCode.HasValue || candidate.MatchesUnknownFnScanCode(scanCode, isExtended));
        }

        if (candidate.VirtualKey != 0 && keyCode == candidate.VirtualKey)
        {
            return true;
        }

        ModifierFlags changingFlag = ShortcutBinding.ModifierFlagForVirtualKey(keyCode);
        return changingFlag != ModifierFlags.None && KeyBelongsToBinding(changingFlag, candidate.Modifiers);
    }

    private static bool KeyBelongsToBinding(ModifierFlags changingFlag, ModifierFlags requiredModifiers)
    {
        if ((changingFlag & requiredModifiers) != 0)
        {
            return true;
        }

        // Generic modifier in binding (e.g. Shift in RightFn | Shift) accepts either LeftShift or RightShift.
        if ((changingFlag & ModifierFlags.AnyShift) != 0 && (requiredModifiers & ModifierFlags.Shift) != 0) return true;
        if ((changingFlag & ModifierFlags.AnyCtrl) != 0 && (requiredModifiers & ModifierFlags.Ctrl) != 0) return true;
        if ((changingFlag & ModifierFlags.AnyAlt) != 0 && (requiredModifiers & ModifierFlags.Alt) != 0) return true;
        if ((changingFlag & ModifierFlags.AnyWin) != 0 && (requiredModifiers & ModifierFlags.Win) != 0) return true;

        return false;
    }

    private static bool IsShiftVirtualKey(int vk) =>
        vk is ShortcutBinding.VkShift or ShortcutBinding.VkLShift or ShortcutBinding.VkRShift;
}
