using System.Buffers.Binary;
using System.Runtime.InteropServices;
using VoiceMore.Core.Audio;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.Platform.Audio;

/// <summary>
/// Archives recorded utterances under <c>%LOCALAPPDATA%\VoiceMore\recordings\</c> (or a custom test root)
/// as MPEG-4 AAC (<c>.m4a</c>, 44.1 kHz mono @ 96 kbps) via Media Foundation <c>IMFSinkWriter</c>,
/// with atomic temp-file write + rename, automatic 16 kHz mono PCM16 <c>.wav</c> fallback on Windows N/KN
/// editions lacking the inbox AAC MFT, <c>IMFSourceReader</c> decoding back to 16 kHz mono for ASR retry
/// and waveform bars, and oldest-first LRU disk budget eviction via <see cref="AudioArchivePolicy"/>.
/// </summary>
public sealed class MediaFoundationAudioArchiveStore : IAudioArchiveStore
{
    public const int CanonicalSampleRate = 16_000;
    public const int AacEncodeSampleRate = 44_100;
    public const int AacEncodeBitrateBytesPerSec = 12_000; // 96 kbps (Windows inbox AAC MFT minimum)
    private const int AacEncodeChunkSamples = 4_096;

    private readonly IDspEngine? _dspEngine;
    private readonly bool _preferAac;
    private readonly object _budgetLock = new();

    public MediaFoundationAudioArchiveStore(
        IDspEngine? dspEngine = null,
        string? archiveDirectory = null,
        bool preferAac = true)
    {
        _dspEngine = dspEngine;
        _preferAac = preferAac;
        ArchiveDirectory = string.IsNullOrWhiteSpace(archiveDirectory)
            ? GetDefaultArchiveDirectory()
            : Path.GetFullPath(archiveDirectory);
    }

    public string ArchiveDirectory { get; }

