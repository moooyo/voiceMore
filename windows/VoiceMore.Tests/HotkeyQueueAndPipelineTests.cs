using System.Runtime.CompilerServices;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;
using VoiceMore.Core.Workflow;
using Xunit;

namespace VoiceMore.Tests;

/// <summary>
/// Comprehensive tests for <see cref="MultiModeHotkeyStateMachine"/>, <see cref="HotkeyRecorderValidator"/>,
/// <see cref="MarkedDraftKeyGate{TEvent}"/>, <see cref="FnFallbackPolicy"/>, <see cref="LiveDraftSession"/>,
/// <see cref="SentenceQueueCoordinator"/>, <see cref="AppStatusEvaluator"/>, <see cref="OverviewBannerEvaluator"/>,
/// <see cref="SoftDeleteUndoController"/>, and end-to-end <see cref="DictationPipelineCoordinator"/> flows.
/// </summary>
public sealed class HotkeyQueueAndPipelineTests : IDisposable
{
    private readonly string _tempRoot;

    public HotkeyQueueAndPipelineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"VoiceMorePipelineTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient cleanup lock.
        }
    }

    // -------------------------------------------------------------------------
    // 1. MultiModeHotkeyStateMachine
    // -------------------------------------------------------------------------

    [Fact]
    public void MultiModeHotkey_HoldDoubleTapChordUpgradeToggleDebounceAndShiftCycle()
    {
        // A. Hold-to-talk, quick-tap double-tap lock, chord upgrade within 0.45s, and late >0.45s non-upgrade
        MultiModeHotkeyStateMachine holdSm = new(
            activationMode: HotkeyActivationMode.HoldAndDoubleTapLock,
            dictationShortcuts: [ShortcutBinding.RightFn],
            translationShortcuts: [ShortcutBinding.RightFnShift]);

        // Hold > 0.28s commits
        Assert.Equal(HotkeyDispatchActionKind.StartRecording, holdSm.ProcessFlagsChanged(0, ModifierFlags.RightFn, 1.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.StopAndCommit, holdSm.ProcessFlagsChanged(0, ModifierFlags.None, 1.50).Kind);

        // Quick tap + second tap within 0.35s locks; next tap commits
        Assert.Equal(HotkeyDispatchActionKind.StartRecording, holdSm.ProcessFlagsChanged(0, ModifierFlags.RightFn, 2.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.CancelRecording, holdSm.ProcessFlagsChanged(0, ModifierFlags.None, 2.10).Kind);
        HotkeyDispatchAction locked = holdSm.ProcessFlagsChanged(0, ModifierFlags.RightFn, 2.25);
        Assert.Equal(HotkeyDispatchActionKind.LockRecording, locked.Kind);
        Assert.True(locked.Locked);
        Assert.Equal(HotkeyDispatchActionKind.None, holdSm.ProcessFlagsChanged(0, ModifierFlags.None, 2.35).Kind);
        Assert.Equal(HotkeyDispatchActionKind.StopAndCommit, holdSm.ProcessFlagsChanged(0, ModifierFlags.RightFn, 5.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.None, holdSm.ProcessFlagsChanged(0, ModifierFlags.None, 5.05).Kind);

        // Chord upgrade <= 0.45s upgrades to Translation without firing Shift language cycle on start combo!
        Assert.Equal(HotkeyDispatchActionKind.StartRecording, holdSm.ProcessFlagsChanged(0, ModifierFlags.RightFn, 10.00).Kind);
        HotkeyDispatchAction upgraded = holdSm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.RightFn | ModifierFlags.LeftShift, 10.10);
        Assert.Equal(HotkeyDispatchActionKind.SwitchMode, upgraded.Kind);
        Assert.Equal(HotkeyMode.Translation, upgraded.Mode);
        // Quick release of Shift locks translation hands-free (does NOT cycle language)
        HotkeyDispatchAction quickLock = holdSm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.RightFn, 10.18);
        Assert.Equal(HotkeyDispatchActionKind.LockRecording, quickLock.Kind);
        Assert.Equal(HotkeyMode.Translation, quickLock.Mode);
        Assert.Equal(HotkeyDispatchActionKind.None, holdSm.ProcessFlagsChanged(0, ModifierFlags.None, 10.20).Kind);

        // Now standalone Shift tap cycles translation language!
        Assert.Equal(HotkeyDispatchActionKind.None, holdSm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.LeftShift, 11.00).Kind);
        HotkeyDispatchAction cycle1 = holdSm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.None, 11.08);
        Assert.Equal(HotkeyDispatchActionKind.CycleTranslationLanguage, cycle1.Kind);
        Assert.Equal(HotkeyDispatchActionKind.StopAndCommit, holdSm.ProcessFlagsChanged(0, ModifierFlags.RightFn, 12.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.None, holdSm.ProcessFlagsChanged(0, ModifierFlags.None, 12.05).Kind);

        // Late Shift (> 0.45s after RightFn hold start) does NOT upgrade to Translation.
        Assert.Equal(HotkeyDispatchActionKind.StartRecording, holdSm.ProcessFlagsChanged(0, ModifierFlags.RightFn, 20.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.None, holdSm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.RightFn | ModifierFlags.LeftShift, 20.60).Kind);
        Assert.Equal(HotkeyMode.Dictation, holdSm.Phase.Mode);

        // B. Single-tap toggle with 0.25s post-stop debounce
        MultiModeHotkeyStateMachine toggleSm = new(
            activationMode: HotkeyActivationMode.SingleTapToggle,
            dictationShortcuts: [ShortcutBinding.RightAlt],
            translationShortcuts: [ShortcutBinding.RightAltShift]);

        Assert.Equal(HotkeyDispatchActionKind.StartRecording, toggleSm.ProcessFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.RightAlt, 1.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.None, toggleSm.ProcessFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.None, 1.05).Kind);
        Assert.Equal(HotkeyDispatchActionKind.StopAndCommit, toggleSm.ProcessFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.RightAlt, 2.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.None, toggleSm.ProcessFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.None, 2.04).Kind);
        // Inside 0.25s debounce -> ignored
        Assert.Equal(HotkeyDispatchActionKind.None, toggleSm.ProcessFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.RightAlt, 2.20).Kind);
        Assert.Equal(HotkeyDispatchActionKind.None, toggleSm.ProcessFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.None, 2.22).Kind);
        // Past 0.25s debounce -> starts recording again
        Assert.Equal(HotkeyDispatchActionKind.StartRecording, toggleSm.ProcessFlagsChanged(ShortcutBinding.VkRMenu, ModifierFlags.RightAlt, 2.30).Kind);

        // C. Holding a non-Shift translation binding (RightCtrl) allows standalone Shift tap while holding
        MultiModeHotkeyStateMachine holdTransSm = new(
            activationMode: HotkeyActivationMode.HoldAndDoubleTapLock,
            dictationShortcuts: [ShortcutBinding.RightAlt],
            translationShortcuts: [ShortcutBinding.RightCtrl]);
        Assert.Equal(HotkeyDispatchActionKind.StartRecording, holdTransSm.ProcessFlagsChanged(ShortcutBinding.VkRControl, ModifierFlags.RightCtrl, 1.00).Kind);
        Assert.Equal(HotkeyDispatchActionKind.None, holdTransSm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.RightCtrl | ModifierFlags.LeftShift, 1.50).Kind);
        Assert.Equal(HotkeyDispatchActionKind.CycleTranslationLanguage, holdTransSm.ProcessFlagsChanged(ShortcutBinding.VkLShift, ModifierFlags.RightCtrl, 1.60).Kind);

        // D. Auxiliary key routing
        Assert.Equal(new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.ConfirmSelectionEdit, true),
            MultiModeHotkeyStateMachine.RouteAuxiliaryKey(ShortcutBinding.VkReturn, ModifierFlags.None, PipelinePhaseKind.SelectionPreview));
        Assert.Equal(new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.PassThrough, false),
            MultiModeHotkeyStateMachine.RouteAuxiliaryKey(ShortcutBinding.VkReturn, ModifierFlags.None, PipelinePhaseKind.Idle));
        Assert.Equal(new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.CycleTranslationLanguage, true),
            MultiModeHotkeyStateMachine.RouteAuxiliaryKey(ShortcutBinding.VkLShift, ModifierFlags.LeftShift, PipelinePhaseKind.Recording, isRecordingTranslation: true, canCycleTranslationLanguage: true, isInitialTranslationShiftHeld: false));
        Assert.Equal(new AuxiliaryKeyRoutingResult(AuxiliaryKeyAction.PassThrough, false),
            MultiModeHotkeyStateMachine.RouteAuxiliaryKey(ShortcutBinding.VkLShift, ModifierFlags.LeftShift, PipelinePhaseKind.Recording, isRecordingTranslation: true, canCycleTranslationLanguage: true, isInitialTranslationShiftHeld: true));
    }

    // -------------------------------------------------------------------------
    // 2. HotkeyRecorderValidator (All 11 rules + Copilot + exact Chinese strings)
    // -------------------------------------------------------------------------

    [Fact]
    public void HotkeyRecorderValidator_CoversAll11RulesCopilotAndSessionLifecycle()
    {
        ShortcutBinding[] dict = [ShortcutBinding.RightFn];
        ShortcutBinding[] trans = [ShortcutBinding.RightFnShift];

        // Rule 1: Single right-side modifier accepted
        foreach (string rightMod in new[] { "右 Alt", "右 Ctrl", "右 Shift", "右 Win" })
        {
            HotkeyValidationResult r = HotkeyRecorderValidator.ValidateDisplayInput(rightMod, HotkeyMode.Dictation, dict, trans);
            Assert.True(r.IsAccepted);
            Assert.False(r.IsNoOp);
            Assert.Equal(rightMod, r.DisplayName);
        }

        // Rule 2: Multi-modifier chord accepted
        HotkeyValidationResult chord = HotkeyRecorderValidator.ValidateDisplayInput("右 Alt + Shift", HotkeyMode.Translation, dict, trans);
        Assert.True(chord.IsAccepted);
        Assert.Equal("右 Alt + Shift", chord.DisplayName);

        // Rule 3: Single left-side modifier rejected with exact Chinese message
        foreach (string leftMod in new[] { "Ctrl", "Alt", "Shift", "Win" })
        {
            HotkeyValidationResult r = HotkeyRecorderValidator.ValidateDisplayInput(leftMod, HotkeyMode.Dictation, dict, trans);
            Assert.True(r.IsRejected);
            Assert.Equal($"左侧的 {leftMod} 平时要用，换成右侧的", r.ErrorMessage);
        }

        // Rule 4 & 5: Bare key or Shift+bare key rejected
        foreach (string bare in new[] { "A", "5", "空格", "Shift + A", "Shift + 空格" })
        {
            HotkeyValidationResult r = HotkeyRecorderValidator.ValidateDisplayInput(bare, HotkeyMode.Dictation, dict, trans);
            Assert.True(r.IsRejected);
            Assert.Equal("单独一个键会影响打字，加上 Ctrl 或 Alt", r.ErrorMessage);
        }

        // Rule 6: Bare function key F1-F24 & Ctrl/Alt/Win + key accepted
        HotkeyValidationResult f8 = HotkeyRecorderValidator.ValidateDisplayInput("F8", HotkeyMode.Dictation, dict, trans);
        Assert.True(f8.IsAccepted);
        Assert.Equal("F8", f8.DisplayName);

        HotkeyValidationResult ctrlSpace = HotkeyRecorderValidator.ValidateDisplayInput("Ctrl + 空格", HotkeyMode.Dictation, dict, trans);
        Assert.True(ctrlSpace.IsAccepted);
        Assert.Equal("Ctrl + 空格", ctrlSpace.DisplayName);

        // Rule 7: Copilot key (Win + Shift + F23) canonicalized to "Copilot 键"
        HotkeyValidationResult copilot = HotkeyRecorderValidator.ValidateKeyDown(
            ShortcutBinding.VkF23, ModifierFlags.LeftWin | ModifierFlags.LeftShift, HotkeyMode.Dictation, dict, trans);
        Assert.True(copilot.IsAccepted);
        Assert.Equal("Copilot 键", copilot.DisplayName);
        Assert.True(copilot.Binding!.IsCopilotKey);

        // Rule 8: All 9 reserved system shortcuts rejected with exact message
        foreach (string reserved in new[] { "Ctrl + C", "Ctrl + V", "Ctrl + X", "Ctrl + Z", "Ctrl + A", "Ctrl + S", "Win + L", "Win + D", "Alt + F4" })
        {
            HotkeyValidationResult r = HotkeyRecorderValidator.ValidateDisplayInput(reserved, HotkeyMode.Dictation, dict, trans);
            Assert.True(r.IsRejected);
            Assert.Equal($"{reserved} 是系统常用的快捷键，换一个", r.ErrorMessage);
        }

        // Rule 9: Assigned to opposite action rejected
        HotkeyValidationResult opposite1 = HotkeyRecorderValidator.ValidateDisplayInput("右 Fn", HotkeyMode.Translation, dict, trans);
        Assert.True(opposite1.IsRejected);
        Assert.Equal("右 Fn 已经用于听写", opposite1.ErrorMessage);

        HotkeyValidationResult opposite2 = HotkeyRecorderValidator.ValidateDisplayInput("右 Fn + Shift", HotkeyMode.Dictation, dict, trans);
        Assert.True(opposite2.IsRejected);
        Assert.Equal("右 Fn + Shift 已经用于翻译", opposite2.ErrorMessage);

        // Rule 10: Duplicate in same action accepted as NoOp
        HotkeyValidationResult dup = HotkeyRecorderValidator.ValidateDisplayInput("右 Fn", HotkeyMode.Dictation, dict, trans);
        Assert.True(dup.IsAccepted);
        Assert.True(dup.IsNoOp);

        // Rule 11: Unknown hardware Right Fn scancode accepted with learned scanCode
        HotkeyValidationResult hwFn = HotkeyRecorderValidator.ValidateUnknownFnScanCode(0x63, isExtended: true, HotkeyMode.Dictation, [], []);
        Assert.True(hwFn.IsAccepted);
        Assert.Equal("右 Fn", hwFn.DisplayName);
        Assert.Equal((ushort)0x63, hwFn.Binding!.ScanCode);
        Assert.True(hwFn.Binding.IsExtendedScanCode);

        // Stateful HotkeyRecorderSession stays listening on rejection and completes on accept or Esc
        HotkeyRecorderSession session = new();
        session.BeginListening(HotkeyMode.Dictation);
        Assert.Equal("按 Esc 取消", session.StatusNote);

        HotkeyValidationResult rej = session.HandleRawKey(new RawKeyInputEvent('A', 0, false, true, ModifierFlags.None), dict, trans);
        Assert.True(rej.IsRejected);
        Assert.True(session.IsListening);
        Assert.Equal("单独一个键会影响打字，加上 Ctrl 或 Alt", session.StatusNote);

        // Unknown hardware Right Fn down + up commits learned binding
        Assert.Equal(HotkeyValidationStatus.Pending, session.HandleRawKey(new RawKeyInputEvent(0, 0x73, true, true, ModifierFlags.None, IsUnknownFnScanCode: true), [], []).Status);
        HotkeyValidationResult acc = session.HandleRawKey(new RawKeyInputEvent(0, 0x73, true, false, ModifierFlags.None, IsUnknownFnScanCode: true), [], []);
        Assert.True(acc.IsAccepted);
        Assert.Equal((ushort)0x73, acc.Binding!.ScanCode);
        Assert.False(session.IsListening);

        // Esc cancels
        session.BeginListening(HotkeyMode.Translation);
        Assert.True(session.HandleRawKey(new RawKeyInputEvent(ShortcutBinding.VkEscape, 0, false, true, ModifierFlags.None)).IsCancelled);
        Assert.False(session.IsListening);

        // Chinese sentence spacing around shortcuts
        Assert.Equal("按住 Ctrl + F8 就能说话", ShortcutBinding.FormatInChineseSentence("按住", "Ctrl + F8", "就能说话"));
        Assert.Equal("按住右 Fn 就能说话", ShortcutBinding.FormatInChineseSentence("按住", "右 Fn", "就能说话"));
        Assert.Equal("按住 Copilot 键就能说话", ShortcutBinding.FormatInChineseSentence("按住", "Copilot 键", "就能说话"));
    }

    // -------------------------------------------------------------------------
    // 3. MarkedDraftKeyGate Windows Policy & 250 ms Watchdog Controller
    // -------------------------------------------------------------------------

    [Fact]
    public void MarkedDraftKeyGate_WindowsPolicyAndWatchdogControllerWorkDeterministically()
    {
        // Windows buffering policy
        Assert.True(MarkedDraftKeyGate<string>.ShouldBufferKeyDown(ShortcutBinding.VkReturn, ModifierFlags.None));
        Assert.True(MarkedDraftKeyGate<string>.ShouldBufferKeyDown(ShortcutBinding.VkReturn, ModifierFlags.Alt));
        Assert.True(MarkedDraftKeyGate<string>.ShouldBufferKeyDown('V', ModifierFlags.Ctrl));
        Assert.True(MarkedDraftKeyGate<string>.ShouldBufferKeyDown('Z', ModifierFlags.Ctrl));
        Assert.True(MarkedDraftKeyGate<string>.ShouldBufferKeyDown(ShortcutBinding.VkHome, ModifierFlags.Ctrl));

        Assert.False(MarkedDraftKeyGate<string>.ShouldBufferKeyDown(ShortcutBinding.VkTab, ModifierFlags.Alt));
        Assert.False(MarkedDraftKeyGate<string>.ShouldBufferKeyDown(ShortcutBinding.VkF1 + 3, ModifierFlags.Alt)); // Alt+F4
        Assert.False(MarkedDraftKeyGate<string>.ShouldBufferKeyDown('D', ModifierFlags.Win));
        Assert.False(MarkedDraftKeyGate<string>.ShouldBufferKeyDown('A', ModifierFlags.Ctrl | ModifierFlags.Alt));
        Assert.False(MarkedDraftKeyGate<string>.ShouldBufferKeyDown(ShortcutBinding.VkTab, ModifierFlags.Ctrl));
        Assert.False(MarkedDraftKeyGate<string>.ShouldBufferKeyDown('W', ModifierFlags.Ctrl));

        // 250 ms watchdog controller with FakeTimeProvider
        FakeTimeProvider fakeTime = new();
        bool isTargetFocused = true;
        List<IReadOnlyList<string>> replayedBatches = [];
        using MarkedDraftKeyGateController<string> controller = new(
            isTargetFrontmost: (pid, _) => isTargetFocused && pid == 100,
            replayAction: batch => replayedBatches.Add(batch),
            timeProvider: fakeTime);

        controller.SetArmed(true, targetProcessId: 100);
        (MarkedDraftKeyDownDecision d1, ulong gen1, _, _) = controller.HandleKeyDown(
            ShortcutBinding.VkReturn, ModifierFlags.None, isActiveTap: true, isAutorepeat: false, () => "enter:down");
        Assert.Equal(MarkedDraftKeyDownDecision.BufferAndTriggerCommit, d1);
        Assert.True(controller.IsDraining);
        Assert.True(controller.HandleKeyUp(ShortcutBinding.VkReturn, isActiveTap: true, () => "enter:up"));

        // Stale generation flush is ignored
        Assert.Empty(controller.FlushBufferedKeyEvents(replay: true, expectedGeneration: gen1 + 99));
        Assert.True(controller.IsDraining);

        // Advancing 250 ms triggers watchdog and replays in FIFO order because target is still focused
        fakeTime.Advance(TimeSpan.FromMilliseconds(250));
        Assert.False(controller.IsDraining);
        Assert.Single(replayedBatches);
        Assert.Equal(["enter:down", "enter:up"], replayedBatches[0].ToArray());

        // When target loses focus before watchdog fires, events are drained WITHOUT replaying into the new app
        isTargetFocused = false;
        controller.SetArmed(true, targetProcessId: 100);
        _ = controller.HandleKeyDown('A', ModifierFlags.None, true, false, () => "a:down");
        fakeTime.Advance(TimeSpan.FromMilliseconds(250));
        Assert.False(controller.IsDraining);
        Assert.Single(replayedBatches);
    }

    // -------------------------------------------------------------------------
    // 4. FnFallbackPolicy (Standard Right Alt vs AltGr Right Ctrl)
    // -------------------------------------------------------------------------

    [Fact]
    public void FnFallbackPolicy_DistinguishesStandardRightAltFromAltGrRightCtrl()
    {
        AppSettings defaults = new();
        Assert.True(FnFallbackPolicy.UsesRightFn(defaults));
        Assert.True(FnFallbackPolicy.IsRightFnUnverified(defaults));
        Assert.True(FnFallbackPolicy.ShouldShowOverviewBanner(defaults));
        Assert.True(FnFallbackPolicy.ShouldShowSettingsWarning(defaults));

        // Standard layout -> Right Alt
        (AppSettings stdSettings, FnFallbackRecommendation stdRec) = FnFallbackPolicy.ApplyFallback(defaults, isAltGrKeyboardLayout: false);
        Assert.False(stdRec.IsAltGrLayout);
        Assert.Equal("右 Alt", stdRec.KeyDisplayName);
        Assert.Equal("改用右 Alt", stdRec.ActionButtonLabel);
        Assert.Equal("听写快捷键已改成右 Alt", stdRec.SwitchedToastMessage);
        Assert.Equal([ShortcutBinding.RightAlt], stdSettings.DictationShortcuts.ToArray());
        Assert.Equal([ShortcutBinding.RightAltShift], stdSettings.TranslationShortcuts.ToArray());
        Assert.False(FnFallbackPolicy.ShouldShowOverviewBanner(stdSettings));

        // AltGr layout -> Right Ctrl
        (AppSettings altGrSettings, FnFallbackRecommendation altGrRec) = FnFallbackPolicy.ApplyFallback(defaults, isAltGrKeyboardLayout: true);
        Assert.True(altGrRec.IsAltGrLayout);
        Assert.Equal("右 Ctrl", altGrRec.KeyDisplayName);
        Assert.Equal("改用右 Ctrl", altGrRec.ActionButtonLabel);
        Assert.Equal("听写快捷键已改成右 Ctrl", altGrRec.SwitchedToastMessage);
        Assert.Equal([ShortcutBinding.RightCtrl], altGrSettings.DictationShortcuts.ToArray());
        Assert.Equal([ShortcutBinding.RightCtrlShift], altGrSettings.TranslationShortcuts.ToArray());

        // MarkRightFnReceived permanently clears unverified state and attaches learned scanCode
        AppSettings verified = FnFallbackPolicy.MarkRightFnReceived(defaults, learnedScanCode: 0x63, isExtendedScanCode: true);
        Assert.True(verified.HasReceivedRightFn);
        Assert.False(FnFallbackPolicy.IsRightFnUnverified(verified));
        Assert.Equal((ushort)0x63, verified.DictationShortcuts[0].ScanCode);
        Assert.Equal((ushort)0x63, verified.TranslationShortcuts[0].ScanCode);

        // RestoreRightFnDefaults brings back RightFn & RightFnShift
        AppSettings restored = FnFallbackPolicy.RestoreRightFnDefaults(altGrSettings);
        Assert.Equal([ShortcutBinding.RightFn], restored.DictationShortcuts.ToArray());
        Assert.Equal([ShortcutBinding.RightFnShift], restored.TranslationShortcuts.ToArray());
    }

    // -------------------------------------------------------------------------
    // 5. IMEBridgeProtocol JSON-Line + LiveDraftSession 4-Way Outcome & Lifecycle
    // -------------------------------------------------------------------------

    [Fact]
    public async Task LiveDraftSession_4WayCommitOutcome_JsonLineProtocol_AndFocusLossClearing()
    {
        // Exhaustive 16-row truth table check of ResolveCommitOutcome
        foreach (bool committed in new[] { false, true })
        foreach (bool intervened in new[] { false, true })
        foreach (bool hadDraft in new[] { false, true })
        foreach (bool frontmost in new[] { false, true })
        {
            LiveDraftCommitOutcome expected = committed
                ? LiveDraftCommitOutcome.CommittedInPlace
                : intervened
                    ? LiveDraftCommitOutcome.SkippedByUser
                    : (!hadDraft && frontmost)
                        ? LiveDraftCommitOutcome.FallbackToPaste
                        : LiveDraftCommitOutcome.FallbackToClipboard;

            Assert.Equal(expected, LiveDraftSession.ResolveCommitOutcome(committed, intervened, hadDraft, frontmost));
        }

        // JSON-line command & response serialization parity
        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.UpdateMarked,
            SessionId = "sess-1",
            Seq = 7,
            Text = "你好\n世界",
            TargetApp = "notepad.exe",
            HostPid = 4242,
            PolishStyle = true,
            PreexistingMarkedRange = new TextSpanRange(10, 4),
        };
        string cmdLine = IMEBridgeProtocol.SerializeCommandLine(cmd);
        Assert.EndsWith("\n", cmdLine, StringComparison.Ordinal);
        Assert.True(IMEBridgeProtocol.TryParseCommandLine(cmdLine, out ImePipeCommand? parsedCmd));
        Assert.Equal(cmd, parsedCmd);

        ImePipeResponse resp = new() { Kind = ImeResponseKind.Ack, SessionId = "sess-1", AckKind = "trackCommit", Ok = true, TrackId = "track-1" };
        string respLine = IMEBridgeProtocol.SerializeResponseLine(resp);
        Assert.True(IMEBridgeProtocol.TryParseResponseLine(respLine, out ImePipeResponse? parsedResp));
        Assert.Equal(resp, parsedResp);

        Assert.Equal(@"\\.\pipe\VoiceMore.TSF.2", IMEBridgeProtocol.GetWindowsNamedPipeName(2));

        MonotonicSeqGuard seqGuard = new();
        Assert.True(seqGuard.Accept(1));
        Assert.True(seqGuard.Accept(1));
        Assert.True(seqGuard.Accept(3));
        Assert.False(seqGuard.Accept(2));

        // LiveDraftSession lifecycle: Apply -> TrackCommit -> ReplaceTracked, and focus-loss draft clearing
        CapturedContext notepadCtx = new()
        {
            BundleId = "notepad.exe",
            AppName = "Notepad",
            TargetProcessId = 500,
            FocusedProcessId = 500,
        };
        Assert.True(LiveDraftSession.SupportsLiveCursorDraft(notepadCtx, true, ImeRegistrationState.Enabled, []));
        Assert.False(LiveDraftSession.SupportsLiveCursorDraft(notepadCtx, false, ImeRegistrationState.Enabled, []));
        Assert.False(LiveDraftSession.SupportsLiveCursorDraft(notepadCtx, true, ImeRegistrationState.Installed, []));
        Assert.False(LiveDraftSession.SupportsLiveCursorDraft(notepadCtx with { IsElevatedTarget = true }, true, ImeRegistrationState.Enabled, []));
        Assert.False(LiveDraftSession.SupportsLiveCursorDraft(notepadCtx with { IsPasswordField = true }, true, ImeRegistrationState.Enabled, []));

        MockTsfBridge bridge = new();
        MockContextCapture ctxCap = new(notepadCtx) { TargetIsForeground = true };
        using LiveDraftSession draft = new(notepadCtx, bridge, ctxCap);
        Assert.True(await draft.ApplyAsync("草稿一"));
        Assert.True(draft.HasActiveMarkedDraft);
        Assert.Equal("草稿一", draft.InsertedText);

        // User switches window mid-polish -> CommitAsync MUST clear the draft in original window and return false!
        ctxCap.TargetIsForeground = false;
        Assert.False(await draft.CommitAsync("成稿一"));
        Assert.True(draft.HasLostFocus);
        Assert.True(draft.HasClearedDraftOnFocusLoss);
        Assert.Contains("cancel", bridge.Operations);
    }

    // -------------------------------------------------------------------------
    // 6. AppStatusEvaluator (All 8 levels) & OverviewBannerEvaluator (All 8 banners)
    // -------------------------------------------------------------------------

    [Fact]
    public void AppStatusEvaluator_All8PriorityLevelsAndSettingsCues()
    {
        AppStatusInfo s1 = AppStatusEvaluator.Evaluate(false, ServerConnectionState.Off, ModelCollectionState.None, "http://127.0.0.1:9931");
        Assert.Equal(AppStatusLevel.NoMicPermission, s1.Level);
        Assert.Equal("需要麦克风权限", s1.Text);
        Assert.Equal("Voice More · 需要麦克风权限", s1.TrayTooltip);

        AppStatusInfo s2 = AppStatusEvaluator.Evaluate(true, ServerConnectionState.Off, ModelCollectionState.None, "http://127.0.0.1:9931");
        Assert.Equal(AppStatusLevel.ServerOffline, s2.Level);
        Assert.Equal("llama.cpp 未连接", s2.Text);

        AppStatusInfo s3 = AppStatusEvaluator.Evaluate(true, ServerConnectionState.Wait, ModelCollectionState.None, "http://127.0.0.1:9931");
        Assert.Equal(AppStatusLevel.ServerConnecting, s3.Level);
        Assert.Equal("正在连接", s3.Text);

        AppStatusInfo s4 = AppStatusEvaluator.Evaluate(true, ServerConnectionState.On, ModelCollectionState.Run, "http://127.0.0.1:9931", downloadPercent: 42);
        Assert.Equal(AppStatusLevel.ModelsDownloading, s4.Level);
        Assert.Equal("正在下载模型 42%", s4.Text);
        Assert.Equal(42, s4.DownloadPercent);

        AppStatusInfo s5a = AppStatusEvaluator.Evaluate(true, ServerConnectionState.On, ModelCollectionState.Stop, "http://127.0.0.1:9931");
        AppStatusInfo s5b = AppStatusEvaluator.Evaluate(true, ServerConnectionState.On, ModelCollectionState.Cut, "http://127.0.0.1:9931");
        Assert.Equal(AppStatusLevel.ModelsDownloadIncomplete, s5a.Level);
        Assert.Equal(AppStatusLevel.ModelsDownloadIncomplete, s5b.Level);
        Assert.Equal("模型没下载完", s5a.Text);

        AppStatusInfo s6 = AppStatusEvaluator.Evaluate(true, ServerConnectionState.On, ModelCollectionState.None, "http://127.0.0.1:9931");
        Assert.Equal(AppStatusLevel.ModelsMissing, s6.Level);
        Assert.Equal("还没有模型", s6.Text);

        AppStatusInfo s7 = AppStatusEvaluator.Evaluate(true, ServerConnectionState.On, ModelCollectionState.Ready, "http://127.0.0.1:9931");
        Assert.Equal(AppStatusLevel.ReadyLocal, s7.Level);
        Assert.Equal("就绪 · 本机处理", s7.Text);

        AppStatusInfo s8 = AppStatusEvaluator.Evaluate(true, ServerConnectionState.On, ModelCollectionState.Ready, "http://192.168.1.20:9931");
        Assert.Equal(AppStatusLevel.ReadyRemote, s8.Level);
        Assert.Equal("就绪", s8.Text);

        // Settings Home AI Models cue
        Assert.Equal(new SettingsCueInfo("llama.cpp 未连接", true), AppStatusEvaluator.EvaluateSettingsModelsCue(ServerConnectionState.Off, ModelCollectionState.None));
        Assert.Equal(new SettingsCueInfo("正在连接", false), AppStatusEvaluator.EvaluateSettingsModelsCue(ServerConnectionState.Wait, ModelCollectionState.None));
        Assert.Equal(new SettingsCueInfo("还没有模型", true), AppStatusEvaluator.EvaluateSettingsModelsCue(ServerConnectionState.On, ModelCollectionState.None));
        Assert.Equal(new SettingsCueInfo("正在下载 60%", false), AppStatusEvaluator.EvaluateSettingsModelsCue(ServerConnectionState.On, ModelCollectionState.Run, 60));
        Assert.Equal(new SettingsCueInfo("下载已暂停", false), AppStatusEvaluator.EvaluateSettingsModelsCue(ServerConnectionState.On, ModelCollectionState.Stop));
        Assert.Equal(new SettingsCueInfo("下载中断了", true), AppStatusEvaluator.EvaluateSettingsModelsCue(ServerConnectionState.On, ModelCollectionState.Cut));
        Assert.Null(AppStatusEvaluator.EvaluateSettingsModelsCue(ServerConnectionState.On, ModelCollectionState.Ready));
    }

    [Fact]
    public void OverviewBannerEvaluator_All8PriorityBannersAndAltGrCopy()
    {
        AppSettings unverifiedFn = new();
        AppSettings verifiedFn = unverifiedFn with { HasReceivedRightFn = true };

        // 1. NeedMic
        OverviewBannerInfo? b1 = OverviewBannerEvaluator.Evaluate(unverifiedFn, false, ServerConnectionState.Off, ModelCollectionState.None, ImeRegistrationState.None);
        Assert.Equal(OverviewBannerKind.NeedMic, b1?.Kind);

        // 2. NeedServer (Off & Wait)
        OverviewBannerInfo? b2Off = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.Off, ModelCollectionState.None, ImeRegistrationState.None);
        Assert.Equal(OverviewBannerKind.NeedServer, b2Off?.Kind);
        Assert.Equal("重新连接", b2Off?.PrimaryActionLabel);

        OverviewBannerInfo? b2Wait = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.Wait, ModelCollectionState.None, ImeRegistrationState.None);
        Assert.Equal(OverviewBannerKind.NeedServer, b2Wait?.Kind);
        Assert.Equal("正在连接…", b2Wait?.PrimaryActionLabel);

        // 3. NeedModel
        OverviewBannerInfo? b3 = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.On, ModelCollectionState.None, ImeRegistrationState.None, selectedPack: ModelPackKind.Full);
        Assert.Equal(OverviewBannerKind.NeedModel, b3?.Kind);
        Assert.Contains("5.3 GB", b3!.Description, StringComparison.Ordinal);

        // 4. NeedModelRun
        OverviewBannerInfo? b4 = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.On, ModelCollectionState.Run, ImeRegistrationState.None, downloadedGB: 2.3);
        Assert.Equal(OverviewBannerKind.NeedModelRun, b4?.Kind);
        Assert.Equal("暂停", b4?.PrimaryActionLabel);
        Assert.Contains("2.3 / 5.3 GB", b4!.Description, StringComparison.Ordinal);

        // 5. NeedModelPaused
        OverviewBannerInfo? b5 = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.On, ModelCollectionState.Stop, ImeRegistrationState.None, downloadedGB: 1.5);
        Assert.Equal(OverviewBannerKind.NeedModelPaused, b5?.Kind);
        Assert.Equal("下载已暂停", b5?.Title);

        // 6. NeedModelCut
        OverviewBannerInfo? b6 = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.On, ModelCollectionState.Cut, ImeRegistrationState.None, downloadedGB: 1.5);
        Assert.Equal(OverviewBannerKind.NeedModelCut, b6?.Kind);
        Assert.Equal("下载中断了", b6?.Title);

        // 7. NeedKey (Standard Right Alt vs AltGr Right Ctrl)
        OverviewBannerInfo? b7Std = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.On, ModelCollectionState.Ready, ImeRegistrationState.None, isAltGrKeyboardLayout: false);
        Assert.Equal(OverviewBannerKind.NeedKey, b7Std?.Kind);
        Assert.Equal("改用右 Alt", b7Std?.PrimaryActionLabel);
        Assert.True(b7Std?.IsDismissible);

        OverviewBannerInfo? b7AltGr = OverviewBannerEvaluator.Evaluate(unverifiedFn, true, ServerConnectionState.On, ModelCollectionState.Ready, ImeRegistrationState.None, isAltGrKeyboardLayout: true);
        Assert.Equal(OverviewBannerKind.NeedKey, b7AltGr?.Kind);
        Assert.Equal("改用右 Ctrl", b7AltGr?.PrimaryActionLabel);

        // 8. NeedIme
        OverviewBannerInfo? b8 = OverviewBannerEvaluator.Evaluate(verifiedFn, true, ServerConnectionState.On, ModelCollectionState.Ready, ImeRegistrationState.None);
        Assert.Equal(OverviewBannerKind.NeedIme, b8?.Kind);
        Assert.Equal("安装…", b8?.PrimaryActionLabel);
        Assert.True(b8?.IsDismissible);

        // Ready & IME enabled (or notice dismissed) -> null
        Assert.Null(OverviewBannerEvaluator.Evaluate(verifiedFn, true, ServerConnectionState.On, ModelCollectionState.Ready, ImeRegistrationState.Enabled));
        Assert.Null(OverviewBannerEvaluator.Evaluate(verifiedFn with { HideIMENotice = true }, true, ServerConnectionState.On, ModelCollectionState.Ready, ImeRegistrationState.None));
    }

    // -------------------------------------------------------------------------
    // 7. SoftDeleteUndoController (5 s undo, overwrite commit, dispose commit)
    // -------------------------------------------------------------------------

    [Fact]
    public void SoftDeleteUndoController_UndoTimerOverwriteAndDisposeSemantics()
    {
        FakeTimeProvider fakeTime = new();
        List<long> deletedHistory = [];
        List<long> deletedDict = [];

        using (SoftDeleteUndoController ctrl = new(fakeTime))
        {
            // Undo within 5 s prevents physical deletion
            ctrl.SoftDeleteHistory(10, id => deletedHistory.Add(id));
            Assert.True(ctrl.IsHistoryPendingDelete(10));
            Assert.True(ctrl.ActiveToast?.CanUndo);

            RestoredSoftDeleteInfo? restored = ctrl.UndoPendingDeletion();
            Assert.Equal(new RestoredSoftDeleteInfo(SoftDeleteTargetKind.History, 10), restored);
            Assert.False(ctrl.IsHistoryPendingDelete(10));
            Assert.Empty(deletedHistory);

            // Overwriting with a normal toast physically commits prior pending deletion first
            ctrl.SoftDeleteHistory(42, id => deletedHistory.Add(id));
            Assert.True(ctrl.IsHistoryPendingDelete(42));
            ctrl.ShowToast("已复制");
            Assert.False(ctrl.IsHistoryPendingDelete(42));
            Assert.Equal([42L], deletedHistory.ToArray());
            Assert.False(ctrl.ActiveToast?.CanUndo);

            // 1.8 s normal toast expires cleanly
            fakeTime.Advance(TimeSpan.FromMilliseconds(1800));
            Assert.Null(ctrl.ActiveToast);

            // 5 s undo timer commits dictionary deletion automatically
            ctrl.SoftDeleteDictionaryEntry(7, id => deletedDict.Add(id));
            Assert.True(ctrl.IsDictionaryEntryPendingDelete(7));
            fakeTime.Advance(TimeSpan.FromSeconds(5.0));
            Assert.False(ctrl.IsDictionaryEntryPendingDelete(7));
            Assert.Equal([7L], deletedDict.ToArray());

            // Pending deletion at Dispose is flushed synchronously
            ctrl.SoftDeleteHistory(99, id => deletedHistory.Add(id));
        }

        Assert.Equal([42L, 99L], deletedHistory.ToArray());
    }

    // -------------------------------------------------------------------------
    // 8. DictationPipelineCoordinator End-to-End Scenarios
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Pipeline_EndToEndDictation_StreamingDraftCommitHistoryAndAutoLearn()
    {
        using DatabaseStore db = new(":memory:");
        FakeTimeProvider fakeTime = new();
        MockAudioRecorder recorder = new() { RecordedSamples = CreateSpeechSamples(16_000) };
        CapturedContext ctx = new()
        {
            BundleId = "Code.exe",
            AppName = "VS Code",
            Scene = WritingScene.Code,
            TargetProcessId = 1234,
            FocusedProcessId = 1234,
        };
        MockContextCapture ctxCap = new(ctx);
        MockTextInjector injector = new();
        MockTsfBridge tsf = new();
        MockSystemServices sys = new();
        MockAudioArchiveStore archive = new();
        MockEditObserver observer = new();
        MockSoundFeedback sounds = new();
        MockLlamaClient llama = new()
        {
            NextAsrText = "嗯明天用派森跑一下测试",
            NextLlmText = "明天用 Python 跑一下测试。",
        };
        using StreamingASREngine asrEngine = new(llama, vadSessionFactory: () => new MockVadSession(0.95f));
        RewriteLLMEngine llmEngine = new(llama);

        using DictationPipelineCoordinator pipeline = new(
            recorder, ctxCap, injector, sys, llama,
            tsfBridge: tsf,
            soundFeedback: sounds,
            audioArchive: archive,
            editObserver: observer,
            database: db,
            asrEngine: asrEngine,
            llmEngine: llmEngine,
            timeProvider: fakeTime);

        Assert.True(await pipeline.BeginRecordingAsync(HotkeyMode.Dictation, locked: false));
        Assert.Equal(PipelinePhaseKind.Recording, pipeline.Phase.Kind);
        Assert.Contains(SoundFeedbackEvent.RecordingStart, sounds.PlayedEvents);

        await pipeline.StopAndCommitRecordingAsync();

        // Delivered atomically via TSF in-place commit (not pasted)
        Assert.Contains("commit:明天用 Python 跑一下测试。", tsf.Operations);
        Assert.Empty(injector.PastedTexts);
        Assert.Equal(VoiceBarStateKind.Done, pipeline.CurrentVoiceBarState.Kind);

        // History saved with archived audio
        IReadOnlyList<DictationRecord> history = db.ListHistory();
        Assert.Single(history);
        Assert.Equal("明天用 Python 跑一下测试。", history[0].FinalText);
        Assert.NotEmpty(history[0].AudioFile);

        // Auto-dictionary learning scheduled & writes AutoLearned entry to SQLite
        Assert.Equal("明天用 Python 跑一下测试。", observer.LastObservedText);
        observer.TriggerLearned([new LearnedCorrection("派森", "Python")]);
        IReadOnlyList<DictionaryEntry> learned = db.ListDictionaryEntries();
        Assert.Single(learned);
        Assert.Equal(DictionaryEntrySource.AutoLearned, learned[0].Source);
        Assert.Equal("Python", learned[0].WrittenForm);

        // Done fades out after 160 ms
        fakeTime.Advance(DictationPipelineCoordinator.DoneFadeDuration);
        Assert.Equal(VoiceBarStateKind.Hidden, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal(PipelinePhaseKind.Idle, pipeline.Phase.Kind);
    }

    [Fact]
    public async Task Pipeline_EndToEndTranslation_ShiftLanguageCycleAndPersistence()
    {
        string settingsPath = Path.Combine(_tempRoot, "trans-settings.json");
        SettingsStore settingsStore = new(settingsPath);
        settingsStore.Save(new AppSettings
        {
            TranslationTargetLanguages = ["en", "zh-Hans", "ja"],
            ActiveTranslationLanguageCode = "en",
        });

        using DatabaseStore db = new(":memory:");
        MockAudioRecorder recorder = new() { RecordedSamples = CreateSpeechSamples(16_000) };
        CapturedContext baseCtx = new() { BundleId = "Slack.exe", AppName = "Slack", Scene = WritingScene.Chat, TargetProcessId = 200 };
        MockContextCapture ctxCap = new(baseCtx);
        MockTextInjector injector = new();
        MockSystemServices sys = new();
        MockLlamaClient llama = new()
        {
            NextAsrText = "明天下午三点开会",
            NextLlmText = "明日の午後3時に会議があります。",
        };

        using DictationPipelineCoordinator pipeline = new(
            recorder, ctxCap, injector, sys, llama,
            database: db,
            settingsStore: settingsStore);

        Assert.True(await pipeline.BeginRecordingAsync(HotkeyMode.Translation, locked: true));
        Assert.Equal(VoiceBarStateKind.TranslationRecording, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal("EN", pipeline.CurrentVoiceBarState.TargetLanguageBadge);
        Assert.True(pipeline.CurrentVoiceBarState.ShowShiftLanguageTip);

        // Cycle EN -> zh-Hans -> ja
        TranslationLanguage? c1 = pipeline.CycleTranslationLanguage();
        Assert.Equal("zh-Hans", c1?.Code);
        Assert.Equal("简中", pipeline.CurrentVoiceBarState.TargetLanguageBadge);

        TranslationLanguage? c2 = pipeline.CycleTranslationLanguage();
        Assert.Equal("ja", c2?.Code);
        Assert.Equal("日本語", pipeline.CurrentVoiceBarState.TargetLanguageBadge);
        Assert.Equal("ja", new SettingsStore(settingsPath).Load().ActiveTranslationLanguageCode);

        await pipeline.StopAndCommitRecordingAsync();

        // LLM system prompt received Target language: Japanese and result pasted & persisted with target_language="ja"
        Assert.Contains("Target language: Japanese", llama.LastSystemPrompt, StringComparison.Ordinal);
        Assert.Equal(["明日の午後3時に会議があります。"], injector.PastedTexts.ToArray());
        IReadOnlyList<DictationRecord> history = db.ListHistory();
        Assert.Single(history);
        Assert.Equal(DictationMode.Translation, history[0].Mode);
        Assert.Equal("ja", history[0].TargetLanguage);
    }

    [Fact]
    public async Task Pipeline_EndToEndSelectionEdit_MultiTurnUndoAndReplace()
    {
        using DatabaseStore db = new(":memory:");
        FakeTimeProvider fakeTime = new();
        MockAudioRecorder recorder = new() { RecordedSamples = CreateSpeechSamples(16_000) };
        CapturedContext selCtx = new()
        {
            BundleId = "OUTLOOK.EXE",
            AppName = "Outlook",
            Scene = WritingScene.Email,
            SelectedText = "Can we move tomorrow's meeting?",
            TargetProcessId = 777,
            FocusedProcessId = 777,
        };
        MockContextCapture ctxCap = new(selCtx);
        MockTextInjector injector = new();
        MockSystemServices sys = new();
        MockLlamaClient llama = new();

        using DictationPipelineCoordinator pipeline = new(
            recorder, ctxCap, injector, sys, llama,
            database: db,
            timeProvider: fakeTime);

        // Turn 1
        llama.NextAsrText = "改正式一点";
        llama.NextLlmText = "Would it be possible to reschedule tomorrow's meeting?";
        Assert.True(await pipeline.BeginRecordingAsync(HotkeyMode.Dictation));
        Assert.Equal(VoiceBarStateKind.SelectionEditRecording, pipeline.CurrentVoiceBarState.Kind);
        await pipeline.StopAndCommitRecordingAsync();

        Assert.Equal(PipelinePhaseKind.SelectionPreview, pipeline.Phase.Kind);
        Assert.Equal(VoiceBarStateKind.SelectionEditPreview, pipeline.CurrentVoiceBarState.Kind);
        Assert.NotNull(pipeline.ActiveSelectionEditSession);
        Assert.Equal(1, pipeline.ActiveSelectionEditSession.RoundCount);
        Assert.False(pipeline.ActiveSelectionEditSession.CanUndo);
        Assert.Equal("Would it be possible to reschedule tomorrow's meeting?", pipeline.CurrentVoiceBarState.SelectionEditResult);

        // Turn 2 follow-up
        llama.NextAsrText = "翻译成中文";
        llama.NextLlmText = "请问方便调整明天的会议时间吗？";
        Assert.True(await pipeline.StartSelectionFollowUpRecordingAsync());
        await pipeline.StopAndCommitRecordingAsync();

        Assert.Contains("Round 1 instruction: 改正式一点", llama.LastUserPrompt, StringComparison.Ordinal);
        Assert.Equal(2, pipeline.ActiveSelectionEditSession!.RoundCount);
        Assert.True(pipeline.ActiveSelectionEditSession.CanUndo);
        Assert.Equal("改正式一点 → 翻译成中文", pipeline.ActiveSelectionEditSession.CombinedInstructions);
        Assert.Equal("改正式一点，翻译成中文", pipeline.CurrentVoiceBarState.SelectionEditInstructions);

        // Undo reverts to Turn 1
        Assert.True(pipeline.UndoSelectionEditTurn());
        Assert.Equal(1, pipeline.ActiveSelectionEditSession.RoundCount);
        Assert.False(pipeline.ActiveSelectionEditSession.CanUndo);
        Assert.Equal("Would it be possible to reschedule tomorrow's meeting?", pipeline.ActiveSelectionEditSession.CurrentDraft);
        Assert.False(pipeline.UndoSelectionEditTurn());

        // Turn 2 again then Replace via Enter
        llama.NextAsrText = "再简短一点";
        llama.NextLlmText = "Could we reschedule tomorrow's meeting?";
        Assert.True(await pipeline.StartSelectionFollowUpRecordingAsync());
        await pipeline.StopAndCommitRecordingAsync();

        await pipeline.HandleEnterAsync();
        Assert.Null(pipeline.ActiveSelectionEditSession);
        Assert.Equal(["Could we reschedule tomorrow's meeting?"], injector.PastedTexts.ToArray());
        Assert.Equal(VoiceBarStateKind.Done, pipeline.CurrentVoiceBarState.Kind);

        IReadOnlyList<DictationRecord> history = db.ListHistory();
        Assert.Single(history);
        Assert.Equal(DictationMode.SelectionEdit, history[0].Mode);
        Assert.Equal("Can we move tomorrow's meeting?", history[0].SelectedText);
        Assert.Equal("改正式一点 → 再简短一点", history[0].RawTranscript);
        Assert.Equal("Could we reschedule tomorrow's meeting?", history[0].FinalText);
    }

    [Fact]
    public async Task Pipeline_EndToEndOfflineAudioPreservation_AdminFallback_AndPreflightBlocking()
    {
        using DatabaseStore db = new(":memory:");
        FakeTimeProvider fakeTime = new();
        MockAudioRecorder recorder = new() { RecordedSamples = CreateSpeechSamples(16_000) };
        CapturedContext notepadCtx = new() { BundleId = "Notepad.exe", AppName = "Notepad", TargetProcessId = 300 };
        MockContextCapture ctxCap = new(notepadCtx);
        MockTextInjector injector = new();
        MockSystemServices sys = new();
        MockAudioArchiveStore archive = new();
        MockLlamaClient llama = new() { ThrowAsrUnreachable = true };

        using DictationPipelineCoordinator pipeline = new(
            recorder, ctxCap, injector, sys, llama,
            audioArchive: archive,
            database: db,
            timeProvider: fakeTime)
        {
            // 1. Server offline STILL allows recording so spoken audio is archived to History!
            ServerState = ServerConnectionState.Off,
        };

        Assert.True(await pipeline.BeginRecordingAsync());
        await pipeline.StopAndCommitRecordingAsync();

        Assert.Equal(VoiceBarStateKind.ErrorServerUnreachable, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal(SentenceQueueCoordinator.AsrOfflineSavedToast, pipeline.CurrentVoiceBarState.StatusText);
        Assert.Single(archive.SavedFilenames);

        IReadOnlyList<DictationRecord> history = db.ListHistory();
        Assert.Single(history);
        Assert.True(history[0].IsUnrecognized);
        Assert.Equal(archive.SavedFilenames[0], history[0].AudioFile);

        // Hover pauses auto-dismiss on error toast; unhover restarts 4.2 s dismiss timer.
        pipeline.SetVoiceBarHovered(true);
        fakeTime.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(VoiceBarStateKind.ErrorServerUnreachable, pipeline.CurrentVoiceBarState.Kind);
        pipeline.SetVoiceBarHovered(false);
        fakeTime.Advance(DictationPipelineCoordinator.ErrorToastDuration);
        Assert.Equal(VoiceBarStateKind.Hidden, pipeline.CurrentVoiceBarState.Kind);

        // 2. Elevated admin target copies to clipboard with AdminWindowCopied state
        pipeline.ServerState = ServerConnectionState.On;
        llama.ThrowAsrUnreachable = false;
        llama.NextAsrText = "管理员内容";
        llama.NextLlmText = "管理员内容。";
        ctxCap.NextContext = notepadCtx with { IsElevatedTarget = true };
        sys.ProcessElevated = false;

        Assert.True(await pipeline.BeginRecordingAsync());
        await pipeline.StopAndCommitRecordingAsync();
        Assert.Equal(VoiceBarStateKind.AdminWindowCopied, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal(SentenceQueueCoordinator.AdminCopiedToast, pipeline.CurrentVoiceBarState.StatusText);
        Assert.Equal("管理员内容。", injector.LastCopiedText);

        // 3. Preflight blocks when mic permission denied, and OpenSettings routes to "general" (or Onboarding if open)
        sys.MicPermission = false;
        Assert.False(await pipeline.BeginRecordingAsync());
        Assert.Equal(VoiceBarStateKind.ErrorNoMicPermission, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal(
            new SettingsNavigationTarget(SettingsNavigationDestinationKind.OpenSettingsSubpage, "general"),
            pipeline.TriggerOpenSettingsFromVoiceBar(isOnboardingOpen: false));

        // Missing models routes to "models" or FocusOnboardingWindow when onboarding is open
        sys.MicPermission = true;
        pipeline.ModelState = ModelCollectionState.None;
        Assert.False(await pipeline.BeginRecordingAsync());
        Assert.Equal(VoiceBarStateKind.ErrorNoModels, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal(
            new SettingsNavigationTarget(SettingsNavigationDestinationKind.FocusOnboardingWindow),
            DictationPipelineCoordinator.ResolveOpenSettingsTarget(pipeline.CurrentVoiceBarState, isOnboardingOpen: true));
        Assert.Equal(
            new SettingsNavigationTarget(SettingsNavigationDestinationKind.OpenSettingsSubpage, "models"),
            DictationPipelineCoordinator.ResolveOpenSettingsTarget(pipeline.CurrentVoiceBarState, isOnboardingOpen: false));
    }

    [Fact]
    public async Task Pipeline_TimersKeptRawPolishOfflineFallbackSleepAndTermination()
    {
        using DatabaseStore db = new(":memory:");
        FakeTimeProvider fakeTime = new();
        MockAudioRecorder recorder = new() { RecordedSamples = CreateSpeechSamples(16_000) };
        CapturedContext ctx = new() { BundleId = "Notepad.exe", AppName = "Notepad", TargetProcessId = 400, FocusedProcessId = 400 };
        MockContextCapture ctxCap = new(ctx);
        MockTextInjector injector = new();
        MockTsfBridge tsf = new();
        MockSystemServices sys = new();
        TaskCompletionSource<string> slowLlmGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MockLlamaClient llama = new()
        {
            NextAsrText = "这是原话草稿",
            NextLlmText = "这是润色后的成稿。",
            LlmGate = slowLlmGate,
        };
        using StreamingASREngine asrEngine = new(llama, vadSessionFactory: () => new MockVadSession(0.95f));
        RewriteLLMEngine llmEngine = new(llama);

        using DictationPipelineCoordinator pipeline = new(
            recorder, ctxCap, injector, sys, llama,
            tsfBridge: tsf,
            database: db,
            asrEngine: asrEngine,
            llmEngine: llmEngine,
            timeProvider: fakeTime);

        // 1. Locked recording shows lock hint and retracts it after 2.2 s
        Assert.True(await pipeline.BeginRecordingAsync(HotkeyMode.Dictation, locked: true));
        Assert.True(pipeline.CurrentVoiceBarState.ShowLockHint);
        Assert.Equal("再按右 Fn 结束", pipeline.CurrentVoiceBarState.StatusText);

        // Emit partial streaming audio chunk (8192 samples = 16 frames >= 4800 interim first pass)
        recorder.EmitChunk(CreateSpeechSamples(8_192));

        fakeTime.Advance(DictationPipelineCoordinator.LockAndLangTipDuration);
        Assert.False(pipeline.CurrentVoiceBarState.ShowLockHint);

        // 2. Stop recording -> LLM blocks on gate -> 2.0 s timer reveals slow processing label "润色中"
        Task stopTask = pipeline.StopAndCommitRecordingAsync();
        await Task.Delay(30);
        fakeTime.Advance(DictationPipelineCoordinator.SlowProcessingLabelDelay);
        Assert.True(pipeline.CurrentVoiceBarState.ShowSlowProcessingLabel);
        Assert.Equal("润色中", pipeline.CurrentVoiceBarState.StatusText);

        // User intervenes while LLM is still rewriting -> commits raw text & shows "已保留原话" + "复制成稿"
        await pipeline.HandleUserIntervenedOnDraftAsync();
        slowLlmGate.TrySetResult("这是润色后的成稿。");
        await stopTask;

        Assert.Equal(VoiceBarStateKind.KeptRaw, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal(SentenceQueueCoordinator.KeptRawToast, pipeline.CurrentVoiceBarState.StatusText);
        Assert.Equal("复制成稿", pipeline.CurrentVoiceBarState.ActionButtonText);
        Assert.Equal("这是润色后的成稿。", pipeline.CurrentVoiceBarState.PolishedTextForCopy);

        // Clicking "复制成稿" copies the polished text and switches VoiceBar to Copied
        pipeline.CopyKeptRawFinalText();
        Assert.Equal("这是润色后的成稿。", injector.LastCopiedText);
        Assert.Equal(VoiceBarStateKind.Copied, pipeline.CurrentVoiceBarState.Kind);

        // 3. Polish LLM offline fallback writes raw transcript & displays PolishOfflineToast
        llama.LlmGate = null;
        llama.ThrowLlmUnreachable = true;
        llama.NextAsrText = "原话内容";
        Assert.True(await pipeline.BeginRecordingAsync(HotkeyMode.Dictation, locked: false));
        await pipeline.StopAndCommitRecordingAsync();
        Assert.Equal(VoiceBarStateKind.ErrorServerUnreachable, pipeline.CurrentVoiceBarState.Kind);
        Assert.Equal(SentenceQueueCoordinator.PolishOfflineToast, pipeline.CurrentVoiceBarState.StatusText);
        Assert.Contains("commit:原话内容", tsf.Operations);

        // 4. Sleep/lock cancels active recording cleanly, and PrepareForTerminationAsync flushes soft deletes
        pipeline.ServerState = ServerConnectionState.On;
        llama.ThrowLlmUnreachable = false;
        Assert.True(await pipeline.BeginRecordingAsync(HotkeyMode.Dictation, locked: true));
        await pipeline.HandleSystemSleepOrLockAsync();
        Assert.Equal(PipelinePhaseKind.Idle, pipeline.Phase.Kind);
        Assert.Equal(VoiceBarStateKind.Hidden, pipeline.CurrentVoiceBarState.Kind);

        bool deletedOnExit = false;
        pipeline.SoftDelete.SoftDeleteHistory(55, _ => deletedOnExit = true);
        Assert.True(pipeline.SoftDelete.IsHistoryPendingDelete(55));
        await pipeline.PrepareForTerminationAsync();
        Assert.True(deletedOnExit);
        Assert.False(pipeline.SoftDelete.IsHistoryPendingDelete(55));
    }

    // -------------------------------------------------------------------------
    // Test Doubles & Deterministic FakeTimeProvider
    // -------------------------------------------------------------------------

    private static float[] CreateSpeechSamples(int count)
    {
        float[] samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = (float)(0.25 * Math.Sin(2.0 * Math.PI * 440.0 * i / 16_000.0));
        }

        return samples;
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            FakeTimer timer = new(this, callback, state);
            timer.Change(dueTime, period);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<FakeTimer> due = [];
            lock (_lock)
            {
                _utcNow += delta;
                foreach (FakeTimer t in _timers)
                {
                    if (!t.IsDisposed && t.NextFireUtc.HasValue && t.NextFireUtc.Value <= _utcNow)
                    {
                        t.NextFireUtc = null;
                        due.Add(t);
                    }
                }
            }

            foreach (FakeTimer t in due)
            {
                t.Fire();
            }
        }

        private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? NextFireUtc { get; set; }
            public bool IsDisposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (IsDisposed)
                {
                    return false;
                }

                NextFireUtc = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow() + dueTime;
                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                IsDisposed = true;
                NextFireUtc = null;
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class MockAudioRecorder : IAudioRecorder
    {
        public bool IsRecording { get; private set; }
        public bool IsMonitoringLevel { get; private set; }
        public float[] RecordedSamples { get; set; } = [];

        public event Action<float>? LevelUpdated;
        public event Action<ReadOnlyMemory<float>>? AudioChunkCaptured;

        public Task StartRecordingAsync(AudioCaptureConfig config, CancellationToken cancellationToken = default)
        {
            IsRecording = true;
            LevelUpdated?.Invoke(0.5f);
            return Task.CompletedTask;
        }

        public Task<float[]> StopRecordingAsync(CancellationToken cancellationToken = default)
        {
            IsRecording = false;
            return Task.FromResult(RecordedSamples);
        }

        public void CancelRecording() => IsRecording = false;

        public Task StartLevelMonitorAsync(string deviceUid = "", CancellationToken cancellationToken = default)
        {
            IsMonitoringLevel = true;
            return Task.CompletedTask;
        }

        public void StopLevelMonitor() => IsMonitoringLevel = false;

        public void EmitChunk(float[] chunk) => AudioChunkCaptured?.Invoke(chunk);

        public void Dispose() { }
    }

    private sealed class MockContextCapture(CapturedContext initial) : IContextCapture
    {
        public CapturedContext NextContext { get; set; } = initial;
        public bool TargetIsForeground { get; set; } = true;

        public Task<CapturedContext> CaptureActiveContextAsync(
            DictationMode? requestedMode = null,
            TranslationLanguage? targetLanguage = null,
            IReadOnlyList<AppStyleRule>? styleOverrides = null,
            bool captureSelection = true,
            CancellationToken cancellationToken = default)
        {
            CapturedContext c = NextContext with
            {
                RequestedMode = requestedMode,
                TranslationTargetLanguage = targetLanguage,
                SelectedText = captureSelection ? NextContext.SelectedText : string.Empty,
            };
            return Task.FromResult(c);
        }

        public bool IsTargetForeground(int targetProcessId, nint targetWindowHandle = 0) => TargetIsForeground;

        public IReadOnlyList<RunningAppInfo> GetRunningApps() => [];
    }

    private sealed class MockTextInjector : ITextInjector
    {
        public List<string> PastedTexts { get; } = [];
        public string? LastCopiedText { get; private set; }
        public bool PasteSucceeds { get; set; } = true;

        public Task<bool> InjectViaPasteAsync(string text, CancellationToken cancellationToken = default)
        {
            if (PasteSucceeds)
            {
                PastedTexts.Add(text);
            }

            return Task.FromResult(PasteSucceeds);
        }

        public void CopyToClipboard(string text) => LastCopiedText = text;

        public Task<string?> ReadClipboardTextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(LastCopiedText);
    }

    private sealed class MockTsfBridge : ITsfBridge
    {
        public ImeRegistrationState State { get; set; } = ImeRegistrationState.Enabled;
        public List<string> Operations { get; } = [];

        public event Action<string>? UserInterrupted;
        public event Action<bool, string>? ClientReadyChanged;

        public ImeRegistrationState GetRegistrationState() => State;
        public Task<bool> InstallAndRegisterAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> UninstallAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> StartServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task StopServerAsync() => Task.CompletedTask;

        public Task<bool> PingAsync(string sessionId, int hostPid, int timeoutMs, CancellationToken cancellationToken = default)
        {
            Operations.Add("ping");
            ClientReadyChanged?.Invoke(true, "notepad.exe");
            return Task.FromResult(true);
        }

        public Task<bool> UpdateMarkedAsync(string sessionId, long seq, string text, string targetApp, int hostPid, bool polishStyle = false, TextSpanRange? preexistingMarkedRange = null, CancellationToken cancellationToken = default)
        {
            Operations.Add($"update:{text}");
            return Task.FromResult(true);
        }

        public Task<bool> CommitAsync(string sessionId, string text, string targetApp, TextSpanRange? preexistingMarkedRange = null, CancellationToken cancellationToken = default)
        {
            Operations.Add($"commit:{text}");
            return Task.FromResult(true);
        }

        public Task<bool> CommitCurrentAsync(string sessionId, string targetApp, CancellationToken cancellationToken = default)
        {
            Operations.Add("commitCurrent");
            return Task.FromResult(true);
        }

        public Task<bool> CancelAsync(string sessionId, string targetApp, CancellationToken cancellationToken = default)
        {
            Operations.Add("cancel");
            return Task.FromResult(true);
        }

        public Task<bool> TrackCommitAsync(string sessionId, string trackId, string rawText, string targetApp, CancellationToken cancellationToken = default)
        {
            Operations.Add($"trackCommit:{trackId}:{rawText}");
            return Task.FromResult(true);
        }

        public Task<bool> ReplaceTrackedAsync(string sessionId, string trackId, string polishedText, string targetApp, CancellationToken cancellationToken = default)
        {
            Operations.Add($"replaceTracked:{trackId}:{polishedText}");
            return Task.FromResult(true);
        }

        public void SimulateUserInterrupted(string sessionId) => UserInterrupted?.Invoke(sessionId);

        public void Dispose() { }
    }

    private sealed class MockSystemServices : ISystemServices
    {
        public bool MicPermission { get; set; } = true;
        public bool ProcessElevated { get; set; }
        public bool AltGrLayout { get; set; }
        public bool LaunchAtLogin { get; set; }

        public event Action? SystemSuspendingOrLocking;
        public event Action? SystemResumedOrUnlocked;

        public bool HasMicrophonePermission() => MicPermission;
        public bool IsProcessElevated() => ProcessElevated;
        public bool IsAltGrKeyboardLayout() => AltGrLayout;
        public bool GetLaunchAtLoginEnabled() => LaunchAtLogin;
        public bool SetLaunchAtLoginEnabled(bool enabled) { LaunchAtLogin = enabled; return true; }
        public void RestartAsAdministrator() { }
        public void OpenMicrophonePrivacySettings() { }
        public void OpenLanguageSettings() { }
        public void OpenUrl(string url) { }
        public void ShowModelReadyNotification(string title, string body) { }
        public void TriggerSleep() => SystemSuspendingOrLocking?.Invoke();
        public void TriggerWake() => SystemResumedOrUnlocked?.Invoke();
    }

    private sealed class MockAudioArchiveStore : IAudioArchiveStore
    {
        private int _counter;
        public string ArchiveDirectory => Path.GetTempPath();
        public List<string> SavedFilenames { get; } = [];

        public string? ResolveFilePath(string filename) => Path.Combine(ArchiveDirectory, filename);

        public Task<AudioArchiveSaveResult> SaveAndEnforceBudgetAsync(ReadOnlyMemory<float> samples, int sampleRate = 16000, long maxDiskBytes = 524288000, CancellationToken cancellationToken = default)
        {
            string name = $"rec-{++_counter}.m4a";
            SavedFilenames.Add(name);
            return Task.FromResult(new AudioArchiveSaveResult(name, []));
        }

        public Task<float[]> LoadSamples16kMonoAsync(string filename, CancellationToken cancellationToken = default) => Task.FromResult(Array.Empty<float>());
        public Task<IReadOnlyList<float>> ComputeWaveformBarsAsync(string filename, int barCount = 56, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<float>>([]);
        public void Delete(string filename) => SavedFilenames.Remove(filename);
        public void Delete(IEnumerable<string> filenames) { foreach (string f in filenames) SavedFilenames.Remove(f); }
        public void DeleteAll() => SavedFilenames.Clear();
        public long GetTotalDiskBytes() => 0;
        public IReadOnlyList<string> EnforceDiskBudget(long maxBytes, IReadOnlySet<string>? protectedFilenames = null) => [];
    }

    private sealed class MockEditObserver : IPostDictationEditObserver
    {
        private Action<IReadOnlyList<LearnedCorrection>>? _callback;
        public string? LastObservedText { get; private set; }

        public void ScheduleObservation(int targetProcessId, string bundleId, string insertedText, Action<IReadOnlyList<LearnedCorrection>> onLearned, IReadOnlyList<double>? checkpointsSeconds = null)
        {
            LastObservedText = insertedText;
            _callback = onLearned;
        }

        public void TriggerLearned(IReadOnlyList<LearnedCorrection> corrections) => _callback?.Invoke(corrections);
        public void Cancel() => _callback = null;
        public void Dispose() { }
    }

    private sealed class MockSoundFeedback : ISoundFeedback
    {
        public List<SoundFeedbackEvent> PlayedEvents { get; } = [];
        public void Play(SoundFeedbackEvent soundEvent, bool enabled) { if (enabled) PlayedEvents.Add(soundEvent); }
        public void Dispose() { }
    }

    private sealed class MockVadSession(float probability) : IVadSession
    {
        public float FeedFrame(ReadOnlySpan<float> frame512) => probability;
        public void Reset() { }
        public void Dispose() { }
    }

    private sealed class MockLlamaClient : ILlamaCppClient
    {
        public string NextAsrText { get; set; } = string.Empty;
        public string NextLlmText { get; set; } = string.Empty;
        public bool ThrowAsrUnreachable { get; set; }
        public bool ThrowLlmUnreachable { get; set; }
        public TaskCompletionSource<string>? LlmGate { get; set; }
        public string LastSystemPrompt { get; private set; } = string.Empty;
        public string LastUserPrompt { get; private set; } = string.Empty;

        public Task<LlamaHealthResult> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult(new LlamaHealthResult(LlamaHealthState.Ready));

        public Task<IReadOnlyList<LlamaModelInfo>> ListModelsAsync(string baseUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LlamaModelInfo>>([]);

        public Task StartModelDownloadAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LoadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnloadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async IAsyncEnumerable<LlamaSseEvent> StreamModelEventsAsync(string baseUrl, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<LlamaTranscriptionResult> TranscribeAsync(string baseUrl, string modelId, ReadOnlyMemory<float> samples16kMono, string? prompt = null, string? language = null, CancellationToken cancellationToken = default)
        {
            if (ThrowAsrUnreachable)
            {
                throw new LlamaCppException(LlamaCppErrorKind.ServerUnreachable, "Mock offline");
            }

            return Task.FromResult(new LlamaTranscriptionResult(NextAsrText, 45));
        }

        public async Task<LlamaChatCompletionResult> CompleteChatAsync(string baseUrl, string modelId, string systemPrompt, string userPrompt, int maxTokens, double temperature = 0, bool enableThinking = false, CancellationToken cancellationToken = default)
        {
            LastSystemPrompt = systemPrompt;
            LastUserPrompt = userPrompt;
            if (ThrowLlmUnreachable)
            {
                throw new LlamaCppException(LlamaCppErrorKind.ServerUnreachable, "Mock LLM offline");
            }

            if (LlmGate is not null)
            {
                string gated = await LlmGate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return new LlamaChatCompletionResult(gated, 85);
            }

            return new LlamaChatCompletionResult(NextLlmText, 85);
        }
    }
}
