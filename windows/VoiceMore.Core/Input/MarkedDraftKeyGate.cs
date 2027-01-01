using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Input;

public enum MarkedDraftKeyDownDecision
{
    PassThrough,
    NotifyWithoutBuffering,
    BufferAndTriggerCommit,
    BufferWhileDraining,
}

/// <summary>
/// Pure policy and FIFO buffering state machine for user key events arriving while VoiceMore IME
/// has active underlined marked text on screen. Enforces <c>IME commit happens-before keyDown</c>
/// so target applications never receive Enter or editing keys while composition is still active.
/// </summary>
public sealed class MarkedDraftKeyGate<TEvent>
{
    public const int MaxBufferedEvents = 16;

    public static int DefaultDrainWatchdogTimeoutMs =>
        SharedSpecLoader.ImeProtocol.TimeoutsMs.KeyGateDrainWatchdogMs;

    private readonly Func<int, ModifierFlags, bool> _shouldBufferPredicate;
    private readonly HashSet<int> _bufferedKeyCodes = [];
    private readonly List<TEvent> _bufferedEvents = [];

    public bool IsArmed { get; private set; }
    public bool IsDraining { get; private set; }
    public IReadOnlySet<int> BufferedKeyCodes => _bufferedKeyCodes;
    public IReadOnlyList<TEvent> BufferedEvents => _bufferedEvents;

    public MarkedDraftKeyGate(Func<int, ModifierFlags, bool>? shouldBufferPredicate = null)
    {
        _shouldBufferPredicate = shouldBufferPredicate ?? ShouldBufferKeyDown;
    }

    /// <summary>
    /// Windows key-buffering policy: system / window-switch shortcuts (<c>Win+*</c>, <c>Alt+Tab</c>,
    /// <c>Alt+Esc</c>, <c>Alt+F4</c>, <c>Alt+Space</c>, <c>Ctrl+Alt+*</c>, non-editing <c>Ctrl+*</c>
    /// such as <c>Ctrl+Tab</c>/<c>Ctrl+W</c>/<c>Ctrl+Space</c>) pass through immediately, while normal
    /// typing, <c>Enter</c>, <c>Alt+Enter</c>, <c>Backspace</c>/<c>Delete</c>, navigation, and Windows
    /// editing shortcuts (<c>Ctrl+Return/A/Z/Y/X/C/V/Backspace/Delete/Arrows/Home/End</c>) are buffered
    /// in FIFO order behind the IME commit.
    /// </summary>
    public static bool ShouldBufferKeyDown(int virtualKey, ModifierFlags modifiers)
    {
        ModifierFlags relevant = modifiers & ModifierFlags.RelevantMask;
        bool hasWin = (relevant & ModifierFlags.AnyWin) != 0;
        bool hasCtrl = (relevant & ModifierFlags.AnyCtrl) != 0;
        bool hasAlt = (relevant & ModifierFlags.AnyAlt) != 0;

        // Win+* (Win+Tab, Win+D, Win+L, Win+Space, Win+Arrows, etc.) always passes through.
        if (hasWin)
        {
            return false;
        }

        // Ctrl+Alt+* system/global shortcuts always pass through.
        if (hasCtrl && hasAlt)
        {
            return false;
        }

        // Alt+* (Alt+Tab, Alt+F4, Alt+Esc, Alt+Space, menu accelerators) passes through except Alt+Enter.
        if (hasAlt)
        {
            return virtualKey == ShortcutBinding.VkReturn;
        }

        // Ctrl+* buffers only text-editing and cursor-navigation commands.
        if (hasCtrl)
        {
            return IsWindowsCtrlEditingKey(virtualKey);
        }

        return true;
    }

    /// <summary>
    /// Cross-platform macOS <c>CGKeyCode</c> buffering policy preserved verbatim for running
    /// <c>shared/test-vectors/hotkey_and_queue.json</c> parity tests.
    /// </summary>
    public static bool ShouldBufferMacKeyDown(int macKeyCode, ModifierFlags flags)
    {
        bool hasCmd = (flags & ModifierFlags.AnyWin) != 0;
        bool hasCtrl = (flags & ModifierFlags.AnyCtrl) != 0;
        bool hasAlt = (flags & ModifierFlags.AnyAlt) != 0;

        if (hasCmd && hasCtrl)
        {
            return false;
        }

        if (hasCtrl)
        {
            return !hasAlt && IsMacCtrlEditingKey(macKeyCode);
        }

        if (hasCmd)
        {
            return IsMacCmdEditingKey(macKeyCode);
        }

        return true;
    }