    public static string GetDefaultArchiveDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VoiceMore",
            "recordings");

    public string? ResolveFilePath(string filename) =>
        AudioArchivePolicy.ResolveSafePath(ArchiveDirectory, filename);

    public Task<AudioArchiveSaveResult> SaveAndEnforceBudgetAsync(
        ReadOnlyMemory<float> samples,
        int sampleRate = CanonicalSampleRate,
        long maxDiskBytes = AudioArchivePolicy.DefaultMaxDiskBytes,
        CancellationToken cancellationToken = default)
    {
        if (samples.IsEmpty)
        {
            throw new ArgumentException("Audio samples cannot be empty.", nameof(samples));
        }

        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(ArchiveDirectory);

            string savedFilename = SaveAtomically(samples.Span, sampleRate, cancellationToken);

            HashSet<string> protectedSet = new(StringComparer.OrdinalIgnoreCase) { savedFilename };
            IReadOnlyList<string> evicted = EnforceDiskBudget(maxDiskBytes, protectedSet);
            return new AudioArchiveSaveResult(savedFilename, evicted);
        }, cancellationToken);
    }

    public Task<float[]> LoadSamples16kMonoAsync(string filename, CancellationToken cancellationToken = default)
    {
        string? path = ResolveFilePath(filename);
        if (path is null)
        {
            throw new ArgumentException($"Invalid or unsafe archive filename: '{filename}'.", nameof(filename));
        }

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Archived audio file not found: '{filename}'.", path);
            }

            return DecodeAudioFileTo16kMono(path, _dspEngine, cancellationToken);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<float>> ComputeWaveformBarsAsync(
        string filename,
        int barCount = WaveformBarPolicy.DefaultBarCount,
        CancellationToken cancellationToken = default)
    {
        if (barCount <= 0)
        {
            return [];
        }

        int seed = WaveformBarPolicy.ComputeDeterministicSeed(filename);
        string? path = ResolveFilePath(filename);
        if (path is null || !File.Exists(path))
        {
            return WaveformBarPolicy.FallbackBars(seed, barCount);
        }

        try
        {
            float[] samples = await LoadSamples16kMonoAsync(filename, cancellationToken).ConfigureAwait(false);
            return WaveformBarPolicy.ComputeBars(samples, barCount, seed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return WaveformBarPolicy.FallbackBars(seed, barCount);
        }
    }

    public void Delete(string filename)
    {
        string? path = ResolveFilePath(filename);
        if (path is null)
        {
            return;
        }

        TryDeleteFile(path);
    }

    public void Delete(IEnumerable<string> filenames)
    {
        ArgumentNullException.ThrowIfNull(filenames);
        foreach (string filename in filenames)
        {
            Delete(filename);
        }
    }

    public void DeleteAll()
    {
        lock (_budgetLock)
        {
            if (!Directory.Exists(ArchiveDirectory))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(ArchiveDirectory))
            {
                TryDeleteFile(file);
            }
        }
    }

    public long GetTotalDiskBytes()
    {
        lock (_budgetLock)
        {
            if (!Directory.Exists(ArchiveDirectory))
            {
                return 0L;
            }

            long total = 0;
            foreach (ArchivedAudioFileInfo entry in EnumerateArchivedFilesLocked())
            {
                total += entry.SizeBytes;
            }

            return total;
        }
    }

    public IReadOnlyList<string> EnforceDiskBudget(
        long maxBytes,
        IReadOnlySet<string>? protectedFilenames = null)
    {
        if (maxBytes <= 0)
        {
            return [];
        }

        lock (_budgetLock)
        {
            if (!Directory.Exists(ArchiveDirectory))
            {
                return [];
            }

            List<ArchivedAudioFileInfo> files = EnumerateArchivedFilesLocked();
            IReadOnlyList<string> toEvict = AudioArchivePolicy.EvictToBudget(files, maxBytes, protectedFilenames);
            if (toEvict.Count == 0)
            {
                return [];
            }

            List<string> evicted = new(toEvict.Count);
            foreach (string filename in toEvict)
            {
                string? fullPath = ResolveFilePath(filename);
                if (fullPath is not null && TryDeleteFile(fullPath))
                {
                    evicted.Add(filename);
                }
            }

            return evicted;
        }
    }

    #region Encoding (Media Foundation AAC .m4a + PCM16 .wav Fallback)

    private string SaveAtomically(
        ReadOnlySpan<float> samples,
        int sampleRate,
        CancellationToken cancellationToken)
    {
        if (_preferAac)
        {
            string m4aFilename = AudioArchivePolicy.GenerateFilename(extension: ".m4a");
            string m4aFinalPath = Path.Combine(ArchiveDirectory, m4aFilename);
            string m4aTempPath = Path.Combine(ArchiveDirectory, AudioArchivePolicy.GetTempFilename(m4aFilename));

            try
            {
                EncodeAacM4aViaMediaFoundation(samples, sampleRate, m4aTempPath, cancellationToken);
                File.Move(m4aTempPath, m4aFinalPath, overwrite: true);
                return m4aFilename;
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(m4aTempPath);
                throw;
            }
            catch
            {
                // Clean up failed AAC temp file and fall back cleanly to 16 kHz mono PCM16 WAV (Windows N/KN).
                TryDeleteFile(m4aTempPath);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        string wavFilename = AudioArchivePolicy.GenerateFilename(extension: ".wav");
        string wavFinalPath = Path.Combine(ArchiveDirectory, wavFilename);
        string wavTempPath = Path.Combine(ArchiveDirectory, AudioArchivePolicy.GetTempFilename(wavFilename));

        try
        {
            byte[] wavBytes = _dspEngine is not null
                ? _dspEngine.EncodeWavPcm16(samples, sampleRate)
                : AudioProcessingPure.EncodeWavPcm16(samples, sampleRate);

            using (FileStream fs = new(wavTempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(wavBytes, 0, wavBytes.Length);
                fs.Flush(flushToDisk: false);
            }

            File.Move(wavTempPath, wavFinalPath, overwrite: true);
            return wavFilename;
        }
        catch
        {
            TryDeleteFile(wavTempPath);
            throw;
        }
    }

    private static unsafe void EncodeAacM4aViaMediaFoundation(
        ReadOnlySpan<float> samples,
        int sourceSampleRate,
        string outputPath,
        CancellationToken cancellationToken)
    {
        // Resample source mono samples (typically 16 kHz) to 44.1 kHz mono PCM16 required by inbox AAC MFT.
        short[] pcm44k = ResampleMonoFloatToPcm16(samples, sourceSampleRate, AacEncodeSampleRate);
        if (pcm44k.Length == 0)
        {
            throw new InvalidOperationException("Resampled AAC input buffer is empty.");
        }

        using ComApartmentScope comScope = new();
        using MediaFoundationScope mfScope = new();

        IMFAttributes? writerAttrs = null;
        IMFSinkWriter? sinkWriter = null;
        IMFMediaType? outputType = null;
        IMFMediaType? inputType = null;

        try
        {
            ThrowHr(MediaFoundationInterop.MFCreateAttributes(out writerAttrs, 1), "MFCreateAttributes");
            ThrowHr(
                writerAttrs!.SetGUID(MediaFoundationInterop.MF_TRANSCODE_CONTAINERTYPE, MediaFoundationInterop.MFTranscodeContainerType_MPEG4),
                "SetGUID(MF_TRANSCODE_CONTAINERTYPE)");

            ThrowHr(
                MediaFoundationInterop.MFCreateSinkWriterFromURL(outputPath, nint.Zero, writerAttrs, out sinkWriter),
                "MFCreateSinkWriterFromURL");

            // Output: MPEG-4 AAC-LC, 44.1 kHz, mono, 96 kbps.
            ThrowHr(MediaFoundationInterop.MFCreateMediaType(out outputType), "MFCreateMediaType(output)");
            ThrowHr(outputType!.SetGUID(MediaFoundationInterop.MF_MT_MAJOR_TYPE, MediaFoundationInterop.MFMediaType_Audio), "SetGUID(Major)");
            ThrowHr(outputType.SetGUID(MediaFoundationInterop.MF_MT_SUBTYPE, MediaFoundationInterop.MFAudioFormat_AAC), "SetGUID(AAC)");
            ThrowHr(outputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_BITS_PER_SAMPLE, 16u), "SetUINT32(OutBits)");
            ThrowHr(outputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_SAMPLES_PER_SECOND, AacEncodeSampleRate), "SetUINT32(OutRate)");
            ThrowHr(outputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_NUM_CHANNELS, 1u), "SetUINT32(OutChannels)");
            ThrowHr(outputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AacEncodeBitrateBytesPerSec), "SetUINT32(Bitrate)");
            ThrowHr(outputType.SetUINT32(MediaFoundationInterop.MF_MT_AAC_PAYLOAD_TYPE, 0u), "SetUINT32(AacPayload)");
            ThrowHr(outputType.SetUINT32(MediaFoundationInterop.MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29u), "SetUINT32(AacProfile)");

            ThrowHr(sinkWriter!.AddStream(outputType, out uint streamIndex), "IMFSinkWriter.AddStream");

            // Input: 44.1 kHz mono 16-bit signed PCM.
            ThrowHr(MediaFoundationInterop.MFCreateMediaType(out inputType), "MFCreateMediaType(input)");
            ThrowHr(inputType!.SetGUID(MediaFoundationInterop.MF_MT_MAJOR_TYPE, MediaFoundationInterop.MFMediaType_Audio), "SetGUID(InMajor)");
            ThrowHr(inputType.SetGUID(MediaFoundationInterop.MF_MT_SUBTYPE, MediaFoundationInterop.MFAudioFormat_PCM), "SetGUID(PCM)");
            ThrowHr(inputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_BITS_PER_SAMPLE, 16u), "SetUINT32(InBits)");
            ThrowHr(inputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_SAMPLES_PER_SECOND, AacEncodeSampleRate), "SetUINT32(InRate)");
            ThrowHr(inputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_NUM_CHANNELS, 1u), "SetUINT32(InChannels)");
            ThrowHr(inputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_BLOCK_ALIGNMENT, 2u), "SetUINT32(BlockAlign)");
            ThrowHr(inputType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AacEncodeSampleRate * 2u), "SetUINT32(AvgBytes)");

            ThrowHr(sinkWriter.SetInputMediaType(streamIndex, inputType, null), "IMFSinkWriter.SetInputMediaType");
            ThrowHr(sinkWriter.BeginWriting(), "IMFSinkWriter.BeginWriting");

            int offset = 0;
            while (offset < pcm44k.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int chunkSamples = Math.Min(AacEncodeChunkSamples, pcm44k.Length - offset);
                uint byteLength = (uint)(chunkSamples * sizeof(short));
                long startHns = (long)offset * 10_000_000L / AacEncodeSampleRate;
                long endHns = (long)(offset + chunkSamples) * 10_000_000L / AacEncodeSampleRate;
                long durationHns = Math.Max(1L, endHns - startHns);

                IMFSample? mfSample = null;
                IMFMediaBuffer? mfBuffer = null;
                try
                {
                    ThrowHr(MediaFoundationInterop.MFCreateSample(out mfSample), "MFCreateSample");
                    ThrowHr(MediaFoundationInterop.MFCreateMemoryBuffer(byteLength, out mfBuffer), "MFCreateMemoryBuffer");

                    ThrowHr(mfBuffer!.Lock(out nint dstPtr, out _, out _), "IMFMediaBuffer.Lock");
                    try
                    {
                        fixed (short* srcPtr = &pcm44k[offset])
                        {
                            Buffer.MemoryCopy(srcPtr, (void*)dstPtr, byteLength, byteLength);
                        }
                    }
                    finally
                    {
                        mfBuffer!.Unlock();
                    }

                    ThrowHr(mfBuffer.SetCurrentLength(byteLength), "IMFMediaBuffer.SetCurrentLength");
                    ThrowHr(mfSample!.AddBuffer(mfBuffer), "IMFSample.AddBuffer");
                    ThrowHr(mfSample.SetSampleTime(startHns), "IMFSample.SetSampleTime");
                    ThrowHr(mfSample.SetSampleDuration(durationHns), "IMFSample.SetSampleDuration");
                    ThrowHr(sinkWriter.WriteSample(streamIndex, mfSample), "IMFSinkWriter.WriteSample");
                }
                finally
                {
                    WasapiComInterop.SafeReleaseComObject(mfBuffer);
                    WasapiComInterop.SafeReleaseComObject(mfSample);
                }

                offset += chunkSamples;
            }

            ThrowHr(sinkWriter.Finalize(), "IMFSinkWriter.Finalize");
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(inputType);
            WasapiComInterop.SafeReleaseComObject(outputType);
            // Release IMFSinkWriter before returning so OS file handle and MP4 moov atom are fully closed.
            WasapiComInterop.SafeReleaseComObject(sinkWriter);
            WasapiComInterop.SafeReleaseComObject(writerAttrs);
        }
    }

    #endregion

    #region Decoding (.m4a via Media Foundation IMFSourceReader & .wav)

    /// <summary>
    /// Decodes an archived <c>.m4a</c> or <c>.wav</c> file on disk to 16 kHz mono Float32 PCM.
    /// Shared by ASR retry, waveform extraction, and <see cref="AudioPlaybackController"/>.
    /// </summary>
    public static float[] DecodeAudioFileTo16kMono(
        string fullPath,
        IDspEngine? dspEngine = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Audio file not found: '{fullPath}'.", fullPath);
        }

        string ext = Path.GetExtension(fullPath);
        if (string.Equals(ext, ".wav", StringComparison.OrdinalIgnoreCase))
        {
            return DecodeWavFileTo16kMono(fullPath, dspEngine);
        }

        return DecodeViaMediaFoundationTo16kMono(fullPath, dspEngine, cancellationToken);
    }

    private static unsafe float[] DecodeViaMediaFoundationTo16kMono(
        string fullPath,
        IDspEngine? dspEngine,
        CancellationToken cancellationToken)
    {
        using ComApartmentScope comScope = new();
        using MediaFoundationScope mfScope = new();

        IMFSourceReader? reader = null;
        IMFMediaType? partialType = null;
        IMFMediaType? actualType = null;

        try
        {
            ThrowHr(
                MediaFoundationInterop.MFCreateSourceReaderFromURL(fullPath, null, out reader),
                "MFCreateSourceReaderFromURL");

            ThrowHr(reader!.SetStreamSelection(MediaFoundationInterop.MF_SOURCE_READER_ALL_STREAMS, false), "DeselectAllStreams");
            ThrowHr(reader.SetStreamSelection(MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM, true), "SelectFirstAudioStream");

            // Request uncompressed IEEE Float32 first (preferring 16 kHz mono if the MFT chain resamples);
            // gracefully fall back to native-rate Float32 or PCM16 if the decoder MFT only outputs native rate.
            ConfigureSourceReaderAudioOutput(reader, out partialType);

            ThrowHr(
                reader.GetCurrentMediaType(MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM, out actualType),
                "GetCurrentMediaType");
            ReadAudioMediaTypeParams(actualType!, out int sampleRate, out int channels, out int bitsPerSample, out bool isFloat);

            List<float> interleaved = new(CanonicalSampleRate * 4);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                IMFSample? sample = null;
                try
                {
                    ThrowHr(
                        reader.ReadSample(
                            MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM,
                            0u,
                            out _,
                            out uint streamFlags,
                            out _,
                            out sample),
                        "IMFSourceReader.ReadSample");

                    if ((streamFlags & MediaFoundationInterop.MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0)
                    {
                        WasapiComInterop.SafeReleaseComObject(actualType);
                        actualType = null;
                        ThrowHr(
                            reader.GetCurrentMediaType(MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM, out actualType),
                            "GetCurrentMediaType(changed)");
                        ReadAudioMediaTypeParams(actualType!, out sampleRate, out channels, out bitsPerSample, out isFloat);
                    }

                    if (sample is not null)
                    {
                        IMFMediaBuffer? buffer = null;
                        try
                        {
                            ThrowHr(sample.ConvertToContiguousBuffer(out buffer), "ConvertToContiguousBuffer");
                            ThrowHr(buffer!.Lock(out nint dataPtr, out _, out uint currentLen), "IMFMediaBuffer.Lock");
                            try
                            {
                                AppendDecodedBytes(dataPtr, (int)currentLen, bitsPerSample, isFloat, interleaved);
                            }
                            finally
                            {
                                buffer!.Unlock();
                            }
                        }
                        finally
                        {
                            WasapiComInterop.SafeReleaseComObject(buffer);
                        }
                    }

                    if ((streamFlags & MediaFoundationInterop.MF_SOURCE_READERF_ENDOFSTREAM) != 0)
                    {
                        break;
                    }
                }
                finally
                {
                    WasapiComInterop.SafeReleaseComObject(sample);
                }
            }

            if (interleaved.Count == 0 || sampleRate <= 0 || channels <= 0)
            {
                return [];
            }

            float[] rawInterleaved = interleaved.ToArray();
            int inputFrames = rawInterleaved.Length / channels;
            if (inputFrames == 0)
            {
                return [];
            }

            if (sampleRate == CanonicalSampleRate && channels == 1)
            {
                return rawInterleaved;
            }

            return DownmixAndResampleTo16kMono(rawInterleaved, inputFrames, sampleRate, channels, dspEngine);
        }
        finally
        {
            WasapiComInterop.SafeReleaseComObject(actualType);
            WasapiComInterop.SafeReleaseComObject(partialType);
            WasapiComInterop.SafeReleaseComObject(reader);
        }
    }

    private static void ConfigureSourceReaderAudioOutput(IMFSourceReader reader, out IMFMediaType? acceptedType)
    {
        acceptedType = null;

        // Attempt 1: 16 kHz mono IEEE Float32 directly.
        if (TrySetReaderType(reader, MediaFoundationInterop.MFAudioFormat_Float, CanonicalSampleRate, 1, 32, out acceptedType))
        {
            return;
        }

        // Attempt 2: Native sample rate / channel count IEEE Float32.
        if (TrySetReaderType(reader, MediaFoundationInterop.MFAudioFormat_Float, null, null, null, out acceptedType))
        {
            return;
        }

        // Attempt 3: Native sample rate / channel count 16-bit PCM.
        if (TrySetReaderType(reader, MediaFoundationInterop.MFAudioFormat_PCM, null, null, 16, out acceptedType))
        {
            return;
        }

        throw new InvalidOperationException("Media Foundation IMFSourceReader could not negotiate an uncompressed audio output format.");
    }

    private static bool TrySetReaderType(
        IMFSourceReader reader,
        Guid subType,
        int? sampleRate,
        int? channels,
        int? bitsPerSample,
        out IMFMediaType? createdType)
    {
        createdType = null;
        if (MediaFoundationInterop.MFCreateMediaType(out IMFMediaType? mediaType) < 0 || mediaType is null)
        {
            return false;
        }

        if (mediaType.SetGUID(MediaFoundationInterop.MF_MT_MAJOR_TYPE, MediaFoundationInterop.MFMediaType_Audio) < 0
            || mediaType.SetGUID(MediaFoundationInterop.MF_MT_SUBTYPE, subType) < 0)
        {
            WasapiComInterop.SafeReleaseComObject(mediaType);
            return false;
        }

        if (sampleRate.HasValue)
        {
            mediaType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_SAMPLES_PER_SECOND, (uint)sampleRate.Value);
        }

        if (channels.HasValue)
        {
            mediaType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_NUM_CHANNELS, (uint)channels.Value);
        }

        if (bitsPerSample.HasValue)
        {
            mediaType.SetUINT32(MediaFoundationInterop.MF_MT_AUDIO_BITS_PER_SAMPLE, (uint)bitsPerSample.Value);
        }

        int hr = reader.SetCurrentMediaType(
            MediaFoundationInterop.MF_SOURCE_READER_FIRST_AUDIO_STREAM,
            nint.Zero,
            mediaType);
        if (hr >= 0)
        {
            createdType = mediaType;
            return true;
        }

        WasapiComInterop.SafeReleaseComObject(mediaType);
        return false;
    }

    private static void ReadAudioMediaTypeParams(
        IMFMediaType mediaType,
        out int sampleRate,
        out int channels,
        out int bitsPerSample,
        out bool isFloat)
    {
        mediaType.GetUINT32(MediaFoundationInterop.MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint sr);
        mediaType.GetUINT32(MediaFoundationInterop.MF_MT_AUDIO_NUM_CHANNELS, out uint ch);
        mediaType.GetUINT32(MediaFoundationInterop.MF_MT_AUDIO_BITS_PER_SAMPLE, out uint bps);
        mediaType.GetGUID(MediaFoundationInterop.MF_MT_SUBTYPE, out Guid subtype);

        sampleRate = sr > 0 ? (int)sr : CanonicalSampleRate;
        channels = ch > 0 ? (int)ch : 1;
        isFloat = subtype == MediaFoundationInterop.MFAudioFormat_Float;
        bitsPerSample = bps > 0 ? (int)bps : (isFloat ? 32 : 16);
    }

    private static unsafe void AppendDecodedBytes(
        nint dataPtr,
        int byteCount,
        int bitsPerSample,
        bool isFloat,
        List<float> destination)
    {
        if (dataPtr == nint.Zero || byteCount <= 0)
        {
            return;
        }

        if (isFloat && bitsPerSample == 32)
        {
            int count = byteCount / sizeof(float);
            ReadOnlySpan<float> src = new((void*)dataPtr, count);
            for (int i = 0; i < count; i++)
            {
                destination.Add(src[i]);
            }
        }
        else if (bitsPerSample == 16)
        {
            int count = byteCount / sizeof(short);
            ReadOnlySpan<short> src = new((void*)dataPtr, count);
            const float inv = 1.0f / 32768.0f;
            for (int i = 0; i < count; i++)
            {
                destination.Add(src[i] * inv);
            }
        }
        else if (bitsPerSample == 24)
        {
            int count = byteCount / 3;
            ReadOnlySpan<byte> raw = new((void*)dataPtr, count * 3);
            const float inv = 1.0f / 8388608.0f;
            for (int i = 0; i < count; i++)
            {
                int v = raw[i * 3] | (raw[i * 3 + 1] << 8) | ((sbyte)raw[i * 3 + 2] << 16);
                destination.Add(v * inv);
            }
        }
        else if (bitsPerSample == 32)
        {
            int count = byteCount / sizeof(int);
            ReadOnlySpan<int> src = new((void*)dataPtr, count);
            const float inv = 1.0f / 2147483648.0f;
            for (int i = 0; i < count; i++)
            {
                destination.Add(src[i] * inv);
            }
        }
    }

    private static unsafe float[] DecodeWavFileTo16kMono(string fullPath, IDspEngine? dspEngine)
    {
        byte[] bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length < 44
            || bytes[0] != (byte)'R' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F' || bytes[3] != (byte)'F'
            || bytes[8] != (byte)'W' || bytes[9] != (byte)'A' || bytes[10] != (byte)'V' || bytes[11] != (byte)'E')
        {
            throw new InvalidDataException($"Invalid RIFF/WAVE file: '{fullPath}'.");
        }

        ushort audioFormat = 0;
        int channels = 0;
        int sampleRate = 0;
        int bitsPerSample = 0;
        int dataOffset = -1;
        int dataLength = 0;
        bool isFloat = false;

        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            int payloadOffset = pos + 8;
            int available = Math.Max(0, bytes.Length - payloadOffset);
            int clampedSize = (int)Math.Min((long)chunkSize, available);

            if (bytes[pos] == (byte)'f' && bytes[pos + 1] == (byte)'m' && bytes[pos + 2] == (byte)'t' && bytes[pos + 3] == (byte)' '
                && clampedSize >= 16)
            {
                ReadOnlySpan<byte> fmt = bytes.AsSpan(payloadOffset, clampedSize);
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(fmt[0..2]);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..4]);
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..8]);
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..16]);

                isFloat = audioFormat == Win32Native.WAVE_FORMAT_IEEE_FLOAT;
                if (audioFormat == Win32Native.WAVE_FORMAT_EXTENSIBLE && clampedSize >= 40)
                {
                    Guid subFormat = new(fmt[24..40]);
                    isFloat = subFormat == Win32Native.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
                }
            }
            else if (bytes[pos] == (byte)'d' && bytes[pos + 1] == (byte)'a' && bytes[pos + 2] == (byte)'t' && bytes[pos + 3] == (byte)'a')
            {
                dataOffset = payloadOffset;
                dataLength = clampedSize;
                break;
            }

            long advance = 8L + chunkSize + (chunkSize & 1u);
            if (advance <= 0 || pos + advance > bytes.Length)
            {
                break;
            }

            pos += (int)advance;
        }

        if (dataOffset < 0 || dataLength <= 0 || channels <= 0 || sampleRate <= 0 || bitsPerSample <= 0)
        {
            return [];
        }

        List<float> interleaved = new(dataLength / Math.Max(1, bitsPerSample / 8));
        fixed (byte* ptr = &bytes[dataOffset])
        {
            AppendDecodedBytes((nint)ptr, dataLength, bitsPerSample, isFloat, interleaved);
        }

        int inputFrames = interleaved.Count / channels;
        if (inputFrames == 0)
        {
            return [];
        }

        float[] raw = interleaved.ToArray();
        if (sampleRate == CanonicalSampleRate && channels == 1)
        {
            return raw;
        }

        return DownmixAndResampleTo16kMono(raw, inputFrames, sampleRate, channels, dspEngine);
    }

    #endregion

    #region Resampling & Filesystem Helpers

    private static float[] DownmixAndResampleTo16kMono(
        float[] interleaved,
        int inputFrames,
        int sourceSampleRate,
        int sourceChannels,
        IDspEngine? dspEngine)
    {
        if (dspEngine is not null)
        {
            return dspEngine.ResampleTo16kMono(interleaved, inputFrames, sourceSampleRate, sourceChannels);
        }

        float[] mono;
        if (sourceChannels == 1)
        {
            mono = interleaved;
        }
        else
        {
            mono = new float[inputFrames];
            float inv = 1.0f / sourceChannels;
            for (int i = 0; i < inputFrames; i++)
            {
                float sum = 0f;
                int baseIdx = i * sourceChannels;
                for (int c = 0; c < sourceChannels; c++)
                {
                    sum += interleaved[baseIdx + c];
                }

                mono[i] = sum * inv;
            }
        }

        return sourceSampleRate == CanonicalSampleRate
            ? mono
            : ResampleMonoBlackmanSinc(mono, sourceSampleRate, CanonicalSampleRate);
    }

    /// <summary>
    /// Anti-aliased Blackman-windowed sinc resampler from arbitrary mono rate to target rate,
    /// returning signed 16-bit PCM samples for Media Foundation AAC encoding.
    /// </summary>
    private static short[] ResampleMonoFloatToPcm16(
        ReadOnlySpan<float> samples,
        int srcRate,
        int dstRate)
    {
        float[] resampled = srcRate == dstRate
            ? samples.ToArray()
            : ResampleMonoBlackmanSinc(samples, srcRate, dstRate);

        short[] pcm = new short[resampled.Length];
        for (int i = 0; i < resampled.Length; i++)
        {
            float clamped = Math.Clamp(resampled[i], -1.0f, 1.0f);
            pcm[i] = (short)MathF.Round(clamped * 32767.0f, MidpointRounding.AwayFromZero);
        }

        return pcm;
    }

    private static float[] ResampleMonoBlackmanSinc(
        ReadOnlySpan<float> mono,
        int srcRate,
        int dstRate)
    {
        if (mono.IsEmpty || srcRate <= 0 || dstRate <= 0)
        {
            return [];
        }

        if (srcRate == dstRate)
        {
            return mono.ToArray();
        }

        int outFrames = (int)(((long)mono.Length * dstRate) / srcRate);
        if (outFrames <= 0)
        {
            return [];
        }

        float[] output = new float[outFrames];
        double ratio = (double)srcRate / dstRate;
        double fc = Math.Min(1.0, (double)dstRate / srcRate) * 0.90;
        int halfTaps = Math.Clamp((int)Math.Ceiling(8.0 / fc), 8, 32);
        double invHalfTaps = 1.0 / halfTaps;
        int maxIdx = mono.Length - 1;

        for (int i = 0; i < outFrames; i++)
        {
            double srcPos = i * ratio;
            int center = (int)Math.Floor(srcPos);
            int kBegin = Math.Max(0, center - halfTaps + 1);
            int kEnd = Math.Min(maxIdx, center + halfTaps);

            double acc = 0.0;
            double wSum = 0.0;
            for (int k = kBegin; k <= kEnd; k++)
            {
                double d = srcPos - k;
                double u = d * invHalfTaps;
                if (Math.Abs(u) >= 1.0)
                {
                    continue;
                }

                double angle = Math.PI * (u + 1.0);
                double win = 0.42 - 0.50 * Math.Cos(angle) + 0.08 * Math.Cos(2.0 * angle);
                double x = Math.PI * fc * d;
                double sinc = Math.Abs(x) < 1e-12 ? 1.0 : Math.Sin(x) / x;
                double w = win * fc * sinc;
                acc += mono[k] * w;
                wSum += w;
            }

            output[i] = Math.Abs(wSum) > 1e-12 ? (float)(acc / wSum) : 0f;
        }

        return output;
    }

    private List<ArchivedAudioFileInfo> EnumerateArchivedFilesLocked()
    {
        List<ArchivedAudioFileInfo> list = [];
        DirectoryInfo dir = new(ArchiveDirectory);
        if (!dir.Exists)
        {
            return list;
        }

        foreach (FileInfo file in dir.EnumerateFiles())
        {
            if (file.Name.StartsWith('.') || (file.Attributes & FileAttributes.Hidden) != 0)
            {
                continue;
            }

            try
            {
                list.Add(new ArchivedAudioFileInfo(
                    Filename: file.Name,
                    SizeBytes: file.Length,
                    LastModifiedUtc: new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero)));
            }
            catch (IOException)
            {
                // File may have been deleted concurrently.
            }
        }

        return list;
    }

    private static bool TryDeleteFile(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static void ThrowHr(int hr, string operation)
    {
        if (hr < 0)
        {
            Exception? ex = Marshal.GetExceptionForHR(hr);
            throw new InvalidOperationException(
                $"Media Foundation call '{operation}' failed with HRESULT 0x{hr:X8}.",
                ex);
        }
    }

    #endregion

    #region Media Foundation RAII & COM Interop

    private readonly struct MediaFoundationScope : IDisposable
    {
        private readonly bool _started;

        public MediaFoundationScope()
        {
            int hr = MediaFoundationInterop.MFStartup(
                MediaFoundationInterop.MF_VERSION,
                MediaFoundationInterop.MFSTARTUP_NOSOCKET);
            ThrowHr(hr, "MFStartup");
            _started = true;
        }

        public void Dispose()
        {
            if (_started)
            {
                MediaFoundationInterop.MFShutdown();
            }
        }
    }

    private static class MediaFoundationInterop
    {
        public const uint MF_VERSION = 0x00020070u;
        public const uint MFSTARTUP_NOSOCKET = 0x1u;

        public const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFEu;
        public const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFDu;

        public const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002u;
        public const uint MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED = 0x00000020u;

        public static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
        public static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");
        public static readonly Guid MFAudioFormat_Float = new("00000003-0000-0010-8000-00AA00389B71");
        public static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");

        public static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
        public static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
        public static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        public static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        public static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
        public static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
        public static readonly Guid MF_MT_AAC_PAYLOAD_TYPE = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
        public static readonly Guid MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION = new("7632f0e6-9538-4d61-acda-ea29c8c14456");

        public static readonly Guid MF_TRANSCODE_CONTAINERTYPE = new("150ff23f-4abc-478b-ac4f-e1916fba1cca");
        public static readonly Guid MFTranscodeContainerType_MPEG4 = new("dc6cd05d-b9d0-40ef-bd35-fa622c1ab28a");

        [DllImport("mfplat.dll", ExactSpelling = true)]
        public static extern int MFStartup(uint version, uint dwFlags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        public static extern int MFShutdown();

        [DllImport("mfplat.dll", ExactSpelling = true)]
        public static extern int MFCreateAttributes(out IMFAttributes? ppMFAttributes, uint cInitialSize);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        public static extern int MFCreateMediaType(out IMFMediaType? ppMFType);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        public static extern int MFCreateSample(out IMFSample? ppIMFSample);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        public static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer? ppBuffer);

        [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int MFCreateSinkWriterFromURL(
            [MarshalAs(UnmanagedType.LPWStr)] string pwszOutputURL,
            nint pByteStream,
            IMFAttributes? pAttributes,
            out IMFSinkWriter? ppSinkWriter);

        [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int MFCreateSourceReaderFromURL(
            [MarshalAs(UnmanagedType.LPWStr)] string pwszURL,
            IMFAttributes? pAttributes,
            out IMFSourceReader? ppSourceReader);
    }

    [ComImport]
    [Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, nint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, nint pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport]
    [Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType
    {
        // Inherited IMFAttributes slots (exact vtable order)
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, nint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, nint pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);

        // IMFMediaType methods
        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out nint ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, nint pvRepresentation);
    }

    [ComImport]
    [Guid("045FA593-8799-42b8-BC8D-8968C6453507")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out nint ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport]
    [Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        // Inherited IMFAttributes slots (exact vtable order)
        [PreserveSig] int GetItem(in Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(in Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(in Guid guidKey, nint value, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int matchType, [MarshalAs(UnmanagedType.Bool)] out bool pbResult);
        [PreserveSig] int GetUINT32(in Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(in Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(in Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(in Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(in Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(in Guid guidKey, nint pwszValue, uint cchBufSize, nint pcchLength);
        [PreserveSig] int GetAllocatedString(in Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(in Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(in Guid guidKey, nint pBuf, uint cbBufSize, nint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(in Guid guidKey, in Guid riid, out nint ppv);
        [PreserveSig] int SetItem(in Guid guidKey, nint value);
        [PreserveSig] int DeleteItem(in Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(in Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(in Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(in Guid guidKey, in Guid guidValue);
        [PreserveSig] int SetString(in Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(in Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(in Guid guidKey, nint pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);

        // IMFSample methods
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer? ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport]
    [Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, IMFAttributes? pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(uint dwStreamIndex, nint pvContext);
        [PreserveSig] int NotifyEndOfSegment(uint dwStreamIndex);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int Finalize();
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, in Guid guidService, in Guid riid, out nint ppvObject);
        [PreserveSig] int GetStatistics(uint dwStreamIndex, nint pStats);
    }

    [ComImport]
    [Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, [MarshalAs(UnmanagedType.Bool)] bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType? ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, nint pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(in Guid guidTimeFormat, in PROPVARIANT varPosition);
        [PreserveSig] int ReadSample(
            uint dwStreamIndex,
            uint dwControlFlags,
            out uint pdwActualStreamIndex,
            out uint pdwStreamFlags,
            out long pllTimestamp,
            out IMFSample? ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, in Guid guidService, in Guid riid, out nint ppvObject);
        [PreserveSig] int GetPresentationAttribute(uint dwStreamIndex, in Guid guidAttribute, out PROPVARIANT pvarAttribute);
    }

    #endregion
}
