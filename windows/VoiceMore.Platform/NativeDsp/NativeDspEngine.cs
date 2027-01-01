using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VoiceMore.Core.Models;

namespace VoiceMore.Platform.NativeDsp;

/// <summary>
/// Runtime function-pointer vtable matching <c>vm_aec3_vtable_t</c> in <c>voicemore_dsp.h</c>
/// for dynamically loaded optional Stage-1 WebRTC AEC3 (<c>voicemore_aec3.dll</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VmAec3Vtable
{
    public nint Create;
    public nint Destroy;
    public nint Reset;
    public nint ProcessFrame;
}

/// <summary>
/// Direct P/Invoke declarations matching every exported C ABI function in
/// <c>shared/dsp/include/voicemore_dsp.h</c> verbatim.
/// </summary>
internal static unsafe partial class NativeDspInterop
{
    public const string DllName = "voicemore_dsp";

    public const uint ExpectedAbiVersion = 1u;
    public const int SampleRate = 16_000;
    public const int VadFrameSize = 512;
    public const int DtlnBlockLen = 512;
    public const int DtlnHopSize = 128;
    public const int Aec3FrameSize = 160;

    public const int StatusOk = 0;
    public const int StatusMoreData = 1;
    public const int ErrInvalidArg = -1;
    public const int ErrBufferTooSmall = -2;
    public const int ErrInternal = -3;

