using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Injection;

/// <summary>
/// Multi-instance asynchronous Windows Named Pipe server implementing <see cref="ITsfBridge"/>
/// to communicate with in-process <c>VoiceMore.Ime.dll</c> TSF text service instances across
/// desktop, Chromium/Electron, and AppContainer/UWP applications.
/// </summary>
public sealed partial class NamedPipeTsfBridge : ITsfBridge
{
    private const uint SddlRevision1 = 1u;
    private const uint PipeAccessDuplex = 0x00000003u;
    private const uint FileFlagFirstPipeInstance = 0x00080000u;
    private const uint FileFlagOverlapped = 0x40000000u;
    private const uint PipeTypeByte = 0x00000000u;
    private const uint PipeReadmodeByte = 0x00000000u;
    private const uint PipeWait = 0x00000000u;
    private const uint PipeRejectRemoteClients = 0x00000008u;
    private const uint PipeUnlimitedInstances = 255u;
    private const uint PipeBufferBytes = 65_536u;
    private const int ReadBufferBytes = 4_096;
    private const int MaxInboundLineBytes = 262_144;

    private static readonly nint InvalidHandleValue = -1;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TsfRegistrationManager _registrationManager;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<long, ClientConnection> _clients = new();
    private readonly ConcurrentDictionary<string, long> _sessionClientMap = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _trackClientMap = new(StringComparer.Ordinal);
    private readonly object _waitersLock = new();
    private readonly List<PendingResponseWaiter> _waiters = [];

    private CancellationTokenSource? _serverCts;
    private Task? _acceptLoopTask;
    private long _nextClientId;
    private volatile bool _disposed;

    public string PipeName { get; }
    public string SecurityDescriptorSddl { get; }
    public bool IsServerRunning => _serverCts is { IsCancellationRequested: false };
    public int ConnectedClientCount => _clients.Count;

    /// <inheritdoc />
    public event Action<string>? UserInterrupted;

    /// <summary>Alias for <see cref="UserInterrupted"/>.</summary>
    public event Action<string>? OnUserInterrupted
    {
        add => UserInterrupted += value;
        remove => UserInterrupted -= value;
    }

    /// <inheritdoc />
    public event Action<bool, string>? ClientReadyChanged;

    public NamedPipeTsfBridge(
        string? pipeNameOverride = null,
        TsfRegistrationManager? registrationManager = null)
    {
        PipeName = NormalizePipeName(pipeNameOverride);
        SecurityDescriptorSddl = BuildPipeSecurityDescriptorSddl();
        _registrationManager = registrationManager ?? new TsfRegistrationManager();
    }

    /// <summary>
    /// Returns the canonical per-session Named Pipe name (<c>\\.\pipe\VoiceMore.TSF.&lt;SessionId&gt;</c>)
    /// matching <c>voicemore::ime::defaultTsfPipeName()</c> in <c>VoiceMore.Ime/pipe_client.cpp</c>.
    /// </summary>
    public static string GetDefaultPipeName()
    {
        uint sessionId = 0;
        Win32Native.ProcessIdToSessionId(Win32Native.GetCurrentProcessId(), out sessionId);
        return IMEBridgeProtocol.GetWindowsNamedPipeName(unchecked((int)sessionId));
    }

    /// <summary>
    /// Builds the explicit Windows SDDL security descriptor granting the current user,
    /// <c>S-1-15-2-1</c> (ALL APPLICATION PACKAGES), and <c>S-1-15-2-2</c>
    /// (ALL RESTRICTED APPLICATION PACKAGES) read/write pipe access with a Low Mandatory
    /// Integrity Label (<c>S:(ML;;NW;;;LW)</c>) so Chrome, Edge, Notepad, and UWP apps can connect.
    /// </summary>
    public static string BuildPipeSecurityDescriptorSddl(string? userSidOverride = null)
    {
        string? userSid = !string.IsNullOrWhiteSpace(userSidOverride)
            ? userSidOverride
            : TryGetCurrentUserSid();

        string ownerAce = !string.IsNullOrEmpty(userSid)
            ? $"(A;;GA;;;{userSid})"
            : "(A;;GA;;;OW)";

        // Grant AppContainer clients strictly FILE_GENERIC_READ | FILE_WRITE_DATA | FILE_WRITE_EA |
        // FILE_WRITE_ATTRIBUTES (0x0012019B), intentionally omitting FILE_APPEND_DATA (0x0004 ==
        // FILE_CREATE_PIPE_INSTANCE) so sandboxed processes cannot spawn rogue server instances.
        return $"D:(A;;GA;;;SY)(A;;GA;;;BA){ownerAce}(A;;0x0012019B;;;S-1-15-2-1)(A;;0x0012019B;;;S-1-15-2-2)S:(ML;;NW;;;LW)";
    }

