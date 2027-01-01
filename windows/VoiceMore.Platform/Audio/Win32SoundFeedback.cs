using System.Runtime.InteropServices;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Audio;

/// <summary>
/// Pre-synthesizes all 5 Voice More interaction sound cues via <see cref="IDspEngine"/> as
/// 44.1 kHz mono PCM16 WAV buffers pinned in memory and plays them asynchronously via
/// <c>winmm.dll PlaySoundW(SND_MEMORY | SND_ASYNC | SND_NODEFAULT)</c>.
/// </summary>
public sealed unsafe class Win32SoundFeedback : ISoundFeedback
{
    public const string SuppressEnvironmentVariable = "VOICEMORE_SUPPRESS_SOUND";

    private static readonly SoundFeedbackEvent[] AllEvents =
    [
        SoundFeedbackEvent.RecordingStart,
        SoundFeedbackEvent.RecordingLocked,
        SoundFeedbackEvent.RecordingCommit,
        SoundFeedbackEvent.RecordingCancel,
        SoundFeedbackEvent.Error,
    ];

    private readonly object _playLock = new();
    private readonly Dictionary<SoundFeedbackEvent, PinnedWavCue> _cues;
    private bool _hasPlayed;
    private bool _disposed;

    public Win32SoundFeedback(IDspEngine dspEngine, bool? suppressPlayback = null)
    {
        ArgumentNullException.ThrowIfNull(dspEngine);

        SuppressPlayback = suppressPlayback ?? IsSuppressedByEnvironment();
        _cues = new Dictionary<SoundFeedbackEvent, PinnedWavCue>(AllEvents.Length);

        try
        {
            foreach (SoundFeedbackEvent evt in AllEvents)
            {
                byte[] wav = dspEngine.GenerateSoundFeedbackWav(evt);
                GCHandle handle = GCHandle.Alloc(wav, GCHandleType.Pinned);
                _cues[evt] = new PinnedWavCue(wav, handle);
            }
        }
        catch
        {
            foreach (PinnedWavCue cue in _cues.Values)
            {
                cue.Free();
            }

            _cues.Clear();
            throw;
        }
    }

    /// <summary>
    /// When <see langword="true"/>, <see cref="Play"/> becomes a no-op (useful for headless and automated tests).
    /// </summary>
    public bool SuppressPlayback { get; set; }

    /// <summary>Returns the pre-synthesized 44.1 kHz mono PCM16 WAV payload for a sound cue.</summary>
    public ReadOnlyMemory<byte> GetSynthesizedWav(SoundFeedbackEvent soundEvent)
    {
        lock (_playLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _cues.TryGetValue(soundEvent, out PinnedWavCue? cue)
                ? cue.Bytes
                : ReadOnlyMemory<byte>.Empty;
        }
    }

    public void Play(SoundFeedbackEvent soundEvent, bool enabled)
    {
        if (!enabled || SuppressPlayback)
        {
            return;
        }

        lock (_playLock)
        {
            if (_disposed || SuppressPlayback)
            {
                return;
            }

            if (!_cues.TryGetValue(soundEvent, out PinnedWavCue? cue) || cue.Bytes.Length == 0)
            {
                return;
            }

            _hasPlayed = true;
            Win32Native.PlaySoundW(
                cue.PinnedPointer,
                nint.Zero,
                Win32Native.SND_MEMORY | Win32Native.SND_ASYNC | Win32Native.SND_NODEFAULT);
        }
    }

    public void Dispose()
    {
        lock (_playLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            // Stop any in-flight asynchronous PlaySoundW BEFORE releasing pinned WAV buffers,
            // even if SuppressPlayback was toggled to true after playback started.
            if (_hasPlayed)
            {
                try
                {
                    Win32Native.PlaySoundW(null, nint.Zero, 0u);
                }
                catch
                {
                    // Ignore teardown errors on audio service shutdown.
                }
            }

            foreach (PinnedWavCue cue in _cues.Values)
            {
                cue.Free();
            }

            _cues.Clear();
        }
    }

    private static bool IsSuppressedByEnvironment()
    {
        string? env = Environment.GetEnvironmentVariable(SuppressEnvironmentVariable);
        return string.Equals(env, "1", StringComparison.Ordinal)
            || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class PinnedWavCue(byte[] bytes, GCHandle pin)
    {
        private GCHandle _pin = pin;

        public byte[] Bytes { get; } = bytes;

        public byte* PinnedPointer => (byte*)_pin.AddrOfPinnedObject();

        public void Free()
        {
            if (_pin.IsAllocated)
            {
                _pin.Free();
            }
        }
    }
}
