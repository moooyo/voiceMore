using System.Runtime.InteropServices;
using System.Threading.Channels;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Input;

/// <summary>
/// Immutable keyboard event captured by <see cref="Win32HotkeyMonitor"/> during a
/// <see cref="MarkedDraftKeyGate{TEvent}"/> drain window for strict FIFO synthetic replay.
/// </summary>
public readonly record struct BufferedWin32KeyEvent(
    ushort VirtualKey,
    ushort ScanCode,
    bool IsExtended,
    bool IsKeyUp);

/// <summary>
/// Global Windows keyboard monitor combining a low-level keyboard hook (<c>WH_KEYBOARD_LL</c>)
/// and a hidden <c>HWND_MESSAGE</c> Raw Input sink (<c>RIDEV_INPUTSINK</c>) on a dedicated
/// background Win32 message-pump thread.
/// <para>
/// Design invariants:
/// <list type="bullet">
/// <item>Hook and Raw Input callbacks execute in sub-millisecond time and NEVER block on I/O or UI;
/// all subscriber notifications and <c>SendInput</c> replays run off the hook thread.</item>
/// <item>Events stamped with <see cref="Win32Native.SyntheticEventMarker"/> (<c>0x564D4F52</c>) are
/// ignored immediately so VoiceMore's own paste and FIFO replays never re-enter.</item>
/// <item>Unknown vendor keyboard scancodes (with no standard VK / <c>0xFF</c>) received via Raw Input
/// map seamlessly to <see cref="ModifierFlags.RightFn"/>.</item>
/// <item><c>Esc</c>, <c>Enter</c>, and standalone <c>Shift</c> are consumed strictly when the state
/// machine explicitly requests consumption; all other keys pass straight through.</item>
/// </list>
/// </para>
/// </summary>
public sealed class Win32HotkeyMonitor : IHotkeyMonitor
{
    private const uint AltGrSyntheticLeftCtrlScanCode = 0x021Du;
    private const double StaleModifierCheckThresholdSeconds = 1.5;

    private readonly object _stateLock = new();
    private readonly object _lifecycleLock = new();

    private readonly MultiModeHotkeyStateMachine _stateMachine;
    private readonly HotkeyRecorderSession _recorderSession = new();
    private readonly MarkedDraftKeyGateController<BufferedWin32KeyEvent> _keyGate;
    private readonly TimeProvider _timeProvider;
    private readonly Func<int, bool> _physicalKeyDownProbe;

    private readonly Win32Native.HookProc _hookProc;
    private readonly nint _hookProcPtr;
    private readonly Win32Native.WndProcDelegate _wndProc;
    private readonly nint _wndProcPtr;

    private readonly Channel<Action> _dispatchChannel;
    private readonly Task _dispatchTask;

    private readonly HashSet<int> _pressedNonModifierKeys = [];
    private readonly HashSet<int> _consumedShiftVks = [];
    private readonly HashSet<int> _consumedAltVks = [];
    private readonly HashSet<int> _consumedNonModifierVks = [];
    private readonly Dictionary<ModifierFlags, double> _modifierDownTimestamps = [];

    private IReadOnlyList<ShortcutBinding> _recorderDictationBindings = [];
    private IReadOnlyList<ShortcutBinding> _recorderTranslationBindings = [];
    private Action<HotkeyValidationResult>? _recorderResultCallback;

    private ModifierFlags _pressedModifiers = ModifierFlags.None;
    private bool _isSuspended;
    private bool _shouldInterceptEscape;
    private bool _shouldInterceptEnter;
    private bool _shouldInterceptStandaloneShift;
    private bool _observeUserKeyDown;

    private Thread? _pumpThread;
    private uint _pumpThreadId;
    private nint _hookHandle;
    private nint _rawInputHwnd;
    private volatile bool _isRunning;
    private bool _disposed;

    public event Action<HotkeyEvent>? HotkeyTriggered;
    public event Action? EscapePressed;
    public event Action? EnterPressed;
    public event Action? StandaloneShiftPressed;
    public event Action<ushort, bool>? RightFnReceived;
    public event Action<RawKeyInputEvent>? RawKeyCaptured;

    /// <summary>Fired when a non-hotkey user keyDown occurs while <see cref="ObserveUserKeyDown"/> is enabled.</summary>
    public event Action? UserKeyDownObserved;

    /// <summary>Fired when the first editing key enters the marked-draft FIFO buffer (generation, targetPid, targetHwnd).</summary>
    public event Action<ulong, int, nint>? MarkedDraftKeyBuffered;

    /// <summary>Fired when <see cref="BeginRecorderCapture"/> produces a validation result from <see cref="HotkeyRecorderValidator"/>.</summary>
    public event Action<HotkeyValidationResult>? RecorderValidationCompleted;

    public bool IsRunning => _isRunning;

    public bool IsSuspended
    {
        get
        {
            lock (_stateLock)
            {
                return _isSuspended;
            }
        }
        set
        {
            bool shouldResetGate = false;
            lock (_stateLock)
            {
                if (_isSuspended == value)
                {
                    return;
                }

                _isSuspended = value;
                if (value)
                {
                    _stateMachine.Reset();
                    ClearLiveKeyTrackingLocked();
                    shouldResetGate = true;
                }
            }

            if (shouldResetGate)
            {
                _keyGate.Reset(replayIfTargetStillFocused: true);
            }
        }
    }

    public bool ShouldInterceptEscape
    {
        get
        {
            lock (_stateLock)
            {
                return _shouldInterceptEscape;
            }
        }
        set
        {
            lock (_stateLock)
            {
                _shouldInterceptEscape = value;
            }
        }
    }

    public bool ShouldInterceptEnter
    {
        get
        {
            lock (_stateLock)
            {
                return _shouldInterceptEnter;
            }
        }
        set
        {
            lock (_stateLock)
            {
                _shouldInterceptEnter = value;
            }
        }
    }

    public bool ShouldInterceptStandaloneShift
    {
        get
        {
            lock (_stateLock)
            {
                return _shouldInterceptStandaloneShift;
            }
        }
        set
        {
            lock (_stateLock)
            {
                _shouldInterceptStandaloneShift = value;
                _stateMachine.CanCycleTranslationLanguage = value;
            }
        }
    }

