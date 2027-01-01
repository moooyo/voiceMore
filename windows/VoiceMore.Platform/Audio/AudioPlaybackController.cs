using System.Runtime.InteropServices;
using VoiceMore.Core.Audio;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Audio;

/// <summary>
/// Controls History detail audio playback with single-active-playback enforcement,
/// <c>.m4a</c>/<c>.wav</c> decoding to 16 kHz mono PCM16, <c>winmm.dll waveOut</c> rendering,
/// 50 ms progress reporting, and clean cancellation on toggle, navigation, delete, or dispose.
/// </summary>
public sealed partial class AudioPlaybackController : IAudioPlaybackController
{
    public const int PlaybackSampleRate = 16_000;
    public const int ProgressPollIntervalMs = 50;

    private const uint WAVE_MAPPER = 0xFFFFFFFFu;
    private const uint CALLBACK_NULL = 0x00000000u;
    private const uint MMSYSERR_NOERROR = 0u;
    private const uint WHDR_DONE = 0x00000001u;
    private const uint TIME_BYTES = 0x0004u;
    private const int WavHeaderBytes = 44;

    private readonly IAudioArchiveStore? _archiveStore;
    private readonly IDspEngine? _dspEngine;
    private readonly object _lock = new();

    private ActiveWaveOutPlayback? _active;
    private Timer? _progressTimer;
    private long? _playingRecordId;
    private double _progress;
    private ulong _generation;
    private bool _disposed;

    public AudioPlaybackController(
        IAudioArchiveStore? archiveStore = null,
        IDspEngine? dspEngine = null)
    {
        _archiveStore = archiveStore;
        _dspEngine = dspEngine;
    }

    public long? PlayingRecordId
    {
        get
        {
            lock (_lock)
            {
                return _playingRecordId;
            }
        }
    }

    public double Progress
    {
        get
        {
            lock (_lock)
            {
                return _progress;
            }
        }
    }

    public event Action? StateChanged;

    public async Task TogglePlayAsync(
        long recordId,
        string filePath,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool wasSameRecord;
        ulong targetGeneration;
        ActiveWaveOutPlayback? priorPlayback;
        Timer? priorTimer;

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            wasSameRecord = _playingRecordId == recordId;
            targetGeneration = ++_generation;

            priorPlayback = _active;
            _active = null;
            priorTimer = _progressTimer;
            _progressTimer = null;
            _playingRecordId = null;
            _progress = 0.0;
        }

        TeardownPlaybackResources(priorTimer, priorPlayback);

        if (wasSameRecord)
        {
            StateChanged?.Invoke();
            return;
        }