    [LibraryImport(DllName, EntryPoint = "vm_dsp_abi_version")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial uint vm_dsp_abi_version();

    #region Silero VAD

    [LibraryImport(DllName, EntryPoint = "vm_silero_vad_create_from_file", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint vm_silero_vad_create_from_file(string utf8_path);

    [LibraryImport(DllName, EntryPoint = "vm_silero_vad_create_from_memory")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint vm_silero_vad_create_from_memory(byte* data, nuint byte_len);

    [LibraryImport(DllName, EntryPoint = "vm_silero_vad_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_silero_vad_destroy(nint engine);

    [LibraryImport(DllName, EntryPoint = "vm_silero_vad_state_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint vm_silero_vad_state_create();

    [LibraryImport(DllName, EntryPoint = "vm_silero_vad_state_reset")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_silero_vad_state_reset(nint state);

    [LibraryImport(DllName, EntryPoint = "vm_silero_vad_state_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_silero_vad_state_destroy(nint state);

    [LibraryImport(DllName, EntryPoint = "vm_silero_vad_feed")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_silero_vad_feed(
        nint engine,
        nint state,
        float* frame_512,
        nuint frame_len,
        float* out_prob);

    #endregion

    #region DTLN-AEC 128

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_create_from_file", StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint vm_dtln128_create_from_file(string utf8_path);

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_create_from_memory")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint vm_dtln128_create_from_memory(byte* data, nuint byte_len);

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_dtln128_destroy(nint engine);

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_state_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint vm_dtln128_state_create();

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_state_reset")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_dtln128_state_reset(nint state);

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_state_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_dtln128_state_destroy(nint state);

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_process_hop")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_dtln128_process_hop(
        nint engine,
        nint state,
        float* near_128,
        float* ref_128,
        float* out_128);

    [LibraryImport(DllName, EntryPoint = "vm_dtln128_process_offline")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_dtln128_process_offline(
        nint engine,
        float* near_samples,
        float* ref_samples,
        nuint sample_count,
        float* out_samples);

    #endregion

    #region Hybrid AEC Processor

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint vm_hybrid_aec_create(nint dtln_engine, VmAec3Vtable* aec3_vtable);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_hybrid_aec_destroy(nint proc);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_reset")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_hybrid_aec_reset(nint proc);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_push_reference")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_hybrid_aec_push_reference(
        nint proc,
        float* samples,
        nuint sample_count,
        ulong start_host_ns);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_push_mic_and_process")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_hybrid_aec_push_mic_and_process(
        nint proc,
        float* samples,
        nuint sample_count,
        ulong start_host_ns,
        float* out_samples,
        nuint out_capacity,
        nuint* out_written);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_flush")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_hybrid_aec_flush(
        nint proc,
        float* out_samples,
        nuint out_capacity,
        nuint* out_written);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_pending_output_count")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nuint vm_hybrid_aec_pending_output_count(nint proc);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_drain_output")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_hybrid_aec_drain_output(
        nint proc,
        float* out_samples,
        nuint out_capacity,
        nuint* out_written);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_process_offline")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_hybrid_aec_process_offline(
        nint proc,
        float* mic_samples,
        float* ref_samples,
        nuint sample_count,
        float* out_samples);

    [LibraryImport(DllName, EntryPoint = "vm_hybrid_aec_has_seen_audible_ref")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_hybrid_aec_has_seen_audible_ref(nint proc);

    #endregion

    #region Audio Processing Utilities

    [LibraryImport(DllName, EntryPoint = "vm_audio_trim_silence_bounds")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_audio_trim_silence_bounds(
        float* samples,
        nuint sample_count,
        int sample_rate,
        float threshold,
        int window_ms,
        int pad_ms,
        nuint* out_start,
        nuint* out_length);

    [LibraryImport(DllName, EntryPoint = "vm_audio_trim_silence")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_audio_trim_silence(
        float* samples,
        nuint sample_count,
        int sample_rate,
        float threshold,
        int window_ms,
        int pad_ms,
        float* out_samples,
        nuint out_capacity,
        nuint* out_written);

    [LibraryImport(DllName, EntryPoint = "vm_audio_apply_whisper_gain")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void vm_audio_apply_whisper_gain(
        float* samples,
        nuint sample_count,
        float gain);

    [LibraryImport(DllName, EntryPoint = "vm_audio_normalize_for_asr")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_audio_normalize_for_asr(
        float* samples,
        nuint sample_count,
        float min_peak,
        float target_peak,
        float max_gain,
        float* out_samples);

    [LibraryImport(DllName, EntryPoint = "vm_audio_compute_normalized_level")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial float vm_audio_compute_normalized_level(
        float* samples,
        nuint sample_count);

    [LibraryImport(DllName, EntryPoint = "vm_audio_wav_pcm16_byte_size")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nuint vm_audio_wav_pcm16_byte_size(nuint sample_count);

    [LibraryImport(DllName, EntryPoint = "vm_audio_encode_wav_pcm16")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_audio_encode_wav_pcm16(
        float* samples,
        nuint sample_count,
        int sample_rate,
        byte* out_wav,
        nuint out_capacity,
        nuint* out_written);

    [LibraryImport(DllName, EntryPoint = "vm_audio_resample_output_capacity")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nuint vm_audio_resample_output_capacity(
        nuint input_frames,
        int src_sample_rate,
        int dst_sample_rate);

    [LibraryImport(DllName, EntryPoint = "vm_audio_resample_to_16k_mono")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_audio_resample_to_16k_mono(
        float* interleaved_samples,
        nuint input_frames,
        int src_sample_rate,
        int src_channels,
        float* out_samples,
        nuint out_capacity,
        nuint* out_written);

    #endregion

    #region Sound Feedback Synthesis

    [LibraryImport(DllName, EntryPoint = "vm_sound_feedback_generate_wav")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int vm_sound_feedback_generate_wav(
        int sound_event,
        byte* out_wav,
        nuint out_capacity,
        nuint* out_written);

    #endregion
}

#region SafeHandle Wrappers

/// <summary>SafeHandle owning a native <c>vm_silero_vad_engine_t*</c>.</summary>
public sealed class SileroVadEngineHandle : SafeHandle
{
    public SileroVadEngineHandle()
        : base(nint.Zero, ownsHandle: true)
    {
    }

    internal SileroVadEngineHandle(nint handle)
        : base(nint.Zero, ownsHandle: true)
    {
        SetHandle(handle);
    }

    public override bool IsInvalid => handle == nint.Zero;

    protected override bool ReleaseHandle()
    {
        NativeDspInterop.vm_silero_vad_destroy(handle);
        return true;
    }
}

/// <summary>
/// SafeHandle owning a native <c>vm_silero_vad_state_t*</c> while retaining an add-ref on its
/// parent <see cref="SileroVadEngineHandle"/> so the engine always outlives every active session.
/// </summary>
public sealed class SileroVadStateHandle : SafeHandle
{
    private SileroVadEngineHandle? _borrowedEngine;

    public SileroVadStateHandle()
        : base(nint.Zero, ownsHandle: true)
    {
    }

    internal SileroVadStateHandle(nint handle, SileroVadEngineHandle? borrowedEngine = null)
        : base(nint.Zero, ownsHandle: true)
    {
        SetHandle(handle);
        _borrowedEngine = borrowedEngine;
    }

    public override bool IsInvalid => handle == nint.Zero;

    internal nint BorrowedEngineDangerousHandle => _borrowedEngine?.DangerousGetHandle() ?? nint.Zero;

    protected override bool ReleaseHandle()
    {
        NativeDspInterop.vm_silero_vad_state_destroy(handle);
        SileroVadEngineHandle? borrowed = Interlocked.Exchange(ref _borrowedEngine, null);
        borrowed?.DangerousRelease();
        return true;
    }
}

/// <summary>SafeHandle owning a native <c>vm_dtln128_engine_t*</c>.</summary>
public sealed class Dtln128EngineHandle : SafeHandle
{
    public Dtln128EngineHandle()
        : base(nint.Zero, ownsHandle: true)
    {
    }

    internal Dtln128EngineHandle(nint handle)
        : base(nint.Zero, ownsHandle: true)
    {
        SetHandle(handle);
    }

    public override bool IsInvalid => handle == nint.Zero;

    protected override bool ReleaseHandle()
    {
        NativeDspInterop.vm_dtln128_destroy(handle);
        return true;
    }
}

/// <summary>
/// SafeHandle owning a native <c>vm_dtln128_state_t*</c> with an optional borrowed reference
/// to its parent <see cref="Dtln128EngineHandle"/>.
/// </summary>
public sealed class Dtln128StateHandle : SafeHandle
{
    private Dtln128EngineHandle? _borrowedEngine;

    public Dtln128StateHandle()
        : base(nint.Zero, ownsHandle: true)
    {
    }

    internal Dtln128StateHandle(nint handle, Dtln128EngineHandle? borrowedEngine = null)
        : base(nint.Zero, ownsHandle: true)
    {
        SetHandle(handle);
        _borrowedEngine = borrowedEngine;
    }

    public override bool IsInvalid => handle == nint.Zero;

    internal nint BorrowedEngineDangerousHandle => _borrowedEngine?.DangerousGetHandle() ?? nint.Zero;

    protected override bool ReleaseHandle()
    {
        NativeDspInterop.vm_dtln128_state_destroy(handle);
        Dtln128EngineHandle? borrowed = Interlocked.Exchange(ref _borrowedEngine, null);
        borrowed?.DangerousRelease();
        return true;
    }
}

/// <summary>SafeHandle owning a dynamically loaded <c>voicemore_aec3.dll</c> native library handle.</summary>
internal sealed class Aec3LibraryHandle : SafeHandle
{
    public Aec3LibraryHandle(nint handle)
        : base(nint.Zero, ownsHandle: true)
    {
        SetHandle(handle);
    }

    public override bool IsInvalid => handle == nint.Zero;

    protected override bool ReleaseHandle()
    {
        NativeLibrary.Free(handle);
        return true;
    }
}

/// <summary>
/// SafeHandle owning a native <c>vm_hybrid_aec_t*</c>. Guarantees the borrowed DTLN-128 engine
/// and optional <c>voicemore_aec3.dll</c> library remain alive until after <c>vm_hybrid_aec_destroy</c>.
/// </summary>
public sealed class HybridAecHandle : SafeHandle
{
    private Dtln128EngineHandle? _borrowedDtlnEngine;
    private Aec3LibraryHandle? _borrowedAec3Library;

    public HybridAecHandle()
        : base(nint.Zero, ownsHandle: true)
    {
    }

    internal HybridAecHandle(
        nint handle,
        Dtln128EngineHandle? borrowedDtlnEngine,
        Aec3LibraryHandle? borrowedAec3Library)
        : base(nint.Zero, ownsHandle: true)
    {
        SetHandle(handle);
        _borrowedDtlnEngine = borrowedDtlnEngine;
        _borrowedAec3Library = borrowedAec3Library;
    }

    public override bool IsInvalid => handle == nint.Zero;

    protected override bool ReleaseHandle()
    {
        NativeDspInterop.vm_hybrid_aec_destroy(handle);

        Dtln128EngineHandle? dtln = Interlocked.Exchange(ref _borrowedDtlnEngine, null);
        dtln?.DangerousRelease();

        Aec3LibraryHandle? aec3 = Interlocked.Exchange(ref _borrowedAec3Library, null);
        aec3?.DangerousRelease();

        return true;
    }
}

#endregion

/// <summary>
/// Managed wrapper over <c>voicemore_dsp.dll</c> (and optional dynamically loaded <c>voicemore_aec3.dll</c>)
/// implementing <see cref="IDspEngine"/> with SafeHandle lifetime management and thread-safe sessions.
/// </summary>
public sealed unsafe class NativeDspEngine : IDspEngine
{
    public const string SileroVadModelFileName = "silero_vad_16k.safetensors";
    public const string Dtln128ModelFileName = "dtln_aec_128.safetensors";
    public const string Aec3DllFileName = "voicemore_aec3.dll";

    private readonly object _sync = new();
    private SileroVadEngineHandle? _vadEngine;
    private Dtln128EngineHandle? _dtlnEngine;
    private Aec3LibraryHandle? _aec3Library;
    private VmAec3Vtable _aec3Vtable;
    private bool _hasAec3Stage1;
    private bool _disposed;

    /// <summary>
    /// Initializes the native DSP engine, verifies ABI version 1, probes for optional
    /// <c>voicemore_aec3.dll</c>, and optionally auto-loads bundled safetensors weights.
    /// </summary>
    public NativeDspEngine(bool autoLoadModels = true, string? resourcesDirectory = null)
    {
        uint abiVersion = NativeDspInterop.vm_dsp_abi_version();
        if (abiVersion != NativeDspInterop.ExpectedAbiVersion)
        {
            throw new InvalidOperationException(
                $"Unsupported voicemore_dsp.dll ABI version {abiVersion}; expected {NativeDspInterop.ExpectedAbiVersion}.");
        }

        AbiVersion = abiVersion;
        TryLoadAec3Stage1();

        if (autoLoadModels)
        {
            string? vadPath = ResolveResourceFile(SileroVadModelFileName, resourcesDirectory);
            if (vadPath is not null)
            {
                LoadSileroVad(vadPath);
            }

            string? dtlnPath = ResolveResourceFile(Dtln128ModelFileName, resourcesDirectory);
            if (dtlnPath is not null)
            {
                LoadDtln128(dtlnPath);
            }
        }
    }

    public uint AbiVersion { get; }

    public bool IsAec3Stage1Available
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _hasAec3Stage1 && _aec3Library is { IsInvalid: false, IsClosed: false };
            }
        }
    }

    public bool IsVadLoaded
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _vadEngine is { IsInvalid: false, IsClosed: false };
            }
        }
    }

    public bool IsDtlnLoaded
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _dtlnEngine is { IsInvalid: false, IsClosed: false };
            }
        }
    }

    /// <summary>
    /// Resolves a model resource file from <c>AppContext.BaseDirectory\Resources\</c>,
    /// <c>AppContext.BaseDirectory\</c>, or an ancestor repository <c>Resources\</c> folder.
    /// </summary>
    public static string? ResolveResourceFile(string fileName, string? explicitResourcesDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(explicitResourcesDirectory))
        {
            string explicitCandidate = Path.Combine(explicitResourcesDirectory, fileName);
            if (File.Exists(explicitCandidate))
            {
                return Path.GetFullPath(explicitCandidate);
            }
        }

        string baseDir = AppContext.BaseDirectory;
        string appResourcesCandidate = Path.Combine(baseDir, "Resources", fileName);
        if (File.Exists(appResourcesCandidate))
        {
            return Path.GetFullPath(appResourcesCandidate);
        }

        string appRootCandidate = Path.Combine(baseDir, fileName);
        if (File.Exists(appRootCandidate))
        {
            return Path.GetFullPath(appRootCandidate);
        }

        string? fromBaseAncestors = SearchAncestorResources(baseDir, fileName);
        if (fromBaseAncestors is not null)
        {
            return fromBaseAncestors;
        }

        return SearchAncestorResources(Environment.CurrentDirectory, fileName);
    }

    #region Silero VAD

    public void LoadSileroVad(string safetensorsPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(safetensorsPath);

        if (!File.Exists(safetensorsPath))
        {
            throw new FileNotFoundException($"Silero VAD model file not found: '{safetensorsPath}'.", safetensorsPath);
        }

        nint nativePtr = NativeDspInterop.vm_silero_vad_create_from_file(safetensorsPath);
        if (nativePtr == nint.Zero)
        {
            throw new InvalidOperationException($"Failed to load Silero VAD model from '{safetensorsPath}'.");
        }

        ReplaceVadEngine(new SileroVadEngineHandle(nativePtr));
    }

    public void LoadSileroVad(ReadOnlySpan<byte> safetensorsBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (safetensorsBytes.IsEmpty)
        {
            throw new ArgumentException("Silero VAD safetensors payload cannot be empty.", nameof(safetensorsBytes));
        }

        nint nativePtr;
        fixed (byte* ptr = safetensorsBytes)
        {
            nativePtr = NativeDspInterop.vm_silero_vad_create_from_memory(ptr, (nuint)safetensorsBytes.Length);
        }

        if (nativePtr == nint.Zero)
        {
            throw new InvalidOperationException("Failed to load Silero VAD model from memory buffer.");
        }

        ReplaceVadEngine(new SileroVadEngineHandle(nativePtr));
    }

    public IVadSession CreateVadSession()
    {
        SileroVadEngineHandle? engine;
        bool engineRefAdded = false;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            engine = _vadEngine;
            if (engine is null || engine.IsInvalid || engine.IsClosed)
            {
                throw new InvalidOperationException("Silero VAD model is not loaded. Call LoadSileroVad first.");
            }

            engine.DangerousAddRef(ref engineRefAdded);
        }

        nint statePtr = nint.Zero;
        try
        {
            statePtr = NativeDspInterop.vm_silero_vad_state_create();
            if (statePtr == nint.Zero)
            {
                throw new InvalidOperationException("Failed to allocate native Silero VAD state.");
            }

            SileroVadStateHandle stateHandle = new(statePtr, engine);
            engineRefAdded = false; // Ownership of ref-count transferred to SileroVadStateHandle.
            return new NativeVadSession(stateHandle);
        }
        catch
        {
            if (statePtr != nint.Zero)
            {
                NativeDspInterop.vm_silero_vad_state_destroy(statePtr);
            }

            if (engineRefAdded)
            {
                engine.DangerousRelease();
            }

            throw;
        }
    }

    #endregion

    #region DTLN-128 & Hybrid AEC

    public void LoadDtln128(string safetensorsPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(safetensorsPath);

        if (!File.Exists(safetensorsPath))
        {
            throw new FileNotFoundException($"DTLN-128 model file not found: '{safetensorsPath}'.", safetensorsPath);
        }

        nint nativePtr = NativeDspInterop.vm_dtln128_create_from_file(safetensorsPath);
        if (nativePtr == nint.Zero)
        {
            throw new InvalidOperationException($"Failed to load DTLN-128 model from '{safetensorsPath}'.");
        }

        ReplaceDtlnEngine(new Dtln128EngineHandle(nativePtr));
    }

    public void LoadDtln128(ReadOnlySpan<byte> safetensorsBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (safetensorsBytes.IsEmpty)
        {
            throw new ArgumentException("DTLN-128 safetensors payload cannot be empty.", nameof(safetensorsBytes));
        }

        nint nativePtr;
        fixed (byte* ptr = safetensorsBytes)
        {
            nativePtr = NativeDspInterop.vm_dtln128_create_from_memory(ptr, (nuint)safetensorsBytes.Length);
        }

        if (nativePtr == nint.Zero)
        {
            throw new InvalidOperationException("Failed to load DTLN-128 model from memory buffer.");
        }

        ReplaceDtlnEngine(new Dtln128EngineHandle(nativePtr));
    }

    /// <summary>Creates a standalone stateful DTLN-128 session handle for direct hop-by-hop processing.</summary>
    public Dtln128StateHandle CreateDtln128State()
    {
        Dtln128EngineHandle? engine;
        bool engineRefAdded = false;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            engine = _dtlnEngine;
            if (engine is null || engine.IsInvalid || engine.IsClosed)
            {
                throw new InvalidOperationException("DTLN-128 model is not loaded. Call LoadDtln128 first.");
            }

            engine.DangerousAddRef(ref engineRefAdded);
        }

        nint statePtr = nint.Zero;
        try
        {
            statePtr = NativeDspInterop.vm_dtln128_state_create();
            if (statePtr == nint.Zero)
            {
                throw new InvalidOperationException("Failed to allocate native DTLN-128 state.");
            }

            Dtln128StateHandle stateHandle = new(statePtr, engine);
            engineRefAdded = false;
            return stateHandle;
        }
        catch
        {
            if (statePtr != nint.Zero)
            {
                NativeDspInterop.vm_dtln128_state_destroy(statePtr);
            }

            if (engineRefAdded)
            {
                engine.DangerousRelease();
            }

            throw;
        }
    }

    /// <summary>Resets a standalone DTLN-128 state handle.</summary>
    public static void ResetDtln128State(Dtln128StateHandle stateHandle)
    {
        ArgumentNullException.ThrowIfNull(stateHandle);
        if (stateHandle.IsInvalid || stateHandle.IsClosed)
        {
            throw new ObjectDisposedException(nameof(Dtln128StateHandle));
        }

        bool refAdded = false;
        try
        {
            stateHandle.DangerousAddRef(ref refAdded);
            NativeDspInterop.vm_dtln128_state_reset(stateHandle.DangerousGetHandle());
        }
        finally
        {
            if (refAdded)
            {
                stateHandle.DangerousRelease();
            }
        }
    }

    /// <summary>Processes a single 128-sample (8 ms) DTLN-128 hop with zero heap allocations.</summary>
    public static void ProcessDtln128Hop(
        Dtln128StateHandle stateHandle,
        ReadOnlySpan<float> near128,
        ReadOnlySpan<float> ref128,
        Span<float> out128)
    {
        ArgumentNullException.ThrowIfNull(stateHandle);
        if (near128.Length != NativeDspInterop.DtlnHopSize)
        {
            throw new ArgumentException($"Expected exactly {NativeDspInterop.DtlnHopSize} near samples.", nameof(near128));
        }

        if (ref128.Length != NativeDspInterop.DtlnHopSize)
        {
            throw new ArgumentException($"Expected exactly {NativeDspInterop.DtlnHopSize} reference samples.", nameof(ref128));
        }

        if (out128.Length < NativeDspInterop.DtlnHopSize)
        {
            throw new ArgumentException($"Output span must be at least {NativeDspInterop.DtlnHopSize} samples.", nameof(out128));
        }

        bool refAdded = false;
        try
        {
            stateHandle.DangerousAddRef(ref refAdded);
            nint enginePtr = stateHandle.BorrowedEngineDangerousHandle;
            if (enginePtr == nint.Zero)
            {
                throw new InvalidOperationException("DTLN-128 state is not bound to a loaded engine.");
            }

            fixed (float* nearPtr = near128)
            fixed (float* refPtr = ref128)
            fixed (float* outPtr = out128)
            {
                int status = NativeDspInterop.vm_dtln128_process_hop(
                    enginePtr,
                    stateHandle.DangerousGetHandle(),
                    nearPtr,
                    refPtr,
                    outPtr);
                ThrowIfNativeError(status, "vm_dtln128_process_hop");
            }
        }
        finally
        {
            if (refAdded)
            {
                stateHandle.DangerousRelease();
            }
        }
    }

    /// <summary>Processes a complete 16 kHz mono utterance offline through DTLN-128.</summary>
    public float[] ProcessDtln128Offline(ReadOnlySpan<float> nearSamples, ReadOnlySpan<float> refSamples)
    {
        if (nearSamples.Length != refSamples.Length)
        {
            throw new ArgumentException("Near and reference buffers must have identical sample counts.", nameof(refSamples));
        }

        if (nearSamples.IsEmpty)
        {
            return [];
        }

        Dtln128EngineHandle? engine;
        bool refAdded = false;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            engine = _dtlnEngine;
            if (engine is null || engine.IsInvalid || engine.IsClosed)
            {
                throw new InvalidOperationException("DTLN-128 model is not loaded. Call LoadDtln128 first.");
            }

            engine.DangerousAddRef(ref refAdded);
        }

        try
        {
            float[] output = new float[nearSamples.Length];
            fixed (float* nearPtr = nearSamples)
            fixed (float* refPtr = refSamples)
            fixed (float* outPtr = output)
            {
                int status = NativeDspInterop.vm_dtln128_process_offline(
                    engine.DangerousGetHandle(),
                    nearPtr,
                    refPtr,
                    (nuint)nearSamples.Length,
                    outPtr);
                ThrowIfNativeError(status, "vm_dtln128_process_offline");
            }

            return output;
        }
        finally
        {
            if (refAdded)
            {
                engine.DangerousRelease();
            }
        }
    }

    public IHybridAecSession CreateHybridAecSession()
    {
        Dtln128EngineHandle? dtlnEngine = null;
        Aec3LibraryHandle? aec3Lib = null;
        VmAec3Vtable aec3Vtable = default;
        bool hasAec3 = false;
        bool dtlnRefAdded = false;
        bool aec3RefAdded = false;

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_dtlnEngine is { IsInvalid: false, IsClosed: false } loadedDtln)
            {
                loadedDtln.DangerousAddRef(ref dtlnRefAdded);
                dtlnEngine = loadedDtln;
            }

            if (_hasAec3Stage1 && _aec3Library is { IsInvalid: false, IsClosed: false } loadedAec3)
            {
                loadedAec3.DangerousAddRef(ref aec3RefAdded);
                aec3Lib = loadedAec3;
                aec3Vtable = _aec3Vtable;
                hasAec3 = true;
            }
        }

        nint procPtr = nint.Zero;
        try
        {
            nint dtlnPtr = dtlnEngine?.DangerousGetHandle() ?? nint.Zero;
            if (hasAec3)
            {
                procPtr = NativeDspInterop.vm_hybrid_aec_create(dtlnPtr, &aec3Vtable);
            }
            else
            {
                procPtr = NativeDspInterop.vm_hybrid_aec_create(dtlnPtr, null);
            }

            if (procPtr == nint.Zero)
            {
                throw new InvalidOperationException("Failed to create native Hybrid AEC processor.");
            }

            HybridAecHandle handle = new(procPtr, dtlnEngine, aec3Lib);
            dtlnRefAdded = false;
            aec3RefAdded = false;
            return new NativeHybridAecSession(handle);
        }
        catch
        {
            if (procPtr != nint.Zero)
            {
                NativeDspInterop.vm_hybrid_aec_destroy(procPtr);
            }

            if (dtlnRefAdded)
            {
                dtlnEngine!.DangerousRelease();
            }

            if (aec3RefAdded)
            {
                aec3Lib!.DangerousRelease();
            }

            throw;
        }
    }

    #endregion

    #region Audio Processing Utilities

    public float[] TrimSilence(
        ReadOnlySpan<float> samples,
        int sampleRate = 16_000,
        float threshold = 0.008f,
        int windowMs = 20,
        int padMs = 120)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        if (windowMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(windowMs));
        }

        if (samples.IsEmpty)
        {
            return [];
        }

        fixed (float* srcPtr = samples)
        {
            nuint start = 0;
            nuint length = 0;
            int boundsStatus = NativeDspInterop.vm_audio_trim_silence_bounds(
                srcPtr,
                (nuint)samples.Length,
                sampleRate,
                threshold,
                windowMs,
                padMs,
                &start,
                &length);
            ThrowIfNativeError(boundsStatus, "vm_audio_trim_silence_bounds");

            if (length == 0)
            {
                return [];
            }

            float[] result = new float[(int)length];
            fixed (float* dstPtr = result)
            {
                nuint written = 0;
                int trimStatus = NativeDspInterop.vm_audio_trim_silence(
                    srcPtr,
                    (nuint)samples.Length,
                    sampleRate,
                    threshold,
                    windowMs,
                    padMs,
                    dstPtr,
                    length,
                    &written);
                ThrowIfNativeError(trimStatus, "vm_audio_trim_silence");

                return (int)written == result.Length ? result : result[..(int)written];
            }
        }
    }

    public void ApplyWhisperGain(Span<float> samples, float gain = 4.0f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.IsEmpty)
        {
            return;
        }

        fixed (float* ptr = samples)
        {
            NativeDspInterop.vm_audio_apply_whisper_gain(ptr, (nuint)samples.Length, gain);
        }
    }

