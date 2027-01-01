using System.Runtime.InteropServices;
using VoiceMore.Core.Context;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Context;

/// <summary>
/// Observes the focused text field across non-blocking post-dictation checkpoints
/// (<c>[2.0, 4.5, 8.0, 12.0]</c> seconds) on a dedicated UI Automation MTA worker thread
/// to automatically learn user spelling and terminology fixes into the Personal Dictionary.
/// <para>
/// Verifies target HWND &amp; UIA element identity at every checkpoint, strictly skips password
/// fields (<c>IsPasswordPropertyId</c>), terminals, and password managers, and truncates huge
/// documents (&gt; 20,000 chars) to their trailing 4,000 characters.
/// </para>
/// </summary>
public sealed class UiaPostDictationEditObserver : IPostDictationEditObserver
{
    public const int MaxDocumentCharacters = UiaComInterop.MaxObserverDocumentChars;
    public const int TrailingSliceCharacters = UiaComInterop.ObserverTrailingSliceChars;

    private const int CheckpointSafeguardTimeoutMs = 500;

    private readonly object _lock = new();
    private readonly UiaMtaWorker _uiaWorker;
    private readonly TimeProvider _timeProvider;
    private readonly Func<int, int, CancellationToken, Task<string?>>? _customCheckpointReader;

    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private bool _disposed;

    /// <summary>
    /// Raised whenever post-dictation observation commits one or more learned spelling corrections.
    /// </summary>
    public event Action<IReadOnlyList<LearnedCorrection>>? OnLearnedCorrections;

    public UiaPostDictationEditObserver(
        uint connectionTimeoutMs = UiaComInterop.DefaultUiaTimeoutMs,
        uint transactionTimeoutMs = UiaComInterop.DefaultUiaTimeoutMs,
        TimeProvider? timeProvider = null)
        : this(connectionTimeoutMs, transactionTimeoutMs, timeProvider, customCheckpointReader: null)
    {
    }

    internal UiaPostDictationEditObserver(
        uint connectionTimeoutMs,
        uint transactionTimeoutMs,
        TimeProvider? timeProvider,
        Func<int, int, CancellationToken, Task<string?>>? customCheckpointReader)
    {
        _uiaWorker = new UiaMtaWorker(connectionTimeoutMs, transactionTimeoutMs);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _customCheckpointReader = customCheckpointReader;
    }

    public bool IsObserving
    {
        get
        {
            lock (_lock)
            {
                return _activeTask is { IsCompleted: false };
            }
        }
    }