    /// <inheritdoc />
    public ImeRegistrationState GetRegistrationState() => _registrationManager.QueryStatus();

    /// <inheritdoc />
    public Task<bool> InstallAndRegisterAsync(CancellationToken cancellationToken = default) =>
        _registrationManager.LaunchElevatedInstallAsync(cancellationToken);

    /// <inheritdoc />
    public Task<bool> UninstallAsync(CancellationToken cancellationToken = default) =>
        _registrationManager.LaunchElevatedUninstallAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<bool> StartServerAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_serverCts is { IsCancellationRequested: false })
            {
                return true;
            }

            // Create the initial server instance with FILE_FLAG_FIRST_PIPE_INSTANCE so a
            // pre-existing squatter pipe is rejected instead of silently joined.
            NamedPipeServerStream? firstInstance = TryCreatePipeServerInstance(isFirstInstance: true);
            if (firstInstance is null)
            {
                return false;
            }

            CancellationTokenSource cts = new();
            _serverCts = cts;
            _acceptLoopTask = Task.Run(() => RunAcceptLoopAsync(firstInstance, cts.Token), CancellationToken.None);
            return true;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <inheritdoc />
    public Task StopServerAsync() => StopServerInternalAsync(markDisposed: false);

    private async Task StopServerInternalAsync(bool markDisposed)
    {
        CancellationTokenSource? cts;
        Task? acceptTask;

        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (markDisposed)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            cts = _serverCts;
            acceptTask = _acceptLoopTask;
            _serverCts = null;
            _acceptLoopTask = null;
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Accept loop shutdown errors are expected on cancellation.
            }
        }

        cts?.Dispose();

        foreach (KeyValuePair<long, ClientConnection> kv in _clients.ToArray())
        {
            if (_clients.TryRemove(kv.Key, out ClientConnection? conn))
            {
                conn.Dispose();
            }
        }

        _sessionClientMap.Clear();
        _trackClientMap.Clear();
        FailAllPendingWaiters();
    }

    /// <inheritdoc />
    public async Task<bool> PingAsync(
        string sessionId,
        int hostPid,
        int timeoutMs,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int effectiveTimeoutMs = timeoutMs > 0
            ? timeoutMs
            : IMEBridgeProtocol.Spec.TimeoutsMs.ClientReadyTimeoutMs;

        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.Ping,
            SessionId = sessionId ?? string.Empty,
            HostPid = hostPid > 0 ? hostPid : Environment.ProcessId,
        };

        string line = IMEBridgeProtocol.SerializeCommandLine(cmd);
        byte[] payload = Utf8NoBom.GetBytes(line);

        ClientConnection[] snapshot = _clients.Values.ToArray();
        PendingResponseWaiter waiter = new(
            isPing: true,
            sessionId: cmd.SessionId,
            expectedAckKind: string.Empty,
            expectedTrackId: string.Empty,
            pingPayload: payload,
            expectedNegativeReplies: snapshot.Length);

        AddWaiter(waiter);
        try
        {
            if (snapshot.Length > 0)
            {
                int sentCount = await BroadcastToClientsAsync(snapshot, payload, cancellationToken).ConfigureAwait(false);
                if (sentCount == 0)
                {
                    waiter.SetExpectedNegativeReplies(0);
                }
                else if (sentCount < snapshot.Length)
                {
                    waiter.AdjustExpectedNegativeReplies(sentCount - snapshot.Length);
                }
            }

            return await AwaitWaiterWithTimeoutAsync(waiter, effectiveTimeoutMs, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RemoveWaiter(waiter);
        }
    }

    /// <inheritdoc />
    public Task<bool> UpdateMarkedAsync(
        string sessionId,
        long seq,
        string text,
        string targetApp,
        int hostPid,
        bool polishStyle = false,
        TextSpanRange? preexistingMarkedRange = null,
        CancellationToken cancellationToken = default)
    {
        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.UpdateMarked,
            SessionId = sessionId ?? string.Empty,
            Seq = seq,
            Text = text ?? string.Empty,
            TargetApp = targetApp ?? string.Empty,
            HostPid = hostPid > 0 ? hostPid : Environment.ProcessId,
            PolishStyle = polishStyle,
            PreexistingMarkedRange = preexistingMarkedRange,
        };

        return SendCommandAndWaitAckAsync(
            cmd,
            expectedAckKind: "updateMarked",
            timeoutMs: IMEBridgeProtocol.Spec.TimeoutsMs.UpdateMarkedAckTimeoutMs,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> CommitAsync(
        string sessionId,
        string text,
        string targetApp,
        TextSpanRange? preexistingMarkedRange = null,
        CancellationToken cancellationToken = default)
    {
        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.Commit,
            SessionId = sessionId ?? string.Empty,
            Text = text ?? string.Empty,
            TargetApp = targetApp ?? string.Empty,
            HostPid = Environment.ProcessId,
            PreexistingMarkedRange = preexistingMarkedRange,
        };

        return SendCommandAndWaitAckAsync(
            cmd,
            expectedAckKind: "commit",
            timeoutMs: IMEBridgeProtocol.Spec.TimeoutsMs.CommitAckTimeoutMs,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> CommitCurrentAsync(
        string sessionId,
        string targetApp,
        CancellationToken cancellationToken = default)
    {
        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.CommitCurrent,
            SessionId = sessionId ?? string.Empty,
            TargetApp = targetApp ?? string.Empty,
            HostPid = Environment.ProcessId,
        };

        return SendCommandAndWaitAckAsync(
            cmd,
            expectedAckKind: "commitCurrent",
            timeoutMs: IMEBridgeProtocol.Spec.TimeoutsMs.CommitCurrentAckTimeoutMs,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> CancelAsync(
        string sessionId,
        string targetApp,
        CancellationToken cancellationToken = default)
    {
        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.Cancel,
            SessionId = sessionId ?? string.Empty,
            TargetApp = targetApp ?? string.Empty,
            HostPid = Environment.ProcessId,
        };

        return SendCommandAndWaitAckAsync(
            cmd,
            expectedAckKind: "cancel",
            timeoutMs: IMEBridgeProtocol.Spec.TimeoutsMs.CancelAckTimeoutMs,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> TrackCommitAsync(
        string sessionId,
        string trackId,
        string rawText,
        string targetApp,
        CancellationToken cancellationToken = default)
    {
        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.TrackCommit,
            SessionId = sessionId ?? string.Empty,
            TrackId = trackId ?? string.Empty,
            Text = rawText ?? string.Empty,
            TargetApp = targetApp ?? string.Empty,
            HostPid = Environment.ProcessId,
        };

        return SendCommandAndWaitAckAsync(
            cmd,
            expectedAckKind: "trackCommit",
            timeoutMs: IMEBridgeProtocol.Spec.TimeoutsMs.CommitAckTimeoutMs,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> ReplaceTrackedAsync(
        string sessionId,
        string trackId,
        string polishedText,
        string targetApp,
        CancellationToken cancellationToken = default)
    {
        ImePipeCommand cmd = new()
        {
            Kind = ImeCommandKind.ReplaceTracked,
            SessionId = sessionId ?? string.Empty,
            TrackId = trackId ?? string.Empty,
            Text = polishedText ?? string.Empty,
            TargetApp = targetApp ?? string.Empty,
            HostPid = Environment.ProcessId,
        };

        return SendCommandAndWaitAckAsync(
            cmd,
            expectedAckKind: "replaceTracked",
            timeoutMs: IMEBridgeProtocol.Spec.TimeoutsMs.CommitAckTimeoutMs,
            cancellationToken);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            StopServerInternalAsync(markDisposed: true).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            _disposed = true;
            // Never throw during Dispose.
        }
    }

    private async Task<bool> SendCommandAndWaitAckAsync(
        ImePipeCommand command,
        string expectedAckKind,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ClientConnection[] targets = SelectTargetClients(command.SessionId, command.TrackId, command.TargetApp);
        if (targets.Length == 0)
        {
            return false;
        }

        byte[] payload = Utf8NoBom.GetBytes(IMEBridgeProtocol.SerializeCommandLine(command));
        PendingResponseWaiter waiter = new(
            isPing: false,
            sessionId: command.SessionId,
            expectedAckKind: expectedAckKind,
            expectedTrackId: command.TrackId,
            pingPayload: null,
            expectedNegativeReplies: targets.Length);

        AddWaiter(waiter);
        try
        {
            int sentCount = await BroadcastToClientsAsync(targets, payload, cancellationToken).ConfigureAwait(false);
            if (sentCount == 0)
            {
                return false;
            }

            if (sentCount < targets.Length)
            {
                waiter.AdjustExpectedNegativeReplies(sentCount - targets.Length);
            }

            bool ackOk = await AwaitWaiterWithTimeoutAsync(waiter, timeoutMs, cancellationToken).ConfigureAwait(false);
            if (command.Kind is ImeCommandKind.Commit or ImeCommandKind.CommitCurrent or ImeCommandKind.Cancel)
            {
                _sessionClientMap.TryRemove(command.SessionId, out _);
            }
            else if (command.Kind == ImeCommandKind.ReplaceTracked && !string.IsNullOrEmpty(command.TrackId))
            {
                _trackClientMap.TryRemove(command.TrackId, out _);
            }

            return ackOk;
        }
        finally
        {
            RemoveWaiter(waiter);
        }
    }

    private ClientConnection[] SelectTargetClients(string sessionId, string trackId, string targetApp)
    {
        if (!string.IsNullOrEmpty(trackId)
            && _trackClientMap.TryGetValue(trackId, out long trackOwnerId)
            && _clients.TryGetValue(trackOwnerId, out ClientConnection? trackOwner))
        {
            return [trackOwner];
        }

        if (!string.IsNullOrEmpty(sessionId)
            && _sessionClientMap.TryGetValue(sessionId, out long sessionOwnerId)
            && _clients.TryGetValue(sessionOwnerId, out ClientConnection? sessionOwner))
        {
            return [sessionOwner];
        }

        ClientConnection[] all = _clients.Values.ToArray();
        if (all.Length == 0)
        {
            return [];
        }

        // Priority 1: Focused ready client matching targetApp.
        ClientConnection? exactReady = all
            .Where(c => c.HasClient && IMEBridgeProtocol.MatchesClientTarget(targetApp, c.ClientApp, caseInsensitive: true))
            .OrderByDescending(static c => c.LastReadyTick)
            .FirstOrDefault();
        if (exactReady is not null)
        {
            return [exactReady];
        }

        // Priority 2: Clients that have not explicitly announced ready=false and match targetApp.
        ClientConnection[] matching = all
            .Where(c => !c.HasReportedReady || c.HasClient)
            .Where(c => IMEBridgeProtocol.MatchesClientTarget(targetApp, c.ClientApp, caseInsensitive: true))
            .ToArray();
        if (matching.Length > 0)
        {
            return matching;
        }

        return all;
    }

    private async Task RunAcceptLoopAsync(NamedPipeServerStream firstInstance, CancellationToken cancellationToken)
    {
        NamedPipeServerStream? pendingServer = firstInstance;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                pendingServer ??= TryCreatePipeServerInstance(isFirstInstance: false);
                if (pendingServer is null)
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await pendingServer.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                NamedPipeServerStream connectedStream = pendingServer;
                pendingServer = null;

                long clientId = Interlocked.Increment(ref _nextClientId);
                ClientConnection conn = new(clientId, connectedStream);
                _clients[clientId] = conn;

                // Start reading immediately before creating the next listening pipe instance.
                _ = Task.Run(() => RunClientReadLoopAsync(conn, cancellationToken), CancellationToken.None);

                // If a PingAsync waiter is currently active, probe the newly connected client too.
                ForwardActivePingsToNewClient(conn);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on StopServerAsync / Dispose.
        }
        catch (Exception)
        {
            // Stop accept loop cleanly on fatal pipe error.
        }
        finally
        {
            pendingServer?.Dispose();
        }
    }

    private void ForwardActivePingsToNewClient(ClientConnection conn)
    {
        List<byte[]> payloads = [];
        lock (_waitersLock)
        {
            foreach (PendingResponseWaiter waiter in _waiters)
            {
                if (waiter.IsPing && waiter.PingPayload is not null && !waiter.Task.IsCompleted)
                {
                    waiter.AdjustExpectedNegativeReplies(1);
                    payloads.Add(waiter.PingPayload);
                }
            }
        }

        if (payloads.Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            foreach (byte[] payload in payloads)
            {
                await conn.WriteAsync(payload, CancellationToken.None).ConfigureAwait(false);
            }
        }, CancellationToken.None);
    }

    private async Task RunClientReadLoopAsync(ClientConnection conn, CancellationToken cancellationToken)
    {
        byte[] readBuffer = new byte[ReadBufferBytes];
        using MemoryStream lineBuffer = new(512);

        try
        {
            while (!cancellationToken.IsCancellationRequested && conn.Stream.IsConnected)
            {
                int bytesRead = await conn.Stream.ReadAsync(readBuffer, cancellationToken).ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    break;
                }

                int segmentStart = 0;
                for (int i = 0; i < bytesRead; i++)
                {
                    if (readBuffer[i] != (byte)'\n')
                    {
                        continue;
                    }

                    int chunkLen = i - segmentStart;
                    if (chunkLen > 0 && lineBuffer.Length + chunkLen <= MaxInboundLineBytes)
                    {
                        lineBuffer.Write(readBuffer, segmentStart, chunkLen);
                    }

                    if (lineBuffer.Length > 0 && lineBuffer.Length <= MaxInboundLineBytes)
                    {
                        int len = (int)lineBuffer.Length;
                        byte[] raw = lineBuffer.GetBuffer();
                        if (len > 0 && raw[len - 1] == (byte)'\r')
                        {
                            len--;
                        }

                        if (len > 0)
                        {
                            string jsonLine = Utf8NoBom.GetString(raw, 0, len);
                            HandleInboundLine(conn, jsonLine);
                        }
                    }

                    lineBuffer.SetLength(0);
                    segmentStart = i + 1;
                }

                int trailing = bytesRead - segmentStart;
                if (trailing > 0)
                {
                    if (lineBuffer.Length + trailing > MaxInboundLineBytes)
                    {
                        // Drop oversized malformed line to bound memory usage.
                        lineBuffer.SetLength(0);
                    }
                    else
                    {
                        lineBuffer.Write(readBuffer, segmentStart, trailing);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal server shutdown.
        }
        catch (IOException)
        {
            // Client pipe disconnected.
        }
        catch (ObjectDisposedException)
        {
            // Stream closed concurrently during shutdown.
        }
        finally
        {
            _clients.TryRemove(conn.Id, out _);
            RemoveClientMappings(conn.Id);
            bool wasReady = conn.HasClient;
            string previousApp = conn.ClientApp;
            conn.Dispose();

            if (wasReady)
            {
                RaiseClientReadyChanged(false, previousApp);
            }

            if (_clients.IsEmpty)
            {
                FailPendingAckWaiters();
            }
        }
    }

    private void HandleInboundLine(ClientConnection conn, string jsonLine)
    {
        if (!IMEBridgeProtocol.TryParseResponseLine(jsonLine, out ImePipeResponse? response) || response is null)
        {
            return;
        }

        switch (response.Kind)
        {
            case ImeResponseKind.Ready:
                conn.UpdateReady(response.HasClient, response.ClientApp);
                RaiseClientReadyChanged(response.HasClient, response.ClientApp);
                break;

            case ImeResponseKind.Pong:
                conn.UpdateReady(response.HasClient, response.ClientApp);
                if (response.HasClient && !string.IsNullOrEmpty(response.SessionId))
                {
                    _sessionClientMap[response.SessionId] = conn.Id;
                }

                ResolvePongWaiters(response);
                break;

            case ImeResponseKind.Ack:
                if (response.Ok && !string.IsNullOrEmpty(response.SessionId))
                {
                    _sessionClientMap[response.SessionId] = conn.Id;
                }

                if (response.Ok && !string.IsNullOrEmpty(response.TrackId))
                {
                    _trackClientMap[response.TrackId] = conn.Id;
                }

                ResolveAckWaiters(response);
                break;

            case ImeResponseKind.UserInterrupted:
                RaiseUserInterrupted(response.SessionId);
                break;
        }
    }

    private void ResolvePongWaiters(ImePipeResponse response)
    {
        lock (_waitersLock)
        {
            foreach (PendingResponseWaiter waiter in _waiters)
            {
                if (!waiter.IsPing)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(waiter.SessionId)
                    && !string.IsNullOrEmpty(response.SessionId)
                    && !string.Equals(waiter.SessionId, response.SessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                waiter.OnReply(response.HasClient);
            }
        }
    }

    private void ResolveAckWaiters(ImePipeResponse response)
    {
        lock (_waitersLock)
        {
            foreach (PendingResponseWaiter waiter in _waiters)
            {
                if (waiter.IsPing)
                {
                    continue;
                }

                if (!string.Equals(waiter.ExpectedAckKind, response.AckKind, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(waiter.SessionId)
                    && !string.Equals(waiter.SessionId, response.SessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(waiter.ExpectedTrackId)
                    && !string.IsNullOrEmpty(response.TrackId)
                    && !string.Equals(waiter.ExpectedTrackId, response.TrackId, StringComparison.Ordinal))
                {
                    continue;
                }

                waiter.OnReply(response.Ok);
            }
        }
    }

    private void RaiseUserInterrupted(string sessionId)
    {
        Action<string>? handler = UserInterrupted;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(sessionId);
        }
        catch (Exception)
        {
            // Keep pipe reader resilient to subscriber exceptions.
        }
    }

    private void RaiseClientReadyChanged(bool hasClient, string clientApp)
    {
        Action<bool, string>? handler = ClientReadyChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(hasClient, clientApp);
        }
        catch (Exception)
        {
            // Keep pipe reader resilient to subscriber exceptions.
        }
    }

    private void RemoveClientMappings(long clientId)
    {
        foreach (KeyValuePair<string, long> kv in _sessionClientMap)
        {
            if (kv.Value == clientId)
            {
                _sessionClientMap.TryRemove(kv.Key, out _);
            }
        }

        foreach (KeyValuePair<string, long> kv in _trackClientMap)
        {
            if (kv.Value == clientId)
            {
                _trackClientMap.TryRemove(kv.Key, out _);
            }
        }
    }

    private void AddWaiter(PendingResponseWaiter waiter)
    {
        lock (_waitersLock)
        {
            _waiters.Add(waiter);
        }
    }

    private void RemoveWaiter(PendingResponseWaiter waiter)
    {
        lock (_waitersLock)
        {
            _waiters.Remove(waiter);
        }
    }

    private void FailPendingAckWaiters()
    {
        lock (_waitersLock)
        {
            foreach (PendingResponseWaiter waiter in _waiters)
            {
                if (!waiter.IsPing)
                {
                    waiter.Complete(false);
                }
            }
        }
    }

    private void FailAllPendingWaiters()
    {
        lock (_waitersLock)
        {
            foreach (PendingResponseWaiter waiter in _waiters)
            {
                waiter.Complete(false);
            }

            _waiters.Clear();
        }
    }

    private static async Task<int> BroadcastToClientsAsync(
        ClientConnection[] clients,
        byte[] payload,
        CancellationToken cancellationToken)
    {
        if (clients.Length == 1)
        {
            return await clients[0].WriteAsync(payload, cancellationToken).ConfigureAwait(false) ? 1 : 0;
        }

        Task<bool>[] writes = new Task<bool>[clients.Length];
        for (int i = 0; i < clients.Length; i++)
        {
            writes[i] = clients[i].WriteAsync(payload, cancellationToken);
        }

        bool[] results = await Task.WhenAll(writes).ConfigureAwait(false);
        int sent = 0;
        foreach (bool ok in results)
        {
            if (ok)
            {
                sent++;
            }
        }

        return sent;
    }

    private static async Task<bool> AwaitWaiterWithTimeoutAsync(
        PendingResponseWaiter waiter,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(Math.Max(1, timeoutMs));

        try
        {
            return await waiter.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private NamedPipeServerStream? TryCreatePipeServerInstance(bool isFirstInstance)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                SecurityDescriptorSddl,
                SddlRevision1,
                out nint sdPtr,
                out _))
        {
            return null;
        }

        try
        {
            SECURITY_ATTRIBUTES sa = new()
            {
                NLength = (uint)Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                LpSecurityDescriptor = sdPtr,
                BInheritHandle = 0,
            };

            uint openMode = PipeAccessDuplex | FileFlagOverlapped | (isFirstInstance ? FileFlagFirstPipeInstance : 0u);
            nint hPipe = CreateNamedPipeW(
                PipeName,
                openMode,
                PipeTypeByte | PipeReadmodeByte | PipeWait | PipeRejectRemoteClients,
                PipeUnlimitedInstances,
                PipeBufferBytes,
                PipeBufferBytes,
                0u,
                ref sa);

            if (hPipe == 0 || hPipe == InvalidHandleValue)
            {
                return null;
            }

            SafePipeHandle safeHandle = new(hPipe, ownsHandle: true);
            try
            {
                return new NamedPipeServerStream(
                    PipeDirection.InOut,
                    isAsync: true,
                    isConnected: false,
                    safeHandle);
            }
            catch (Exception)
            {
                safeHandle.Dispose();
                return null;
            }
        }
        finally
        {
            if (sdPtr != 0)
            {
                LocalFree(sdPtr);
            }
        }
    }

    private static string NormalizePipeName(string? pipeNameOverride)
    {
        if (string.IsNullOrWhiteSpace(pipeNameOverride))
        {
            return GetDefaultPipeName();
        }

        string trimmed = pipeNameOverride.Trim();
        return trimmed.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : @"\\.\pipe\" + trimmed.TrimStart('\\');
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

    private sealed class ClientConnection : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private int _disposed;

        public long Id { get; }
        public NamedPipeServerStream Stream { get; }
        public bool HasReportedReady { get; private set; }
        public bool HasClient { get; private set; }
        public string ClientApp { get; private set; } = string.Empty;
        public long LastReadyTick { get; private set; }

        public ClientConnection(long id, NamedPipeServerStream stream)
        {
            Id = id;
            Stream = stream;
        }

        public void UpdateReady(bool hasClient, string clientApp)
        {
            HasReportedReady = true;
            HasClient = hasClient;
            ClientApp = clientApp ?? string.Empty;
            LastReadyTick = Environment.TickCount64;
        }

        public async Task<bool> WriteAsync(byte[] payload, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) != 0 || !Stream.IsConnected)
            {
                return false;
            }

            try
            {
                await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            try
            {
                if (Volatile.Read(ref _disposed) != 0 || !Stream.IsConnected)
                {
                    return false;
                }

                await Stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                try
                {
                    _writeLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently.
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (Stream.IsConnected)
                {
                    Stream.Disconnect();
                }
            }
            catch (Exception)
            {
                // Ignore disconnect errors on already-broken pipes.
            }

            Stream.Dispose();
            _writeLock.Dispose();
        }
    }

    private sealed class PendingResponseWaiter
    {
        private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _remainingNegativeReplies;

        public bool IsPing { get; }
        public string SessionId { get; }
        public string ExpectedAckKind { get; }
        public string ExpectedTrackId { get; }
        public byte[]? PingPayload { get; }
        public Task<bool> Task => _tcs.Task;

        public PendingResponseWaiter(
            bool isPing,
            string sessionId,
            string expectedAckKind,
            string expectedTrackId,
            byte[]? pingPayload,
            int expectedNegativeReplies)
        {
            IsPing = isPing;
            SessionId = sessionId;
            ExpectedAckKind = expectedAckKind;
            ExpectedTrackId = expectedTrackId;
            PingPayload = pingPayload;
            _remainingNegativeReplies = Math.Max(0, expectedNegativeReplies);
        }

        public void SetExpectedNegativeReplies(int value)
        {
            Volatile.Write(ref _remainingNegativeReplies, Math.Max(0, value));
        }

        public void AdjustExpectedNegativeReplies(int delta)
        {
            int next = Interlocked.Add(ref _remainingNegativeReplies, delta);
            if (!IsPing && next <= 0)
            {
                _tcs.TrySetResult(false);
            }
        }

        public void OnReply(bool ok)
        {
            if (ok)
            {
                _tcs.TrySetResult(true);
                return;
            }

            int remaining = Interlocked.Decrement(ref _remainingNegativeReplies);
            if (remaining <= 0)
            {
                _tcs.TrySetResult(false);
            }
        }

        public void Complete(bool result) => _tcs.TrySetResult(result);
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

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);
}