    public void SetArmed(bool armed)
    {
        // Re-arming while already draining is ignored so the gate never stays armed post-flush.
        if (armed && IsDraining)
        {
            return;
        }

        IsArmed = armed;
    }

    public bool ShouldDropAutorepeat(int keyCode) =>
        IsDraining && _bufferedKeyCodes.Contains(keyCode);

    public MarkedDraftKeyDownDecision HandleKeyDown(
        int keyCode,
        ModifierFlags modifiers,
        bool isActiveTap,
        bool isAutorepeat,
        Func<TEvent?> makeEvent,
        bool consumeWithoutReplay = false)
    {
        ArgumentNullException.ThrowIfNull(makeEvent);

        if (!IsDraining && !IsArmed)
        {
            return MarkedDraftKeyDownDecision.PassThrough;
        }

        if (IsDraining)
        {
            if (!isActiveTap
                || isAutorepeat
                || _bufferedEvents.Count >= MaxBufferedEvents
                || !_shouldBufferPredicate(keyCode, modifiers))
            {
                return MarkedDraftKeyDownDecision.PassThrough;
            }

            TEvent? ev = makeEvent();
            if (ev is null)
            {
                return MarkedDraftKeyDownDecision.PassThrough;
            }

            _bufferedKeyCodes.Add(keyCode);
            _bufferedEvents.Add(ev);
            return MarkedDraftKeyDownDecision.BufferWhileDraining;
        }

        if (isAutorepeat)
        {
            return MarkedDraftKeyDownDecision.PassThrough;
        }

        if (consumeWithoutReplay)
        {
            IsArmed = false;
            if (!isActiveTap)
            {
                return MarkedDraftKeyDownDecision.NotifyWithoutBuffering;
            }

            IsDraining = true;
            return MarkedDraftKeyDownDecision.BufferAndTriggerCommit;
        }

        if (!isActiveTap || !_shouldBufferPredicate(keyCode, modifiers))
        {
            IsArmed = false;
            return MarkedDraftKeyDownDecision.NotifyWithoutBuffering;
        }

        TEvent? firstEvent = makeEvent();
        if (firstEvent is null)
        {
            IsArmed = false;
            return MarkedDraftKeyDownDecision.NotifyWithoutBuffering;
        }

        IsArmed = false;
        IsDraining = true;
        _bufferedKeyCodes.Add(keyCode);
        _bufferedEvents.Add(firstEvent);
        return MarkedDraftKeyDownDecision.BufferAndTriggerCommit;
    }

    /// <summary>
    /// Buffers keyUp events ONLY for keyCodes whose keyDown was buffered in the active drain
    /// window, preserving strict <c>keyDown -&gt; keyUp</c> ordering so target apps never see stuck keys.
    /// </summary>
    public bool HandleKeyUp(int keyCode, bool isActiveTap, Func<TEvent?> makeEvent)
    {
        ArgumentNullException.ThrowIfNull(makeEvent);

        if (!IsDraining
            || !isActiveTap
            || !_bufferedKeyCodes.Contains(keyCode)
            || _bufferedEvents.Count >= MaxBufferedEvents)
        {
            return false;
        }

        TEvent? ev = makeEvent();
        if (ev is null)
        {
            return false;
        }

        _bufferedEvents.Add(ev);
        return true;
    }

    public IReadOnlyList<TEvent> DrainBufferedEvents()
    {
        IsDraining = false;
        _bufferedKeyCodes.Clear();
        if (_bufferedEvents.Count == 0)
        {
            return [];
        }

        TEvent[] drained = [.. _bufferedEvents];
        _bufferedEvents.Clear();
        return drained;
    }

    public void Reset()
    {
        IsArmed = false;
        IsDraining = false;
        _bufferedKeyCodes.Clear();
        _bufferedEvents.Clear();
    }

    private static bool IsWindowsCtrlEditingKey(int vk) => vk is
        ShortcutBinding.VkReturn or
        'A' or 'Z' or 'Y' or 'X' or 'C' or 'V' or
        ShortcutBinding.VkBack or ShortcutBinding.VkDelete or
        ShortcutBinding.VkLeft or ShortcutBinding.VkRight or
        ShortcutBinding.VkUp or ShortcutBinding.VkDown or
        ShortcutBinding.VkHome or ShortcutBinding.VkEnd;

