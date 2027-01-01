using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.SystemServices;

/// <summary>
/// Enforces single-instance execution per Windows user using a named <see cref="Mutex"/>
/// (<c>Global\VoiceMore.SingleInstance.&lt;UserSid&gt;</c>, falling back to
/// <c>Local\VoiceMore.SingleInstance</c>) paired with a named <see cref="EventWaitHandle"/>
/// that allows secondary launches (including across UAC elevation boundaries) to signal the
/// primary instance to activate its main window.
/// </summary>
public sealed partial class SingleInstanceGuard : IDisposable
{
    private const uint SddlRevision1 = 1u;
    private const uint SynchronizeAccess = 0x00100000u;
    private const int ErrorAccessDenied = 5;
    private const int ErrorAlreadyExists = 183;

    private static readonly object ProcessOwnedLock = new();
    private static readonly HashSet<string> OwnedInCurrentProcess = new(StringComparer.OrdinalIgnoreCase);

    private SafeWaitHandle? _mutexHandle;
    private NativeWaitHandle? _activationEvent;
    private ManualResetEvent? _stopEvent;
    private Thread? _listenerThread;
    private bool _ownsMutex;
    private bool _disposed;

    public string MutexName { get; }
    public string ActivationEventName { get; }
    public bool IsPrimaryInstance { get; }

    /// <summary>
    /// Raised on the primary instance whenever a secondary launch signals activation.
    /// </summary>
    public event Action? ActivationRequested;

    public SingleInstanceGuard(string? instanceKeyOverride = null)
    {
        (string primaryMutexName, string primaryEventName, string fallbackMutexName, string fallbackEventName) =
            BuildSynchronizationNames(instanceKeyOverride);

        AcquireOutcome primaryOutcome = TryAcquireNames(
            primaryMutexName,
            primaryEventName,
            out SafeWaitHandle? mutexHandle,
            out NativeWaitHandle? actEvent,
            out bool isPrimary);

        if (primaryOutcome == AcquireOutcome.Succeeded)
        {
            MutexName = primaryMutexName;
            ActivationEventName = primaryEventName;
            _mutexHandle = mutexHandle;
            _activationEvent = actEvent;
            _ownsMutex = isPrimary;
            IsPrimaryInstance = isPrimary;
        }
        else if (primaryOutcome == AcquireOutcome.ExistingDenied)
        {
            // Another instance (e.g., running elevated under a split token) already owns the
            // primary mutex. Do NOT fall back to Local\ or claim primary ownership.
            MutexName = primaryMutexName;
            ActivationEventName = primaryEventName;
            IsPrimaryInstance = false;
        }
        else if (TryAcquireNames(
                     fallbackMutexName,
                     fallbackEventName,
                     out mutexHandle,
                     out actEvent,
                     out isPrimary) == AcquireOutcome.Succeeded)
        {
            MutexName = fallbackMutexName;
            ActivationEventName = fallbackEventName;
            _mutexHandle = mutexHandle;
            _activationEvent = actEvent;
            _ownsMutex = isPrimary;
            IsPrimaryInstance = isPrimary;
        }
        else
        {
            MutexName = fallbackMutexName;
            ActivationEventName = fallbackEventName;
            IsPrimaryInstance = false;
        }

        if (IsPrimaryInstance && _activationEvent is not null)
        {
            _stopEvent = new ManualResetEvent(initialState: false);
            _listenerThread = new Thread(RunActivationListener)
            {
                IsBackground = true,
                Name = "VoiceMore.SingleInstanceListener",
            };
            _listenerThread.Start();
        }
    }