    public bool ObserveUserKeyDown
    {
        get
        {
            lock (_stateLock)
            {
                return _observeUserKeyDown;
            }
        }
        set
        {
            lock (_stateLock)
            {
                _observeUserKeyDown = value;
            }
        }
    }

    public bool IsRecorderCaptureMode
    {
        get
        {
            lock (_stateLock)
            {
                return _recorderSession.IsListening;
            }
        }
    }

    public HotkeyMode? RecorderTargetAction
    {
        get
        {
            lock (_stateLock)
            {
                return _recorderSession.TargetAction;
            }
        }
    }

    public bool IsMarkedDraftKeyGateArmed => _keyGate.IsArmed;
    public bool IsMarkedDraftKeyGateDraining => _keyGate.IsDraining;

    public Win32HotkeyMonitor(
        HotkeyActivationMode activationMode = HotkeyActivationMode.HoldAndDoubleTapLock,
        IReadOnlyList<ShortcutBinding>? dictationShortcuts = null,
        IReadOnlyList<ShortcutBinding>? translationShortcuts = null,
        Func<int, nint, bool>? isTargetFrontmost = null,
        TimeProvider? timeProvider = null,
        Action<IReadOnlyList<BufferedWin32KeyEvent>>? replayAction = null,
        Func<int, bool>? physicalKeyDownProbe = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _physicalKeyDownProbe = physicalKeyDownProbe ?? DefaultPhysicalKeyDownProbe;

        _stateMachine = new MultiModeHotkeyStateMachine(
            activationMode: activationMode,
            dictationShortcuts: dictationShortcuts,
            translationShortcuts: translationShortcuts)
        {
            CanCycleTranslationLanguage = false,
        };

        Action<IReadOnlyList<BufferedWin32KeyEvent>> effectiveReplay = replayAction ?? ReplayBufferedEventsViaSendInput;
        _keyGate = new MarkedDraftKeyGateController<BufferedWin32KeyEvent>(
            isTargetFrontmost: isTargetFrontmost,
            replayAction: events => EnqueueDispatch(() => effectiveReplay(events)),
            timeProvider: _timeProvider);

        _hookProc = KeyboardHookCallback;
        _hookProcPtr = Marshal.GetFunctionPointerForDelegate(_hookProc);
        _wndProc = RawInputWindowProc;
        _wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProc);