    public float[] NormalizeForAsr(
        ReadOnlySpan<float> samples,
        float minPeak = 0.015f,
        float targetPeak = 0.50f,
        float maxGain = 4.0f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.IsEmpty)
        {
            return [];
        }

        float[] output = new float[samples.Length];
        fixed (float* srcPtr = samples)
        fixed (float* dstPtr = output)
        {
            int status = NativeDspInterop.vm_audio_normalize_for_asr(
                srcPtr,
                (nuint)samples.Length,
                minPeak,
                targetPeak,
                maxGain,
                dstPtr);
            ThrowIfNativeError(status, "vm_audio_normalize_for_asr");
        }

        return output;
    }

    public float ComputeNormalizedLevel(ReadOnlySpan<float> samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.IsEmpty)
        {
            return 0f;
        }

        fixed (float* ptr = samples)
        {
            return NativeDspInterop.vm_audio_compute_normalized_level(ptr, (nuint)samples.Length);
        }
    }

    public byte[] EncodeWavPcm16(ReadOnlySpan<float> samples, int sampleRate = 16_000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        nuint byteSize = NativeDspInterop.vm_audio_wav_pcm16_byte_size((nuint)samples.Length);
        byte[] wav = new byte[(int)byteSize];

        fixed (float* srcPtr = samples)
        fixed (byte* dstPtr = wav)
        {
            nuint written = 0;
            int status = NativeDspInterop.vm_audio_encode_wav_pcm16(
                samples.IsEmpty ? null : srcPtr,
                (nuint)samples.Length,
                sampleRate,
                dstPtr,
                byteSize,
                &written);
            ThrowIfNativeError(status, "vm_audio_encode_wav_pcm16");

            return (int)written == wav.Length ? wav : wav[..(int)written];
        }
    }

    public float[] ResampleTo16kMono(
        ReadOnlySpan<float> interleavedSamples,
        int inputFrames,
        int sourceSampleRate,
        int sourceChannels)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (inputFrames < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputFrames));
        }

        if (sourceSampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRate));
        }

        if (sourceChannels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        }

        if (inputFrames == 0 || interleavedSamples.IsEmpty)
        {
            return [];
        }

        int requiredSamples = checked(inputFrames * sourceChannels);
        if (interleavedSamples.Length < requiredSamples)
        {
            throw new ArgumentException(
                $"Interleaved buffer has {interleavedSamples.Length} samples, fewer than required {requiredSamples} ({inputFrames} frames x {sourceChannels} channels).",
                nameof(interleavedSamples));
        }

        nuint capacity = NativeDspInterop.vm_audio_resample_output_capacity(
            (nuint)inputFrames,
            sourceSampleRate,
            NativeDspInterop.SampleRate);
        if (capacity == 0)
        {
            return [];
        }

        float[] output = new float[(int)capacity];
        fixed (float* srcPtr = interleavedSamples)
        fixed (float* dstPtr = output)
        {
            nuint written = 0;
            int status = NativeDspInterop.vm_audio_resample_to_16k_mono(
                srcPtr,
                (nuint)inputFrames,
                sourceSampleRate,
                sourceChannels,
                dstPtr,
                capacity,
                &written);
            ThrowIfNativeError(status, "vm_audio_resample_to_16k_mono");

            if (written == 0)
            {
                return [];
            }

            return (int)written == output.Length ? output : output[..(int)written];
        }
    }

    public byte[] GenerateSoundFeedbackWav(SoundFeedbackEvent soundEvent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int nativeEvent = (int)soundEvent;

        nuint requiredBytes = 0;
        int queryStatus = NativeDspInterop.vm_sound_feedback_generate_wav(
            nativeEvent,
            null,
            0,
            &requiredBytes);
        ThrowIfNativeError(queryStatus, "vm_sound_feedback_generate_wav(query)");

        if (requiredBytes == 0)
        {
            return [];
        }

        byte[] wav = new byte[(int)requiredBytes];
        fixed (byte* dstPtr = wav)
        {
            nuint written = 0;
            int status = NativeDspInterop.vm_sound_feedback_generate_wav(
                nativeEvent,
                dstPtr,
                requiredBytes,
                &written);
            ThrowIfNativeError(status, "vm_sound_feedback_generate_wav");

            return (int)written == wav.Length ? wav : wav[..(int)written];
        }
    }

    #endregion

    public void Dispose()
    {
        SileroVadEngineHandle? vad;
        Dtln128EngineHandle? dtln;
        Aec3LibraryHandle? aec3;

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            vad = _vadEngine;
            _vadEngine = null;

            dtln = _dtlnEngine;
            _dtlnEngine = null;

            aec3 = _aec3Library;
            _aec3Library = null;
            _aec3Vtable = default;
            _hasAec3Stage1 = false;
        }

        vad?.Dispose();
        dtln?.Dispose();
        aec3?.Dispose();
    }

    #region Private Helpers

    private void ReplaceVadEngine(SileroVadEngineHandle next)
    {
        SileroVadEngineHandle? previous;
        lock (_sync)
        {
            if (_disposed)
            {
                next.Dispose();
                throw new ObjectDisposedException(nameof(NativeDspEngine));
            }

            previous = _vadEngine;
            _vadEngine = next;
        }

        previous?.Dispose();
    }

    private void ReplaceDtlnEngine(Dtln128EngineHandle next)
    {
        Dtln128EngineHandle? previous;
        lock (_sync)
        {
            if (_disposed)
            {
                next.Dispose();
                throw new ObjectDisposedException(nameof(NativeDspEngine));
            }

            previous = _dtlnEngine;
            _dtlnEngine = next;
        }

        previous?.Dispose();
    }

    private void TryLoadAec3Stage1()
    {
        nint libHandle = nint.Zero;
        string appDirPath = Path.Combine(AppContext.BaseDirectory, Aec3DllFileName);
        if (File.Exists(appDirPath))
        {
            NativeLibrary.TryLoad(appDirPath, out libHandle);
        }

        if (libHandle == nint.Zero)
        {
            NativeLibrary.TryLoad(
                Aec3DllFileName,
                typeof(NativeDspEngine).Assembly,
                DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.SafeDirectories,
                out libHandle);
        }

        if (libHandle == nint.Zero)
        {
            return;
        }

        bool hasCreate = NativeLibrary.TryGetExport(libHandle, "voicemore_aec3_create", out nint createFn);
        bool hasDestroy = NativeLibrary.TryGetExport(libHandle, "voicemore_aec3_destroy", out nint destroyFn);
        bool hasProcess = NativeLibrary.TryGetExport(libHandle, "voicemore_aec3_process_frame", out nint processFn);
        NativeLibrary.TryGetExport(libHandle, "voicemore_aec3_reset", out nint resetFn);

        if (!hasCreate || !hasDestroy || !hasProcess)
        {
            NativeLibrary.Free(libHandle);
            return;
        }

        _aec3Library = new Aec3LibraryHandle(libHandle);
        _aec3Vtable = new VmAec3Vtable
        {
            Create = createFn,
            Destroy = destroyFn,
            Reset = resetFn,
            ProcessFrame = processFn,
        };
        _hasAec3Stage1 = true;
    }

    private static string? SearchAncestorResources(string? startDirectory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(startDirectory))
        {
            return null;
        }

        DirectoryInfo? current = new(startDirectory);
        for (int depth = 0; depth < 8 && current is not null; depth++)
        {
            string candidate = Path.Combine(current.FullName, "Resources", fileName);
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }

            current = current.Parent;
        }

        return null;
    }

    internal static void ThrowIfNativeError(int status, string operation)
    {
        if (status >= NativeDspInterop.StatusOk)
        {
            return;
        }

        throw status switch
        {
            NativeDspInterop.ErrInvalidArg => new ArgumentException($"Native DSP call '{operation}' failed with VM_DSP_ERR_INVALID_ARG."),
            NativeDspInterop.ErrBufferTooSmall => new InvalidOperationException($"Native DSP call '{operation}' failed with VM_DSP_ERR_BUFFER_TOO_SMALL."),
            _ => new InvalidOperationException($"Native DSP call '{operation}' failed with status code {status}."),
        };
    }

    #endregion

    #region Session Implementations

    private sealed class NativeVadSession : IVadSession
    {
        private readonly object _sync = new();
        private readonly SileroVadStateHandle _stateHandle;
        private bool _disposed;

        public NativeVadSession(SileroVadStateHandle stateHandle)
        {
            _stateHandle = stateHandle;
        }

        public float FeedFrame(ReadOnlySpan<float> frame512)
        {
            if (frame512.Length != NativeDspInterop.VadFrameSize)
            {
                throw new ArgumentException(
                    $"Silero VAD requires exactly {NativeDspInterop.VadFrameSize} samples per frame (received {frame512.Length}).",
                    nameof(frame512));
            }

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                bool refAdded = false;
                try
                {
                    _stateHandle.DangerousAddRef(ref refAdded);
                    float prob = 0f;
                    fixed (float* framePtr = frame512)
                    {
                        int status = NativeDspInterop.vm_silero_vad_feed(
                            _stateHandle.BorrowedEngineDangerousHandle,
                            _stateHandle.DangerousGetHandle(),
                            framePtr,
                            (nuint)NativeDspInterop.VadFrameSize,
                            &prob);
                        ThrowIfNativeError(status, "vm_silero_vad_feed");
                    }

                    return prob;
                }
                finally
                {
                    if (refAdded)
                    {
                        _stateHandle.DangerousRelease();
                    }
                }
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                bool refAdded = false;
                try
                {
                    _stateHandle.DangerousAddRef(ref refAdded);
                    NativeDspInterop.vm_silero_vad_state_reset(_stateHandle.DangerousGetHandle());
                }
                finally
                {
                    if (refAdded)
                    {
                        _stateHandle.DangerousRelease();
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _stateHandle.Dispose();
            }
        }
    }

    private sealed class NativeHybridAecSession : IHybridAecSession
    {
        private readonly object _sync = new();
        private readonly HybridAecHandle _handle;
        private bool _disposed;

        public NativeHybridAecSession(HybridAecHandle handle)
        {
            _handle = handle;
        }

        public bool HasSeenAudibleReference
        {
            get
            {
                lock (_sync)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    bool refAdded = false;
                    try
                    {
                        _handle.DangerousAddRef(ref refAdded);
                        return NativeDspInterop.vm_hybrid_aec_has_seen_audible_ref(_handle.DangerousGetHandle()) != 0;
                    }
                    finally
                    {
                        if (refAdded)
                        {
                            _handle.DangerousRelease();
                        }
                    }
                }
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                bool refAdded = false;
                try
                {
                    _handle.DangerousAddRef(ref refAdded);
                    NativeDspInterop.vm_hybrid_aec_reset(_handle.DangerousGetHandle());
                }
                finally
                {
                    if (refAdded)
                    {
                        _handle.DangerousRelease();
                    }
                }
            }
        }

        public void PushReference(ReadOnlySpan<float> samples16kMono, ulong startHostNs)
        {
            if (samples16kMono.IsEmpty)
            {
                return;
            }

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                bool refAdded = false;
                try
                {
                    _handle.DangerousAddRef(ref refAdded);
                    fixed (float* ptr = samples16kMono)
                    {
                        int status = NativeDspInterop.vm_hybrid_aec_push_reference(
                            _handle.DangerousGetHandle(),
                            ptr,
                            (nuint)samples16kMono.Length,
                            startHostNs);
                        ThrowIfNativeError(status, "vm_hybrid_aec_push_reference");
                    }
                }
                finally
                {
                    if (refAdded)
                    {
                        _handle.DangerousRelease();
                    }
                }
            }
        }

        public float[] PushMicAndProcess(ReadOnlySpan<float> samples16kMono, ulong startHostNs)
        {
            if (samples16kMono.IsEmpty)
            {
                return [];
            }

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                bool refAdded = false;
                try
                {
                    _handle.DangerousAddRef(ref refAdded);
                    nint procPtr = _handle.DangerousGetHandle();

                    int initialCapacity = Math.Max(samples16kMono.Length + 512, 1024);
                    float[] buffer = new float[initialCapacity];
                    nuint written = 0;
                    int status;

                    fixed (float* srcPtr = samples16kMono)
                    fixed (float* dstPtr = buffer)
                    {
                        status = NativeDspInterop.vm_hybrid_aec_push_mic_and_process(
                            procPtr,
                            srcPtr,
                            (nuint)samples16kMono.Length,
                            startHostNs,
                            dstPtr,
                            (nuint)buffer.Length,
                            &written);
                    }

                    ThrowIfNativeError(status, "vm_hybrid_aec_push_mic_and_process");
                    return CompleteDrainLocked(procPtr, buffer, (int)written, status == NativeDspInterop.StatusMoreData);
                }
                finally
                {
                    if (refAdded)
                    {
                        _handle.DangerousRelease();
                    }
                }
            }
        }

        public float[] Flush()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                bool refAdded = false;
                try
                {
                    _handle.DangerousAddRef(ref refAdded);
                    nint procPtr = _handle.DangerousGetHandle();

                    nuint pendingHint = NativeDspInterop.vm_hybrid_aec_pending_output_count(procPtr);
                    int initialCapacity = Math.Max((int)pendingHint + 1024, 2048);
                    float[] buffer = new float[initialCapacity];
                    nuint written = 0;
                    int status;

                    fixed (float* dstPtr = buffer)
                    {
                        status = NativeDspInterop.vm_hybrid_aec_flush(
                            procPtr,
                            dstPtr,
                            (nuint)buffer.Length,
                            &written);
                    }

                    ThrowIfNativeError(status, "vm_hybrid_aec_flush");
                    return CompleteDrainLocked(procPtr, buffer, (int)written, status == NativeDspInterop.StatusMoreData);
                }
                finally
                {
                    if (refAdded)
                    {
                        _handle.DangerousRelease();
                    }
                }
            }
        }

        public float[] ProcessOffline(ReadOnlySpan<float> micSamples, ReadOnlySpan<float> refSamples)
        {
            if (micSamples.Length != refSamples.Length)
            {
                throw new ArgumentException("Mic and reference buffers must have identical sample counts.", nameof(refSamples));
            }

            if (micSamples.IsEmpty)
            {
                return [];
            }

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                bool refAdded = false;
                try
                {
                    _handle.DangerousAddRef(ref refAdded);
                    float[] output = new float[micSamples.Length];
                    fixed (float* micPtr = micSamples)
                    fixed (float* refPtr = refSamples)
                    fixed (float* outPtr = output)
                    {
                        int status = NativeDspInterop.vm_hybrid_aec_process_offline(
                            _handle.DangerousGetHandle(),
                            micPtr,
                            refPtr,
                            (nuint)micSamples.Length,
                            outPtr);
                        ThrowIfNativeError(status, "vm_hybrid_aec_process_offline");
                    }

                    return output;
                }
                finally
                {
                    if (refAdded)
                    {
                        _handle.DangerousRelease();
                    }
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _handle.Dispose();
            }
        }

        private static float[] CompleteDrainLocked(nint procPtr, float[] initialBuffer, int initialWritten, bool hasMore)
        {
            if (!hasMore)
            {
                if (initialWritten == 0)
                {
                    return [];
                }

                return initialWritten == initialBuffer.Length
                    ? initialBuffer
                    : initialBuffer[..initialWritten];
            }

            nuint remainingHint = NativeDspInterop.vm_hybrid_aec_pending_output_count(procPtr);
            List<float> all = new(initialWritten + (int)remainingHint);
            for (int i = 0; i < initialWritten; i++)
            {
                all.Add(initialBuffer[i]);
            }

            bool more = true;
            while (more)
            {
                nuint pending = NativeDspInterop.vm_hybrid_aec_pending_output_count(procPtr);
                int chunkSize = Math.Max((int)pending, 1024);
                float[] chunk = new float[chunkSize];
                nuint chunkWritten = 0;
                int drainStatus;

                fixed (float* chunkPtr = chunk)
                {
                    drainStatus = NativeDspInterop.vm_hybrid_aec_drain_output(
                        procPtr,
                        chunkPtr,
                        (nuint)chunk.Length,
                        &chunkWritten);
                }

                ThrowIfNativeError(drainStatus, "vm_hybrid_aec_drain_output");
                for (int i = 0; i < (int)chunkWritten; i++)
                {
                    all.Add(chunk[i]);
                }

                more = drainStatus == NativeDspInterop.StatusMoreData && chunkWritten > 0;
            }

            return all.ToArray();
        }
    }

    #endregion
}
