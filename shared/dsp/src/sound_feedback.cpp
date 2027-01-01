#include "sound_feedback.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace vm_dsp {

namespace {

constexpr int kSampleRate = 44100;
constexpr double kPi = 3.141592653589793238462643383279502884;

struct ToneSegment {
    double start_frequency;
    double end_frequency;
    double duration_seconds;
    double amplitude;
    double silence_after_seconds;
};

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

bool get_segments(vm_sound_event_t event, const ToneSegment*& out_ptr, size_t& out_count) noexcept {
    static constexpr ToneSegment kStart[] = {
        {520.0, 680.0, 0.085, 0.16, 0.0}
    };
    static constexpr ToneSegment kLocked[] = {
        {620.0, 660.0, 0.055, 0.14, 0.025},
        {820.0, 920.0, 0.065, 0.16, 0.0}
    };
    static constexpr ToneSegment kCommit[] = {
        {680.0, 880.0, 0.080, 0.15, 0.0}
    };
    static constexpr ToneSegment kCancel[] = {
        {460.0, 310.0, 0.080, 0.14, 0.0}
    };
    static constexpr ToneSegment kError[] = {
        {320.0, 280.0, 0.070, 0.16, 0.030},
        {260.0, 220.0, 0.090, 0.16, 0.0}
    };

    switch (event) {
        case VM_SOUND_RECORDING_START:
            out_ptr = kStart;
            out_count = 1;
            return true;
        case VM_SOUND_RECORDING_LOCKED:
            out_ptr = kLocked;
            out_count = 2;
            return true;
        case VM_SOUND_RECORDING_COMMIT:
            out_ptr = kCommit;
            out_count = 1;
            return true;
        case VM_SOUND_RECORDING_CANCEL:
            out_ptr = kCancel;
            out_count = 1;
            return true;
        case VM_SOUND_ERROR:
            out_ptr = kError;
            out_count = 2;
            return true;
        default:
            out_ptr = nullptr;
            out_count = 0;
            return false;
    }
}

}  // namespace

bool generate_sound_feedback_wav(
    vm_sound_event_t event,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t& out_written
) noexcept {
    const ToneSegment* segments = nullptr;
    size_t segment_count = 0;
    if (!get_segments(event, segments, segment_count)) {
        out_written = 0;
        return false;
    }

    size_t total_samples = 0;
    for (size_t s = 0; s < segment_count; ++s) {
        const int count = (std::max)(1, static_cast<int>(static_cast<double>(kSampleRate) * segments[s].duration_seconds));
        const int silence = static_cast<int>(static_cast<double>(kSampleRate) * segments[s].silence_after_seconds);
        total_samples += static_cast<size_t>(count);
        if (silence > 0) {
            total_samples += static_cast<size_t>(silence);
        }
    }

    const size_t data_bytes = total_samples * sizeof(int16_t);
    const size_t total_bytes = 44u + data_bytes;
    out_written = total_bytes;
    if (!out_wav) {
        return true;
    }
    if (out_capacity < total_bytes) {
        return false;
    }

    const uint32_t data_byte_count = static_cast<uint32_t>(data_bytes);
    const uint32_t riff_chunk_size = 36u + data_byte_count;
    const uint32_t byte_rate = static_cast<uint32_t>(kSampleRate * 2);

    std::memcpy(out_wav + 0, "RIFF", 4);
    write_u32_le(out_wav + 4, riff_chunk_size);
    std::memcpy(out_wav + 8, "WAVE", 4);
    std::memcpy(out_wav + 12, "fmt ", 4);
    write_u32_le(out_wav + 16, 16u);
    write_u16_le(out_wav + 20, 1u);
    write_u16_le(out_wav + 22, 1u);
    write_u32_le(out_wav + 24, static_cast<uint32_t>(kSampleRate));
    write_u32_le(out_wav + 28, byte_rate);
    write_u16_le(out_wav + 32, 2u);
    write_u16_le(out_wav + 34, 16u);
    std::memcpy(out_wav + 36, "data", 4);
    write_u32_le(out_wav + 40, data_byte_count);

    uint8_t* pcm_dst = out_wav + 44;
    size_t sample_idx = 0;

    for (size_t s = 0; s < segment_count; ++s) {
        const ToneSegment& seg = segments[s];
        const int count = (std::max)(1, static_cast<int>(static_cast<double>(kSampleRate) * seg.duration_seconds));
        double phase = 0.0;
        for (int i = 0; i < count; ++i) {
            const double t = static_cast<double>(i) / static_cast<double>(count);
            const double freq = seg.start_frequency + (seg.end_frequency - seg.start_frequency) * t;
            phase += (2.0 * kPi * freq) / static_cast<double>(kSampleRate);
            const double envelope = std::sin(kPi * t);
            const double sample = (std::sin(phase) * 0.85 + std::sin(phase * 2.0) * 0.15) * envelope * seg.amplitude;
            const double clamped = (std::max)(-1.0, (std::min)(1.0, sample));
            const int16_t pcm = static_cast<int16_t>(clamped * 32767.0);
            write_u16_le(pcm_dst + sample_idx * 2u, static_cast<uint16_t>(pcm));
            ++sample_idx;
        }
        const int silence_count = static_cast<int>(static_cast<double>(kSampleRate) * seg.silence_after_seconds);
        if (silence_count > 0) {
            std::memset(pcm_dst + sample_idx * 2u, 0, static_cast<size_t>(silence_count) * 2u);
            sample_idx += static_cast<size_t>(silence_count);
        }
    }

    return true;
}

}  // namespace vm_dsp