        _dispatchChannel = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        _dispatchTask = Task.Run(RunDispatchLoopAsync);
    }

    public void UpdateConfiguration(
        HotkeyActivationMode activationMode,
        IReadOnlyList<ShortcutBinding> dictationShortcuts,
        IReadOnlyList<ShortcutBinding> translationShortcuts)
    {
        ArgumentNullException.ThrowIfNull(dictationShortcuts);
        ArgumentNullException.ThrowIfNull(translationShortcuts);

        lock (_stateLock)
        {
            _stateMachine.ActivationMode = activationMode;
            _stateMachine.DictationShortcuts = dictationShortcuts.ToArray();
            _stateMachine.TranslationShortcuts = translationShortcuts.ToArray();
            _stateMachine.Reset();
            ClearLiveKeyTrackingLocked();
        }
    }

    public void ForceIdle()
    {
        lock (_stateLock)
        {
            _stateMachine.ForceIdle();
            _consumedShiftVks.Clear();
            _consumedNonModifierVks.Clear();
            _pressedNonModifierKeys.Clear();
        }
    }

    public void ForceLocked(HotkeyMode mode)
    {
        lock (_stateLock)
        {
            _stateMachine.ForceLocked(mode);
            _consumedShiftVks.Clear();
            _consumedNonModifierVks.Clear();
        }
    }

    /// <summary>
    /// Enters shortcut recorder capture mode, routing all incoming keyboard and Raw Input vendor Fn
    /// events to <see cref="HotkeyRecorderValidator"/> without firing global dictation triggers.
    /// </summary>
    public void BeginRecorderCapture(
        HotkeyMode targetAction,
        IReadOnlyList<ShortcutBinding>? dictationBindings = null,
        IReadOnlyList<ShortcutBinding>? translationBindings = null,
        Action<HotkeyValidationResult>? onValidationResult = null)
    {
        lock (_stateLock)
        {
            _recorderDictationBindings = dictationBindings is not null
                ? dictationBindings.ToArray()
                : _stateMachine.DictationShortcuts;
            _recorderTranslationBindings = translationBindings is not null
                ? translationBindings.ToArray()
                : _stateMachine.TranslationShortcuts;
            _recorderResultCallback = onValidationResult;
            _stateMachine.Reset();
            ClearLiveKeyTrackingLocked();
            _recorderSession.BeginListening(targetAction);
        }

        _keyGate.Reset(replayIfTargetStillFocused: true);
    }

    /// <summary>Exits shortcut recorder capture mode and clears pending modifier chord state.</summary>
    public void CancelRecorderCapture()
    {
        lock (_stateLock)
        {
            _recorderSession.Cancel();
            _recorderResultCallback = null;
            ClearLiveKeyTrackingLocked();
        }
    }

    /// <summary>
    /// Arms or disarms the marked-draft FIFO key buffering gate with 250 ms watchdog protection.
    /// </summary>
    public void SetMarkedDraftKeyGateArmed(bool enabled, int targetProcessId = 0, nint targetWindowHandle = 0) =>
        _keyGate.SetArmed(enabled, targetProcessId, targetWindowHandle);

    /// <summary>
    /// Exits the marked-draft drain window and replays (or discards) buffered key events in FIFO order.
    /// </summary>
    public void FlushBufferedKeyEvents(bool replay, ulong? expectedGeneration = null, bool verifyTargetFocus = false) =>
        _ = _keyGate.FlushBufferedKeyEvents(replay, expectedGeneration, verifyTargetFocus);

    public void Start()
    {
        ManualResetEventSlim? readyEvent = null;
        Thread? threadToStart = null;

        lock (_lifecycleLock)
        {
            if (_disposed || _pumpThread is not null)
            {
                return;
            }

            readyEvent = new ManualResetEventSlim(false);
            ManualResetEventSlim capturedReady = readyEvent;
            threadToStart = new Thread(() => RunMessagePump(capturedReady))
            {
                IsBackground = true,
                Priority = ThreadPriority.Highest,
                Name = "VoiceMore.HotkeyMonitor",
            };
            _pumpThread = threadToStart;
        }

        threadToStart.Start();
        try
        {
            readyEvent.Wait(TimeSpan.FromSeconds(3));
        }
        finally
        {
            readyEvent.Dispose();
        }
    }

    public void Stop()
    {
        Thread? threadToJoin;
        uint threadIdToQuit;
        nint hwndToClose;

        lock (_lifecycleLock)
        {
            threadToJoin = _pumpThread;
            threadIdToQuit = _pumpThreadId;
            hwndToClose = _rawInputHwnd;
            _pumpThread = null;
            _pumpThreadId = 0;
        }

        lock (_stateLock)
        {
            _stateMachine.Reset();
            _recorderSession.Cancel();
            _recorderResultCallback = null;
            ClearLiveKeyTrackingLocked();
        }

        _keyGate.Reset(replayIfTargetStillFocused: true);

        if (hwndToClose != 0)
        {
            _ = Win32Native.PostMessageW(hwndToClose, Win32Native.WM_CLOSE, 0, 0);
        }

        if (threadIdToQuit != 0)
        {
            _ = Win32Native.PostThreadMessageW(threadIdToQuit, Win32Native.WM_QUIT, 0, 0);
        }

        if (threadToJoin is not null && !ReferenceEquals(Thread.CurrentThread, threadToJoin))
        {
            _ = threadToJoin.Join(TimeSpan.FromSeconds(2));
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Stop();
        _keyGate.Dispose();
        _dispatchChannel.Writer.TryComplete();
        try
        {
            _ = _dispatchTask.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Ignore shutdown wait errors.
        }
    }

    /// <summary>
    /// Processes a low-level keyboard event and returns <see langword="true"/> if the hook should
    /// consume (swallow) the keystroke instead of passing it to the foreground application.
    /// </summary>
    internal bool ProcessKeyboardHookEvent(
        uint vkCode,
        uint scanCode,
        uint flags,
        bool isKeyDown,
        nuint extraInfo,
        double? nowSeconds = null,
        bool reconcilePhysicalModifiers = false)
    {
        // Rule 1: Immediately ignore VoiceMore's own synthetic SendInput keystrokes (paste & FIFO replay).
        if (extraInfo == Win32Native.SyntheticEventMarkerPtr)
        {
            return false;
        }

        // Ignore Windows's fake LControl event (scancode 0x021D) injected immediately before Right Alt on AltGr layouts.
        if (vkCode == ShortcutBinding.VkLControl && scanCode == AltGrSyntheticLeftCtrlScanCode)
        {
            return false;
        }

        double now = nowSeconds ?? GetMonotonicSeconds();
        bool isExtended = (flags & Win32Native.LLKHF_EXTENDED) != 0;

        // Vendor drivers that deliver an unknown Fn key directly through WH_KEYBOARD_LL (VK 0 / 0xFF).
        if (IsUnknownVendorFnKey(vkCode, (ushort)(scanCode & 0xFFFFu), isExtended, isE1: false))
        {
            return ProcessUnknownFnEvent((ushort)(scanCode & 0xFFFFu), isExtended, isKeyDown, now);
        }

        int normalizedVk = NormalizeVirtualKey((int)vkCode, scanCode, isExtended);
        bool isModifierKey = ShortcutBinding.IsModifierVirtualKey(normalizedVk) && normalizedVk != ShortcutBinding.VkCapital;
        ModifierFlags modifierFlag = isModifierKey
            ? ShortcutBinding.ModifierFlagForVirtualKey(normalizedVk)
            : ModifierFlags.None;

        List<Action>? toDispatch = null;
        bool shouldConsume = false;

        lock (_stateLock)
        {
            if (reconcilePhysicalModifiers && isKeyDown)
            {
                ReconcileStaleModifiersLocked(now, excludeFlag: modifierFlag);
            }

            if (isModifierKey)
            {
                bool wasDown = (_pressedModifiers & modifierFlag) != 0;
                bool modifierStateChanged;
                if (isKeyDown)
                {
                    _pressedModifiers |= modifierFlag;
                    _modifierDownTimestamps[modifierFlag] = now;
                    modifierStateChanged = !wasDown;
                }
                else
                {
                    _pressedModifiers &= ~modifierFlag;
                    _modifierDownTimestamps.Remove(modifierFlag);
                    modifierStateChanged = wasDown;
                }

                // Emit RawKeyCaptured for non-repeat transitions (and always on keyUp).
                if (modifierStateChanged || !isKeyDown)
                {
                    RawKeyInputEvent rawEvent = new(
                        VirtualKey: normalizedVk,
                        ScanCode: (ushort)(scanCode & 0xFFFFu),
                        IsExtended: isExtended,
                        IsKeyDown: isKeyDown,
                        ActiveModifiers: _pressedModifiers,
                        IsUnknownFnScanCode: false);
                    QueueRawKeyCapture(ref toDispatch, rawEvent);

                    if (_recorderSession.IsListening)
                    {
                        HandleRecorderKeyLocked(rawEvent, ref toDispatch);
                        // Pass modifiers through during capture so OS modifier state never sticks.
                        shouldConsume = false;
                        goto Finish;
                    }
                }

                if (_isSuspended)
                {
                    shouldConsume = false;
                    goto Finish;
                }

                if (!modifierStateChanged)
                {
                    // Drop Windows auto-repeat WM_KEYDOWN on held modifier keys, but keep consuming
                    // repeated Shift or Alt downs if the initial press was consumed by VoiceMore.
                    shouldConsume = isKeyDown && (_consumedShiftVks.Contains(normalizedVk) || _consumedAltVks.Contains(normalizedVk));
                    goto Finish;
                }

                bool isShiftKey = IsShiftVirtualKey(normalizedVk);
                bool isAltKey = IsAltVirtualKey(normalizedVk);
                bool consumeThisShiftDown = false;
                if (isShiftKey && isKeyDown && _shouldInterceptStandaloneShift && _stateMachine.ShouldInterceptStandaloneShift)
                {
                    ModifierFlags remainingMods = RemoveActiveBindingModifiersLocked(_pressedModifiers);
                    AuxiliaryKeyRoutingResult aux = MultiModeHotkeyStateMachine.RouteAuxiliaryKey(
                        virtualKey: normalizedVk,
                        activeModifiers: remainingMods,
                        phaseKind: PipelinePhaseKind.Recording,
                        isRecordingTranslation: _stateMachine.IsRecordingTranslation,
                        canCycleTranslationLanguage: _shouldInterceptStandaloneShift,
                        isInitialTranslationShiftHeld: !_stateMachine.ShouldInterceptStandaloneShift);
                    if (aux.Action == AuxiliaryKeyAction.CycleTranslationLanguage && aux.ShouldConsume)
                    {
                        _consumedShiftVks.Add(normalizedVk);
                        consumeThisShiftDown = true;
                    }
                }

                HotkeyDispatchAction modAction = _stateMachine.ProcessFlagsChanged(
                    keyCode: normalizedVk,
                    flags: _pressedModifiers,
                    now: now);

                QueueDispatchAction(modAction, ref toDispatch);

                // Consume Alt down/up when Alt directly triggers a VoiceMore hotkey so Windows
                // DefWindowProc never activates the foreground window's menu bar (SC_KEYMENU),
                // which would otherwise swallow subsequent Ctrl+V paste injection.
                bool consumeThisAlt = false;
                if (isAltKey)
                {
                    if (isKeyDown && modAction.Kind != HotkeyDispatchActionKind.None)
                    {
                        _consumedAltVks.Add(normalizedVk);
                        consumeThisAlt = true;
                    }
                    else if (!isKeyDown && _consumedAltVks.Remove(normalizedVk))
                    {
                        consumeThisAlt = true;
                    }
                }

                if (isShiftKey && !isKeyDown && _consumedShiftVks.Remove(normalizedVk))
                {
                    shouldConsume = true;
                }
                else
                {
                    shouldConsume = consumeThisShiftDown || consumeThisAlt || modAction.ShouldConsume;
                }

                goto Finish;
            }

            // Non-modifier key path.
            if (!isKeyDown)
            {
                _pressedNonModifierKeys.Remove(normalizedVk);

                RawKeyInputEvent rawUp = new(
                    VirtualKey: normalizedVk,
                    ScanCode: (ushort)(scanCode & 0xFFFFu),
                    IsExtended: isExtended,
                    IsKeyDown: false,
                    ActiveModifiers: _pressedModifiers,
                    IsUnknownFnScanCode: false);
                QueueRawKeyCapture(ref toDispatch, rawUp);

                if (_recorderSession.IsListening)
                {
                    HandleRecorderKeyLocked(rawUp, ref toDispatch);
                    shouldConsume = _consumedNonModifierVks.Remove(normalizedVk);
                    goto Finish;
                }

                if (_consumedNonModifierVks.Remove(normalizedVk))
                {
                    shouldConsume = true;
                    goto Finish;
                }

                if (_isSuspended)
                {
                    shouldConsume = false;
                    goto Finish;
                }

                if (_keyGate.IsDraining)
                {
                    shouldConsume = _keyGate.HandleKeyUp(
                        normalizedVk,
                        isActiveTap: true,
                        () => new BufferedWin32KeyEvent((ushort)normalizedVk, (ushort)(scanCode & 0xFFFFu), isExtended, IsKeyUp: true));
                }

                goto Finish;
            }

            // Non-modifier keyDown path.
            bool isAutorepeat = !_pressedNonModifierKeys.Add(normalizedVk);

            if (!isAutorepeat)
            {
                RawKeyInputEvent rawDown = new(
                    VirtualKey: normalizedVk,
                    ScanCode: (ushort)(scanCode & 0xFFFFu),
                    IsExtended: isExtended,
                    IsKeyDown: true,
                    ActiveModifiers: _pressedModifiers,
                    IsUnknownFnScanCode: false);
                QueueRawKeyCapture(ref toDispatch, rawDown);

                if (_recorderSession.IsListening)
                {
                    HandleRecorderKeyLocked(rawDown, ref toDispatch);
                    _consumedNonModifierVks.Add(normalizedVk);
                    shouldConsume = true;
                    goto Finish;
                }
            }
            else if (_recorderSession.IsListening)
            {
                shouldConsume = true;
                goto Finish;
            }

            if (_isSuspended)
            {
                shouldConsume = false;
                goto Finish;
            }

            if (_keyGate.IsDraining)
            {
                if (isAutorepeat)
                {
                    shouldConsume = _keyGate.ShouldDropAutorepeat(normalizedVk);
                    goto Finish;
                }

                (MarkedDraftKeyDownDecision drainDecision, _, _, _) = _keyGate.HandleKeyDown(
                    keyCode: normalizedVk,
                    modifiers: _pressedModifiers,
                    isActiveTap: true,
                    isAutorepeat: false,
                    makeEvent: () => new BufferedWin32KeyEvent((ushort)normalizedVk, (ushort)(scanCode & 0xFFFFu), isExtended, IsKeyUp: false));
                shouldConsume = drainDecision == MarkedDraftKeyDownDecision.BufferWhileDraining;
                goto Finish;
            }

            if (isAutorepeat)
            {
                shouldConsume = _consumedNonModifierVks.Contains(normalizedVk);
                goto Finish;
            }

            PipelinePhaseKind effectivePhase = _shouldInterceptEnter
                ? PipelinePhaseKind.SelectionPreview
                : (_shouldInterceptEscape ? PipelinePhaseKind.Transcribing : PipelinePhaseKind.Idle);
            bool hasQueued = _shouldInterceptEscape && !_shouldInterceptEnter;

            HotkeyDispatchAction keyAction = _stateMachine.ProcessKeyDown(
                keyCode: normalizedVk,
                flags: _pressedModifiers,
                now: now,
                pipelinePhase: effectivePhase,
                hasQueuedSentences: hasQueued);

            if (keyAction.Kind != HotkeyDispatchActionKind.None)
            {
                if (keyAction.Kind == HotkeyDispatchActionKind.CancelRecording)
                {
                    _keyGate.SetArmed(false);
                }
                else if (keyAction.Kind == HotkeyDispatchActionKind.EscapePressed)
                {
                    if (!keyAction.ShouldConsume)
                    {
                        // Idle Escape when VoiceMore is not intercepting Esc: do not fire or consume;
                        // check armed marked-draft gate or pass straight through to the foreground app.
                        shouldConsume = TryHandleArmedGateKeyDownLocked(
                            normalizedVk,
                            (ushort)(scanCode & 0xFFFFu),
                            isExtended,
                            ref toDispatch);
                        goto Finish;
                    }

                    _keyGate.SetArmed(false);
                }

                QueueDispatchAction(keyAction, ref toDispatch);
                shouldConsume = keyAction.ShouldConsume;
                if (shouldConsume)
                {
                    _consumedNonModifierVks.Add(normalizedVk);
                }

                goto Finish;
            }

            shouldConsume = TryHandleArmedGateKeyDownLocked(
                normalizedVk,
                (ushort)(scanCode & 0xFFFFu),
                isExtended,
                ref toDispatch);

        Finish: ;
        }

        DispatchQueued(toDispatch);
        return shouldConsume;
    }

    /// <summary>
    /// Processes a Raw Input keyboard packet (<c>WM_INPUT</c>) to detect unknown vendor Fn scancodes
    /// that carry no standard virtual-key mapping (<c>VKey == 0</c> or <c>0xFF</c>).
    /// </summary>
    internal bool ProcessRawKeyboardInput(
        ushort vkey,
        ushort makeCode,
        ushort rawFlags,
        nint deviceHandle,
        uint extraInformation,
        double? nowSeconds = null)
    {
        // Synthetic SendInput events arrive in WM_INPUT with hDevice == 0 or our VMOR marker.
        if (deviceHandle == 0 || extraInformation == Win32Native.SyntheticEventMarker)
        {
            return false;
        }

        bool isKeyDown = (rawFlags & Win32Native.RI_KEY_BREAK) == 0;
        bool isExtended = (rawFlags & Win32Native.RI_KEY_E0) != 0;
        bool isE1 = (rawFlags & Win32Native.RI_KEY_E1) != 0;

        if (!IsUnknownVendorFnKey(vkey, makeCode, isExtended, isE1))
        {
            return false;
        }

        double now = nowSeconds ?? GetMonotonicSeconds();
        _ = ProcessUnknownFnEvent(makeCode, isExtended, isKeyDown, now);
        return true;
    }

    private bool ProcessUnknownFnEvent(ushort scanCode, bool isExtended, bool isKeyDown, double now)
    {
        List<Action>? toDispatch = null;

        lock (_stateLock)
        {
            bool wasDown = (_pressedModifiers & ModifierFlags.RightFn) != 0;
            if (isKeyDown == wasDown)
            {
                return false;
            }

            if (isKeyDown)
            {
                _pressedModifiers |= ModifierFlags.RightFn;
                ushort capturedScan = scanCode;
                bool capturedExt = isExtended;
                AddDispatch(ref toDispatch, () => RightFnReceived?.Invoke(capturedScan, capturedExt));
            }
            else
            {
                _pressedModifiers &= ~ModifierFlags.RightFn;
            }

            RawKeyInputEvent rawEvent = new(
                VirtualKey: 0,
                ScanCode: scanCode,
                IsExtended: isExtended,
                IsKeyDown: isKeyDown,
                ActiveModifiers: _pressedModifiers,
                IsUnknownFnScanCode: true);
            QueueRawKeyCapture(ref toDispatch, rawEvent);

            if (_recorderSession.IsListening)
            {
                HandleRecorderKeyLocked(rawEvent, ref toDispatch);
            }
            else if (!_isSuspended)
            {
                HotkeyDispatchAction action = _stateMachine.ProcessFlagsChanged(
                    keyCode: 0,
                    flags: _pressedModifiers,
                    now: now,
                    isUnknownFnScanCode: true,
                    scanCode: scanCode,
                    isExtended: isExtended);
                QueueDispatchAction(action, ref toDispatch);
            }
        }

        DispatchQueued(toDispatch);
        return false;
    }

    private bool TryHandleArmedGateKeyDownLocked(
        int normalizedVk,
        ushort scanCode,
        bool isExtended,
        ref List<Action>? toDispatch)
    {
        if (_keyGate.IsArmed)
        {
            (MarkedDraftKeyDownDecision decision, ulong generation, int targetPid, nint targetHwnd) = _keyGate.HandleKeyDown(
                keyCode: normalizedVk,
                modifiers: _pressedModifiers,
                isActiveTap: true,
                isAutorepeat: false,
                makeEvent: () => new BufferedWin32KeyEvent((ushort)normalizedVk, scanCode, isExtended, IsKeyUp: false));

            switch (decision)
            {
                case MarkedDraftKeyDownDecision.BufferAndTriggerCommit:
                    AddDispatch(ref toDispatch, () => MarkedDraftKeyBuffered?.Invoke(generation, targetPid, targetHwnd));
                    return true;

                case MarkedDraftKeyDownDecision.BufferWhileDraining:
                    return true;

                case MarkedDraftKeyDownDecision.NotifyWithoutBuffering:
                    AddDispatch(ref toDispatch, () => UserKeyDownObserved?.Invoke());
                    return false;
            }
        }

        if (_observeUserKeyDown)
        {
            AddDispatch(ref toDispatch, () => UserKeyDownObserved?.Invoke());
        }

        return false;
    }

    private void HandleRecorderKeyLocked(RawKeyInputEvent rawEvent, ref List<Action>? toDispatch)
    {
        HotkeyValidationResult result = _recorderSession.HandleRawKey(
            rawEvent,
            _recorderDictationBindings,
            _recorderTranslationBindings);

        if (result.Status == HotkeyValidationStatus.Pending)
        {
            return;
        }

        Action<HotkeyValidationResult>? callback = _recorderResultCallback;
        if (result.IsAccepted || result.IsCancelled)
        {
            _recorderResultCallback = null;
        }

        AddDispatch(ref toDispatch, () =>
        {
            callback?.Invoke(result);
            RecorderValidationCompleted?.Invoke(result);
        });
    }

    private void QueueRawKeyCapture(ref List<Action>? toDispatch, RawKeyInputEvent rawEvent)
    {
        if (RawKeyCaptured is not null)
        {
            AddDispatch(ref toDispatch, () => RawKeyCaptured?.Invoke(rawEvent));
        }
    }

    private void QueueDispatchAction(HotkeyDispatchAction action, ref List<Action>? toDispatch)
    {
        switch (action.Kind)
        {
            case HotkeyDispatchActionKind.None:
                return;

            case HotkeyDispatchActionKind.CycleTranslationLanguage:
                AddDispatch(ref toDispatch, () => StandaloneShiftPressed?.Invoke());
                return;

            case HotkeyDispatchActionKind.ConfirmSelectionEdit:
                AddDispatch(ref toDispatch, () => EnterPressed?.Invoke());
                return;

            case HotkeyDispatchActionKind.EscapePressed:
                AddDispatch(ref toDispatch, () =>
                {
                    Action? escapeHandler = EscapePressed;
                    if (escapeHandler is not null)
                    {
                        escapeHandler.Invoke();
                    }
                    else
                    {
                        HotkeyTriggered?.Invoke(new HotkeyEvent(HotkeyEventKind.EscapePressed));
                    }
                });
                return;

            default:
                HotkeyEvent? ev = action.ToHotkeyEvent();
                if (ev is not null)
                {
                    AddDispatch(ref toDispatch, () => HotkeyTriggered?.Invoke(ev));
                }

                return;
        }
    }

    private ModifierFlags RemoveActiveBindingModifiersLocked(ModifierFlags active)
    {
        if (_stateMachine.Phase.Kind != MultiModeHotkeyStateMachine.PhaseKind.Holding
            || _stateMachine.Phase.Binding is not { } binding)
        {
            return active;
        }

        ModifierFlags remaining = active;
        if ((binding.Modifiers & ModifierFlags.RightFn) != 0) remaining &= ~ModifierFlags.RightFn;
        if ((binding.Modifiers & ModifierFlags.AnyCtrl) != 0) remaining &= ~ModifierFlags.AnyCtrl;
        if ((binding.Modifiers & ModifierFlags.AnyAlt) != 0) remaining &= ~ModifierFlags.AnyAlt;
        if ((binding.Modifiers & ModifierFlags.AnyShift) != 0) remaining &= ~ModifierFlags.AnyShift;
        if ((binding.Modifiers & ModifierFlags.AnyWin) != 0) remaining &= ~ModifierFlags.AnyWin;
        return remaining;
    }

    private void ReconcileStaleModifiersLocked(double now, ModifierFlags excludeFlag)
    {
        if (_pressedModifiers == ModifierFlags.None)
        {
            return;
        }

        CheckStaleModifierLocked(ModifierFlags.LeftShift, ShortcutBinding.VkLShift, now, excludeFlag);
        CheckStaleModifierLocked(ModifierFlags.RightShift, ShortcutBinding.VkRShift, now, excludeFlag);
        CheckStaleModifierLocked(ModifierFlags.LeftCtrl, ShortcutBinding.VkLControl, now, excludeFlag);
        CheckStaleModifierLocked(ModifierFlags.RightCtrl, ShortcutBinding.VkRControl, now, excludeFlag);
        CheckStaleModifierLocked(ModifierFlags.LeftAlt, ShortcutBinding.VkLMenu, now, excludeFlag);
        CheckStaleModifierLocked(ModifierFlags.RightAlt, ShortcutBinding.VkRMenu, now, excludeFlag);
        CheckStaleModifierLocked(ModifierFlags.LeftWin, ShortcutBinding.VkLWin, now, excludeFlag);
        CheckStaleModifierLocked(ModifierFlags.RightWin, ShortcutBinding.VkRWin, now, excludeFlag);
    }

    private void CheckStaleModifierLocked(ModifierFlags flag, int vk, double now, ModifierFlags excludeFlag)
    {
        if (flag == excludeFlag || (_pressedModifiers & flag) == 0 || _consumedAltVks.Contains(vk) || _consumedShiftVks.Contains(vk))
        {
            return;
        }

        if (_modifierDownTimestamps.TryGetValue(flag, out double downAt)
            && (now - downAt) < StaleModifierCheckThresholdSeconds)
        {
            return;
        }

        if (!_physicalKeyDownProbe(vk))
        {
            _pressedModifiers &= ~flag;
            _modifierDownTimestamps.Remove(flag);
        }
    }

    private void ClearLiveKeyTrackingLocked()
    {
        _pressedModifiers = ModifierFlags.None;
        _pressedNonModifierKeys.Clear();
        _consumedShiftVks.Clear();
        _consumedAltVks.Clear();
        _consumedNonModifierVks.Clear();
        _modifierDownTimestamps.Clear();
    }

    private double GetMonotonicSeconds() =>
        _timeProvider.GetTimestamp() / (double)_timeProvider.TimestampFrequency;

    private static void AddDispatch(ref List<Action>? list, Action item)
    {
        list ??= new List<Action>(2);
        list.Add(item);
    }

    private void DispatchQueued(List<Action>? items)
    {
        if (items is null)
        {
            return;
        }

        foreach (Action item in items)
        {
            EnqueueDispatch(item);
        }
    }

    private void EnqueueDispatch(Action action)
    {
        if (!_disposed)
        {
            _ = _dispatchChannel.Writer.TryWrite(action);
        }
    }

    private async Task RunDispatchLoopAsync()
    {
        ChannelReader<Action> reader = _dispatchChannel.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out Action? item))
                {
                    try
                    {
                        item();
                    }
                    catch
                    {
                        // Isolate subscriber exceptions so global hotkey dispatch never dies.
                    }
                }
            }
        }
        catch
        {
            // Channel completed during disposal.
        }
    }

    private unsafe nint KeyboardHookCallback(int nCode, nuint wParam, nint lParam)
    {
        if (nCode == Win32Native.HC_ACTION && lParam != 0)
        {
            uint msg = (uint)wParam;
            bool isKeyDown = msg is Win32Native.WM_KEYDOWN or Win32Native.WM_SYSKEYDOWN;
            bool isKeyUp = msg is Win32Native.WM_KEYUP or Win32Native.WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                Win32Native.KBDLLHOOKSTRUCT* kb = (Win32Native.KBDLLHOOKSTRUCT*)lParam;
                if (ProcessKeyboardHookEvent(
                    vkCode: kb->VkCode,
                    scanCode: kb->ScanCode,
                    flags: kb->Flags,
                    isKeyDown: isKeyDown,
                    extraInfo: kb->DwExtraInfo,
                    reconcilePhysicalModifiers: true))
                {
                    return 1;
                }
            }
        }

        return Win32Native.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private unsafe nint RawInputWindowProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == Win32Native.WM_INPUT && lParam != 0)
        {
            HandleRawInputMessage(lParam);
            return 0;
        }

        if (msg == Win32Native.WM_CLOSE)
        {
            _ = Win32Native.DestroyWindow(hWnd);
            return 0;
        }

        if (msg == Win32Native.WM_DESTROY)
        {
            Win32Native.PostQuitMessage(0);
            return 0;
        }

        return Win32Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private unsafe void HandleRawInputMessage(nint hRawInput)
    {
        uint headerSize = (uint)sizeof(Win32Native.RAWINPUTHEADER);
        uint requiredSize = (uint)sizeof(Win32Native.RAWINPUT_KEYBOARD);

        // Fast stack path for standard RAWINPUT_KEYBOARD packets (40 bytes on x64).
        byte* stackBuf = stackalloc byte[64];
        uint bufferSize = 64;
        uint copied = Win32Native.GetRawInputData(hRawInput, Win32Native.RID_INPUT, stackBuf, ref bufferSize, headerSize);

        if (copied == unchecked((uint)-1))
        {
            if (Win32Native.GetRawInputData(hRawInput, Win32Native.RID_INPUT, null, ref requiredSize, headerSize) != 0
                || requiredSize < (uint)sizeof(Win32Native.RAWINPUT_KEYBOARD)
                || requiredSize > 4096)
            {
                return;
            }

            byte[] heapBuf = new byte[requiredSize];
            fixed (byte* heapPtr = heapBuf)
            {
                uint heapSize = requiredSize;
                copied = Win32Native.GetRawInputData(hRawInput, Win32Native.RID_INPUT, heapPtr, ref heapSize, headerSize);
                if (copied >= (uint)sizeof(Win32Native.RAWINPUT_KEYBOARD))
                {
                    Win32Native.RAWINPUT_KEYBOARD* raw = (Win32Native.RAWINPUT_KEYBOARD*)heapPtr;
                    if (raw->Header.DwType == Win32Native.RIM_TYPEKEYBOARD)
                    {
                        _ = ProcessRawKeyboardInput(
                            raw->Keyboard.VKey,
                            raw->Keyboard.MakeCode,
                            raw->Keyboard.Flags,
                            raw->Header.HDevice,
                            raw->Keyboard.ExtraInformation);
                    }
                }
            }

            return;
        }

        if (copied >= (uint)sizeof(Win32Native.RAWINPUT_KEYBOARD))
        {
            Win32Native.RAWINPUT_KEYBOARD* raw = (Win32Native.RAWINPUT_KEYBOARD*)stackBuf;
            if (raw->Header.DwType == Win32Native.RIM_TYPEKEYBOARD)
            {
                _ = ProcessRawKeyboardInput(
                    raw->Keyboard.VKey,
                    raw->Keyboard.MakeCode,
                    raw->Keyboard.Flags,
                    raw->Header.HDevice,
                    raw->Keyboard.ExtraInformation);
            }
        }
    }

    private unsafe void RunMessagePump(ManualResetEventSlim readyEvent)
    {
        nint moduleHandle = Win32Native.GetModuleHandleW(null);
        string className = $"VoiceMore.HotkeyRawInput.{Guid.NewGuid():N}";
        bool classRegistered = false;
        nint hwnd = 0;
        bool rawInputRegistered = false;
        nint hook = 0;

        try
        {
            // Force creation of the thread message queue before publishing _pumpThreadId.
            _ = Win32Native.PeekMessageW(out _, 0, 0, 0, Win32Native.PM_NOREMOVE);
            uint currentThreadId = Win32Native.GetCurrentThreadId();

            Win32Native.WNDCLASSEXW wndClass = new()
            {
                CbSize = (uint)Marshal.SizeOf<Win32Native.WNDCLASSEXW>(),
                LpfnWndProc = _wndProcPtr,
                HInstance = moduleHandle,
                LpszClassName = className,
            };

            if (Win32Native.RegisterClassExW(ref wndClass) != 0)
            {
                classRegistered = true;
                hwnd = Win32Native.CreateWindowExW(
                    dwExStyle: 0,
                    lpClassName: className,
                    lpWindowName: "VoiceMoreRawInputSink",
                    dwStyle: 0,
                    x: 0,
                    y: 0,
                    nWidth: 0,
                    nHeight: 0,
                    hWndParent: Win32Native.HWND_MESSAGE,
                    hMenu: 0,
                    hInstance: moduleHandle,
                    lpParam: 0);

                if (hwnd != 0)
                {
                    Win32Native.RAWINPUTDEVICE rid = new()
                    {
                        UsUsagePage = Win32Native.HID_USAGE_PAGE_GENERIC,
                        UsUsage = Win32Native.HID_USAGE_GENERIC_KEYBOARD,
                        DwFlags = Win32Native.RIDEV_INPUTSINK,
                        HwndTarget = hwnd,
                    };

                    rawInputRegistered = Win32Native.RegisterRawInputDevices(
                        &rid,
                        1,
                        (uint)sizeof(Win32Native.RAWINPUTDEVICE));
                }
            }

            hook = Win32Native.SetWindowsHookExW(Win32Native.WH_KEYBOARD_LL, _hookProcPtr, moduleHandle, 0);

            bool shouldPump;
            lock (_lifecycleLock)
            {
                _pumpThreadId = currentThreadId;
                _hookHandle = hook;
                _rawInputHwnd = hwnd;
                shouldPump = (hook != 0 || rawInputRegistered)
                    && !_disposed
                    && ReferenceEquals(_pumpThread, Thread.CurrentThread);
                _isRunning = shouldPump;
            }

            readyEvent.Set();

            if (!shouldPump)
            {
                return;
            }

            while (Win32Native.GetMessageW(out Win32Native.MSG msg, 0, 0, 0) > 0)
            {
                _ = Win32Native.TranslateMessage(ref msg);
                _ = Win32Native.DispatchMessageW(ref msg);
            }
        }
        finally
        {
            if (hook != 0)
            {
                _ = Win32Native.UnhookWindowsHookEx(hook);
            }

            if (rawInputRegistered)
            {
                Win32Native.RAWINPUTDEVICE removeRid = new()
                {
                    UsUsagePage = Win32Native.HID_USAGE_PAGE_GENERIC,
                    UsUsage = Win32Native.HID_USAGE_GENERIC_KEYBOARD,
                    DwFlags = Win32Native.RIDEV_REMOVE,
                    HwndTarget = 0,
                };
                _ = Win32Native.RegisterRawInputDevices(&removeRid, 1, (uint)sizeof(Win32Native.RAWINPUTDEVICE));
            }

            if (hwnd != 0 && Win32Native.IsWindow(hwnd))
            {
                _ = Win32Native.DestroyWindow(hwnd);
            }

            if (classRegistered)
            {
                _ = Win32Native.UnregisterClassW(className, moduleHandle);
            }

            lock (_lifecycleLock)
            {
                if (_hookHandle == hook)
                {
                    _hookHandle = 0;
                }

                if (_rawInputHwnd == hwnd)
                {
                    _rawInputHwnd = 0;
                }

                if (ReferenceEquals(_pumpThread, Thread.CurrentThread))
                {
                    _pumpThread = null;
                    _pumpThreadId = 0;
                }

                _isRunning = false;
            }

            readyEvent.Set();
        }
    }

    private static unsafe void ReplayBufferedEventsViaSendInput(IReadOnlyList<BufferedWin32KeyEvent> events)
    {
        if (events.Count == 0)
        {
            return;
        }

        Win32Native.INPUT[] inputs = new Win32Native.INPUT[events.Count];
        for (int i = 0; i < events.Count; i++)
        {
            BufferedWin32KeyEvent ev = events[i];
            uint flags = 0;
            if (ev.IsExtended)
            {
                flags |= Win32Native.KEYEVENTF_EXTENDEDKEY;
            }

            if (ev.IsKeyUp)
            {
                flags |= Win32Native.KEYEVENTF_KEYUP;
            }

            inputs[i] = Win32Native.INPUT.CreateKeyboard(
                vk: ev.VirtualKey,
                scanCode: ev.ScanCode,
                flags: flags,
                extraInfo: Win32Native.SyntheticEventMarkerPtr);
        }

        fixed (Win32Native.INPUT* ptr = inputs)
        {
            _ = Win32Native.SendInput((uint)inputs.Length, ptr, sizeof(Win32Native.INPUT));
        }
    }

    /// <summary>
    /// Identifies hardware vendor Fn scancodes that emit no standard Virtual-Key (<c>0x00</c> or <c>0xFF</c>),
    /// filtering out PS/2 &amp; USB HID fake Shift (<c>0x2A/0x36/0xAA/0xB6</c>) and Pause/Break <c>E1</c> prefixes.
    /// </summary>
    internal static bool IsUnknownVendorFnKey(uint vkey, ushort makeCode, bool isExtended, bool isE1)
    {
        if (vkey is not (0u or 0xFFu))
        {
            return false;
        }

        if (isE1 || makeCode is 0 or 0xFF)
        {
            return false;
        }

        // Ignore hardware-synthesized fake Shift prefixes sent around extended NumLock / PrintScreen keys.
        if (makeCode is 0x2A or 0x36 or 0xAA or 0xB6)
        {
            return false;
        }

        // Ignore PrintScreen/Pause residual 0x45 with E0/no VK.
        if (isExtended && makeCode == 0x45)
        {
            return false;
        }

        return true;
    }

    private static int NormalizeVirtualKey(int vk, uint scanCode, bool isExtended) => vk switch
    {
        ShortcutBinding.VkControl => isExtended ? ShortcutBinding.VkRControl : ShortcutBinding.VkLControl,
        ShortcutBinding.VkMenu => isExtended ? ShortcutBinding.VkRMenu : ShortcutBinding.VkLMenu,
        ShortcutBinding.VkShift => scanCode == 0x36u
            ? ShortcutBinding.VkRShift
            : (Win32Native.MapVirtualKeyExW(scanCode, Win32Native.MAPVK_VSC_TO_VK_EX, 0) == ShortcutBinding.VkRShift
                ? ShortcutBinding.VkRShift
                : ShortcutBinding.VkLShift),
        _ => vk,
    };

    private static bool IsShiftVirtualKey(int vk) =>
        vk is ShortcutBinding.VkShift or ShortcutBinding.VkLShift or ShortcutBinding.VkRShift;

    private static bool IsAltVirtualKey(int vk) =>
        vk is ShortcutBinding.VkMenu or ShortcutBinding.VkLMenu or ShortcutBinding.VkRMenu;

    private static bool DefaultPhysicalKeyDownProbe(int vk) =>
        (Win32Native.GetAsyncKeyState(vk) & 0x8000) != 0;
}
