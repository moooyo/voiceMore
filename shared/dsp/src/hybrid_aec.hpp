#pragma once

#include "dtln_128.hpp"
#include "voicemore_dsp.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <vector>

namespace vm_dsp {

// Two-stage Hybrid Residual Echo Suppressor (Hybrid RES) at 16 kHz mono:
//   Stage 1: Optional WebRTC AEC3 pure linear adaptive filter injected via vm_aec3_vtable_t
//   Stage 2: Portable C++17 DTLN-AEC 128 neural residual echo suppressor
//
// Exact behavioral parity with macOS HybridAECProcessor.swift:
//   - Nanosecond host-time stream alignment
//   - Missing-reference fail-open at 640 samples (40 ms)
//   - Smart digital-silence bypass at -66 dBFS (0.0005 RMS) with 150-frame (1.5 s) hangover
//   - Automatic Stage-2 circular reference delay line when delay > 28 ms (extraDelayMs > 12)
//   - 384-sample DTLN leading zero priming and 640-sample flush drain
class HybridAECProcessor {
public:
    static constexpr int kSampleRate = 16000;
    static constexpr size_t kAec3FrameSize = 160;        // 10 ms at 16 kHz
    static constexpr size_t kDtlnHopSize = 128;          // 8 ms at 16 kHz
    static constexpr size_t kDtlnLookaheadSamples = 384; // 512 - 128 overlap-add padding
    static constexpr float kSilenceRmsThreshold = 0.0005f; // -66 dBFS
    static constexpr int kActiveHangoverFrames = 150;    // 150 * 10 ms = 1.5 s
    static constexpr int32_t kBaselineRenderDelayMs = 16;

    HybridAECProcessor(
        const DTLN128Engine* dtln_engine,
        const vm_aec3_vtable_t* aec3_vtable
    );
    ~HybridAECProcessor();

    HybridAECProcessor(const HybridAECProcessor&) = delete;
    HybridAECProcessor& operator=(const HybridAECProcessor&) = delete;

    void reset();

    void push_reference(const float* samples, size_t sample_count, uint64_t start_host_ns);
    void push_microphone_and_process(const float* samples, size_t sample_count, uint64_t start_host_ns);
    void flush();

    size_t pending_output_count() const noexcept;
    // Copies up to out_capacity samples into out_samples and advances pending output cursor.
    // Returns true if more pending samples remain after copying.
    bool drain_output(float* out_samples, size_t out_capacity, size_t& out_written) noexcept;

    // Resets state and synchronously processes count samples, writing count samples to out_samples.
    void process_offline(
        const float* mic_samples,
        const float* ref_samples,
        size_t sample_count,
        float* out_samples
    );

    bool has_seen_audible_ref() const noexcept { return has_seen_audible_ref_; }

private:
    void apply_initial_alignment_if_ready();
    void drain_aligned_pairs(bool allow_zero_pad_ref);
    void process_single_10ms_pair(
        const float* mic_frame,
        const float* ref_frame,
        size_t real_sample_count
    );
    void apply_stage2_ref_delay(
        const float* frame,
        size_t frame_len,
        size_t extra_delay_samples,
        float* out_frame
    );
    void append_with_initial_discard(const float* hop, size_t hop_len, std::vector<float>& dst);
    void compact_queues();

    const DTLN128Engine* dtln_engine_ = nullptr;
    vm_aec3_vtable_t aec3_vtable_{};
    bool has_aec3_vtable_ = false;
    void* aec3_handle_ = nullptr;
    DTLN128State dtln_state_{};

    // Host-time alignment state (nanoseconds)
    bool has_mic_origin_ = false;
    uint64_t mic_origin_ns_ = 0;
    bool has_ref_origin_ = false;
    uint64_t ref_origin_ns_ = 0;
    std::vector<float> mic_queue_;
    size_t mic_read_index_ = 0;
    std::vector<float> ref_queue_;
    size_t ref_read_index_ = 0;
    bool alignment_applied_ = false;

    // Stage 1 -> Stage 2 staging queues
    std::vector<float> linear_queue_;
    size_t linear_read_index_ = 0;
    std::vector<float> stage2_ref_queue_;
    size_t stage2_ref_read_index_ = 0;
    std::vector<float> stage2_delay_line_;
    size_t stage2_delay_line_index_ = 0;
    size_t current_extra_delay_samples_ = 0;
    bool dtln_primed_ = false;
    size_t dtln_discard_remaining_ = 0;

    // Smart silence bypass tracking
    bool has_seen_audible_ref_ = false;
    int hangover_frames_remaining_ = 0;
    size_t total_fed_to_pipeline_ = 0;
    size_t total_emitted_from_pipeline_ = 0;

    // Reusable 10 ms / 8 ms scratch buffers
    std::array<float, kAec3FrameSize> mic_frame_buf_{};
    std::array<float, kAec3FrameSize> ref_frame_buf_{};
    std::array<float, kAec3FrameSize> aec3_out_frame_{};
    std::array<float, kAec3FrameSize> delayed_ref_frame_{};
    std::array<float, kDtlnHopSize> dtln_out_hop_{};
    std::vector<float> hop_output_scratch_;

    // Pending cleaned output queue for zero-loss C ABI draining
    std::vector<float> pending_output_;
    size_t pending_output_read_index_ = 0;
};

}  // namespace vm_dsp