    private static bool IsMacCmdEditingKey(int keyCode) => keyCode is
        36 or 76 or                  // Return, Keypad Enter
        0 or 6 or 7 or 8 or 9 or     // A, Z, X, C, V
        51 or 117 or                 // Backspace, Forward Delete
        123 or 124 or 125 or 126;    // Left, Right, Down, Up

    private static bool IsMacCtrlEditingKey(int keyCode) => keyCode is
        0 or 14 or 11 or 3 or 45 or 35 or // A, E, B, F, N, P
        4 or 2 or 40 or 13 or             // H, D, K, W
        16 or 17 or 31;                   // Y, T, O
}

/// <summary>
/// Thread-safe coordinator wrapping <see cref="MarkedDraftKeyGate{TEvent}"/> with the 250 ms
/// drain watchdog timer, generation guards, and target-still-focused replay verification.
/// </summary>
public sealed class MarkedDraftKeyGateController<TEvent> : IDisposable
{
    private readonly object _gateLock = new();
    private readonly MarkedDraftKeyGate<TEvent> _gate;
    private readonly Func<int, nint, bool>? _isTargetFrontmost;
    private readonly Action<IReadOnlyList<TEvent>>? _replayAction;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _watchdogTimeout;

    private ulong _drainGeneration;
    private int _targetProcessId;
    private nint _targetWindowHandle;
    private ITimer? _watchdogTimer;
    private bool _disposed;

    public MarkedDraftKeyGateController(
        Func<int, nint, bool>? isTargetFrontmost = null,
        Action<IReadOnlyList<TEvent>>? replayAction = null,
        Func<int, ModifierFlags, bool>? shouldBufferPredicate = null,
        TimeProvider? timeProvider = null,
        int? watchdogTimeoutMs = null)
    {
        _gate = new MarkedDraftKeyGate<TEvent>(shouldBufferPredicate);
        _isTargetFrontmost = isTargetFrontmost;
        _replayAction = replayAction;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _watchdogTimeout = TimeSpan.FromMilliseconds(watchdogTimeoutMs ?? MarkedDraftKeyGate<TEvent>.DefaultDrainWatchdogTimeoutMs);
    }

    public bool IsArmed
    {
        get
        {
            lock (_gateLock)
            {
                return _gate.IsArmed;
            }
        }
    }

    public bool IsDraining
    {
        get
        {
            lock (_gateLock)
            {
                return _gate.IsDraining;
            }
        }
    }

    public ulong CurrentDrainGeneration
    {
        get
        {
            lock (_gateLock)
            {
                return _drainGeneration;
            }
        }
    }

    public void SetArmed(bool enabled, int targetProcessId = 0, nint targetWindowHandle = 0)
    {
        lock (_gateLock)
        {
            _gate.SetArmed(enabled);
            if (enabled)
            {
                if (!_gate.IsDraining)
                {
                    _targetProcessId = targetProcessId;
                    _targetWindowHandle = targetWindowHandle;
                }
            }
            else if (!_gate.IsDraining)
            {
                _targetProcessId = 0;
                _targetWindowHandle = 0;
            }
        }
    }

    /// <summary>
    /// Verifies that the original target process/window still holds keyboard focus before
    /// replaying buffered events (preventing key leakage into a newly focused app).
    /// </summary>
    public bool ShouldReplayEvents(int targetProcessId, nint targetWindowHandle = 0)
    {
        if (targetProcessId <= 0 && targetWindowHandle == 0)
        {
            return true;
        }

        return _isTargetFrontmost is null || _isTargetFrontmost(targetProcessId, targetWindowHandle);
    }

    public bool ShouldDropAutorepeat(int keyCode)
    {
        lock (_gateLock)
        {
            return _gate.ShouldDropAutorepeat(keyCode);
        }
    }

