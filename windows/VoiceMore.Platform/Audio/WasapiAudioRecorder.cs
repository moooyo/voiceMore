using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Audio;

/// <summary>
/// Shared-mode event-driven WASAPI microphone recorder with optional Win11 Process Loopback
/// (excluding VoiceMore's own PID) + automatic standard loopback fallback, 100-ns QPC alignment
/// into <see cref="IHybridAecSession"/>, <see cref="IDspEngine"/> 16 kHz mono resampling,
/// whisper gain, live level monitoring, incremental sample draining, and 30–140 ms post-release tail drain.
/// </summary>
public sealed class WasapiAudioRecorder : IAudioRecorder
{
    public const int TargetSampleRate = 16_000;
    public const float DefaultWhisperGain = 4.0f;

    public static readonly TimeSpan DefaultTailDrainMinPostRelease = TimeSpan.FromMilliseconds(30);
    public static readonly TimeSpan DefaultTailDrainMaxWait = TimeSpan.FromMilliseconds(140);

    private const int TailDrainPollIntervalMs = 15;
    private const long SharedModeBufferDurationHns = 1_000_000; // 100 ms in 100-ns units
    private const int ThreadJoinTimeoutMs = 2_000;
    private const int StartupTimeoutMs = 5_000;
    private const int LoopbackActivationTimeoutMs = 1_500;

    private readonly IDspEngine _dspEngine;
    private readonly IAudioDeviceManager _deviceManager;
    private readonly bool _ownsDeviceManager;
    private readonly TimeSpan _tailDrainMinPostRelease;
    private readonly TimeSpan _tailDrainMaxWait;
    private readonly object _stateLock = new();

    private RecordingSession? _activeRecording;
    private LevelMonitorSession? _activeMonitor;
    private bool _disposed;

    public WasapiAudioRecorder(
        IDspEngine dspEngine,
        IAudioDeviceManager? deviceManager = null,
        TimeSpan? tailDrainMinPostRelease = null,
        TimeSpan? tailDrainMaxWait = null)
    {
        ArgumentNullException.ThrowIfNull(dspEngine);
        _dspEngine = dspEngine;
        _deviceManager = deviceManager ?? new WasapiDeviceManager();
        _ownsDeviceManager = deviceManager is null;
        _tailDrainMinPostRelease = tailDrainMinPostRelease ?? DefaultTailDrainMinPostRelease;
        _tailDrainMaxWait = tailDrainMaxWait ?? DefaultTailDrainMaxWait;
    }

    public bool IsRecording
    {
        get
        {
            lock (_stateLock)
            {
                return _activeRecording is not null;
            }
        }
    }

    public bool IsMonitoringLevel
    {
        get
        {
            lock (_stateLock)
            {
                return _activeMonitor is not null;
            }
        }
    }

    /// <summary>True when system loopback reference capture is running for the active recording.</summary>
    public bool IsLoopbackActive
    {
        get
        {
            lock (_stateLock)
            {
                return _activeRecording?.IsLoopbackActive ?? false;
            }
        }
    }

    /// <summary>True when Win11 Process Loopback (excluding self PID) is active for the current recording.</summary>
    public bool IsUsingProcessLoopback
    {
        get
        {
            lock (_stateLock)
            {
                return _activeRecording?.IsUsingProcessLoopback ?? false;
            }
        }
    }

    /// <summary>Actual endpoint UID opened for the active capture (never mutates configured <c>selectedMicrophoneUID</c>).</summary>
    public string? ActiveInputDeviceUid
    {
        get
        {
            lock (_stateLock)
            {
                return _activeRecording?.ActiveDeviceUid ?? _activeMonitor?.ActiveDeviceUid;
            }
        }
    }

    /// <inheritdoc />
    public event Action<float>? LevelUpdated;

    /// <summary>Alias event for Settings › Audio (44-bar meter) &amp; Onboarding Step 3 (31-bar meter).</summary>
    public event Action<float>? OnLevelChanged;

    /// <inheritdoc />
    public event Action<ReadOnlyMemory<float>>? AudioChunkCaptured;

