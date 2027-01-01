#ifndef VOICEMORE_DSP_H
#define VOICEMORE_DSP_H

#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32) || defined(__CYGWIN__)
  #if defined(VM_DSP_BUILD_DLL)
    #define VM_DSP_EXPORT __declspec(dllexport)
  #elif defined(VM_DSP_STATIC)
    #define VM_DSP_EXPORT
  #else
    #define VM_DSP_EXPORT __declspec(dllimport)
  #endif
#else
  #if defined(__GNUC__) || defined(__clang__)
    #define VM_DSP_EXPORT __attribute__((visibility("default")))
  #else
    #define VM_DSP_EXPORT
  #endif
#endif

#define VM_DSP_ABI_VERSION          1u
#define VM_DSP_SAMPLE_RATE          16000
#define VM_VAD_FRAME_SIZE           512
#define VM_DTLN_BLOCK_LEN           512
#define VM_DTLN_HOP_SIZE            128
#define VM_AEC3_FRAME_SIZE          160

/* Status / error codes */
#define VM_DSP_OK                   0
#define VM_DSP_STATUS_MORE_DATA     1
#define VM_DSP_ERR_INVALID_ARG      (-1)
#define VM_DSP_ERR_BUFFER_TOO_SMALL (-2)
#define VM_DSP_ERR_INTERNAL         (-3)

/* Returns the C ABI version implemented by this library (currently 1). */
VM_DSP_EXPORT uint32_t vm_dsp_abi_version(void);

/* ============================================================================
 * Silero VAD (16 kHz, 512-sample / 32 ms frames)
 * ============================================================================ */

typedef struct vm_silero_vad_engine vm_silero_vad_engine_t;
typedef struct vm_silero_vad_state  vm_silero_vad_state_t;

VM_DSP_EXPORT vm_silero_vad_engine_t* vm_silero_vad_create_from_file(const char* utf8_path);
VM_DSP_EXPORT vm_silero_vad_engine_t* vm_silero_vad_create_from_memory(const uint8_t* data, size_t byte_len);
VM_DSP_EXPORT void vm_silero_vad_destroy(vm_silero_vad_engine_t* engine);

VM_DSP_EXPORT vm_silero_vad_state_t* vm_silero_vad_state_create(void);
VM_DSP_EXPORT void vm_silero_vad_state_reset(vm_silero_vad_state_t* state);
VM_DSP_EXPORT void vm_silero_vad_state_destroy(vm_silero_vad_state_t* state);

/* Evaluates one 512-sample 16 kHz mono frame and advances state.
 * Writes speech probability in (0, 1) to *out_prob.
 * Zero heap allocations per call.
 */
VM_DSP_EXPORT int32_t vm_silero_vad_feed(
    const vm_silero_vad_engine_t* engine,
    vm_silero_vad_state_t* state,
    const float* frame_512,
    size_t frame_len,
    float* out_prob
);

/* ============================================================================
 * DTLN-AEC 128 (16 kHz, 512-sample window, 128-sample / 8 ms hop)
 * ============================================================================ */

typedef struct vm_dtln128_engine vm_dtln128_engine_t;
typedef struct vm_dtln128_state  vm_dtln128_state_t;

VM_DSP_EXPORT vm_dtln128_engine_t* vm_dtln128_create_from_file(const char* utf8_path);
VM_DSP_EXPORT vm_dtln128_engine_t* vm_dtln128_create_from_memory(const uint8_t* data, size_t byte_len);
VM_DSP_EXPORT void vm_dtln128_destroy(vm_dtln128_engine_t* engine);

VM_DSP_EXPORT vm_dtln128_state_t* vm_dtln128_state_create(void);
VM_DSP_EXPORT void vm_dtln128_state_reset(vm_dtln128_state_t* state);
VM_DSP_EXPORT void vm_dtln128_state_destroy(vm_dtln128_state_t* state);

/* Processes one 128-sample (8 ms) hop. Zero heap allocations per call. */
VM_DSP_EXPORT int32_t vm_dtln128_process_hop(
    const vm_dtln128_engine_t* engine,
    vm_dtln128_state_t* state,
    const float* near_128,
    const float* ref_128,
    float* out_128
);

/* Processes a complete 16 kHz utterance offline with 384-sample leading/trailing padding. */
VM_DSP_EXPORT int32_t vm_dtln128_process_offline(
    const vm_dtln128_engine_t* engine,
    const float* near_samples,
    const float* ref_samples,
    size_t sample_count,
    float* out_samples
);

/* ============================================================================
 * Hybrid AEC Processor (Optional Stage-1 WebRTC AEC3 vtable + Stage-2 DTLN-128)
 * ============================================================================ */

/* Optional runtime vtable for Stage-1 linear echo cancellation (e.g. dynamically
 * loaded voicemore_aec3.dll). Passing NULL bypasses Stage-1 cleanly with zero
 * link-time dependency on WebRTC.
 */
typedef struct vm_aec3_vtable {
    void*   (*create)(void);
    void    (*destroy)(void* handle);
    void    (*reset)(void* handle);
    int32_t (*process_frame)(
        void* handle,
        const float* ref_160,
        const float* mic_160,
        float* out_linear_160
    );
} vm_aec3_vtable_t;

typedef struct vm_hybrid_aec vm_hybrid_aec_t;

