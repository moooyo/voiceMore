#include "audio_processing.hpp"

#include "math_kernels.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>
#include <vector>

namespace vm_dsp {

namespace {

constexpr double kPi = 3.141592653589793238462643383279502884;

void write_u16_le(uint8_t* dst, uint16_t v) noexcept {
    dst[0] = static_cast<uint8_t>(v & 0xFFu);
    dst[1] = static_cast<uint8_t>((v >> 8) & 0xFFu);
}

void write_u32_le(uint8_t* dst, uint32_t v) noexcept {
    dst[0] = static_cast<uint8_t>(v & 0xFFu);
    dst[1] = static_cast<uint8_t>((v >> 8) & 0xFFu);
    dst[2] = static_cast<uint8_t>((v >> 16) & 0xFFu);
    dst[3] = static_cast<uint8_t>((v >> 24) & 0xFFu);
}

}  // namespace

void trim_silence_bounds(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    float threshold,
    int32_t window_ms,
    int32_t pad_ms,
    size_t& out_start,
    size_t& out_length
) noexcept {
    out_start = 0;
    out_length = 0;
    if (!samples || sample_count == 0u || sample_rate <= 0 || window_ms <= 0) {
        return;
    }

    const int64_t raw_win = (static_cast<int64_t>(sample_rate) * static_cast<int64_t>(window_ms)) / 1000;
    const size_t window_size = static_cast<size_t>(raw_win > 1 ? raw_win : 1);
    const size_t pad_samples = pad_ms > 0
        ? static_cast<size_t>((static_cast<int64_t>(sample_rate) * static_cast<int64_t>(pad_ms)) / 1000)
        : 0u;

    bool found = false;
    size_t first_speech = 0;
    size_t last_speech = 0;

    size_t offset = 0;
    while (offset < sample_count) {
        const size_t end = (std::min)(offset + window_size, sample_count);
        float sum_sq = 0.0f;
        for (size_t i = offset; i < end; ++i) {
            const float s = samples[i];
            sum_sq += s * s;
        }
        const float rms = std::sqrt(sum_sq / static_cast<float>(end - offset));
        if (rms >= threshold) {
            if (!found) {
                first_speech = offset;
                found = true;
            }
            last_speech = end;
        }
        offset = end;
    }

    if (!found) {
        return;
    }

    const size_t padded_start = (first_speech > pad_samples) ? (first_speech - pad_samples) : 0u;
    const size_t padded_end = (std::min)(sample_count, last_speech + pad_samples);
    out_start = padded_start;
    out_length = (padded_end > padded_start) ? (padded_end - padded_start) : 0u;
}

void apply_whisper_gain(float* samples, size_t sample_count, float gain) noexcept {
    if (!samples || sample_count == 0u || gain <= 1.0f) {
        return;
    }
    for (size_t i = 0; i < sample_count; ++i) {
        samples[i] = std::tanh(samples[i] * gain);
    }
}

void normalize_for_asr(
    const float* samples,
    size_t sample_count,
    float min_peak,
    float target_peak,
    float max_gain,
    float* out_samples
) noexcept {
    if (!samples || !out_samples || sample_count == 0u) {
        return;
    }
    const float peak = vec_max_abs(samples, sample_count);
    if (peak < min_peak) {
        if (out_samples != samples) {
            std::memcpy(out_samples, samples, sample_count * sizeof(float));
        }
        return;
    }

    const float gain = (std::min)(max_gain, target_peak / peak);
    if (gain <= 1.05f) {
        if (out_samples != samples) {
            std::memcpy(out_samples, samples, sample_count * sizeof(float));
        }
        return;
    }

    for (size_t i = 0; i < sample_count; ++i) {
        out_samples[i] = samples[i] * gain;
    }
}

float compute_normalized_level(const float* samples, size_t sample_count) noexcept {
    if (!samples || sample_count == 0u) {
        return 0.0f;
    }
    float sum_sq = 0.0f;
    for (size_t i = 0; i < sample_count; ++i) {
        const float s = samples[i];
        sum_sq += s * s;
    }
    const float rms = std::sqrt(sum_sq / static_cast<float>(sample_count));
    const float clamped_rms = rms > 1e-6f ? rms : 1e-6f;
    const float db = 20.0f * std::log10(clamped_rms);
    const float normalized = (db + 50.0f) / 42.0f;
    if (normalized < 0.0f) return 0.0f;
    if (normalized > 1.0f) return 1.0f;
    return normalized;
}

namespace {

constexpr size_t max_wav_pcm16_sample_count() noexcept {
    const uint64_t max_riff_samples = (static_cast<uint64_t>((std::numeric_limits<uint32_t>::max)()) - 36ULL) / 2ULL;
    const uint64_t max_size_t_samples = (static_cast<uint64_t>((std::numeric_limits<size_t>::max)()) - 44ULL) / 2ULL;
    return static_cast<size_t>(max_riff_samples < max_size_t_samples ? max_riff_samples : max_size_t_samples);
}

}  // namespace

size_t wav_pcm16_byte_size(size_t sample_count) noexcept {
    if (sample_count > max_wav_pcm16_sample_count()) {
        return 0u;
    }
    return 44u + sample_count * 2u;
}

bool encode_wav_pcm16(
    const float* samples,
    size_t sample_count,
    int32_t sample_rate,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t& out_written
) noexcept {
    if (sample_rate <= 0) {
        out_written = 0;
        return false;
    }
    if (sample_count > 0u && !samples) {
        out_written = 0;
        return false;
    }
    if (sample_count > max_wav_pcm16_sample_count()) {
        out_written = 0;
        return false;
    }

    const size_t total_bytes = wav_pcm16_byte_size(sample_count);
    if (total_bytes < 44u) {
        out_written = 0;
        return false;
    }
    out_written = total_bytes;
    if (!out_wav) {
        return true;
    }
    if (out_capacity < total_bytes) {
        return false;
    }

    const uint32_t data_size = static_cast<uint32_t>(sample_count * 2u);
    const uint32_t chunk_size = 36u + data_size;
    const uint32_t byte_rate = static_cast<uint32_t>(sample_rate) * 2u;

    std::memcpy(out_wav + 0, "RIFF", 4);
    write_u32_le(out_wav + 4, chunk_size);
    std::memcpy(out_wav + 8, "WAVE", 4);
    std::memcpy(out_wav + 12, "fmt ", 4);
    write_u32_le(out_wav + 16, 16u);
    write_u16_le(out_wav + 20, 1u);   // PCM
    write_u16_le(out_wav + 22, 1u);   // Mono
    write_u32_le(out_wav + 24, static_cast<uint32_t>(sample_rate));
    write_u32_le(out_wav + 28, byte_rate);
    write_u16_le(out_wav + 32, 2u);   // Block align
    write_u16_le(out_wav + 34, 16u);  // Bits per sample
    std::memcpy(out_wav + 36, "data", 4);
    write_u32_le(out_wav + 40, data_size);

    uint8_t* dst = out_wav + 44;
    for (size_t i = 0; i < sample_count; ++i) {
        float s = samples[i];
        if (s < -1.0f) s = -1.0f;
        else if (s > 1.0f) s = 1.0f;
        long rounded = std::lround(s * 32767.0f);
        if (rounded < -32768L) rounded = -32768L;
        else if (rounded > 32767L) rounded = 32767L;
        write_u16_le(dst + i * 2u, static_cast<uint16_t>(static_cast<int16_t>(rounded)));
    }
    return true;
}

size_t resample_output_frame_count(
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t dst_sample_rate
) noexcept {
    if (input_frames == 0u || src_sample_rate <= 0 || dst_sample_rate <= 0) {
        return 0u;
    }
    if (src_sample_rate == dst_sample_rate) {
        return input_frames;
    }
    return static_cast<size_t>(
        (static_cast<uint64_t>(input_frames) * static_cast<uint64_t>(dst_sample_rate)) /
        static_cast<uint64_t>(src_sample_rate)
    );
}

size_t resample_output_capacity(
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t dst_sample_rate
) noexcept {
    if (input_frames == 0u || src_sample_rate <= 0 || dst_sample_rate <= 0) {
        return 0u;
    }
    return static_cast<size_t>(
        (static_cast<uint64_t>(input_frames) * static_cast<uint64_t>(dst_sample_rate) +
         static_cast<uint64_t>(src_sample_rate) - 1ULL) /
        static_cast<uint64_t>(src_sample_rate)
    );
}

bool resample_to_16k_mono(
    const float* interleaved_samples,
    size_t input_frames,
    int32_t src_sample_rate,
    int32_t src_channels,
    float* out_samples,
    size_t out_capacity,
    size_t& out_written
) {
    constexpr int32_t kTargetRate = 16000;
    if (src_sample_rate <= 0 || src_channels <= 0) {
        out_written = 0;
        return false;
    }
    if (input_frames == 0u) {
        out_written = 0;
        return true;
    }
    if (!interleaved_samples) {
        out_written = 0;
        return false;
    }

    const size_t out_frames = resample_output_frame_count(input_frames, src_sample_rate, kTargetRate);
    out_written = out_frames;
    if (!out_samples) {
        return true;
    }
    if (out_capacity < out_frames) {
        return false;
    }
    if (out_frames == 0u) {
        return true;
    }

    // 1. Downmix interleaved channels to mono
    const size_t ch_count = static_cast<size_t>(src_channels);
    const float inv_ch = 1.0f / static_cast<float>(src_channels);

    if (src_sample_rate == kTargetRate) {
        if (ch_count == 1u) {
            std::memcpy(out_samples, interleaved_samples, input_frames * sizeof(float));
        } else {
            for (size_t i = 0; i < input_frames; ++i) {
                float sum = 0.0f;
                const float* frame = interleaved_samples + i * ch_count;
                for (size_t c = 0; c < ch_count; ++c) {
                    sum += frame[c];
                }
                out_samples[i] = sum * inv_ch;
            }
        }
        return true;
    }

    std::vector<float> mono_buf;
    const float* mono = interleaved_samples;
    if (ch_count > 1u) {
        mono_buf.resize(input_frames);
        for (size_t i = 0; i < input_frames; ++i) {
            float sum = 0.0f;
            const float* frame = interleaved_samples + i * ch_count;
            for (size_t c = 0; c < ch_count; ++c) {
                sum += frame[c];
            }
            mono_buf[i] = sum * inv_ch;
        }
        mono = mono_buf.data();
    }

    // 2. Anti-aliased Blackman-windowed sinc resampling to 16 kHz
    const double ratio = static_cast<double>(src_sample_rate) / static_cast<double>(kTargetRate);
    const double fc = (std::min)(1.0, static_cast<double>(kTargetRate) / static_cast<double>(src_sample_rate)) * 0.90;
    const int half_taps = (std::max)(8, (std::min)(48, static_cast<int>(std::ceil(8.0 / fc))));
    const double inv_half_taps = 1.0 / static_cast<double>(half_taps);
    const ptrdiff_t max_idx = static_cast<ptrdiff_t>(input_frames) - 1;

    for (size_t out_i = 0; out_i < out_frames; ++out_i) {
        const double src_pos = static_cast<double>(out_i) * ratio;
        const ptrdiff_t center = static_cast<ptrdiff_t>(std::floor(src_pos));
        const ptrdiff_t k_begin = (std::max)(static_cast<ptrdiff_t>(0), center - half_taps + 1);
        const ptrdiff_t k_end = (std::min)(max_idx, center + half_taps);

        double acc = 0.0;
        double w_sum = 0.0;
        for (ptrdiff_t k = k_begin; k <= k_end; ++k) {
            const double d = src_pos - static_cast<double>(k);
            const double u = d * inv_half_taps;  // in (-1, 1]
            if (std::fabs(u) >= 1.0) {
                continue;
            }
            // Blackman window over [-half_taps, +half_taps]
            const double angle = kPi * (u + 1.0);
            const double win = 0.42 - 0.50 * std::cos(angle) + 0.08 * std::cos(2.0 * angle);
            // Low-pass sinc kernel: fc * sinc(fc * d)
            const double x = kPi * fc * d;
            const double sinc = (std::fabs(x) < 1e-12) ? 1.0 : (std::sin(x) / x);
            const double w = win * fc * sinc;
            acc += static_cast<double>(mono[k]) * w;
            w_sum += w;
        }

        out_samples[out_i] = (std::fabs(w_sum) > 1e-12)
            ? static_cast<float>(acc / w_sum)
            : 0.0f;
    }

    return true;
}

}  // namespace vm_dsp
