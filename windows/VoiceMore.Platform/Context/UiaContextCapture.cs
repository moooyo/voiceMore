using System.Runtime.InteropServices;
using VoiceMore.Core.Context;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Context;

/// <summary>
/// Captures foreground application identity, UWP <c>ApplicationFrameHost.exe</c> unwrapping,
/// UIPI elevation status, floating overlay / launcher classification, password field state,
/// writing scene, and selected text via Windows UI Automation on a dedicated MTA worker thread
/// configured with 150 ms Connection &amp; Transaction timeouts.
/// </summary>
public sealed class UiaContextCapture : IContextCapture, IDisposable
{
    private const int UiaSafeguardTimeoutMs = 500;

    private static readonly HashSet<string> ExcludedShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "Windows.UI.Core.CoreWindow",
    };

    private static readonly HashSet<string> ExcludedSystemHostExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost.exe",
        "TextInputHost.exe",
        "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe",
        "SearchHost.exe",
        "SearchApp.exe",
        "LockApp.exe",
        "SystemSettingsBroker.exe",
    };

    private readonly UiaMtaWorker _uiaWorker;
    private readonly ITextInjector? _textInjector;
    private readonly bool _enableClipboardSelectionFallback;
    private readonly Func<CancellationToken, Task<string?>>? _clipboardSelectionStrategy;
    private bool _disposed;

    public uint ConnectionTimeoutMs => _uiaWorker.ConnectionTimeoutMs;
    public uint TransactionTimeoutMs => _uiaWorker.TransactionTimeoutMs;
    public bool IsAutomationInitialized => _uiaWorker.IsInitialized;
    public bool SupportsUiaTimeouts => _uiaWorker.SupportsTimeouts;

    public UiaContextCapture(
        ITextInjector? textInjector = null,
        bool enableClipboardSelectionFallback = false,
        uint connectionTimeoutMs = UiaComInterop.DefaultUiaTimeoutMs,
        uint transactionTimeoutMs = UiaComInterop.DefaultUiaTimeoutMs,
        Func<CancellationToken, Task<string?>>? clipboardSelectionStrategy = null)
    {
        _textInjector = textInjector;
        _enableClipboardSelectionFallback = enableClipboardSelectionFallback;
        _clipboardSelectionStrategy = clipboardSelectionStrategy;
        _uiaWorker = new UiaMtaWorker(connectionTimeoutMs, transactionTimeoutMs);
    }

    public async Task<CapturedContext> CaptureActiveContextAsync(
        DictationMode? requestedMode = null,
        TranslationLanguage? targetLanguage = null,
        IReadOnlyList<AppStyleRule>? styleOverrides = null,
        bool captureSelection = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // Phase 1: Instant Win32 foreground window metadata (< 1 ms, zero COM calls).
        nint fgHwnd = Win32Native.GetForegroundWindow();
        if (fgHwnd == 0)
        {
            return new CapturedContext
            {
                BundleId = string.Empty,
                AppName = "Unknown",
                ExecutablePath = string.Empty,
                WindowTitle = string.Empty,
                Scene = WritingScene.General,
                RequestedMode = requestedMode,
                TranslationTargetLanguage = targetLanguage,
            };
        }

        ResolvedWindowIdentity front = WindowIdentityResolver.ResolveWindow(fgHwnd);
        string windowTitle = Win32Native.GetWindowTextSafe(fgHwnd);
        bool selfElevated = WindowIdentityResolver.IsCurrentProcessElevated();
        bool isElevatedTarget = WindowIdentityResolver.IsTargetElevatedRelativeToSelf(front.ProcessId, selfElevated);
        bool win32FrontOverlay = WindowIdentityResolver.IsWin32FloatingOverlayWindow(fgHwnd);

        nint guiFocusHwnd = QueryGuiFocusWindow(front.ThreadId);

        // Phase 2: UI Automation inspection on the dedicated MTA worker thread (150 ms COM timeouts).
        bool wantSelection = captureSelection && requestedMode != DictationMode.Translation;
        UiaFocusSnapshot snapshot = await QueryUiaSnapshotBoundedAsync(
            fgHwnd,
            guiFocusHwnd,
            wantSelection,
            needTitleFallback: string.IsNullOrEmpty(windowTitle),
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrEmpty(windowTitle) && !string.IsNullOrEmpty(snapshot.FallbackWindowTitle))
        {
            windowTitle = snapshot.FallbackWindowTitle;
        }

        nint effectiveFocusHwnd = snapshot.FocusedHwnd != 0 ? snapshot.FocusedHwnd : guiFocusHwnd;
        int focusedPid = snapshot.FocusedProcessId;
        if (focusedPid <= 0 && effectiveFocusHwnd != 0)
        {
            _ = Win32Native.GetWindowThreadProcessId(effectiveFocusHwnd, out uint hwndPid);
            focusedPid = (int)hwndPid;
        }

        if (focusedPid <= 0)
        {
            focusedPid = (int)front.ProcessId;
        }

        string effectiveExeName = front.ExeName;
        string effectiveExePath = front.ExecutablePath;
        string effectiveAppName = front.DisplayName;
        bool isFocusedHelper = false;

        if (focusedPid > 0 && front.ProcessId > 0 && focusedPid != (int)front.ProcessId)
        {
            (string focusedPath, string focusedExe) = WindowIdentityResolver.QueryProcessPathAndName((uint)focusedPid);
            isFocusedHelper = WindowIdentityResolver.IsEmbeddedWindowsHelper(focusedPath, focusedExe, front.ExecutablePath)
                || (front.IsUnwrappedUwp && string.Equals(focusedExe, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase));

            if (!isFocusedHelper && !string.IsNullOrEmpty(focusedExe))
            {
                effectiveExeName = focusedExe;
                effectiveExePath = focusedPath;
                effectiveAppName = WindowIdentityResolver.ResolveDisplayName(focusedPath, focusedExe);
                isElevatedTarget = isElevatedTarget
                    || WindowIdentityResolver.IsTargetElevatedRelativeToSelf((uint)focusedPid, selfElevated);
            }
        }

        bool isPasswordField = snapshot.IsPassword
            || UiaComInterop.IsWin32EditPasswordControl(effectiveFocusHwnd);

        bool hasOverlayPopup = win32FrontOverlay
            || (effectiveFocusHwnd != 0 && effectiveFocusHwnd != fgHwnd && WindowIdentityResolver.IsWin32FloatingOverlayWindow(effectiveFocusHwnd))
            || snapshot.ControlType is UiaComInterop.UIA_MenuControlTypeId or UiaComInterop.UIA_ToolTipControlTypeId
            || (!string.IsNullOrEmpty(snapshot.ClassName)
                && snapshot.ClassName.Contains("Popup", StringComparison.OrdinalIgnoreCase));

        bool isFloatingOverlay = FocusGuardPolicy.ClassifyFloatingOverlay(
            frontmostProcessId: (int)front.ProcessId,
            focusedProcessId: focusedPid,
            focusedBundleId: effectiveExeName,
            isFocusedProcessHelper: isFocusedHelper,
            hasPopoverAncestor: hasOverlayPopup);

        string selectedText = !isPasswordField && wantSelection
            ? NormalizeSelection(snapshot.SelectedText)
            : string.Empty;

        // Phase 3: Opt-in clipboard fallback behind ITextInjector (disabled by default for headless safety).
        if (string.IsNullOrEmpty(selectedText)
            && wantSelection
            && !isPasswordField
            && !isElevatedTarget
            && _enableClipboardSelectionFallback)
        {
            string? fallbackSelection = await TryCaptureSelectionViaClipboardAsync(front.ThreadId, cancellationToken)
                .ConfigureAwait(false);
            selectedText = NormalizeSelection(fallbackSelection);
        }

        SceneClassificationResult classified = SceneClassifier.Classify(
            effectiveExeName,
            windowTitle,
            styleOverrides);

        return new CapturedContext
        {
            BundleId = effectiveExeName,
            AppName = effectiveAppName,
            ExecutablePath = effectiveExePath,
            WindowTitle = windowTitle,
            Scene = classified.Scene,
            CustomInstruction = classified.CustomInstruction,
            SelectedText = selectedText,
            TargetProcessId = (int)front.ProcessId,
            FocusedProcessId = isFocusedHelper ? (int)front.ProcessId : focusedPid,
            TargetWindowHandle = fgHwnd,
            IsFloatingOverlay = isFloatingOverlay,
            IsElevatedTarget = isElevatedTarget,
            IsPasswordField = isPasswordField,
            PreexistingMarkedRange = null,
            RequestedMode = requestedMode,
            TranslationTargetLanguage = targetLanguage,
        };
    }

    public bool IsTargetForeground(int targetProcessId, nint targetWindowHandle = 0)
    {
        if (targetProcessId <= 0 && targetWindowHandle == 0)
        {
            return true;
        }

        nint currentFg = Win32Native.GetForegroundWindow();
        if (currentFg == 0)
        {
            return false;
        }

        if (targetWindowHandle != 0 && currentFg != targetWindowHandle)
        {
            return false;
        }

        ResolvedWindowIdentity current = WindowIdentityResolver.ResolveWindow(currentFg);
        if (targetProcessId > 0 && (int)current.ProcessId != targetProcessId)
        {
            return false;
        }

        // Verify no external non-activating cross-process overlay stole keyboard focus over the window.
        nint focusHwnd = QueryGuiFocusWindow(current.ThreadId);
        if (focusHwnd != 0 && focusHwnd != currentFg)
        {
            _ = Win32Native.GetWindowThreadProcessId(focusHwnd, out uint focusPid);
            if (focusPid != 0 && focusPid != current.ProcessId)
            {
                (string focusPath, string focusExe) = WindowIdentityResolver.QueryProcessPathAndName(focusPid);
                bool isHelper = WindowIdentityResolver.IsEmbeddedWindowsHelper(focusPath, focusExe, current.ExecutablePath)
                    || (current.IsUnwrappedUwp && string.Equals(focusExe, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase));
                if (!isHelper)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Evaluates full <see cref="FocusGuardPolicy"/> focus continuity for a previously captured
    /// <see cref="CapturedContext"/>, including floating overlay and launcher checks.
    /// </summary>
    public bool IsTargetStillFocused(CapturedContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        nint currentFg = Win32Native.GetForegroundWindow();
        if (currentFg == 0)
        {
            return context.TargetProcessId == 0 && context.FocusedProcessId == 0 && context.TargetWindowHandle == 0;
        }

        ResolvedWindowIdentity current = WindowIdentityResolver.ResolveWindow(currentFg);
        int? currentFocusedPid = null;
        bool currentFocusIsOverlay = WindowIdentityResolver.IsWin32FloatingOverlayWindow(currentFg)
            || FocusGuardPolicy.IsLauncherApp(current.ExeName);

        nint focusHwnd = QueryGuiFocusWindow(current.ThreadId);
        if (focusHwnd != 0)
        {
            _ = Win32Native.GetWindowThreadProcessId(focusHwnd, out uint focusPid);
            if (focusPid != 0)
            {
                if (focusPid != current.ProcessId)
                {
                    (string focusPath, string focusExe) = WindowIdentityResolver.QueryProcessPathAndName(focusPid);
                    bool isHelper = WindowIdentityResolver.IsEmbeddedWindowsHelper(focusPath, focusExe, current.ExecutablePath)
                        || (current.IsUnwrappedUwp && string.Equals(focusExe, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase));
                    currentFocusedPid = isHelper ? (int)current.ProcessId : (int)focusPid;
                    if (!isHelper)
                    {
                        currentFocusIsOverlay = true;
                    }
                }
                else
                {
                    currentFocusedPid = (int)current.ProcessId;
                }
            }

            if (!currentFocusIsOverlay && focusHwnd != currentFg)
            {
                currentFocusIsOverlay = WindowIdentityResolver.IsWin32FloatingOverlayWindow(focusHwnd);
            }
        }

        return FocusGuardPolicy.EvaluateTargetStillFocused(
            context: context,
            currentFrontProcessId: (int)current.ProcessId,
            currentFocusedProcessId: currentFocusedPid,
            currentFocusIsOverlay: currentFocusIsOverlay,
            currentFrontWindowHandle: currentFg);
    }

    public IReadOnlyList<RunningAppInfo> GetRunningApps() => ListRunningApps();

    /// <summary>
    /// Enumerates distinct visible user-window applications currently running on the desktop
    /// (unwrapping UWP <c>ApplicationFrameHost.exe</c> windows and skipping cloaked/tool/shell windows)
    /// for Writing Style "添加应用" and Settings › Input "例外应用" menus.
    /// </summary>
    public IReadOnlyList<RunningAppInfo> ListRunningApps()
    {
        uint selfPid = Win32Native.GetCurrentProcessId();
        Dictionary<string, RunningAppInfo> distinctByExe = new(StringComparer.OrdinalIgnoreCase);

        Win32Native.EnumWindowsProc enumProc = (hwnd, lParam) =>
        {
            _ = lParam;
            if (!IsUserVisibleAppWindow(hwnd))
            {
                return true;
            }

            ResolvedWindowIdentity identity = WindowIdentityResolver.ResolveWindow(hwnd);
            if (identity.ProcessId == 0
                || identity.ProcessId == selfPid
                || string.IsNullOrWhiteSpace(identity.ExeName)
                || ExcludedSystemHostExes.Contains(identity.ExeName))
            {
                return true;
            }

            if (!distinctByExe.ContainsKey(identity.ExeName))
            {
                distinctByExe[identity.ExeName] = new RunningAppInfo(
                    BundleId: identity.ExeName,
                    AppName: identity.DisplayName,
                    ExecutablePath: identity.ExecutablePath);
            }

            return true;
        };

        _ = Win32Native.EnumWindows(enumProc, 0);
        GC.KeepAlive(enumProc);

        return distinctByExe.Values
            .OrderBy(static app => app.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static app => app.BundleId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _uiaWorker.Dispose();
    }

    internal Task<(bool Initialized, bool SupportsTimeouts, uint ConnectionMs, uint TransactionMs)> ProbeAutomationTimeoutsAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _uiaWorker.RunAsync(
            uia =>
            {
                uint conn = 0;
                uint tx = 0;
                if (uia != 0 && _uiaWorker.SupportsTimeouts)
                {
                    _ = UiaComInterop.TryGetConnectionTimeout(uia, out conn);
                    _ = UiaComInterop.TryGetTransactionTimeout(uia, out tx);
                }

                return (_uiaWorker.IsInitialized, _uiaWorker.SupportsTimeouts, conn, tx);
            },
            cancellationToken);
    }

    private async Task<UiaFocusSnapshot> QueryUiaSnapshotBoundedAsync(
        nint fgHwnd,
        nint guiFocusHwnd,
        bool captureSelection,
        bool needTitleFallback,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(UiaSafeguardTimeoutMs);

        try
        {
            return await _uiaWorker.RunAsync(
                uia => CaptureUiaFocusSnapshotOnMta(uia, fgHwnd, guiFocusHwnd, captureSelection, needTitleFallback),
                timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Safeguard timeout expired on a stalled target app — degrade cleanly to Win32 metadata.
            return UiaFocusSnapshot.Empty;
        }
        catch (ObjectDisposedException)
        {
            return UiaFocusSnapshot.Empty;
        }
        catch
        {
            return UiaFocusSnapshot.Empty;
        }
    }

    private static UiaFocusSnapshot CaptureUiaFocusSnapshotOnMta(
        nint uia,
        nint fgHwnd,
        nint guiFocusHwnd,
        bool captureSelection,
        bool needTitleFallback)
    {
        if (uia == 0)
        {
            return UiaFocusSnapshot.Empty;
        }

        string? fallbackTitle = null;
        if (needTitleFallback && fgHwnd != 0)
        {
            using ComPtr winElement = UiaComInterop.ElementFromHandle(uia, fgHwnd);
            if (!winElement.IsNull)
            {
                fallbackTitle = UiaComInterop.GetCurrentName(winElement.Pointer);
            }
        }

        using ComPtr focused = UiaComInterop.GetFocusedElement(uia);
        if (focused.IsNull)
        {
            string? fallbackSel = captureSelection && guiFocusHwnd != 0 && !UiaComInterop.IsWin32EditPasswordControl(guiFocusHwnd)
                ? UiaComInterop.ReadSelectedTextFromElement(0, guiFocusHwnd, UiaComInterop.MaxSelectionChars)
                : null;

            return new UiaFocusSnapshot(
                FocusedProcessId: 0,
                FocusedHwnd: guiFocusHwnd,
                IsPassword: UiaComInterop.IsWin32EditPasswordControl(guiFocusHwnd),
                ControlType: 0,
                ClassName: null,
                SelectedText: fallbackSel,
                FallbackWindowTitle: fallbackTitle);
        }

        int focusedPid = UiaComInterop.GetCurrentProcessId(focused.Pointer);
        nint focusedHwnd = UiaComInterop.GetCurrentNativeWindowHandle(focused.Pointer);
        bool isPassword = UiaComInterop.GetCurrentIsPassword(focused.Pointer);
        int controlType = UiaComInterop.GetCurrentControlType(focused.Pointer);
        string? className = UiaComInterop.GetCurrentClassName(focused.Pointer);

        nint editFallbackHwnd = focusedHwnd != 0 ? focusedHwnd : guiFocusHwnd;
        if (!isPassword && editFallbackHwnd != 0)
        {
            isPassword = UiaComInterop.IsWin32EditPasswordControl(editFallbackHwnd);
        }

        string? selectedText = null;
        if (captureSelection && !isPassword)
        {
            selectedText = UiaComInterop.ReadSelectedTextFromElement(
                focused.Pointer,
                editFallbackHwnd,
                UiaComInterop.MaxSelectionChars);
        }

        return new UiaFocusSnapshot(
            FocusedProcessId: focusedPid,
            FocusedHwnd: focusedHwnd,
            IsPassword: isPassword,
            ControlType: controlType,
            ClassName: className,
            SelectedText: selectedText,
            FallbackWindowTitle: fallbackTitle);
    }

    private async Task<string?> TryCaptureSelectionViaClipboardAsync(uint targetThreadId, CancellationToken cancellationToken)
    {
        if (_clipboardSelectionStrategy is not null)
        {
            try
            {
                return await _clipboardSelectionStrategy(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }
        }

        if (_textInjector is null)
        {
            return null;
        }

        try
        {
            string? priorClipboard = await _textInjector.ReadClipboardTextAsync(cancellationToken).ConfigureAwait(false);
            uint beforeSeq = Win32Native.GetClipboardSequenceNumber();

            SendSyntheticCtrlC(targetThreadId);

            bool changed = false;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                if (Win32Native.GetClipboardSequenceNumber() != beforeSeq)
                {
                    changed = true;
                    break;
                }
            }

            if (!changed)
            {
                return null;
            }

            string? captured = await _textInjector.ReadClipboardTextAsync(cancellationToken).ConfigureAwait(false);

            if (priorClipboard is not null)
            {
                _textInjector.CopyToClipboard(priorClipboard);
            }

            return captured;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static unsafe void SendSyntheticCtrlC(uint targetThreadId)
    {
        nint hkl = targetThreadId != 0
            ? Win32Native.GetKeyboardLayout(targetThreadId)
            : Win32Native.GetKeyboardLayout(0);
        short cScan = Win32Native.VkKeyScanExW('c', hkl);
        ushort cVk = cScan != -1 ? (ushort)(cScan & 0xFF) : (ushort)'C';

        Win32Native.INPUT* inputs = stackalloc Win32Native.INPUT[4];
        inputs[0] = Win32Native.INPUT.CreateKeyboard(ShortcutBinding.VkControl, 0, 0, Win32Native.SyntheticEventMarkerPtr);
        inputs[1] = Win32Native.INPUT.CreateKeyboard(cVk, 0, 0, Win32Native.SyntheticEventMarkerPtr);
        inputs[2] = Win32Native.INPUT.CreateKeyboard(cVk, 0, Win32Native.KEYEVENTF_KEYUP, Win32Native.SyntheticEventMarkerPtr);
        inputs[3] = Win32Native.INPUT.CreateKeyboard(ShortcutBinding.VkControl, 0, Win32Native.KEYEVENTF_KEYUP, Win32Native.SyntheticEventMarkerPtr);
        _ = Win32Native.SendInput(4, inputs, sizeof(Win32Native.INPUT));
    }

    private static nint QueryGuiFocusWindow(uint threadId)
    {
        if (threadId == 0)
        {
            return 0;
        }

        Win32Native.GUITHREADINFO info = new()
        {
            CbSize = (uint)Marshal.SizeOf<Win32Native.GUITHREADINFO>(),
        };

        return Win32Native.GetGUIThreadInfo(threadId, ref info) ? info.HwndFocus : 0;
    }

    private static bool IsUserVisibleAppWindow(nint hwnd)
    {
        if (hwnd == 0 || !Win32Native.IsWindowVisible(hwnd))
        {
            return false;
        }

        if (WindowIdentityResolver.IsWindowCloaked(hwnd))
        {
            return false;
        }

        if (Win32Native.GetWindowTextLengthW(hwnd) <= 0)
        {
            return false;
        }

        uint exStyle = (uint)Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE);
        bool isAppWindow = (exStyle & UiaComInterop.WS_EX_APPWINDOW) != 0;
        if (!isAppWindow)
        {
            if ((exStyle & Win32Native.WS_EX_TOOLWINDOW) != 0)
            {
                return false;
            }

            if (UiaComInterop.GetWindow(hwnd, UiaComInterop.GW_OWNER) != 0)
            {
                return false;
            }
        }

        if (Win32Native.GetWindowRect(hwnd, out Win32Native.RECT rect)
            && (rect.Width <= 0 || rect.Height <= 0))
        {
            return false;
        }

        string className = Win32Native.GetWindowClassNameSafe(hwnd);
        if (ExcludedShellWindowClasses.Contains(className))
        {
            return false;
        }

        return true;
    }

    private static string NormalizeSelection(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Length > UiaComInterop.MaxSelectionChars
            ? raw[..UiaComInterop.MaxSelectionChars]
            : raw;
    }

    private readonly record struct UiaFocusSnapshot(
        int FocusedProcessId,
        nint FocusedHwnd,
        bool IsPassword,
        int ControlType,
        string? ClassName,
        string? SelectedText,
        string? FallbackWindowTitle)
    {
        public static UiaFocusSnapshot Empty { get; } = new(0, 0, false, 0, null, null, null);
    }
}