        if (priorPlayback is not null)
        {
            StateChanged?.Invoke();
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        string? resolvedPath = ResolveAudioPath(filePath);
        if (resolvedPath is null || !File.Exists(resolvedPath))
        {
            return;
        }

        byte[] wavBytes;
        try
        {
            wavBytes = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                float[] samples = MediaFoundationAudioArchiveStore.DecodeAudioFileTo16kMono(
                    resolvedPath,
                    _dspEngine,
                    cancellationToken);
                if (samples.Length == 0)
                {
                    return [];
                }

                return _dspEngine is not null
                    ? _dspEngine.EncodeWavPcm16(samples, PlaybackSampleRate)
                    : AudioProcessingPure.EncodeWavPcm16(samples, PlaybackSampleRate);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (wavBytes.Length <= WavHeaderBytes || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        ActiveWaveOutPlayback? nextPlayback = null;
        try
        {
            nextPlayback = ActiveWaveOutPlayback.Start(
                targetGeneration,
                wavBytes,
                WavHeaderBytes,
                PlaybackSampleRate);
        }
        catch
        {
            nextPlayback?.Dispose();
            return;
        }

        bool started = false;
        lock (_lock)
        {
            if (!_disposed && _generation == targetGeneration && !cancellationToken.IsCancellationRequested)
            {
                _active = nextPlayback;
                _playingRecordId = recordId;
                _progress = 0.0;
                _progressTimer = new Timer(
                    static state =>
                    {
                        (AudioPlaybackController self, ulong gen) = ((AudioPlaybackController, ulong))state!;
                        self.OnProgressTick(gen);
                    },
                    (this, targetGeneration),
                    ProgressPollIntervalMs,
                    ProgressPollIntervalMs);
                started = true;
            }
        }

        if (!started)
        {
            nextPlayback.Dispose();
            return;
        }

        StateChanged?.Invoke();
    }

    public void Stop()
    {
        bool hadState;
        ActiveWaveOutPlayback? priorPlayback;
        Timer? priorTimer;

        lock (_lock)
        {
            _generation++;
            hadState = _active is not null || _playingRecordId is not null || _progress > 0.0;
            priorPlayback = _active;
            _active = null;
            priorTimer = _progressTimer;
            _progressTimer = null;
            _playingRecordId = null;
            _progress = 0.0;
        }

        TeardownPlaybackResources(priorTimer, priorPlayback);

        if (hadState)
        {
            StateChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        ActiveWaveOutPlayback? priorPlayback;
        Timer? priorTimer;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _generation++;
            priorPlayback = _active;
            _active = null;
            priorTimer = _progressTimer;
            _progressTimer = null;
            _playingRecordId = null;
            _progress = 0.0;
        }

        TeardownPlaybackResources(priorTimer, priorPlayback);
    }

    #region Private Helpers

    private string? ResolveAudioPath(string filePath)
    {
        if (Path.IsPathRooted(filePath))
        {
            return filePath;
        }

        if (_archiveStore is not null)
        {
            return _archiveStore.ResolveFilePath(filePath);
        }

        return Path.GetFullPath(filePath);
    }

    private void OnProgressTick(ulong expectedGeneration)
    {
        bool shouldNotify = false;
        ActiveWaveOutPlayback? finishedPlayback = null;
        Timer? finishedTimer = null;

        lock (_lock)
        {
            if (_disposed || _active is null || _generation != expectedGeneration)
            {
                return;
            }

            if (_active.IsDone)
            {
                finishedPlayback = _active;
                _active = null;
                finishedTimer = _progressTimer;
                _progressTimer = null;
                _playingRecordId = null;
                _progress = 0.0;
                shouldNotify = true;
            }
            else
            {
                double nextProgress = _active.QueryProgress();
                if (Math.Abs(nextProgress - _progress) >= 0.001)
                {
                    _progress = nextProgress;
                    shouldNotify = true;
                }
            }
        }

        if (finishedPlayback is not null || finishedTimer is not null)
        {
            TeardownPlaybackResources(finishedTimer, finishedPlayback);
        }

        if (shouldNotify)
        {
            StateChanged?.Invoke();
        }
    }

    private static void TeardownPlaybackResources(Timer? timer, ActiveWaveOutPlayback? playback)
    {
        timer?.Dispose();
        playback?.Dispose();
    }

    #endregion

    #region WaveOut Native Playback Wrapper

    private sealed unsafe class ActiveWaveOutPlayback : IDisposable
    {
        private readonly nint _hWaveOut;
        private readonly WAVEHDR* _header;
        private GCHandle _bufferPin;
        private readonly uint _pcmByteLength;
        private bool _disposed;

        private ActiveWaveOutPlayback(
            ulong generation,
            nint hWaveOut,
            WAVEHDR* header,
            GCHandle bufferPin,
            uint pcmByteLength)
        {
            Generation = generation;
            _hWaveOut = hWaveOut;
            _header = header;
            _bufferPin = bufferPin;
            _pcmByteLength = pcmByteLength;
        }

        public ulong Generation { get; }

        public bool IsDone =>
            _disposed || _header == null || (_header->DwFlags & WHDR_DONE) != 0;

        public static ActiveWaveOutPlayback Start(
            ulong generation,
            byte[] wavBytes,
            int pcmOffset,
            int sampleRate)
        {
            uint pcmLength = (uint)(wavBytes.Length - pcmOffset);
            Win32Native.WAVEFORMATEX wfx = new()
            {
                WFormatTag = Win32Native.WAVE_FORMAT_PCM,
                NChannels = 1,
                NSamplesPerSec = (uint)sampleRate,
                WBitsPerSample = 16,
                NBlockAlign = 2,
                NAvgBytesPerSec = (uint)(sampleRate * 2),
                CbSize = 0,
            };

            uint openRes = WaveOutNative.waveOutOpen(
                out nint hWaveOut,
                WAVE_MAPPER,
                in wfx,
                nint.Zero,
                nint.Zero,
                CALLBACK_NULL);
            if (openRes != MMSYSERR_NOERROR || hWaveOut == nint.Zero)
            {
                throw new InvalidOperationException($"waveOutOpen failed with MMRESULT {openRes}.");
            }

            GCHandle pin = default;
            WAVEHDR* header = null;
            bool prepared = false;

            try
            {
                pin = GCHandle.Alloc(wavBytes, GCHandleType.Pinned);
                byte* basePtr = (byte*)pin.AddrOfPinnedObject();

                header = (WAVEHDR*)NativeMemory.AllocZeroed((nuint)sizeof(WAVEHDR));
                header->LpData = (nint)(basePtr + pcmOffset);
                header->DwBufferLength = pcmLength;
                header->DwFlags = 0;

                uint prepRes = WaveOutNative.waveOutPrepareHeader(hWaveOut, header, (uint)sizeof(WAVEHDR));
                if (prepRes != MMSYSERR_NOERROR)
                {
                    throw new InvalidOperationException($"waveOutPrepareHeader failed with MMRESULT {prepRes}.");
                }

                prepared = true;

                uint writeRes = WaveOutNative.waveOutWrite(hWaveOut, header, (uint)sizeof(WAVEHDR));
                if (writeRes != MMSYSERR_NOERROR)
                {
                    throw new InvalidOperationException($"waveOutWrite failed with MMRESULT {writeRes}.");
                }

                return new ActiveWaveOutPlayback(generation, hWaveOut, header, pin, pcmLength);
            }
            catch
            {
                if (prepared && header != null)
                {
                    WaveOutNative.waveOutReset(hWaveOut);
                    WaveOutNative.waveOutUnprepareHeader(hWaveOut, header, (uint)sizeof(WAVEHDR));
                }

                WaveOutNative.waveOutClose(hWaveOut);

                if (header != null)
                {
                    NativeMemory.Free(header);
                }

                if (pin.IsAllocated)
                {
                    pin.Free();
                }

                throw;
            }
        }

        public double QueryProgress()
        {
            if (_disposed || _pcmByteLength == 0 || _hWaveOut == nint.Zero)
            {
                return 0.0;
            }

            MMTIME mmTime = new()
            {
                WType = TIME_BYTES,
            };

            uint res = WaveOutNative.waveOutGetPosition(_hWaveOut, ref mmTime, (uint)sizeof(MMTIME));
            if (res != MMSYSERR_NOERROR || mmTime.WType != TIME_BYTES)
            {
                return 0.0;
            }

            return Math.Clamp((double)mmTime.Value / _pcmByteLength, 0.0, 1.0);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_hWaveOut != nint.Zero)
            {
                try
                {
                    WaveOutNative.waveOutReset(_hWaveOut);
                    if (_header != null)
                    {
                        WaveOutNative.waveOutUnprepareHeader(_hWaveOut, _header, (uint)sizeof(WAVEHDR));
                    }

                    WaveOutNative.waveOutClose(_hWaveOut);
                }
                catch
                {
                    // Ignore teardown errors on audio device removal.
                }
            }

            if (_header != null)
            {
                NativeMemory.Free(_header);
            }

            if (_bufferPin.IsAllocated)
            {
                _bufferPin.Free();
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint LpData;
        public uint DwBufferLength;
        public uint DwBytesRecorded;
        public nuint DwUser;
        public uint DwFlags;
        public uint DwLoops;
        public nint LpNext;
        public nuint Reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct MMTIME
    {
        public uint WType;
        public uint Value;
        public uint Padding;
    }

    private static unsafe partial class WaveOutNative
    {
        [LibraryImport("winmm.dll", EntryPoint = "waveOutOpen")]
        public static partial uint waveOutOpen(
            out nint phwo,
            uint uDeviceID,
            in Win32Native.WAVEFORMATEX pwfx,
            nint dwCallback,
            nint dwInstance,
            uint fdwOpen);

        [LibraryImport("winmm.dll", EntryPoint = "waveOutPrepareHeader")]
        public static partial uint waveOutPrepareHeader(nint hwo, WAVEHDR* pwh, uint cbwh);

        [LibraryImport("winmm.dll", EntryPoint = "waveOutUnprepareHeader")]
        public static partial uint waveOutUnprepareHeader(nint hwo, WAVEHDR* pwh, uint cbwh);

        [LibraryImport("winmm.dll", EntryPoint = "waveOutWrite")]
        public static partial uint waveOutWrite(nint hwo, WAVEHDR* pwh, uint cbwh);

        [LibraryImport("winmm.dll", EntryPoint = "waveOutReset")]
        public static partial uint waveOutReset(nint hwo);

        [LibraryImport("winmm.dll", EntryPoint = "waveOutClose")]
        public static partial uint waveOutClose(nint hwo);

        [LibraryImport("winmm.dll", EntryPoint = "waveOutGetPosition")]
        public static partial uint waveOutGetPosition(nint hwo, ref MMTIME pmmt, uint cbmmt);
    }

    #endregion
}
