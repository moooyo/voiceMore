using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using VoiceMore.Core.Injection;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Injection;
using Xunit;

namespace VoiceMore.Platform.Tests;

public sealed class NamedPipeTsfBridgeTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static string CreateIsolatedPipeShortName() =>
        $"VoiceMore.TSF.Test.{Environment.ProcessId}.{Guid.NewGuid():N}";

    [Fact]
    public async Task StartServer_CreatesPipeWithAppContainerAndLowIntegritySddl_AndAcceptsClient()
    {
        string shortName = CreateIsolatedPipeShortName();
        using NamedPipeTsfBridge bridge = new(pipeNameOverride: shortName);

        Assert.Equal($@"\\.\pipe\{shortName}", bridge.PipeName);
        Assert.Contains("(A;;0x0012019B;;;S-1-15-2-1)", bridge.SecurityDescriptorSddl, StringComparison.Ordinal);
        Assert.Contains("(A;;0x0012019B;;;S-1-15-2-2)", bridge.SecurityDescriptorSddl, StringComparison.Ordinal);
        Assert.DoesNotContain("GRGW", bridge.SecurityDescriptorSddl, StringComparison.Ordinal);
        Assert.Contains("S:(ML;;NW;;;LW)", bridge.SecurityDescriptorSddl, StringComparison.Ordinal);

        bool started = await bridge.StartServerAsync();
        Assert.True(started, "CreateNamedPipeW with AppContainer + Low-IL SDDL must succeed.");
        Assert.True(bridge.IsServerRunning);

        // FILE_FLAG_FIRST_PIPE_INSTANCE must prevent a second server from silently joining/squatting.
        using NamedPipeTsfBridge secondBridge = new(pipeNameOverride: shortName);
        Assert.False(await secondBridge.StartServerAsync());

        try
        {
            using NamedPipeClientStream client = new(
                ".",
                shortName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(timeout: 3000);
            Assert.True(client.IsConnected);

            // Wait briefly for the server accept loop to register the connected client.
            bool registered = await WaitUntilAsync(() => bridge.ConnectedClientCount == 1, timeoutMs: 2000);
            Assert.True(registered);
        }
        finally
        {
            await bridge.StopServerAsync();
        }

        Assert.False(bridge.IsServerRunning);
        Assert.Equal(0, bridge.ConnectedClientCount);
    }

    [Fact]
    public async Task FullProtocolExchange_PingUpdateMarkedCommitTrackReplaceAndUserInterrupted()
    {
        string shortName = CreateIsolatedPipeShortName();
        using NamedPipeTsfBridge bridge = new(pipeNameOverride: shortName);

        TaskCompletionSource<(bool HasClient, string ClientApp)> readyTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> interruptedTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        bridge.ClientReadyChanged += (hasClient, app) =>
        {
            if (hasClient)
            {
                readyTcs.TrySetResult((hasClient, app));
            }
        };
        bridge.UserInterrupted += sessionId => interruptedTcs.TrySetResult(sessionId);

        Assert.True(await bridge.StartServerAsync());

        ConcurrentQueue<ImePipeCommand> receivedCommands = new();
        using CancellationTokenSource clientCts = new(TimeSpan.FromSeconds(15));

        try
        {
            using NamedPipeClientStream client = new(
                ".",
                shortName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(3000, clientCts.Token);

            using StreamReader reader = new(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            using StreamWriter writer = new(client, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

            // Announce IME client readiness just like VoiceMore.Ime.dll.
            await writer.WriteAsync(IMEBridgeProtocol.SerializeResponseLine(new ImePipeResponse
            {
                Kind = ImeResponseKind.Ready,
                HasClient = true,
                ClientApp = "notepad.exe",
            }));

            (bool hasClient, string clientApp) = await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(hasClient);
            Assert.Equal("notepad.exe", clientApp);

            // Background mock TSF client loop echoing protocol responses.
            Task clientLoop = Task.Run(async () =>
            {
                while (!clientCts.IsCancellationRequested && client.IsConnected)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(clientCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (IOException)
                    {
                        break;
                    }

                    if (line is null)
                    {
                        break;
                    }

                    if (!IMEBridgeProtocol.TryParseCommandLine(line, out ImePipeCommand? cmd) || cmd is null)
                    {
                        continue;
                    }

                    receivedCommands.Enqueue(cmd);

                    ImePipeResponse reply = cmd.Kind switch
                    {
                        ImeCommandKind.Ping => new ImePipeResponse
                        {
                            Kind = ImeResponseKind.Pong,
                            SessionId = cmd.SessionId,
                            HasClient = true,
                            ClientApp = "notepad.exe",
                        },
                        _ => new ImePipeResponse
                        {
                            Kind = ImeResponseKind.Ack,
                            SessionId = cmd.SessionId,
                            AckKind = IMEBridgeProtocol.ToWireName(cmd.Kind),
                            Ok = !string.Equals(cmd.Text, "__FAIL__", StringComparison.Ordinal),
                            TrackId = cmd.TrackId,
                        },
                    };

                    await writer.WriteAsync(IMEBridgeProtocol.SerializeResponseLine(reply));
                }
            }, CancellationToken.None);

            const string sessionId = "sess-roundtrip-01";
            const string trackId = "trk-sentence-01";

            // 1. ping / pong
            bool pingOk = await bridge.PingAsync(sessionId, Environment.ProcessId, timeoutMs: 2000, clientCts.Token);
            Assert.True(pingOk);

            // 2. updateMarked / ack (including polishStyle & preexistingMarkedRange)
            bool markedOk = await bridge.UpdateMarkedAsync(
                sessionId,
                seq: 1,
                text: "hello draft",
                targetApp: "notepad.exe",
                hostPid: Environment.ProcessId,
                polishStyle: true,
                preexistingMarkedRange: new TextSpanRange(4, 7),
                cancellationToken: clientCts.Token);
            Assert.True(markedOk);

            // 3. commit / ack
            bool commitOk = await bridge.CommitAsync(
                sessionId,
                text: "Hello, world!",
                targetApp: "notepad.exe",
                cancellationToken: clientCts.Token);
            Assert.True(commitOk);

            // 4. commitCurrent & cancel / ack
            Assert.True(await bridge.CommitCurrentAsync("sess-cur", "notepad.exe", clientCts.Token));
            Assert.True(await bridge.CancelAsync("sess-cancel", "notepad.exe", clientCts.Token));

            // 5. trackCommit / ack
            bool trackOk = await bridge.TrackCommitAsync(
                "sess-tracked",
                trackId,
                rawText: "um test sentence",
                targetApp: "notepad.exe",
                cancellationToken: clientCts.Token);
            Assert.True(trackOk);

            // 6. replaceTracked / ack
            bool replaceOk = await bridge.ReplaceTrackedAsync(
                "sess-tracked",
                trackId,
                polishedText: "Test sentence.",
                targetApp: "notepad.exe",
                cancellationToken: clientCts.Token);
            Assert.True(replaceOk);

            // 7. Negative ack propagates false cleanly.
            bool failedCommit = await bridge.CommitAsync(
                "sess-neg",
                text: "__FAIL__",
                targetApp: "notepad.exe",
                cancellationToken: clientCts.Token);
            Assert.False(failedCommit);

            // 8. userInterrupted unsolicited event from IME client -> bridge event.
            await writer.WriteAsync(IMEBridgeProtocol.SerializeResponseLine(new ImePipeResponse
            {
                Kind = ImeResponseKind.UserInterrupted,
                SessionId = "sess-tracked",
            }));

            string interruptedSession = await interruptedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("sess-tracked", interruptedSession);

            clientCts.Cancel();
            await clientLoop;

            // Verify every command arrived intact in order.
            ImePipeCommand[] commands = receivedCommands.ToArray();
            Assert.Equal(8, commands.Length);

            Assert.Equal(ImeCommandKind.Ping, commands[0].Kind);
            Assert.Equal(sessionId, commands[0].SessionId);

            Assert.Equal(ImeCommandKind.UpdateMarked, commands[1].Kind);
            Assert.Equal(1L, commands[1].Seq);
            Assert.Equal("hello draft", commands[1].Text);
            Assert.True(commands[1].PolishStyle);
            Assert.Equal(new TextSpanRange(4, 7), commands[1].PreexistingMarkedRange);

            Assert.Equal(ImeCommandKind.Commit, commands[2].Kind);
            Assert.Equal("Hello, world!", commands[2].Text);

            Assert.Equal(ImeCommandKind.CommitCurrent, commands[3].Kind);
            Assert.Equal(ImeCommandKind.Cancel, commands[4].Kind);

            Assert.Equal(ImeCommandKind.TrackCommit, commands[5].Kind);
            Assert.Equal(trackId, commands[5].TrackId);
            Assert.Equal("um test sentence", commands[5].Text);

            Assert.Equal(ImeCommandKind.ReplaceTracked, commands[6].Kind);
            Assert.Equal(trackId, commands[6].TrackId);
            Assert.Equal("Test sentence.", commands[6].Text);

            Assert.Equal(ImeCommandKind.Commit, commands[7].Kind);
            Assert.Equal("__FAIL__", commands[7].Text);
        }
        finally
        {
            await bridge.StopServerAsync();
        }
    }

    [Fact]
    public async Task MultiClientRouting_TargetsMatchingClientApp_AndPingTimesOutWithoutClients()
    {
        string shortName = CreateIsolatedPipeShortName();
        using NamedPipeTsfBridge bridge = new(pipeNameOverride: shortName);

        Assert.True(await bridge.StartServerAsync());

        try
        {
            // With no connected clients, PingAsync times out cleanly and returns false.
            bool noClientPing = await bridge.PingAsync("sess-none", Environment.ProcessId, timeoutMs: 80);
            Assert.False(noClientPing);

            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            ConcurrentQueue<string> receivedByNotepad = new();
            ConcurrentQueue<string> receivedByCode = new();

            TaskCompletionSource<bool> bothReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int readyCount = 0;
            bridge.ClientReadyChanged += (hasClient, _) =>
            {
                if (hasClient && Interlocked.Increment(ref readyCount) >= 2)
                {
                    bothReady.TrySetResult(true);
                }
            };

            using NamedPipeClientStream clientA = new(".", shortName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using NamedPipeClientStream clientB = new(".", shortName, PipeDirection.InOut, PipeOptions.Asynchronous);

            await clientA.ConnectAsync(3000, cts.Token);
            await clientB.ConnectAsync(3000, cts.Token);

            Task loopA = RunMockClientAsync(clientA, "notepad.exe", receivedByNotepad, cts.Token);
            Task loopB = RunMockClientAsync(clientB, "code.exe", receivedByCode, cts.Token);

            Assert.True(await bothReady.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(2, bridge.ConnectedClientCount);

            // Command targeting code.exe must route specifically to clientB.
            Assert.True(await bridge.TrackCommitAsync("sess-code", "trk-code-1", "hello code", "code.exe", cts.Token));
            Assert.True(await bridge.ReplaceTrackedAsync("sess-code", "trk-code-1", "Hello, Code!", "code.exe", cts.Token));

            Assert.Empty(receivedByNotepad);
            Assert.Equal(["trackCommit:hello code", "replaceTracked:Hello, Code!"], receivedByCode.ToArray());

            cts.Cancel();
            await Task.WhenAll(loopA, loopB);
        }
        finally
        {
            await bridge.StopServerAsync();
        }
    }

    private static async Task RunMockClientAsync(
        NamedPipeClientStream client,
        string appName,
        ConcurrentQueue<string> log,
        CancellationToken cancellationToken)
    {
        using StreamReader reader = new(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        using StreamWriter writer = new(client, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

        await writer.WriteAsync(IMEBridgeProtocol.SerializeResponseLine(new ImePipeResponse
        {
            Kind = ImeResponseKind.Ready,
            HasClient = true,
            ClientApp = appName,
        }));

        while (!cancellationToken.IsCancellationRequested && client.IsConnected)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (IOException)
            {
                break;
            }

            if (line is null)
            {
                break;
            }

            if (!IMEBridgeProtocol.TryParseCommandLine(line, out ImePipeCommand? cmd) || cmd is null)
            {
                continue;
            }

            log.Enqueue($"{IMEBridgeProtocol.ToWireName(cmd.Kind)}:{cmd.Text}");

            ImePipeResponse reply = cmd.Kind == ImeCommandKind.Ping
                ? new ImePipeResponse
                {
                    Kind = ImeResponseKind.Pong,
                    SessionId = cmd.SessionId,
                    HasClient = true,
                    ClientApp = appName,
                }
                : new ImePipeResponse
                {
                    Kind = ImeResponseKind.Ack,
                    SessionId = cmd.SessionId,
                    AckKind = IMEBridgeProtocol.ToWireName(cmd.Kind),
                    Ok = true,
                    TrackId = cmd.TrackId,
                };

            await writer.WriteAsync(IMEBridgeProtocol.SerializeResponseLine(reply));
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(15);
        }

        return predicate();
    }
}