    /// <summary>
    /// Converts a WASAPI <c>IAudioCaptureClient::GetBuffer</c> 100-ns <c>pu64QPCPosition</c>
    /// timestamp to common monotonic nanoseconds for <see cref="IHybridAecSession"/> alignment.
    /// Falls back to <see cref="Win32Native.GetHostTimestampNanoseconds"/> if the timestamp flag indicates an error.
    /// </summary>
    public static ulong ConvertWasapiQpcPositionToNanoseconds(ulong qpcPosition100Ns, uint bufferFlags)
    {
        if ((bufferFlags & WasapiComInterop.AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0 || qpcPosition100Ns == 0)
        {
            return Win32Native.GetHostTimestampNanoseconds();
        }

        return unchecked(qpcPosition100Ns * 100UL);
    }

    public Task StartRecordingAsync(AudioCaptureConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        // Stop any live Settings/Onboarding level meter so level events do not collide.
        StopLevelMonitor();

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool engageAec = ShouldEngageAec(config);
            IHybridAecSession? aecSession = engageAec ? _dspEngine.CreateHybridAecSession() : null;

            RecordingSession session = new(
                config,
                aecSession,
                _dspEngine,
                RaiseAudioChunk,
                RaiseLevelUpdated);

            lock (_stateLock)
            {
                if (_disposed)
                {
                    session.Dispose();
                    ObjectDisposedException.ThrowIf(true, this);
                }

                if (_activeRecording is not null)
                {
                    session.Dispose();
                    throw new InvalidOperationException("Audio recording is already in progress.");
                }

                _activeRecording = session;
            }

            try
            {
                session.Start(cancellationToken);
            }
            catch
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeRecording, session))
                    {
                        _activeRecording = null;
                    }
                }

                session.CancelAndDispose();
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Returns any newly captured 16 kHz mono samples accumulated since the previous
    /// <see cref="DrainNewSamples"/> call without stopping the recording.
    /// </summary>
    public float[] DrainNewSamples()
    {
        RecordingSession? session;
        lock (_stateLock)
        {
            session = _activeRecording;
        }

        return session?.DrainNewSamples() ?? [];
    }

    /// <summary>
    /// Stops recording after the 30–140 ms post-release tail drain, flushes AEC state,
    /// and returns ONLY the remaining undrained 16 kHz mono samples.
    /// </summary>
    public Task<float[]> StopAndDrainRemainingAsync(CancellationToken cancellationToken = default) =>
        StopRecordingCoreAsync(returnCompleteBuffer: false, cancellationToken);

    /// <inheritdoc />
    public Task<float[]> StopRecordingAsync(CancellationToken cancellationToken = default) =>
        StopRecordingCoreAsync(returnCompleteBuffer: true, cancellationToken);

    public void CancelRecording()
    {
        RecordingSession? session;
        lock (_stateLock)
        {
            session = _activeRecording;
            _activeRecording = null;
        }

        session?.CancelAndDispose();
    }

    public Task StartLevelMonitorAsync(string deviceUid = "", CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        StopLevelMonitor();

        lock (_stateLock)
        {
            if (_activeRecording is not null)
            {
                // Active recording already emits live level updates; avoid competing capture sessions.
                return Task.CompletedTask;
            }
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            LevelMonitorSession monitor = new(deviceUid ?? string.Empty, _dspEngine, RaiseLevelUpdated);
            lock (_stateLock)
            {
                if (_disposed)
                {
                    monitor.Dispose();
                    ObjectDisposedException.ThrowIf(true, this);
                }

                if (_activeRecording is not null)
                {
                    monitor.Dispose();
                    return;
                }

                _activeMonitor = monitor;
            }

            try
            {
                monitor.Start(cancellationToken);
            }
            catch
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeMonitor, monitor))
                    {
                        _activeMonitor = null;
                    }
                }

                monitor.StopAndDispose();
                throw;
            }
        }, cancellationToken);
    }

    public void StopLevelMonitor()
    {
        LevelMonitorSession? monitor;
        lock (_stateLock)
        {
            monitor = _activeMonitor;
            _activeMonitor = null;
        }

        monitor?.StopAndDispose();
    }

    public void Dispose()
    {
        RecordingSession? recording;
        LevelMonitorSession? monitor;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            recording = _activeRecording;
            _activeRecording = null;
            monitor = _activeMonitor;
            _activeMonitor = null;
        }

        monitor?.StopAndDispose();
        recording?.CancelAndDispose();

        if (_ownsDeviceManager)
        {
            _deviceManager.Dispose();
        }
    }

    #region Private Helpers

    private bool ShouldEngageAec(AudioCaptureConfig config)
    {
        if (config.BackgroundAudioMode != BackgroundAudioProcessingMode.HybridAEC)
        {
            return false;
        }

        if (_deviceManager is WasapiDeviceManager wasapiManager)
        {
            return wasapiManager.ShouldEngageSpeakerEchoCancellation();
        }

        return _deviceManager.IsDefaultOutputSpeaker() && _deviceManager.IsSystemAudioPlaying();
    }

    private async Task<float[]> StopRecordingCoreAsync(bool returnCompleteBuffer, CancellationToken cancellationToken)
    {
        RecordingSession? session;
        lock (_stateLock)
        {
            session = _activeRecording;
            _activeRecording = null;
        }

        if (session is null)
        {
            return [];
        }

        try
        {
            await WaitForTailDrainAsync(session, cancellationToken).ConfigureAwait(false);
            return await Task.Run(
                () => session.StopFlushAndCollect(returnCompleteBuffer),
                CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            session.Dispose();
        }
    }

    private async Task WaitForTailDrainAsync(RecordingSession session, CancellationToken cancellationToken)
    {
        if (_tailDrainMaxWait <= TimeSpan.Zero)
        {
            return;
        }

        long releaseTimestamp = Stopwatch.GetTimestamp();
        long minPostReleaseTicks = (long)(_tailDrainMinPostRelease.TotalSeconds * Stopwatch.Frequency);

        while (!cancellationToken.IsCancellationRequested)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(releaseTimestamp);
            if (elapsed >= _tailDrainMaxWait)
            {
                break;
            }

            long lastPacket = session.LastMicPacketTimestamp;
            if (lastPacket > releaseTimestamp && (lastPacket - releaseTimestamp) >= minPostReleaseTicks)
            {
                break;
            }

            int remainingMs = (int)Math.Ceiling((_tailDrainMaxWait - elapsed).TotalMilliseconds);
            if (remainingMs <= 0)
            {
                break;
            }

            int delayMs = Math.Min(TailDrainPollIntervalMs, remainingMs);
            try
            {
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void RaiseLevelUpdated(float level)
    {
        LevelUpdated?.Invoke(level);
        OnLevelChanged?.Invoke(level);
    }

    private void RaiseAudioChunk(ReadOnlyMemory<float> chunk)
    {
        AudioChunkCaptured?.Invoke(chunk);
    }

    #endregion

    #region Shared WASAPI Audio Format Parsing & Conversion

    private readonly record struct ParsedWaveFormat(
        int SampleRate,
        int Channels,
        int BitsPerSample,
        int BlockAlign,
        bool IsFloat,
        bool IsPcm);

    private static ParsedWaveFormat ParseWaveFormat(nint formatPtr)
    {
        Win32Native.WAVEFORMATEX wfx = Marshal.PtrToStructure<Win32Native.WAVEFORMATEX>(formatPtr);
        bool isFloat = wfx.WFormatTag == Win32Native.WAVE_FORMAT_IEEE_FLOAT;
        bool isPcm = wfx.WFormatTag == Win32Native.WAVE_FORMAT_PCM;

        if (wfx.WFormatTag == Win32Native.WAVE_FORMAT_EXTENSIBLE && wfx.CbSize >= 22)
        {
            Win32Native.WAVEFORMATEXTENSIBLE ext = Marshal.PtrToStructure<Win32Native.WAVEFORMATEXTENSIBLE>(formatPtr);
            isFloat = ext.SubFormat == Win32Native.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            isPcm = ext.SubFormat == Win32Native.KSDATAFORMAT_SUBTYPE_PCM;
        }

        return new ParsedWaveFormat(
            SampleRate: (int)wfx.NSamplesPerSec,
            Channels: wfx.NChannels,
            BitsPerSample: wfx.WBitsPerSample,
            BlockAlign: wfx.NBlockAlign,
            IsFloat: isFloat,
            IsPcm: isPcm);
    }

    private static unsafe float[] DecodePacketTo16kMono(
        nint dataPtr,
        uint numFrames,
        uint bufferFlags,
        ParsedWaveFormat format,
        IDspEngine dspEngine)
    {
        if (numFrames == 0 || format.SampleRate <= 0 || format.Channels <= 0)
        {
            return [];
        }

        if ((bufferFlags & WasapiComInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == nint.Zero)
        {
            int silentOutFrames = format.SampleRate == TargetSampleRate
                ? (int)numFrames
                : (int)(((long)numFrames * TargetSampleRate) / format.SampleRate);
            return silentOutFrames > 0 ? new float[silentOutFrames] : [];
        }

        int frameCount = (int)numFrames;
        int totalSamples = checked(frameCount * format.Channels);
        float[] interleaved = new float[totalSamples];

        if (format.IsFloat && format.BitsPerSample == 32)
        {
            ReadOnlySpan<float> src = new((void*)dataPtr, totalSamples);
            src.CopyTo(interleaved);
        }
        else if (format.IsPcm && format.BitsPerSample == 16)
        {
            ReadOnlySpan<short> src = new((void*)dataPtr, totalSamples);
            const float inv = 1.0f / 32768.0f;
            for (int i = 0; i < totalSamples; i++)
            {
                interleaved[i] = src[i] * inv;
            }
        }
        else if (format.IsPcm && format.BitsPerSample == 24)
        {
            ReadOnlySpan<byte> bytes = new((void*)dataPtr, checked(totalSamples * 3));
            const float inv = 1.0f / 8388608.0f;
            for (int i = 0; i < totalSamples; i++)
            {
                int b0 = bytes[i * 3];
                int b1 = bytes[i * 3 + 1];
                int b2 = (sbyte)bytes[i * 3 + 2];
                int sample24 = b0 | (b1 << 8) | (b2 << 16);
                interleaved[i] = sample24 * inv;
            }
        }
        else if (format.IsPcm && format.BitsPerSample == 32)
        {
            ReadOnlySpan<int> src = new((void*)dataPtr, totalSamples);
            const float inv = 1.0f / 2147483648.0f;
            for (int i = 0; i < totalSamples; i++)
            {
                interleaved[i] = src[i] * inv;
            }
        }
        else if (format.IsPcm && format.BitsPerSample == 8)
        {
            ReadOnlySpan<byte> src = new((void*)dataPtr, totalSamples);
            const float inv = 1.0f / 128.0f;
            for (int i = 0; i < totalSamples; i++)
            {
                interleaved[i] = (src[i] - 128) * inv;
            }
        }
        else
        {
            // Fallback for exotic container bit-depths (e.g., 24-in-32 container).
            int bytesPerSample = Math.Max(1, format.BlockAlign / format.Channels);
            ReadOnlySpan<byte> raw = new((void*)dataPtr, checked(frameCount * format.BlockAlign));
            if (bytesPerSample == 4)
            {
                const float inv = 1.0f / 2147483648.0f;
                for (int i = 0; i < totalSamples; i++)
                {
                    interleaved[i] = BinaryPrimitives.ReadInt32LittleEndian(raw[(i * 4)..]) * inv;
                }
            }
        }

        return dspEngine.ResampleTo16kMono(interleaved, frameCount, format.SampleRate, format.Channels);
    }

    private static (IMMDevice Device, string? ActualUid) OpenCaptureDeviceWithFallback(
        IMMDeviceEnumerator enumerator,
        string requestedDeviceUid)
    {
        if (!string.IsNullOrWhiteSpace(requestedDeviceUid))
        {
            IMMDevice? preferred = null;
            if (enumerator.GetDevice(requestedDeviceUid, out preferred) == Win32Native.S_OK && preferred is not null)
            {
                if (preferred.GetState(out uint state) == Win32Native.S_OK
                    && state == WasapiComInterop.DEVICE_STATE_ACTIVE)
                {
                    return (preferred, WasapiComInterop.GetDeviceIdSafe(preferred) ?? requestedDeviceUid);
                }

                // Selected device is unplugged or disabled: fall back to Windows default without mutating settings.
                WasapiComInterop.SafeReleaseComObject(preferred);
            }
        }

        int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.Capture, ERole.Console, out IMMDevice? defaultDevice);
        if (hr < 0 || defaultDevice is null)
        {
            Marshal.ThrowExceptionForHR(hr < 0 ? hr : WasapiComInterop.E_NOTFOUND);
            throw new InvalidOperationException("No active Windows default audio capture device was found.");
        }

        return (defaultDevice, WasapiComInterop.GetDeviceIdSafe(defaultDevice));
    }

    private static (IAudioClient Client, ParsedWaveFormat Format, nint BufferEvent, bool EventDriven) InitializeMicClient(
        IMMDevice device)
    {
        int hr = device.Activate(
            WasapiComInterop.IID_IAudioClient,
            Win32Native.CLSCTX_ALL,
            nint.Zero,
            out nint clientPtr);
        if (hr < 0 || clientPtr == nint.Zero)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        IAudioClient client = WasapiComInterop.WrapAndRelease<IAudioClient>(clientPtr);
        nint mixFormatPtr = nint.Zero;
        nint bufferEvent = nint.Zero;

        try
        {
            hr = client.GetMixFormat(out mixFormatPtr);
            if (hr < 0 || mixFormatPtr == nint.Zero)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            ParsedWaveFormat format = ParseWaveFormat(mixFormatPtr);

            // Prefer event-driven shared mode; fall back to polling only if driver rejects event callback.
            int initHr = client.Initialize(
                AUDCLNT_SHAREMODE.Shared,
                WasapiComInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                SharedModeBufferDurationHns,
                0,
                mixFormatPtr,
                nint.Zero);

            if (initHr >= 0)
            {
                bufferEvent = Win32Native.CreateEventW(nint.Zero, false, false, null);
                if (bufferEvent == nint.Zero)
                {
                    throw new InvalidOperationException("Failed to create WASAPI capture buffer event.");
                }

                hr = client.SetEventHandle(bufferEvent);
                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                return (client, format, bufferEvent, true);
            }

            // Polling fallback for virtual drivers that do not support event-driven shared mode.
            int pollInitHr = client.Initialize(
                AUDCLNT_SHAREMODE.Shared,
                0,
                SharedModeBufferDurationHns,
                0,
                mixFormatPtr,
                nint.Zero);
            if (pollInitHr < 0)
            {
                Marshal.ThrowExceptionForHR(pollInitHr);
            }

            return (client, format, nint.Zero, false);
        }
        catch
        {
            if (bufferEvent != nint.Zero)
            {
                Win32Native.CloseHandle(bufferEvent);
            }

            WasapiComInterop.SafeReleaseComObject(client);
            throw;
        }
        finally
        {
            if (mixFormatPtr != nint.Zero)
            {
                Win32Native.CoTaskMemFree(mixFormatPtr);
            }
        }
    }

    #endregion

    #region Recording Session (Mic + Optional Process/Standard Loopback + HybridAEC)

    private sealed unsafe class RecordingSession : IDisposable
    {
        private readonly AudioCaptureConfig _config;
        private readonly IHybridAecSession? _aecSession;
        private readonly IDspEngine _dspEngine;
        private readonly Action<ReadOnlyMemory<float>> _onAudioChunk;
        private readonly Action<float> _onLevel;

        private readonly object _bufferLock = new();
        private readonly List<float> _recordedSamples = new(TargetSampleRate * 10);
        private int _drainedIndex;

        private readonly nint _stopEvent;
        private readonly ManualResetEventSlim _micReady = new(false);
        private readonly ManualResetEventSlim _loopbackReady = new(false);

        private Thread? _micThread;
        private Thread? _loopbackThread;
        private Exception? _micStartupError;
        private long _lastMicPacketTimestamp;
        private volatile bool _isLoopbackActive;
        private volatile bool _isUsingProcessLoopback;
        private volatile string? _activeDeviceUid;
        private int _resourceRefCount = 1;
        private bool _stopped;
        private bool _disposed;

        public RecordingSession(
            AudioCaptureConfig config,
            IHybridAecSession? aecSession,
            IDspEngine dspEngine,
            Action<ReadOnlyMemory<float>> onAudioChunk,
            Action<float> onLevel)
        {
            _config = config;
            _aecSession = aecSession;
            _dspEngine = dspEngine;
            _onAudioChunk = onAudioChunk;
            _onLevel = onLevel;

            _stopEvent = Win32Native.CreateEventW(nint.Zero, bManualReset: true, bInitialState: false, null);
            if (_stopEvent == nint.Zero)
            {
                throw new InvalidOperationException("Failed to create WASAPI stop event.");
            }
        }

        public long LastMicPacketTimestamp => Interlocked.Read(ref _lastMicPacketTimestamp);
        public bool IsLoopbackActive => _isLoopbackActive;
        public bool IsUsingProcessLoopback => _isUsingProcessLoopback;
        public string? ActiveDeviceUid => _activeDeviceUid;

        public void Start(CancellationToken cancellationToken)
        {
            if (_aecSession is not null)
            {
                Interlocked.Increment(ref _resourceRefCount);
                _loopbackThread = new Thread(LoopbackCaptureThreadMain)
                {
                    IsBackground = true,
                    Name = "VoiceMore.WasapiLoopbackCapture",
                };
                try
                {
                    _loopbackThread.Start();
                }
                catch
                {
                    ReleaseResourceRef();
                    throw;
                }
            }

            Interlocked.Increment(ref _resourceRefCount);
            _micThread = new Thread(MicCaptureThreadMain)
            {
                IsBackground = true,
                Name = "VoiceMore.WasapiMicCapture",
            };
            try
            {
                _micThread.Start();
            }
            catch
            {
                ReleaseResourceRef();
                throw;
            }

            if (!_micReady.Wait(StartupTimeoutMs, cancellationToken))
            {
                throw new TimeoutException("Timed out initializing WASAPI microphone capture.");
            }

            if (_micStartupError is not null)
            {
                throw new InvalidOperationException(
                    $"Failed to start WASAPI microphone capture: {_micStartupError.Message}",
                    _micStartupError);
            }

            if (_loopbackThread is not null)
            {
                // Best-effort brief wait so loopback reports its active mode; mic capture proceeds either way.
                _loopbackReady.Wait(250, cancellationToken);
            }
        }

        public float[] DrainNewSamples()
        {
            lock (_bufferLock)
            {
                int available = _recordedSamples.Count - _drainedIndex;
                if (available <= 0)
                {
                    return [];
                }

                float[] chunk = new float[available];
                _recordedSamples.CopyTo(_drainedIndex, chunk, 0, available);
                _drainedIndex = _recordedSamples.Count;
                return chunk;
            }
        }

        public float[] StopFlushAndCollect(bool returnCompleteBuffer)
        {
            StopThreads();

            if (_aecSession is not null)
            {
                try
                {
                    float[] flushed = _aecSession.Flush();
                    if (flushed.Length > 0)
                    {
                        if (_config.WhisperMode)
                        {
                            _dspEngine.ApplyWhisperGain(flushed.AsSpan(), DefaultWhisperGain);
                        }

                        lock (_bufferLock)
                        {
                            for (int i = 0; i < flushed.Length; i++)
                            {
                                _recordedSamples.Add(flushed[i]);
                            }
                        }
                    }
                }
                catch
                {
                    // Never lose already-captured speech if AEC flush encounters a fault.
                }
            }

            lock (_bufferLock)
            {
                if (returnCompleteBuffer)
                {
                    float[] all = _recordedSamples.ToArray();
                    _recordedSamples.Clear();
                    _drainedIndex = 0;
                    return all;
                }

                int remaining = _recordedSamples.Count - _drainedIndex;
                if (remaining <= 0)
                {
                    _recordedSamples.Clear();
                    _drainedIndex = 0;
                    return [];
                }

                float[] tail = new float[remaining];
                _recordedSamples.CopyTo(_drainedIndex, tail, 0, remaining);
                _recordedSamples.Clear();
                _drainedIndex = 0;
                return tail;
            }
        }

        public void CancelAndDispose()
        {
            StopThreads();
            lock (_bufferLock)
            {
                _recordedSamples.Clear();
                _drainedIndex = 0;
            }

            Dispose();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopThreads();
            ReleaseResourceRef();
        }

        private void ReleaseResourceRef()
        {
            if (Interlocked.Decrement(ref _resourceRefCount) != 0)
            {
                return;
            }

            _aecSession?.Dispose();
            _micReady.Dispose();
            _loopbackReady.Dispose();

            if (_stopEvent != nint.Zero)
            {
                Win32Native.CloseHandle(_stopEvent);
            }
        }

        private void StopThreads()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            if (_stopEvent != nint.Zero)
            {
                Win32Native.SetEvent(_stopEvent);
            }

            if (_micThread is not null && _micThread != Thread.CurrentThread)
            {
                _micThread.Join(ThreadJoinTimeoutMs);
            }

            if (_loopbackThread is not null && _loopbackThread != Thread.CurrentThread)
            {
                _loopbackThread.Join(ThreadJoinTimeoutMs);
            }
        }

        private void MicCaptureThreadMain()
        {
            using ComApartmentScope comScope = new();
            uint mmcssTaskIndex = 0;
            nint mmcssHandle = Win32Native.AvSetMmThreadCharacteristicsW("Pro Audio", ref mmcssTaskIndex);

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            nint bufferEvent = nint.Zero;

            try
            {
                enumerator = WasapiComInterop.CreateDeviceEnumerator();
                (device, string? actualUid) = OpenCaptureDeviceWithFallback(enumerator, _config.DeviceUid);

                bool eventDriven;
                ParsedWaveFormat format;
                try
                {
                    (audioClient, format, bufferEvent, eventDriven) = InitializeMicClient(device);
                }
                catch when (!string.IsNullOrWhiteSpace(_config.DeviceUid))
                {
                    // If the selected endpoint vanished between GetState and Activate/Initialize, fall back to default.
                    WasapiComInterop.SafeReleaseComObject(device);
                    device = null;
                    (device, actualUid) = OpenCaptureDeviceWithFallback(enumerator, string.Empty);
                    (audioClient, format, bufferEvent, eventDriven) = InitializeMicClient(device);
                }

                _activeDeviceUid = actualUid;

                int hr = audioClient.GetService(WasapiComInterop.IID_IAudioCaptureClient, out nint capturePtr);
                if (hr < 0 || capturePtr == nint.Zero)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                captureClient = WasapiComInterop.WrapAndRelease<IAudioCaptureClient>(capturePtr);

                hr = audioClient.Start();
                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                _micReady.Set();

                nint* waitHandles = stackalloc nint[2];
                waitHandles[0] = _stopEvent;
                waitHandles[1] = bufferEvent;

                while (true)
                {
                    uint waitResult = eventDriven
                        ? Win32Native.WaitForMultipleObjects(2, waitHandles, false, 50)
                        : Win32Native.WaitForSingleObject(_stopEvent, 10);

                    if (waitResult == Win32Native.WAIT_OBJECT_0)
                    {
                        DrainMicPackets(captureClient, format);
                        break;
                    }

                    if (!DrainMicPackets(captureClient, format))
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                _micStartupError = ex;
                if (!_micReady.IsSet)
                {
                    _micReady.Set();
                }
            }
            finally
            {
                if (audioClient is not null)
                {
                    try
                    {
                        audioClient.Stop();
                    }
                    catch
                    {
                        // Ignore stop failures on invalidated devices.
                    }
                }

                WasapiComInterop.SafeReleaseComObject(captureClient);
                WasapiComInterop.SafeReleaseComObject(audioClient);
                WasapiComInterop.SafeReleaseComObject(device);
                WasapiComInterop.SafeReleaseComObject(enumerator);

                if (bufferEvent != nint.Zero)
                {
                    Win32Native.CloseHandle(bufferEvent);
                }

                if (mmcssHandle != nint.Zero)
                {
                    Win32Native.AvRevertMmThreadCharacteristics(mmcssHandle);
                }

                ReleaseResourceRef();
            }
        }

        private bool DrainMicPackets(IAudioCaptureClient captureClient, ParsedWaveFormat format)
        {
            while (true)
            {
                int hr = captureClient.GetNextPacketSize(out uint packetFrames);
                if (hr == WasapiComInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                {
                    return false;
                }

                if (hr < 0 || packetFrames == 0)
                {
                    return true;
                }

                hr = captureClient.GetBuffer(
                    out nint dataPtr,
                    out uint numFrames,
                    out uint flags,
                    out _,
                    out ulong qpcPosition100Ns);

                if (hr == WasapiComInterop.AUDCLNT_S_BUFFER_EMPTY)
                {
                    return true;
                }

                if (hr == WasapiComInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                {
                    return false;
                }

                if (hr < 0)
                {
                    return true;
                }

                float[] mono16k;
                ulong startHostNs = ConvertWasapiQpcPositionToNanoseconds(qpcPosition100Ns, flags);
                try
                {
                    mono16k = DecodePacketTo16kMono(dataPtr, numFrames, flags, format, _dspEngine);
                }
                finally
                {
                    captureClient.ReleaseBuffer(numFrames);
                }

                Interlocked.Exchange(ref _lastMicPacketTimestamp, Stopwatch.GetTimestamp());
                if (mono16k.Length == 0)
                {
                    continue;
                }

                float[] outputChunk = _aecSession is not null
                    ? _aecSession.PushMicAndProcess(mono16k, startHostNs)
                    : mono16k;

                if (outputChunk.Length > 0)
                {
                    if (_config.WhisperMode)
                    {
                        _dspEngine.ApplyWhisperGain(outputChunk.AsSpan(), DefaultWhisperGain);
                    }

                    lock (_bufferLock)
                    {
                        for (int i = 0; i < outputChunk.Length; i++)
                        {
                            _recordedSamples.Add(outputChunk[i]);
                        }
                    }

                    float level = _dspEngine.ComputeNormalizedLevel(outputChunk);
                    _onAudioChunk(outputChunk);
                    _onLevel(level);
                }
                else
                {
                    // While AEC buffers its first alignment frames, keep the VoiceBar meter responsive.
                    float rawLevel = _dspEngine.ComputeNormalizedLevel(mono16k);
                    _onLevel(rawLevel);
                }
            }
        }

        private void LoopbackCaptureThreadMain()
        {
            using ComApartmentScope comScope = new();
            uint mmcssTaskIndex = 0;
            nint mmcssHandle = Win32Native.AvSetMmThreadCharacteristicsW("Pro Audio", ref mmcssTaskIndex);

            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            nint bufferEvent = nint.Zero;

            try
            {
                bool eventDriven;
                ParsedWaveFormat format;

                if (TryInitializeProcessLoopback(out audioClient, out format, out bufferEvent) && audioClient is not null)
                {
                    eventDriven = true;
                    _isUsingProcessLoopback = true;
                }
                else if (TryInitializeStandardRenderLoopback(out audioClient, out format) && audioClient is not null)
                {
                    eventDriven = false;
                    _isUsingProcessLoopback = false;
                }
                else
                {
                    _loopbackReady.Set();
                    return;
                }

                int hr = audioClient.GetService(WasapiComInterop.IID_IAudioCaptureClient, out nint capturePtr);
                if (hr < 0 || capturePtr == nint.Zero)
                {
                    _loopbackReady.Set();
                    return;
                }

                captureClient = WasapiComInterop.WrapAndRelease<IAudioCaptureClient>(capturePtr);

                hr = audioClient.Start();
                if (hr < 0)
                {
                    _loopbackReady.Set();
                    return;
                }

                _isLoopbackActive = true;
                _loopbackReady.Set();

                nint* waitHandles = stackalloc nint[2];
                waitHandles[0] = _stopEvent;
                waitHandles[1] = bufferEvent;

                while (true)
                {
                    uint waitResult = eventDriven
                        ? Win32Native.WaitForMultipleObjects(2, waitHandles, false, 50)
                        : Win32Native.WaitForSingleObject(_stopEvent, 10);

                    if (waitResult == Win32Native.WAIT_OBJECT_0)
                    {
                        break;
                    }

                    if (!DrainLoopbackPackets(captureClient, format))
                    {
                        break;
                    }
                }
            }
            catch
            {
                // Best-effort loopback: HybridAEC fails open to raw mic if reference stream is unavailable.
            }
            finally
            {
                _isLoopbackActive = false;
                if (!_loopbackReady.IsSet)
                {
                    _loopbackReady.Set();
                }

                if (audioClient is not null)
                {
                    try
                    {
                        audioClient.Stop();
                    }
                    catch
                    {
                        // Ignore stop failures on invalidated render endpoints.
                    }
                }

                WasapiComInterop.SafeReleaseComObject(captureClient);
                WasapiComInterop.SafeReleaseComObject(audioClient);

                if (bufferEvent != nint.Zero)
                {
                    Win32Native.CloseHandle(bufferEvent);
                }

                if (mmcssHandle != nint.Zero)
                {
                    Win32Native.AvRevertMmThreadCharacteristics(mmcssHandle);
                }

                ReleaseResourceRef();
            }
        }

        private bool DrainLoopbackPackets(IAudioCaptureClient captureClient, ParsedWaveFormat format)
        {
            while (true)
            {
                int hr = captureClient.GetNextPacketSize(out uint packetFrames);
                if (hr == WasapiComInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                {
                    return false;
                }

                if (hr < 0 || packetFrames == 0)
                {
                    return true;
                }

                hr = captureClient.GetBuffer(
                    out nint dataPtr,
                    out uint numFrames,
                    out uint flags,
                    out _,
                    out ulong qpcPosition100Ns);

                if (hr == WasapiComInterop.AUDCLNT_S_BUFFER_EMPTY)
                {
                    return true;
                }

                if (hr == WasapiComInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                {
                    return false;
                }

                if (hr < 0)
                {
                    return true;
                }

                float[] ref16k;
                ulong startHostNs = ConvertWasapiQpcPositionToNanoseconds(qpcPosition100Ns, flags);
                try
                {
                    ref16k = DecodePacketTo16kMono(dataPtr, numFrames, flags, format, _dspEngine);
                }
                finally
                {
                    captureClient.ReleaseBuffer(numFrames);
                }

                if (ref16k.Length > 0 && _aecSession is not null)
                {
                    _aecSession.PushReference(ref16k, startHostNs);
                }
            }
        }

        /// <summary>
        /// Activates Win11 / Win10 20348+ Process Loopback excluding VoiceMore's own process tree
        /// so sound feedback chimes never contaminate the AEC far-end reference stream.
        /// </summary>
        private static bool TryInitializeProcessLoopback(
            out IAudioClient? client,
            out ParsedWaveFormat format,
            out nint bufferEvent)
        {
            client = null;
            format = default;
            bufferEvent = nint.Zero;

            AUDIOCLIENT_ACTIVATION_PARAMS activationParams = new()
            {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.ProcessLoopback,
                ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                {
                    TargetProcessId = Win32Native.GetCurrentProcessId(),
                    ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.ExcludeTargetProcessTree,
                },
            };

            PROPVARIANT propVariant = new()
            {
                Vt = WasapiComInterop.VT_BLOB,
                Data1 = (nint)sizeof(AUDIOCLIENT_ACTIVATION_PARAMS),
                Data2 = (nint)(&activationParams),
            };

            using ProcessLoopbackActivationHandler completionHandler = new();
            IActivateAudioInterfaceAsyncOperation? asyncOp = null;

            try
            {
                int hr = WasapiComInterop.ActivateAudioInterfaceAsync(
                    WasapiComInterop.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                    WasapiComInterop.IID_IAudioClient,
                    (nint)(&propVariant),
                    completionHandler,
                    out asyncOp);
                if (hr < 0)
                {
                    return false;
                }

                if (!completionHandler.Wait(LoopbackActivationTimeoutMs))
                {
                    return false;
                }

                if (completionHandler.ActivateHr < 0)
                {
                    return false;
                }

                nint rawActivatedPtr = completionHandler.TakeActivatedPointer();
                if (rawActivatedPtr == nint.Zero)
                {
                    return false;
                }

                client = WasapiComInterop.WrapAndRelease<IAudioClient>(rawActivatedPtr);

                // Process Loopback does not implement GetMixFormat; caller supplies desired capture format.
                Win32Native.WAVEFORMATEX float48kStereo = new()
                {
                    WFormatTag = Win32Native.WAVE_FORMAT_IEEE_FLOAT,
                    NChannels = 2,
                    NSamplesPerSec = 48_000,
                    WBitsPerSample = 32,
                    NBlockAlign = 8,
                    NAvgBytesPerSec = 48_000 * 8,
                    CbSize = 0,
                };

                uint flags = WasapiComInterop.AUDCLNT_STREAMFLAGS_LOOPBACK | WasapiComInterop.AUDCLNT_STREAMFLAGS_EVENTCALLBACK;
                int initHr = client.Initialize(
                    AUDCLNT_SHAREMODE.Shared,
                    flags,
                    SharedModeBufferDurationHns,
                    0,
                    (nint)(&float48kStereo),
                    nint.Zero);

                if (initHr >= 0)
                {
                    format = new ParsedWaveFormat(48_000, 2, 32, 8, IsFloat: true, IsPcm: false);
                }
                else
                {
                    Win32Native.WAVEFORMATEX pcm48kStereo = new()
                    {
                        WFormatTag = Win32Native.WAVE_FORMAT_PCM,
                        NChannels = 2,
                        NSamplesPerSec = 48_000,
                        WBitsPerSample = 16,
                        NBlockAlign = 4,
                        NAvgBytesPerSec = 48_000 * 4,
                        CbSize = 0,
                    };

                    initHr = client.Initialize(
                        AUDCLNT_SHAREMODE.Shared,
                        flags,
                        SharedModeBufferDurationHns,
                        0,
                        (nint)(&pcm48kStereo),
                        nint.Zero);

                    if (initHr < 0)
                    {
                        WasapiComInterop.SafeReleaseComObject(client);
                        client = null;
                        return false;
                    }

                    format = new ParsedWaveFormat(48_000, 2, 16, 4, IsFloat: false, IsPcm: true);
                }

                bufferEvent = Win32Native.CreateEventW(nint.Zero, false, false, null);
                if (bufferEvent == nint.Zero || client.SetEventHandle(bufferEvent) < 0)
                {
                    if (bufferEvent != nint.Zero)
                    {
                        Win32Native.CloseHandle(bufferEvent);
                        bufferEvent = nint.Zero;
                    }

                    WasapiComInterop.SafeReleaseComObject(client);
                    client = null;
                    return false;
                }

                return true;
            }
            catch
            {
                if (bufferEvent != nint.Zero)
                {
                    Win32Native.CloseHandle(bufferEvent);
                    bufferEvent = nint.Zero;
                }

                WasapiComInterop.SafeReleaseComObject(client);
                client = null;
                return false;
            }
            finally
            {
                WasapiComInterop.SafeReleaseComObject(asyncOp);
            }
        }

        /// <summary>
        /// Fallback to standard WASAPI <c>AUDCLNT_STREAMFLAGS_LOOPBACK</c> on the default render
        /// endpoint (polling mode, as standard render loopback rejects <c>EVENTCALLBACK</c>).
        /// </summary>
        private static bool TryInitializeStandardRenderLoopback(
            out IAudioClient? client,
            out ParsedWaveFormat format)
        {
            client = null;
            format = default;

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? renderDevice = null;
            nint mixFormatPtr = nint.Zero;

            try
            {
                enumerator = WasapiComInterop.CreateDeviceEnumerator();
                if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Console, out renderDevice) < 0
                    || renderDevice is null)
                {
                    return false;
                }

                if (renderDevice.Activate(
                        WasapiComInterop.IID_IAudioClient,
                        Win32Native.CLSCTX_ALL,
                        nint.Zero,
                        out nint clientPtr) < 0
                    || clientPtr == nint.Zero)
                {
                    return false;
                }

                client = WasapiComInterop.WrapAndRelease<IAudioClient>(clientPtr);

                if (client.GetMixFormat(out mixFormatPtr) < 0 || mixFormatPtr == nint.Zero)
                {
                    WasapiComInterop.SafeReleaseComObject(client);
                    client = null;
                    return false;
                }

                format = ParseWaveFormat(mixFormatPtr);

                int hr = client.Initialize(
                    AUDCLNT_SHAREMODE.Shared,
                    WasapiComInterop.AUDCLNT_STREAMFLAGS_LOOPBACK,
                    SharedModeBufferDurationHns,
                    0,
                    mixFormatPtr,
                    nint.Zero);
                if (hr < 0)
                {
                    WasapiComInterop.SafeReleaseComObject(client);
                    client = null;
                    return false;
                }

                return true;
            }
            catch
            {
                WasapiComInterop.SafeReleaseComObject(client);
                client = null;
                return false;
            }
            finally
            {
                if (mixFormatPtr != nint.Zero)
                {
                    Win32Native.CoTaskMemFree(mixFormatPtr);
                }

                WasapiComInterop.SafeReleaseComObject(renderDevice);
                WasapiComInterop.SafeReleaseComObject(enumerator);
            }
        }
    }

    /// <summary>
    /// Agile COM completion handler for <c>ActivateAudioInterfaceAsync</c>.
    /// </summary>
    private sealed class ProcessLoopbackActivationHandler
        : IActivateAudioInterfaceCompletionHandler, IAgileObject, IDisposable
    {
        private readonly object _lock = new();
        private readonly ManualResetEventSlim _completed = new(false);
        private nint _activatedPtr;
        private int _activateHr = Win32Native.E_FAIL;
        private bool _disposed;

        public int ActivateHr
        {
            get
            {
                lock (_lock)
                {
                    return _activateHr;
                }
            }
        }

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            int activateHr = Win32Native.E_FAIL;
            nint activatedInterface = nint.Zero;

            try
            {
                int hr = activateOperation.GetActivateResult(out int resultHr, out nint ptr);
                if (hr >= 0)
                {
                    activateHr = resultHr;
                    activatedInterface = ptr;
                }
                else
                {
                    activateHr = hr;
                }
            }
            catch (Exception ex)
            {
                activateHr = ex.HResult != 0 ? ex.HResult : Win32Native.E_FAIL;
            }

            nint toRelease = nint.Zero;
            lock (_lock)
            {
                _activateHr = activateHr;
                if (_disposed)
                {
                    toRelease = activatedInterface;
                }
                else
                {
                    _activatedPtr = activatedInterface;
                    _completed.Set();
                }
            }

            if (toRelease != nint.Zero)
            {
                Marshal.Release(toRelease);
            }

            return Win32Native.S_OK;
        }

        public bool Wait(int timeoutMs) => _completed.Wait(timeoutMs);

        public nint TakeActivatedPointer()
        {
            lock (_lock)
            {
                nint ptr = _activatedPtr;
                _activatedPtr = nint.Zero;
                return ptr;
            }
        }

        public void Dispose()
        {
            nint unconsumed;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                unconsumed = _activatedPtr;
                _activatedPtr = nint.Zero;
                _completed.Dispose();
            }

            if (unconsumed != nint.Zero)
            {
                Marshal.Release(unconsumed);
            }
        }
    }

    #endregion

    #region Live Level Monitor Session (Settings › Audio & Onboarding Step 3)

    private sealed unsafe class LevelMonitorSession : IDisposable
    {
        private readonly string _deviceUid;
        private readonly IDspEngine _dspEngine;
        private readonly Action<float> _onLevel;
        private readonly nint _stopEvent;
        private readonly ManualResetEventSlim _ready = new(false);

        private Thread? _thread;
        private Exception? _startupError;
        private volatile string? _activeDeviceUid;
        private bool _stopped;
        private bool _disposed;

        public LevelMonitorSession(string deviceUid, IDspEngine dspEngine, Action<float> onLevel)
        {
            _deviceUid = deviceUid;
            _dspEngine = dspEngine;
            _onLevel = onLevel;

            _stopEvent = Win32Native.CreateEventW(nint.Zero, bManualReset: true, bInitialState: false, null);
            if (_stopEvent == nint.Zero)
            {
                throw new InvalidOperationException("Failed to create WASAPI level monitor stop event.");
            }
        }

        public string? ActiveDeviceUid => _activeDeviceUid;

        public void Start(CancellationToken cancellationToken)
        {
            _thread = new Thread(MonitorThreadMain)
            {
                IsBackground = true,
                Name = "VoiceMore.WasapiLevelMonitor",
            };
            _thread.Start();

            if (!_ready.Wait(StartupTimeoutMs, cancellationToken))
            {
                throw new TimeoutException("Timed out initializing WASAPI level monitor.");
            }

            if (_startupError is not null)
            {
                throw new InvalidOperationException(
                    $"Failed to start WASAPI level monitor: {_startupError.Message}",
                    _startupError);
            }
        }

        public void StopAndDispose()
        {
            if (!_stopped)
            {
                _stopped = true;
                if (_stopEvent != nint.Zero)
                {
                    Win32Native.SetEvent(_stopEvent);
                }

                if (_thread is not null && _thread != Thread.CurrentThread)
                {
                    _thread.Join(ThreadJoinTimeoutMs);
                }
            }

            Dispose();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _ready.Dispose();
            if (_stopEvent != nint.Zero)
            {
                Win32Native.CloseHandle(_stopEvent);
            }
        }

        private void MonitorThreadMain()
        {
            using ComApartmentScope comScope = new();

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            nint bufferEvent = nint.Zero;

            try
            {
                enumerator = WasapiComInterop.CreateDeviceEnumerator();
                (device, string? actualUid) = OpenCaptureDeviceWithFallback(enumerator, _deviceUid);
                _activeDeviceUid = actualUid;

                (audioClient, ParsedWaveFormat format, bufferEvent, bool eventDriven) = InitializeMicClient(device);

                int hr = audioClient.GetService(WasapiComInterop.IID_IAudioCaptureClient, out nint capturePtr);
                if (hr < 0 || capturePtr == nint.Zero)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                captureClient = WasapiComInterop.WrapAndRelease<IAudioCaptureClient>(capturePtr);

                hr = audioClient.Start();
                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                _ready.Set();

                nint* waitHandles = stackalloc nint[2];
                waitHandles[0] = _stopEvent;
                waitHandles[1] = bufferEvent;

                while (true)
                {
                    uint waitResult = eventDriven
                        ? Win32Native.WaitForMultipleObjects(2, waitHandles, false, 50)
                        : Win32Native.WaitForSingleObject(_stopEvent, 16);

                    if (waitResult == Win32Native.WAIT_OBJECT_0)
                    {
                        break;
                    }

                    while (true)
                    {
                        int nextHr = captureClient.GetNextPacketSize(out uint packetFrames);
                        if (nextHr == WasapiComInterop.AUDCLNT_E_DEVICE_INVALIDATED)
                        {
                            return;
                        }

                        if (nextHr < 0 || packetFrames == 0)
                        {
                            break;
                        }

                        int bufHr = captureClient.GetBuffer(
                            out nint dataPtr,
                            out uint numFrames,
                            out uint flags,
                            out _,
                            out _);
                        if (bufHr < 0 || bufHr == WasapiComInterop.AUDCLNT_S_BUFFER_EMPTY)
                        {
                            break;
                        }

                        float[] mono16k;
                        try
                        {
                            mono16k = DecodePacketTo16kMono(dataPtr, numFrames, flags, format, _dspEngine);
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(numFrames);
                        }

                        if (mono16k.Length > 0)
                        {
                            float level = _dspEngine.ComputeNormalizedLevel(mono16k);
                            _onLevel(level);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _startupError = ex;
                if (!_ready.IsSet)
                {
                    _ready.Set();
                }
            }
            finally
            {
                if (audioClient is not null)
                {
                    try
                    {
                        audioClient.Stop();
                    }
                    catch
                    {
                        // Ignore stop failures on invalidated devices.
                    }
                }

                WasapiComInterop.SafeReleaseComObject(captureClient);
                WasapiComInterop.SafeReleaseComObject(audioClient);
                WasapiComInterop.SafeReleaseComObject(device);
                WasapiComInterop.SafeReleaseComObject(enumerator);

                if (bufferEvent != nint.Zero)
                {
                    Win32Native.CloseHandle(bufferEvent);
                }
            }
        }
    }

    #endregion
}