/* Creates a Hybrid AEC processor.
 * - dtln_engine: borrowed non-owning pointer (may be NULL to run Stage-1 only);
 *                must outlive the created processor.
 * - aec3_vtable: optional Stage-1 vtable copied by value (may be NULL to bypass Stage-1).
 */
VM_DSP_EXPORT vm_hybrid_aec_t* vm_hybrid_aec_create(
    const vm_dtln128_engine_t* dtln_engine,
    const vm_aec3_vtable_t* aec3_vtable
);

VM_DSP_EXPORT void vm_hybrid_aec_destroy(vm_hybrid_aec_t* proc);
VM_DSP_EXPORT void vm_hybrid_aec_reset(vm_hybrid_aec_t* proc);

VM_DSP_EXPORT int32_t vm_hybrid_aec_push_reference(
    vm_hybrid_aec_t* proc,
    const float* samples,
    size_t sample_count,
    uint64_t start_host_ns
);

/* Appends a timestamped 16 kHz mono mic chunk and drains cleaned output into out_samples.
 * Returns VM_DSP_OK (0) when all available output fit into out_samples, or
 * VM_DSP_STATUS_MORE_DATA (1) when additional samples remain in the internal output queue
 * (retrievable via vm_hybrid_aec_drain_output).
 */
VM_DSP_EXPORT int32_t vm_hybrid_aec_push_mic_and_process(
    vm_hybrid_aec_t* proc,
    const float* samples,
    size_t sample_count,
    uint64_t start_host_ns,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
);

/* Flushes partial frames and DTLN overlap-add tail when recording stops.
 * Returns VM_DSP_OK (0) or VM_DSP_STATUS_MORE_DATA (1).
 */
VM_DSP_EXPORT int32_t vm_hybrid_aec_flush(
    vm_hybrid_aec_t* proc,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
);

VM_DSP_EXPORT size_t vm_hybrid_aec_pending_output_count(const vm_hybrid_aec_t* proc);

VM_DSP_EXPORT int32_t vm_hybrid_aec_drain_output(
    vm_hybrid_aec_t* proc,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
);

/* Synchronous offline helper matching Swift HybridAECProcessor.processOffline.
 * Resets processor state and writes exactly sample_count samples to out_samples.
 */
VM_DSP_EXPORT int32_t vm_hybrid_aec_process_offline(
    vm_hybrid_aec_t* proc,
    const float* mic_samples,
    const float* ref_samples,
    size_t sample_count,
    float* out_samples
);

VM_DSP_EXPORT int32_t vm_hybrid_aec_has_seen_audible_ref(const vm_hybrid_aec_t* proc);

/* ============================================================================
 * Audio Processing Utilities
 * ============================================================================ */

VM_DSP_EXPORT int32_t vm_audio_trim_silence_bounds(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    float threshold,
    int32_t window_ms,
    int32_t pad_ms,
    size_t* out_start,
    size_t* out_length
);

VM_DSP_EXPORT int32_t vm_audio_trim_silence(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    float threshold,
    int32_t window_ms,
    int32_t pad_ms,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
);

VM_DSP_EXPORT void vm_audio_apply_whisper_gain(
    float* samples,
    size_t sample_count,
    float gain
);

/* Supports both out-of-place and in-place (out_samples == samples). */
VM_DSP_EXPORT int32_t vm_audio_normalize_for_asr(
    const float* samples,
    size_t sample_count,
    float min_peak,
    float target_peak,
    float max_gain,
    float* out_samples
);

VM_DSP_EXPORT float vm_audio_compute_normalized_level(
    const float* samples,
    size_t sample_count
);

VM_DSP_EXPORT size_t vm_audio_wav_pcm16_byte_size(size_t sample_count);

/* Encodes mono Float32 samples in [-1, 1] as a 44-byte RIFF/WAVE Int16 buffer.
 * Pass out_wav == NULL to query required byte count into *out_written.
 */
VM_DSP_EXPORT int32_t vm_audio_encode_wav_pcm16(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t* out_written
);

VM_DSP_EXPORT size_t vm_audio_resample_output_capacity(
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t dst_sample_rate
);

/* Downmixes interleaved multi-channel Float32 audio to mono and resamples to 16 kHz.
 * Pass out_samples == NULL to query required output sample count into *out_written.
 */
VM_DSP_EXPORT int32_t vm_audio_resample_to_16k_mono(
    const float* interleaved_samples,
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t src_channels,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
);

/* ============================================================================
 * Sound Feedback Synthesis (44.1 kHz mono PCM16 chirp WAV)
 * ============================================================================ */

typedef enum vm_sound_event {
    VM_SOUND_RECORDING_START  = 0,
    VM_SOUND_RECORDING_LOCKED = 1,
    VM_SOUND_RECORDING_COMMIT = 2,
    VM_SOUND_RECORDING_CANCEL = 3,
    VM_SOUND_ERROR            = 4
} vm_sound_event_t;

/* Synthesizes a complete 44.1 kHz mono PCM16 WAV chime for the given event.
 * Pass out_wav == NULL to query exact WAV byte length into *out_written.
 */
VM_DSP_EXPORT int32_t vm_sound_feedback_generate_wav(
    vm_sound_event_t event,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t* out_written
);

#ifdef __cplusplus
}
#endif

#endif /* VOICEMORE_DSP_H */