    /// <summary>
    /// Handles a keyDown through the gate and automatically arms the 250 ms watchdog when
    /// transitioning into the drain window.
    /// </summary>
    public (MarkedDraftKeyDownDecision Decision, ulong Generation, int TargetProcessId, nint TargetWindowHandle) HandleKeyDown(
        int keyCode,
        ModifierFlags modifiers,
        bool isActiveTap,
        bool isAutorepeat,
        Func<TEvent?> makeEvent,
        bool consumeWithoutReplay = false)
    {
        MarkedDraftKeyDownDecision decision;
        ulong generation;
        int targetPid;
        nint targetHwnd;

        lock (_gateLock)
        {
            decision = _gate.HandleKeyDown(keyCode, modifiers, isActiveTap, isAutorepeat, makeEvent, consumeWithoutReplay);
            if (decision == MarkedDraftKeyDownDecision.BufferAndTriggerCommit)
            {
                _drainGeneration++;
                generation = _drainGeneration;
                targetPid = _targetProcessId;
                targetHwnd = _targetWindowHandle;
                ScheduleWatchdogLocked(generation, targetPid, targetHwnd);
            }
            else
            {
                generation = _drainGeneration;
                targetPid = _targetProcessId;
                targetHwnd = _targetWindowHandle;
            }
        }

        return (decision, generation, targetPid, targetHwnd);
    }

    public bool HandleKeyUp(int keyCode, bool isActiveTap, Func<TEvent?> makeEvent)
    {
        lock (_gateLock)
        {
            return _gate.HandleKeyUp(keyCode, isActiveTap, makeEvent);
        }
    }

    /// <summary>
    /// Exits the drain window and replays (if <paramref name="replay"/> is true and target focus
    /// still matches when <paramref name="verifyTargetFocus"/> is true) or discards buffered events in FIFO order.
    /// </summary>
    public IReadOnlyList<TEvent> FlushBufferedKeyEvents(
        bool replay,
        ulong? expectedGeneration = null,
        bool verifyTargetFocus = false)
    {
        IReadOnlyList<TEvent> drained;
        int targetPid;
        nint targetHwnd;

        lock (_gateLock)
        {
            if (expectedGeneration.HasValue && _drainGeneration != expectedGeneration.Value)
            {
                return [];
            }

            if (!_gate.IsDraining && _gate.BufferedEvents.Count == 0)
            {
                return [];
            }

            CancelWatchdogLocked();
            _drainGeneration++;
            targetPid = _targetProcessId;
            targetHwnd = _targetWindowHandle;
            _targetProcessId = 0;
            _targetWindowHandle = 0;
            drained = _gate.DrainBufferedEvents();
        }

        if (replay && drained.Count > 0 && (!verifyTargetFocus || ShouldReplayEvents(targetPid, targetHwnd)))
        {
            _replayAction?.Invoke(drained);
        }

        return drained;
    }

    public void Reset(bool replayIfTargetStillFocused = false)
    {
        IReadOnlyList<TEvent> drained;
        int targetPid;
        nint targetHwnd;

        lock (_gateLock)
        {
            CancelWatchdogLocked();
            _drainGeneration++;
            targetPid = _targetProcessId;
            targetHwnd = _targetWindowHandle;
            _targetProcessId = 0;
            _targetWindowHandle = 0;
            drained = _gate.DrainBufferedEvents();
            _gate.Reset();
        }

        if (replayIfTargetStillFocused && drained.Count > 0 && ShouldReplayEvents(targetPid, targetHwnd))
        {
            _replayAction?.Invoke(drained);
        }
    }

    public void Dispose()
    {
        lock (_gateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelWatchdogLocked();
            _gate.Reset();
            _targetProcessId = 0;
            _targetWindowHandle = 0;
        }
    }

    private void ScheduleWatchdogLocked(ulong generation, int targetPid, nint targetHwnd)
    {
        CancelWatchdogLocked();
        if (_disposed)
        {
            return;
        }

        _watchdogTimer = _timeProvider.CreateTimer(
            static state =>
            {
                (MarkedDraftKeyGateController<TEvent> controller, ulong gen, int pid, nint hwnd) =
                    ((MarkedDraftKeyGateController<TEvent>, ulong, int, nint))state!;
                bool shouldReplay = controller.ShouldReplayEvents(pid, hwnd);
                controller.FlushBufferedKeyEvents(replay: shouldReplay, expectedGeneration: gen, verifyTargetFocus: false);
            },
            (this, generation, targetPid, targetHwnd),
            _watchdogTimeout,
            Timeout.InfiniteTimeSpan);
    }

    private void CancelWatchdogLocked()
    {
        _watchdogTimer?.Dispose();
        _watchdogTimer = null;
    }
}
