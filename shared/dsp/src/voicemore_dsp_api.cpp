#include "voicemore_dsp.h"

#include "audio_processing.hpp"
#include "dtln_128.hpp"
#include "hybrid_aec.hpp"
#include "silero_vad.hpp"
#include "sound_feedback.hpp"

#include <cstring>
#include <memory>
#include <new>

struct vm_silero_vad_engine {
    vm_dsp::SileroVADEngine impl;
};

struct vm_silero_vad_state {
    vm_dsp::SileroVADState impl;
};

struct vm_dtln128_engine {
    vm_dsp::DTLN128Engine impl;
};

struct vm_dtln128_state {
    vm_dsp::DTLN128State impl;
};

struct vm_hybrid_aec {
    vm_dsp::HybridAECProcessor impl;

    vm_hybrid_aec(const vm_dsp::DTLN128Engine* dtln, const vm_aec3_vtable_t* vtable)
        : impl(dtln, vtable) {}
};

extern "C" {

uint32_t vm_dsp_abi_version(void) {
    return VM_DSP_ABI_VERSION;
}

/* ============================================================================
 * Silero VAD
 * ============================================================================ */

vm_silero_vad_engine_t* vm_silero_vad_create_from_file(const char* utf8_path) {
    if (!utf8_path) {
        return nullptr;
    }
    try {
        auto engine = std::make_unique<vm_silero_vad_engine>();
        if (!engine->impl.load_from_file(utf8_path)) {
            return nullptr;
        }
        return engine.release();
    } catch (...) {
        return nullptr;
    }
}

vm_silero_vad_engine_t* vm_silero_vad_create_from_memory(const uint8_t* data, size_t byte_len) {
    if (!data || byte_len == 0u) {
        return nullptr;
    }
    try {
        auto engine = std::make_unique<vm_silero_vad_engine>();
        if (!engine->impl.load_from_memory(data, byte_len)) {
            return nullptr;
        }
        return engine.release();
    } catch (...) {
        return nullptr;
    }
}

void vm_silero_vad_destroy(vm_silero_vad_engine_t* engine) {
    delete engine;
}

vm_silero_vad_state_t* vm_silero_vad_state_create(void) {
    try {
        return new vm_silero_vad_state();
    } catch (...) {
        return nullptr;
    }
}

void vm_silero_vad_state_reset(vm_silero_vad_state_t* state) {
    if (!state) {
        return;
    }
    state->impl.reset();
}

void vm_silero_vad_state_destroy(vm_silero_vad_state_t* state) {
    delete state;
}

int32_t vm_silero_vad_feed(
    const vm_silero_vad_engine_t* engine,
    vm_silero_vad_state_t* state,
    const float* frame_512,
    size_t frame_len,
    float* out_prob
) {
    if (!engine || !state || !frame_512 || !out_prob || frame_len != VM_VAD_FRAME_SIZE) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    *out_prob = engine->impl.feed(frame_512, state->impl);
    return VM_DSP_OK;
}

/* ============================================================================
 * DTLN-128
 * ============================================================================ */

vm_dtln128_engine_t* vm_dtln128_create_from_file(const char* utf8_path) {
    if (!utf8_path) {
        return nullptr;
    }
    try {
        auto engine = std::make_unique<vm_dtln128_engine>();
        if (!engine->impl.load_from_file(utf8_path)) {
            return nullptr;
        }
        return engine.release();
    } catch (...) {
        return nullptr;
    }
}

vm_dtln128_engine_t* vm_dtln128_create_from_memory(const uint8_t* data, size_t byte_len) {
    if (!data || byte_len == 0u) {
        return nullptr;
    }
    try {
        auto engine = std::make_unique<vm_dtln128_engine>();
        if (!engine->impl.load_from_memory(data, byte_len)) {
            return nullptr;
        }
        return engine.release();
    } catch (...) {
        return nullptr;
    }
}

void vm_dtln128_destroy(vm_dtln128_engine_t* engine) {
    delete engine;
}

vm_dtln128_state_t* vm_dtln128_state_create(void) {
    try {
        return new vm_dtln128_state();
    } catch (...) {
        return nullptr;
    }
}

void vm_dtln128_state_reset(vm_dtln128_state_t* state) {
    if (!state) {
        return;
    }
    state->impl.reset();
}

void vm_dtln128_state_destroy(vm_dtln128_state_t* state) {
    delete state;
}

int32_t vm_dtln128_process_hop(
    const vm_dtln128_engine_t* engine,
    vm_dtln128_state_t* state,
    const float* near_128,
    const float* ref_128,
    float* out_128
) {
    if (!engine || !state || !near_128 || !ref_128 || !out_128) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    engine->impl.process_hop(near_128, ref_128, out_128, state->impl);
    return VM_DSP_OK;
}

int32_t vm_dtln128_process_offline(
    const vm_dtln128_engine_t* engine,
    const float* near_samples,
    const float* ref_samples,
    size_t sample_count,
    float* out_samples
) {
    if (!engine) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    if (sample_count == 0u) {
        return VM_DSP_OK;
    }
    if (!near_samples || !ref_samples || !out_samples) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    try {
        engine->impl.process_offline(near_samples, ref_samples, sample_count, out_samples);
        return VM_DSP_OK;
    } catch (...) {
        return VM_DSP_ERR_INTERNAL;
    }
}

/* ============================================================================
 * Hybrid AEC
 * ============================================================================ */

vm_hybrid_aec_t* vm_hybrid_aec_create(
    const vm_dtln128_engine_t* dtln_engine,
    const vm_aec3_vtable_t* aec3_vtable
) {
    try {
        const vm_dsp::DTLN128Engine* dtln_ptr = dtln_engine ? &dtln_engine->impl : nullptr;
        return new vm_hybrid_aec(dtln_ptr, aec3_vtable);
    } catch (...) {
        return nullptr;
    }
}

void vm_hybrid_aec_destroy(vm_hybrid_aec_t* proc) {
    delete proc;
}

void vm_hybrid_aec_reset(vm_hybrid_aec_t* proc) {
    if (!proc) {
        return;
    }
    try {
        proc->impl.reset();
    } catch (...) {
        // Swallow exceptions across C ABI boundary
    }
}

int32_t vm_hybrid_aec_push_reference(
    vm_hybrid_aec_t* proc,
    const float* samples,
    size_t sample_count,
    uint64_t start_host_ns
) {
    if (!proc || (sample_count > 0u && !samples)) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    try {
        proc->impl.push_reference(samples, sample_count, start_host_ns);
        return VM_DSP_OK;
    } catch (...) {
        return VM_DSP_ERR_INTERNAL;
    }
}

int32_t vm_hybrid_aec_push_mic_and_process(
    vm_hybrid_aec_t* proc,
    const float* samples,
    size_t sample_count,
    uint64_t start_host_ns,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
) {
    if (!proc || (sample_count > 0u && !samples)) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    try {
        proc->impl.push_microphone_and_process(samples, sample_count, start_host_ns);
        size_t written = 0;
        const bool more = proc->impl.drain_output(out_samples, out_capacity, written);
        if (out_written) {
            *out_written = written;
        }
        return more ? VM_DSP_STATUS_MORE_DATA : VM_DSP_OK;
    } catch (...) {
        if (out_written) {
            *out_written = 0;
        }
        return VM_DSP_ERR_INTERNAL;
    }
}

int32_t vm_hybrid_aec_flush(
    vm_hybrid_aec_t* proc,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
) {
    if (!proc) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    try {
        proc->impl.flush();
        size_t written = 0;
        const bool more = proc->impl.drain_output(out_samples, out_capacity, written);
        if (out_written) {
            *out_written = written;
        }
        return more ? VM_DSP_STATUS_MORE_DATA : VM_DSP_OK;
    } catch (...) {
        if (out_written) {
            *out_written = 0;
        }
        return VM_DSP_ERR_INTERNAL;
    }
}

size_t vm_hybrid_aec_pending_output_count(const vm_hybrid_aec_t* proc) {
    return proc ? proc->impl.pending_output_count() : 0u;
}

int32_t vm_hybrid_aec_drain_output(
    vm_hybrid_aec_t* proc,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
) {
    if (!proc) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    size_t written = 0;
    const bool more = proc->impl.drain_output(out_samples, out_capacity, written);
    if (out_written) {
        *out_written = written;
    }
    return more ? VM_DSP_STATUS_MORE_DATA : VM_DSP_OK;
}

int32_t vm_hybrid_aec_process_offline(
    vm_hybrid_aec_t* proc,
    const float* mic_samples,
    const float* ref_samples,
    size_t sample_count,
    float* out_samples
) {
    if (!proc) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    if (sample_count == 0u) {
        return VM_DSP_OK;
    }
    if (!mic_samples || !ref_samples || !out_samples) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    try {
        proc->impl.process_offline(mic_samples, ref_samples, sample_count, out_samples);
        return VM_DSP_OK;
    } catch (...) {
        return VM_DSP_ERR_INTERNAL;
    }
}

int32_t vm_hybrid_aec_has_seen_audible_ref(const vm_hybrid_aec_t* proc) {
    return (proc && proc->impl.has_seen_audible_ref()) ? 1 : 0;
}

/* ============================================================================
 * Audio Processing
 * ============================================================================ */

int32_t vm_audio_trim_silence_bounds(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    float threshold,
    int32_t window_ms,
    int32_t pad_ms,
    size_t* out_start,
    size_t* out_length
) {
    if (!out_start || !out_length || sample_rate <= 0 || window_ms <= 0) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    if (sample_count > 0u && !samples) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    size_t start = 0;
    size_t length = 0;
    vm_dsp::trim_silence_bounds(samples, sample_count, sample_rate, threshold, window_ms, pad_ms, start, length);
    *out_start = start;
    *out_length = length;
    return VM_DSP_OK;
}

int32_t vm_audio_trim_silence(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    float threshold,
    int32_t window_ms,
    int32_t pad_ms,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
) {
    if (sample_rate <= 0 || window_ms <= 0 || (sample_count > 0u && !samples)) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    size_t start = 0;
    size_t length = 0;
    vm_dsp::trim_silence_bounds(samples, sample_count, sample_rate, threshold, window_ms, pad_ms, start, length);
    if (out_written) {
        *out_written = length;
    }
    if (!out_samples) {
        return VM_DSP_OK;
    }
    if (out_capacity < length) {
        return VM_DSP_ERR_BUFFER_TOO_SMALL;
    }
    if (length > 0u) {
        std::memmove(out_samples, samples + start, length * sizeof(float));
    }
    return VM_DSP_OK;
}

void vm_audio_apply_whisper_gain(float* samples, size_t sample_count, float gain) {
    vm_dsp::apply_whisper_gain(samples, sample_count, gain);
}

int32_t vm_audio_normalize_for_asr(
    const float* samples,
    size_t sample_count,
    float min_peak,
    float target_peak,
    float max_gain,
    float* out_samples
) {
    if (sample_count == 0u) {
        return VM_DSP_OK;
    }
    if (!samples || !out_samples) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    vm_dsp::normalize_for_asr(samples, sample_count, min_peak, target_peak, max_gain, out_samples);
    return VM_DSP_OK;
}

float vm_audio_compute_normalized_level(const float* samples, size_t sample_count) {
    return vm_dsp::compute_normalized_level(samples, sample_count);
}

size_t vm_audio_wav_pcm16_byte_size(size_t sample_count) {
    return vm_dsp::wav_pcm16_byte_size(sample_count);
}

int32_t vm_audio_encode_wav_pcm16(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t* out_written
) {
    if (sample_rate <= 0 || (sample_count > 0u && !samples)) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    size_t written = 0;
    const bool ok = vm_dsp::encode_wav_pcm16(samples, sample_count, sample_rate, out_wav, out_capacity, written);
    if (out_written) {
        *out_written = written;
    }
    if (!ok) {
        return out_wav ? VM_DSP_ERR_BUFFER_TOO_SMALL : VM_DSP_ERR_INVALID_ARG;
    }
    return VM_DSP_OK;
}

size_t vm_audio_resample_output_capacity(
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t dst_sample_rate
) {
    return vm_dsp::resample_output_capacity(input_frames, src_sample_rate, dst_sample_rate);
}

int32_t vm_audio_resample_to_16k_mono(
    const float* interleaved_samples,
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t src_channels,
    float* out_samples,
    size_t out_capacity,
    size_t* out_written
) {
    if (src_sample_rate <= 0 || src_channels <= 0 || (input_frames > 0u && !interleaved_samples)) {
        return VM_DSP_ERR_INVALID_ARG;
    }
    try {
        size_t written = 0;
        const bool ok = vm_dsp::resample_to_16k_mono(
            interleaved_samples,
            input_frames,
            src_sample_rate,
            src_channels,
            out_samples,
            out_capacity,
            written
        );
        if (out_written) {
            *out_written = written;
        }
        if (!ok) {
            return out_samples ? VM_DSP_ERR_BUFFER_TOO_SMALL : VM_DSP_ERR_INVALID_ARG;
        }
        return VM_DSP_OK;
    } catch (...) {
        if (out_written) {
            *out_written = 0;
        }
        return VM_DSP_ERR_INTERNAL;
    }
}

/* ============================================================================
 * Sound Feedback
 * ============================================================================ */

int32_t vm_sound_feedback_generate_wav(
    vm_sound_event_t event,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t* out_written
) {
    size_t written = 0;
    const bool ok = vm_dsp::generate_sound_feedback_wav(event, out_wav, out_capacity, written);
    if (out_written) {
        *out_written = written;
    }
    if (!ok) {
        return (written > 0u && out_wav) ? VM_DSP_ERR_BUFFER_TOO_SMALL : VM_DSP_ERR_INVALID_ARG;
    }
    return VM_DSP_OK;
}

}  // extern "C"