    public void ScheduleObservation(
        int targetProcessId,
        string bundleId,
        string insertedText,
        Action<IReadOnlyList<LearnedCorrection>> onLearned,
        IReadOnlyList<double>? checkpointsSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(onLearned);

        Cancel();

        if (_disposed)
        {
            return;
        }

        IReadOnlyList<double> rawCheckpoints = checkpointsSeconds ?? PostDictationObservationTracker.DefaultCheckpointsSeconds;
        double[] sortedCheckpoints = rawCheckpoints
            .Where(static s => s > 0.0 && !double.IsNaN(s) && !double.IsInfinity(s))
            .OrderBy(static s => s)
            .ToArray();

        if (targetProcessId <= 0
            || sortedCheckpoints.Length == 0
            || string.IsNullOrWhiteSpace(insertedText)
            || FocusGuardPolicy.ShouldSkipAutoDictionaryLearning(bundleId, isPasswordField: false))
        {
            return;
        }

        CancellationTokenSource cts = new();
        CancellationTokenSource? previousCts;
        lock (_lock)
        {
            if (_disposed)
            {
                cts.Dispose();
                return;
            }

            previousCts = _activeCts;
            _activeCts = cts;
            _activeTask = RunObservationLoopAsync(
                targetProcessId,
                insertedText,
                sortedCheckpoints,
                onLearned,
                cts);
        }

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by completing task.
            }
        }
    }

    public void Cancel()
    {
        CancellationTokenSource? toCancel;
        lock (_lock)
        {
            toCancel = _activeCts;
            _activeCts = null;
        }

        if (toCancel is not null)
        {
            try
            {
                toCancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by completing task.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        Cancel();
        _uiaWorker.Dispose();
    }

    /// <summary>
    /// Truncates documents exceeding 20,000 characters down to their trailing 4,000 characters
    /// so <see cref="CorrectionExtractor"/> stays fast and bounded.
    /// </summary>
    public static string TruncateHugeDocument(string text) =>
        UiaComInterop.TruncateHugeDocument(text, MaxDocumentCharacters, TrailingSliceCharacters);

    internal Task WaitForCurrentObservationAsync()
    {
        Task? current;
        lock (_lock)
        {
            current = _activeTask;
        }

        return current ?? Task.CompletedTask;
    }

    private async Task RunObservationLoopAsync(
        int targetProcessId,
        string insertedText,
        double[] sortedCheckpoints,
        Action<IReadOnlyList<LearnedCorrection>> onLearned,
        CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;

        try
        {
            ObservationTargetAnchor? anchor = null;
            if (_customCheckpointReader is null)
            {
                anchor = await CaptureInitialAnchorBoundedAsync(targetProcessId, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || anchor is null)
                {
                    return;
                }
            }

            PostDictationObservationTracker tracker = new(insertedText);
            double elapsedSeconds = 0.0;

            for (int index = 0; index < sortedCheckpoints.Length; index++)
            {
                double targetTime = sortedCheckpoints[index];
                double delta = Math.Max(0.0, targetTime - elapsedSeconds);
                if (delta > 0.0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(delta), _timeProvider, ct).ConfigureAwait(false);
                }

                elapsedSeconds = targetTime;
                if (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }

                bool isFinal = index == sortedCheckpoints.Length - 1;
                string? fieldValue;

                if (_customCheckpointReader is not null)
                {
                    string? raw = await _customCheckpointReader(targetProcessId, index, ct).ConfigureAwait(false);
                    fieldValue = raw is not null ? TruncateHugeDocument(raw) : null;
                }
                else
                {
                    CheckpointReadResult read = await ReadCheckpointBoundedAsync(targetProcessId, anchor!, ct)
                        .ConfigureAwait(false);
                    if (read.IsPasswordAbort)
                    {
                        return;
                    }

                    fieldValue = read.FieldValue;
                }

                if (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }

                ObservationAction action = tracker.Record(fieldValue, isFinal);
                switch (action.Kind)
                {
                    case ObservationActionKind.ContinueWaiting:
                        continue;

                    case ObservationActionKind.Commit:
                        if (action.Corrections.Count > 0)
                        {
                            EmitLearnedCorrections(action.Corrections, onLearned);
                        }

                        return;

                    case ObservationActionKind.Stop:
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Cancel(), overlapping ScheduleObservation(), or Dispose().
        }
        catch (ObjectDisposedException)
        {
            // Expected during disposal.
        }
        catch
        {
            // Best-effort background learning must never crash the host process.
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeCts, cts))
                {
                    _activeCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private void EmitLearnedCorrections(
        IReadOnlyList<LearnedCorrection> corrections,
        Action<IReadOnlyList<LearnedCorrection>> onLearned)
    {
        try
        {
            onLearned(corrections);
        }
        catch
        {
            // Isolate callback errors so event subscribers still execute.
        }

        try
        {
            OnLearnedCorrections?.Invoke(corrections);
        }
        catch
        {
            // Isolate subscriber errors.
        }
    }

    private async Task<ObservationTargetAnchor?> CaptureInitialAnchorBoundedAsync(
        int targetProcessId,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CheckpointSafeguardTimeoutMs);

        try
        {
            return await _uiaWorker.RunAsync(
                uia => CaptureInitialAnchorOnMta(uia, targetProcessId),
                timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<CheckpointReadResult> ReadCheckpointBoundedAsync(
        int targetProcessId,
        ObservationTargetAnchor anchor,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(CheckpointSafeguardTimeoutMs);

        try
        {
            return await _uiaWorker.RunAsync(
                uia => ReadCheckpointOnMta(uia, targetProcessId, anchor),
                timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CheckpointReadResult.SwitchedOrEmpty;
        }
    }

    private static ObservationTargetAnchor? CaptureInitialAnchorOnMta(nint uia, int targetProcessId)
    {
        nint fgHwnd = Win32Native.GetForegroundWindow();
        if (fgHwnd == 0)
        {
            return null;
        }

        ResolvedWindowIdentity front = WindowIdentityResolver.ResolveWindow(fgHwnd);
        if ((int)front.ProcessId != targetProcessId)
        {
            return null;
        }

        if (FocusGuardPolicy.ShouldSkipAutoDictionaryLearning(front.ExeName, isPasswordField: false))
        {
            return null;
        }

        nint guiFocusHwnd = QueryGuiFocusWindow(front.ThreadId);

        if (uia != 0)
        {
            using ComPtr focused = UiaComInterop.GetFocusedElement(uia);
            if (!focused.IsNull)
            {
                if (UiaComInterop.GetCurrentIsPassword(focused.Pointer))
                {
                    return null;
                }

                int focusedPid = UiaComInterop.GetCurrentProcessId(focused.Pointer);
                if (focusedPid > 0 && focusedPid != targetProcessId)
                {
                    (string focusedPath, string focusedExe) = WindowIdentityResolver.QueryProcessPathAndName((uint)focusedPid);
                    bool isHelper = WindowIdentityResolver.IsEmbeddedWindowsHelper(focusedPath, focusedExe, front.ExecutablePath)
                        || (front.IsUnwrappedUwp && string.Equals(focusedExe, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase));
                    if (!isHelper)
                    {
                        return null;
                    }
                }

                nint focusedHwnd = UiaComInterop.GetCurrentNativeWindowHandle(focused.Pointer);
                nint effectiveHwnd = focusedHwnd != 0 ? focusedHwnd : guiFocusHwnd;
                if (UiaComInterop.IsWin32EditPasswordControl(effectiveHwnd))
                {
                    return null;
                }

                int[]? runtimeId = UiaComInterop.GetRuntimeId(focused.Pointer);
                return new ObservationTargetAnchor(
                    ForegroundHwnd: fgHwnd,
                    ExecutablePath: front.ExecutablePath,
                    IsUnwrappedUwp: front.IsUnwrappedUwp,
                    FocusedHwnd: effectiveHwnd,
                    RuntimeId: runtimeId);
            }
        }

        if (guiFocusHwnd == 0 || UiaComInterop.IsWin32EditPasswordControl(guiFocusHwnd))
        {
            return null;
        }

        return new ObservationTargetAnchor(
            ForegroundHwnd: fgHwnd,
            ExecutablePath: front.ExecutablePath,
            IsUnwrappedUwp: front.IsUnwrappedUwp,
            FocusedHwnd: guiFocusHwnd,
            RuntimeId: null);
    }

    private static CheckpointReadResult ReadCheckpointOnMta(
        nint uia,
        int targetProcessId,
        ObservationTargetAnchor anchor)
    {
        nint currentFg = Win32Native.GetForegroundWindow();
        if (currentFg == 0 || currentFg != anchor.ForegroundHwnd)
        {
            return CheckpointReadResult.SwitchedOrEmpty;
        }

        ResolvedWindowIdentity currentFront = WindowIdentityResolver.ResolveWindow(currentFg);
        if ((int)currentFront.ProcessId != targetProcessId)
        {
            return CheckpointReadResult.SwitchedOrEmpty;
        }

        nint guiFocusHwnd = QueryGuiFocusWindow(currentFront.ThreadId);

        if (uia != 0)
        {
            using ComPtr focused = UiaComInterop.GetFocusedElement(uia);
            if (!focused.IsNull)
            {
                if (UiaComInterop.GetCurrentIsPassword(focused.Pointer))
                {
                    return CheckpointReadResult.PasswordAbort;
                }

                nint currentHwnd = UiaComInterop.GetCurrentNativeWindowHandle(focused.Pointer);
                nint effectiveHwnd = currentHwnd != 0 ? currentHwnd : guiFocusHwnd;
                if (UiaComInterop.IsWin32EditPasswordControl(effectiveHwnd))
                {
                    return CheckpointReadResult.PasswordAbort;
                }

                if (!MatchesTargetElement(focused.Pointer, effectiveHwnd, anchor))
                {
                    return CheckpointReadResult.SwitchedOrEmpty;
                }

                string? text = UiaComInterop.ReadFieldTextForObservation(
                    focused.Pointer,
                    effectiveHwnd,
                    MaxDocumentCharacters,
                    TrailingSliceCharacters);
                return CheckpointReadResult.WithValue(text);
            }
        }

        if (guiFocusHwnd == 0)
        {
            return CheckpointReadResult.SwitchedOrEmpty;
        }

        if (UiaComInterop.IsWin32EditPasswordControl(guiFocusHwnd))
        {
            return CheckpointReadResult.PasswordAbort;
        }

        if (anchor.FocusedHwnd != 0 && guiFocusHwnd != anchor.FocusedHwnd)
        {
            return CheckpointReadResult.SwitchedOrEmpty;
        }

        string? win32Text = UiaComInterop.ReadFieldTextForObservation(
            0,
            guiFocusHwnd,
            MaxDocumentCharacters,
            TrailingSliceCharacters);
        return CheckpointReadResult.WithValue(win32Text);
    }

    private static bool MatchesTargetElement(nint currentElement, nint currentHwnd, ObservationTargetAnchor anchor)
    {
        if (anchor.RuntimeId is { Length: > 0 } expectedId)
        {
            int[]? currentId = UiaComInterop.GetRuntimeId(currentElement);
            return currentId is not null && currentId.AsSpan().SequenceEqual(expectedId);
        }

        if (anchor.FocusedHwnd != 0 && currentHwnd != 0)
        {
            return currentHwnd == anchor.FocusedHwnd;
        }

        return true;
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

    private sealed record ObservationTargetAnchor(
        nint ForegroundHwnd,
        string ExecutablePath,
        bool IsUnwrappedUwp,
        nint FocusedHwnd,
        int[]? RuntimeId);

    private readonly record struct CheckpointReadResult(string? FieldValue, bool IsPasswordAbort)
    {
        public static CheckpointReadResult SwitchedOrEmpty { get; } = new(null, IsPasswordAbort: false);
        public static CheckpointReadResult PasswordAbort { get; } = new(null, IsPasswordAbort: true);
        public static CheckpointReadResult WithValue(string? value) => new(value, IsPasswordAbort: false);
    }
}