    /// <summary>
    /// Signals the already-running primary instance to bring its main window to the foreground.
    /// </summary>
    public bool TrySignalExistingInstance()
    {
        if (_disposed)
        {
            return false;
        }

        if (_activationEvent is not null)
        {
            try
            {
                return Win32Native.SetEvent(_activationEvent.SafeWaitHandle.DangerousGetHandle());
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        try
        {
            if (EventWaitHandle.TryOpenExisting(ActivationEventName, out EventWaitHandle? existing))
            {
                using (existing)
                {
                    return existing.Set();
                }
            }
        }
        catch (Exception)
        {
            // Unable to open existing named event.
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            _stopEvent?.Set();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        Thread? thread = _listenerThread;
        _listenerThread = null;
        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        _stopEvent?.Dispose();
        _stopEvent = null;

        _activationEvent?.Dispose();
        _activationEvent = null;

        if (_mutexHandle is not null)
        {
            if (_ownsMutex)
            {
                try
                {
                    if (!_mutexHandle.IsClosed && !_mutexHandle.IsInvalid)
                    {
                        _ = ReleaseMutex(_mutexHandle.DangerousGetHandle());
                    }
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed.
                }

                lock (ProcessOwnedLock)
                {
                    OwnedInCurrentProcess.Remove(MutexName);
                }

                _ownsMutex = false;
            }

            _mutexHandle.Dispose();
            _mutexHandle = null;
        }
    }

    private void RunActivationListener()
    {
        WaitHandle? activate = _activationEvent;
        ManualResetEvent? stop = _stopEvent;
        if (activate is null || stop is null)
        {
            return;
        }

        WaitHandle[] handles = [stop, activate];
        while (!_disposed)
        {
            try
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0 || _disposed)
                {
                    break;
                }

                if (signaled == 1)
                {
                    InvokeSafe(ActivationRequested);
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception)
            {
                break;
            }
        }
    }

    private enum AcquireOutcome
    {
        Succeeded,
        ExistingDenied,
        Failed,
    }

    private static AcquireOutcome TryAcquireNames(
        string mutexName,
        string eventName,
        out SafeWaitHandle? mutexHandle,
        out NativeWaitHandle? activationEvent,
        out bool isPrimary)
    {
        mutexHandle = null;
        activationEvent = null;
        isPrimary = false;

        SafeWaitHandle? candidate = null;
        bool acquired = false;
        bool addedToProcessSet = false;
        nint sdPtr = nint.Zero;

        try
        {
            string sddl = BuildSyncObjectSddl();
            nint saPtr = nint.Zero;
            SECURITY_ATTRIBUTES sa = default;

            if (ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SddlRevision1, out sdPtr, out _))
            {
                sa = new SECURITY_ATTRIBUTES
                {
                    NLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                    LpSecurityDescriptor = sdPtr,
                    BInheritHandle = 0,
                };
            }

            nint rawMutex = sdPtr != nint.Zero
                ? CreateMutexWithSecurityW(ref sa, bInitialOwner: false, mutexName)
                : CreateMutexRawW(nint.Zero, bInitialOwner: false, mutexName);
            int mutexErr = Marshal.GetLastWin32Error();

            if (rawMutex == nint.Zero)
            {
                if (mutexErr == ErrorAccessDenied)
                {
                    // Probe OpenMutexW to distinguish an already-running elevated instance from a
                    // namespace creation restriction.
                    nint probe = OpenMutexW(SynchronizeAccess, bInheritHandle: false, mutexName);
                    int probeErr = Marshal.GetLastWin32Error();
                    if (probe != nint.Zero)
                    {
                        Win32Native.CloseHandle(probe);
                        return AcquireOutcome.ExistingDenied;
                    }

                    if (probeErr == ErrorAccessDenied)
                    {
                        return AcquireOutcome.ExistingDenied;
                    }
                }

                return AcquireOutcome.Failed;
            }

            bool createdNew = mutexErr != ErrorAlreadyExists;
            candidate = new SafeWaitHandle(rawMutex, ownsHandle: true);

            bool alreadyOwnedInProcess;
            lock (ProcessOwnedLock)
            {
                alreadyOwnedInProcess = OwnedInCurrentProcess.Contains(mutexName);
            }

            if (createdNew || !alreadyOwnedInProcess)
            {
                uint waitRes = Win32Native.WaitForSingleObject(candidate.DangerousGetHandle(), 0u);
                // WAIT_OBJECT_0 (0) or WAIT_ABANDONED (0x80) both grant ownership to this thread.
                acquired = waitRes is Win32Native.WAIT_OBJECT_0 or 0x00000080u;
                if (acquired)
                {
                    lock (ProcessOwnedLock)
                    {
                        OwnedInCurrentProcess.Add(mutexName);
                        addedToProcessSet = true;
                    }
                }
            }

            nint rawEvent = sdPtr != nint.Zero
                ? CreateEventWithSecurityW(ref sa, bManualReset: false, bInitialState: false, eventName)
                : Win32Native.CreateEventW(saPtr, bManualReset: false, bInitialState: false, eventName);
            int eventErr = Marshal.GetLastWin32Error();

            if (rawEvent == nint.Zero)
            {
                CleanupFailedCandidate(candidate, mutexName, acquired, addedToProcessSet);
                return eventErr == ErrorAccessDenied && !acquired
                    ? AcquireOutcome.ExistingDenied
                    : AcquireOutcome.Failed;
            }

            mutexHandle = candidate;
            candidate = null;
            activationEvent = new NativeWaitHandle(new SafeWaitHandle(rawEvent, ownsHandle: true));
            isPrimary = acquired;
            return AcquireOutcome.Succeeded;
        }
        catch (Exception)
        {
            CleanupFailedCandidate(candidate, mutexName, acquired, addedToProcessSet);
            mutexHandle = null;
            activationEvent?.Dispose();
            activationEvent = null;
            isPrimary = false;
            return AcquireOutcome.Failed;
        }
        finally
        {
            if (sdPtr != nint.Zero)
            {
                _ = LocalFree(sdPtr);
            }
        }
    }

    private static void CleanupFailedCandidate(
        SafeWaitHandle? candidate,
        string mutexName,
        bool acquired,
        bool addedToProcessSet)
    {
        if (candidate is null)
        {
            return;
        }

        if (acquired)
        {
            try
            {
                if (!candidate.IsClosed && !candidate.IsInvalid)
                {
                    _ = ReleaseMutex(candidate.DangerousGetHandle());
                }
            }
            catch (Exception)
            {
                // Best-effort release on acquisition failure.
            }
        }

        if (addedToProcessSet)
        {
            lock (ProcessOwnedLock)
            {
                OwnedInCurrentProcess.Remove(mutexName);
            }
        }

        candidate.Dispose();
    }

    private static string BuildSyncObjectSddl()
    {
        string? userSid = TryGetCurrentUserSid();
        string userAce = !string.IsNullOrEmpty(userSid)
            ? $"(A;;GA;;;{userSid})"
            : "(A;;GA;;;OW)";
        return $"D:(A;;GA;;;SY)(A;;GA;;;BA){userAce}S:(ML;;NW;;;LW)";
    }

    private sealed class NativeWaitHandle : WaitHandle
    {
        public NativeWaitHandle(SafeWaitHandle handle)
        {
            SafeWaitHandle = handle;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public uint NLength;
        public nint LpSecurityDescriptor;
        public int BInheritHandle;
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out nint securityDescriptor,
        out uint securityDescriptorSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint LocalFree(nint hMem);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateMutexWithSecurityW(
        ref SECURITY_ATTRIBUTES lpMutexAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialOwner,
        string lpName);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateMutexW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateMutexRawW(
        nint lpMutexAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialOwner,
        string lpName);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenMutexW(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        string lpName);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseMutex(nint hMutex);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateEventWithSecurityW(
        ref SECURITY_ATTRIBUTES lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        string lpName);

    private static (string PrimaryMutex, string PrimaryEvent, string FallbackMutex, string FallbackEvent)
        BuildSynchronizationNames(string? instanceKeyOverride)
    {
        if (!string.IsNullOrWhiteSpace(instanceKeyOverride))
        {
            string safeKey = SanitizeKernelNameSuffix(instanceKeyOverride);
            return (
                $@"Local\VoiceMore.SingleInstance.{safeKey}",
                $@"Local\VoiceMore.SingleInstance.Activate.{safeKey}",
                $@"Local\VoiceMore.SingleInstance.{safeKey}",
                $@"Local\VoiceMore.SingleInstance.Activate.{safeKey}");
        }

        string? userSid = TryGetCurrentUserSid();
        if (!string.IsNullOrEmpty(userSid))
        {
            string safeSid = SanitizeKernelNameSuffix(userSid);
            return (
                $@"Global\VoiceMore.SingleInstance.{safeSid}",
                $@"Global\VoiceMore.SingleInstance.Activate.{safeSid}",
                @"Local\VoiceMore.SingleInstance",
                @"Local\VoiceMore.SingleInstance.Activate");
        }

        return (
            @"Local\VoiceMore.SingleInstance",
            @"Local\VoiceMore.SingleInstance.Activate",
            @"Local\VoiceMore.SingleInstance",
            @"Local\VoiceMore.SingleInstance.Activate");
    }

    private static string? TryGetCurrentUserSid()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string SanitizeKernelNameSuffix(string value)
    {
        Span<char> buffer = stackalloc char[Math.Min(value.Length, 128)];
        int count = 0;
        foreach (char ch in value.Trim())
        {
            if (count >= buffer.Length)
            {
                break;
            }

            buffer[count++] = ch is '\\' or '/' or ' ' ? '_' : ch;
        }

        return count > 0 ? new string(buffer[..count]) : "Default";
    }

    private static void InvokeSafe(Action? handler)
    {
        if (handler is null)
        {
            return;
        }

        try
        {
            handler();
        }
        catch (Exception)
        {
            // Keep listener alive even if UI activation callback throws.
        }
    }
}
