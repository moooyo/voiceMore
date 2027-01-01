#pragma once

#include <cstddef>
#include <cstdint>

namespace vm_dsp {

void trim_silence_bounds(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    float threshold,
    int32_t window_ms,
    int32_t pad_ms,
    size_t& out_start,
    size_t& out_length
) noexcept;

void apply_whisper_gain(float* samples, size_t sample_count, float gain) noexcept;

void normalize_for_asr(
    const float* samples,
    size_t sample_count,
    float min_peak,
    float target_peak,
    float max_gain,
    float* out_samples
) noexcept;

float compute_normalized_level(const float* samples, size_t sample_count) noexcept;

size_t wav_pcm16_byte_size(size_t sample_count) noexcept;

bool encode_wav_pcm16(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t& out_written
) noexcept;

size_t resample_output_frame_count(
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t dst_sample_rate
) noexcept;

size_t resample_output_capacity(
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t dst_sample_rate
) noexcept;

bool resample_to_16k_mono(
    const float* interleaved_samples,
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t src_channels,
    float* out_samples,
    size_t out_capacity,
    size_t& out_written
);

}  // namespace vm_dsp
