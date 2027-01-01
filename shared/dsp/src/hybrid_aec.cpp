#include "hybrid_aec.hpp"

#include "math_kernels.hpp"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace vm_dsp {

HybridAECProcessor::HybridAECProcessor(
    const DTLN128Engine* dtln_engine,
    const vm_aec3_vtable_t* aec3_vtable
) : dtln_engine_(dtln_engine) {
    if (aec3_vtable && aec3_vtable->create && aec3_vtable->destroy && aec3_vtable->process_frame) {
        aec3_vtable_ = *aec3_vtable;
        has_aec3_vtable_ = true;
        aec3_handle_ = aec3_vtable_.create();
    }
    mic_queue_.reserve(16000);
    ref_queue_.reserve(16000);
    linear_queue_.reserve(4096);
    stage2_ref_queue_.reserve(4096);
    hop_output_scratch_.reserve(1024);
    pending_output_.reserve(4096);
}

HybridAECProcessor::~HybridAECProcessor() {
    if (aec3_handle_ && has_aec3_vtable_ && aec3_vtable_.destroy) {
        aec3_vtable_.destroy(aec3_handle_);
        aec3_handle_ = nullptr;
    }
}

void HybridAECProcessor::reset() {
    if (has_aec3_vtable_) {
        if (aec3_handle_ && aec3_vtable_.reset) {
            aec3_vtable_.reset(aec3_handle_);
        } else {
            if (aec3_handle_ && aec3_vtable_.destroy) {
                aec3_vtable_.destroy(aec3_handle_);
            }
            aec3_handle_ = aec3_vtable_.create ? aec3_vtable_.create() : nullptr;
        }
    }

    dtln_state_.reset();

    has_mic_origin_ = false;
    mic_origin_ns_ = 0;
    has_ref_origin_ = false;
    ref_origin_ns_ = 0;
    mic_queue_.clear();
    mic_read_index_ = 0;
    ref_queue_.clear();
    ref_read_index_ = 0;
    alignment_applied_ = false;

    linear_queue_.clear();
    linear_read_index_ = 0;
    stage2_ref_queue_.clear();
    stage2_ref_read_index_ = 0;
    stage2_delay_line_.clear();
    stage2_delay_line_index_ = 0;
    current_extra_delay_samples_ = 0;
    dtln_primed_ = false;
    dtln_discard_remaining_ = 0;

    has_seen_audible_ref_ = false;
    hangover_frames_remaining_ = 0;
    total_fed_to_pipeline_ = 0;
    total_emitted_from_pipeline_ = 0;

    pending_output_.clear();
    pending_output_read_index_ = 0;
}

void HybridAECProcessor::push_reference(
    const float* samples,
    size_t sample_count,
    uint64_t start_host_ns
) {
    if (!samples || sample_count == 0u) {
        return;
    }
    if (!has_ref_origin_) {
        has_ref_origin_ = true;
        ref_origin_ns_ = start_host_ns;
    }
    ref_queue_.insert(ref_queue_.end(), samples, samples + sample_count);
    apply_initial_alignment_if_ready();
}

void HybridAECProcessor::push_microphone_and_process(
    const float* samples,
    size_t sample_count,
    uint64_t start_host_ns
) {
    if (!samples || sample_count == 0u) {
        return;
    }
    if (!has_mic_origin_) {
        has_mic_origin_ = true;
        mic_origin_ns_ = start_host_ns;
    }
    mic_queue_.insert(mic_queue_.end(), samples, samples + sample_count);
    apply_initial_alignment_if_ready();

    // Missing-reference fail-open: if system audio reference has not delivered its first
    // frame yet and mic already accumulated >= 40 ms (640 samples), emit untouched raw mic.
    if (!has_ref_origin_) {
        const size_t pending_mic = mic_queue_.size() - mic_read_index_;
        if (pending_mic >= 640u) {
            pending_output_.insert(
                pending_output_.end(),
                mic_queue_.begin() + static_cast<ptrdiff_t>(mic_read_index_),
                mic_queue_.end()
            );
            mic_queue_.clear();
            mic_read_index_ = 0;
            // Advance mic_origin_ns_ by the exact duration of emitted raw mic samples so a
            // late-arriving reference stream aligns with the remaining un-emitted timeline.
            const uint64_t emitted_ns = (static_cast<uint64_t>(pending_mic) * 1000000000ULL) /
                                        static_cast<uint64_t>(kSampleRate);
            mic_origin_ns_ += emitted_ns;
        }
        return;
    }

    drain_aligned_pairs(false);
}

void HybridAECProcessor::flush() {
    // If reference stream never arrived, emit all pending raw mic samples untouched.
    if (!has_ref_origin_) {
        if (mic_read_index_ < mic_queue_.size()) {
            pending_output_.insert(
                pending_output_.end(),
                mic_queue_.begin() + static_cast<ptrdiff_t>(mic_read_index_),
                mic_queue_.end()
            );
        }
        mic_queue_.clear();
        mic_read_index_ = 0;
        return;
    }

    drain_aligned_pairs(true);

    // Flush any remaining < 160 mic samples (tail of final syllable)
    const size_t rem_mic = mic_queue_.size() - mic_read_index_;
    if (rem_mic > 0u) {
        mic_frame_buf_.fill(0.0f);
        ref_frame_buf_.fill(0.0f);
        for (size_t i = 0; i < rem_mic; ++i) {
            mic_frame_buf_[i] = mic_queue_[mic_read_index_ + i];
            if (ref_read_index_ + i < ref_queue_.size()) {
                ref_frame_buf_[i] = ref_queue_[ref_read_index_ + i];
            }
        }
        mic_read_index_ = mic_queue_.size();
        ref_read_index_ = (std::min)(ref_queue_.size(), ref_read_index_ + rem_mic);

        process_single_10ms_pair(mic_frame_buf_.data(), ref_frame_buf_.data(), rem_mic);
    }

    // Flush DTLN overlap-add look-ahead (384 samples) with 640 zero-pad drain if DTLN was primed
    if (dtln_primed_ && dtln_engine_) {
        const size_t needed = (total_fed_to_pipeline_ > total_emitted_from_pipeline_)
            ? (total_fed_to_pipeline_ - total_emitted_from_pipeline_)
            : 0u;
        if (needed > 0u) {
            constexpr size_t kPadCount = kDtlnLookaheadSamples + kDtlnHopSize * 2u;  // 640
            linear_queue_.insert(linear_queue_.end(), kPadCount, 0.0f);
            stage2_ref_queue_.insert(stage2_ref_queue_.end(), kPadCount, 0.0f);

            hop_output_scratch_.clear();
            while (hop_output_scratch_.size() < needed &&
                   linear_read_index_ + kDtlnHopSize <= linear_queue_.size() &&
                   stage2_ref_read_index_ + kDtlnHopSize <= stage2_ref_queue_.size()) {
                dtln_engine_->process_hop(
                    linear_queue_.data() + linear_read_index_,
                    stage2_ref_queue_.data() + stage2_ref_read_index_,
                    dtln_out_hop_.data(),
                    dtln_state_
                );
                linear_read_index_ += kDtlnHopSize;
                stage2_ref_read_index_ += kDtlnHopSize;
                append_with_initial_discard(dtln_out_hop_.data(), kDtlnHopSize, hop_output_scratch_);
            }
            const size_t emit_count = (std::min)(needed, hop_output_scratch_.size());
            if (emit_count > 0u) {
                pending_output_.insert(
                    pending_output_.end(),
                    hop_output_scratch_.begin(),
                    hop_output_scratch_.begin() + static_cast<ptrdiff_t>(emit_count)
                );
                total_emitted_from_pipeline_ += emit_count;
            }
        }
    }

    compact_queues();
}

size_t HybridAECProcessor::pending_output_count() const noexcept {
    return pending_output_.size() - pending_output_read_index_;
}

bool HybridAECProcessor::drain_output(
    float* out_samples,
    size_t out_capacity,
    size_t& out_written
) noexcept {
    const size_t avail = pending_output_.size() - pending_output_read_index_;
    const size_t to_copy = (out_samples && out_capacity > 0u) ? (std::min)(avail, out_capacity) : 0u;
    if (to_copy > 0u) {
        std::memcpy(
            out_samples,
            pending_output_.data() + pending_output_read_index_,
            to_copy * sizeof(float)
        );
        pending_output_read_index_ += to_copy;
    }
    out_written = to_copy;

    if (pending_output_read_index_ >= pending_output_.size()) {
        pending_output_.clear();
        pending_output_read_index_ = 0;
        return false;
    }
    if (pending_output_read_index_ > 4096u) {
        pending_output_.erase(
            pending_output_.begin(),
            pending_output_.begin() + static_cast<ptrdiff_t>(pending_output_read_index_)
        );
        pending_output_read_index_ = 0;
    }
    return true;
}

void HybridAECProcessor::process_offline(
    const float* mic_samples,
    const float* ref_samples,
    size_t sample_count,
    float* out_samples
) {
    if (!mic_samples || !ref_samples || !out_samples || sample_count == 0u) {
        return;
    }
    reset();
    push_reference(ref_samples, sample_count, 1000000ULL);
    push_microphone_and_process(mic_samples, sample_count, 1000000ULL);
    flush();

    size_t written = 0;
    (void)drain_output(out_samples, sample_count, written);
    if (written < sample_count) {
        std::memset(out_samples + written, 0, (sample_count - written) * sizeof(float));
    }
    pending_output_.clear();
    pending_output_read_index_ = 0;
}

void HybridAECProcessor::apply_initial_alignment_if_ready() {
    if (alignment_applied_ || !has_mic_origin_ || !has_ref_origin_) {
        return;
    }
    alignment_applied_ = true;

    // Align stream origins using exact host timestamps (16 kHz = 16 samples/ms).
    if (mic_origin_ns_ > ref_origin_ns_) {
        const uint64_t delta_ns = mic_origin_ns_ - ref_origin_ns_;
        const double raw_shift = static_cast<double>(delta_ns) * static_cast<double>(kSampleRate) / 1e9;
        const size_t shift_samples = static_cast<size_t>(std::llround(raw_shift));
        if (shift_samples > 0u) {
            const size_t avail_ref = ref_queue_.size() - ref_read_index_;
            if (shift_samples < avail_ref) {
                ref_read_index_ += shift_samples;
            } else {
                // Mic started significantly after ref; keep ref synced to mic start.
                ref_queue_.clear();
                ref_read_index_ = 0;
            }
        }
    } else if (ref_origin_ns_ > mic_origin_ns_) {
        const uint64_t delta_ns = ref_origin_ns_ - mic_origin_ns_;
        const double raw_pad = static_cast<double>(delta_ns) * static_cast<double>(kSampleRate) / 1e9;
        const size_t pad_samples = (std::min)(
            static_cast<size_t>(kSampleRate / 2),
            static_cast<size_t>(std::llround(raw_pad))
        );
        if (pad_samples > 0u) {
            ref_queue_.insert(
                ref_queue_.begin() + static_cast<ptrdiff_t>(ref_read_index_),
                pad_samples,
                0.0f
            );
        }
    }
}

void HybridAECProcessor::drain_aligned_pairs(bool allow_zero_pad_ref) {
    while (true) {
        const size_t avail_mic = mic_queue_.size() - mic_read_index_;
        const size_t avail_ref = ref_queue_.size() - ref_read_index_;
        if (avail_mic < kAec3FrameSize) {
            break;
        }
        if (avail_ref < kAec3FrameSize) {
            // Allow up to ~30 ms waiting for the next reference callback before zero-padding
            if (!allow_zero_pad_ref && avail_mic < kAec3FrameSize * 4u) {
                break;
            }
        }

        for (size_t i = 0; i < kAec3FrameSize; ++i) {
            mic_frame_buf_[i] = mic_queue_[mic_read_index_ + i];
            ref_frame_buf_[i] = (ref_read_index_ + i < ref_queue_.size())
                ? ref_queue_[ref_read_index_ + i]
                : 0.0f;
        }
        mic_read_index_ += kAec3FrameSize;
        ref_read_index_ = (std::min)(ref_queue_.size(), ref_read_index_ + kAec3FrameSize);

        process_single_10ms_pair(mic_frame_buf_.data(), ref_frame_buf_.data(), kAec3FrameSize);
    }

    compact_queues();
}

void HybridAECProcessor::process_single_10ms_pair(
    const float* mic_frame,
    const float* ref_frame,
    size_t real_sample_count
) {
    // Measure reference RMS for smart digital-silence bypass
    const float ref_rms = vec_rms(ref_frame, kAec3FrameSize);

    if (ref_rms >= kSilenceRmsThreshold) {
        has_seen_audible_ref_ = true;
        hangover_frames_remaining_ = kActiveHangoverFrames;
    } else if (hangover_frames_remaining_ > 0) {
        --hangover_frames_remaining_;
    }

    // Smart bypass: if no audible speaker audio has played yet, pass raw mic through bit-identically.
    if (!has_seen_audible_ref_) {
        pending_output_.insert(pending_output_.end(), mic_frame, mic_frame + real_sample_count);
        return;
    }

    // Stage 1: Optional WebRTC AEC3 pure linear echo cancellation
    int32_t delay_ms = kBaselineRenderDelayMs;
    if (aec3_handle_ && has_aec3_vtable_ && aec3_vtable_.process_frame) {
        delay_ms = aec3_vtable_.process_frame(
            aec3_handle_,
            ref_frame,
            mic_frame,
            aec3_out_frame_.data()
        );
    } else {
        std::memcpy(aec3_out_frame_.data(), mic_frame, kAec3FrameSize * sizeof(float));
    }

    // If DTLN-128 engine was not provided, degrade gracefully to Stage-1 linear output
    if (!dtln_engine_) {
        pending_output_.insert(
            pending_output_.end(),
            aec3_out_frame_.data(),
            aec3_out_frame_.data() + real_sample_count
        );
        return;
    }

    // Align Stage-2 reference if external speakers introduce > 12 ms extra render buffer delay (> 28 ms total)
    const int32_t extra_delay_ms = (delay_ms > kBaselineRenderDelayMs)
        ? (delay_ms - kBaselineRenderDelayMs)
        : 0;
    const size_t target_extra_samples = (extra_delay_ms > 12)
        ? (std::min)(static_cast<size_t>(kSampleRate / 2), static_cast<size_t>(extra_delay_ms) * 16u)
        : 0u;

    const float* stage2_ref_ptr = ref_frame;
    if (target_extra_samples > 0u || current_extra_delay_samples_ != 0u) {
        apply_stage2_ref_delay(ref_frame, kAec3FrameSize, target_extra_samples, delayed_ref_frame_.data());
        stage2_ref_ptr = delayed_ref_frame_.data();
    }

    if (!dtln_primed_) {
        dtln_primed_ = true;
        // Match DTLN offline zero-padding (384 leading zeros -> discard first 384 emitted samples)
        linear_queue_.insert(linear_queue_.end(), kDtlnLookaheadSamples, 0.0f);
        stage2_ref_queue_.insert(stage2_ref_queue_.end(), kDtlnLookaheadSamples, 0.0f);
        dtln_discard_remaining_ = kDtlnLookaheadSamples;
    }

    linear_queue_.insert(
        linear_queue_.end(),
        aec3_out_frame_.data(),
        aec3_out_frame_.data() + real_sample_count
    );
    stage2_ref_queue_.insert(
        stage2_ref_queue_.end(),
        stage2_ref_ptr,
        stage2_ref_ptr + real_sample_count
    );
    total_fed_to_pipeline_ += real_sample_count;

    hop_output_scratch_.clear();
    while ((linear_queue_.size() - linear_read_index_) >= kDtlnHopSize &&
           (stage2_ref_queue_.size() - stage2_ref_read_index_) >= kDtlnHopSize) {
        dtln_engine_->process_hop(
            linear_queue_.data() + linear_read_index_,
            stage2_ref_queue_.data() + stage2_ref_read_index_,
            dtln_out_hop_.data(),
            dtln_state_
        );
        linear_read_index_ += kDtlnHopSize;
        stage2_ref_read_index_ += kDtlnHopSize;
        append_with_initial_discard(dtln_out_hop_.data(), kDtlnHopSize, hop_output_scratch_);
    }

    const size_t max_allowed = (total_fed_to_pipeline_ > total_emitted_from_pipeline_)
        ? (total_fed_to_pipeline_ - total_emitted_from_pipeline_)
        : 0u;
    const size_t emit_count = (std::min)(hop_output_scratch_.size(), max_allowed);
    if (emit_count > 0u) {
        pending_output_.insert(
            pending_output_.end(),
            hop_output_scratch_.begin(),
            hop_output_scratch_.begin() + static_cast<ptrdiff_t>(emit_count)
        );
        total_emitted_from_pipeline_ += emit_count;
    }
}

void HybridAECProcessor::apply_stage2_ref_delay(
    const float* frame,
    size_t frame_len,
    size_t extra_delay_samples,
    float* out_frame
) {
    if (extra_delay_samples == 0u) {
        if (current_extra_delay_samples_ != 0u) {
            current_extra_delay_samples_ = 0;
            stage2_delay_line_.clear();
            stage2_delay_line_index_ = 0;
        }
        std::memcpy(out_frame, frame, frame_len * sizeof(float));
        return;
    }

    if (extra_delay_samples != current_extra_delay_samples_) {
        current_extra_delay_samples_ = extra_delay_samples;
        stage2_delay_line_.assign(extra_delay_samples, 0.0f);
        stage2_delay_line_index_ = 0;
    }

    const size_t cap = stage2_delay_line_.size();
    for (size_t i = 0; i < frame_len; ++i) {
        out_frame[i] = stage2_delay_line_[stage2_delay_line_index_];
        stage2_delay_line_[stage2_delay_line_index_] = frame[i];
        ++stage2_delay_line_index_;
        if (stage2_delay_line_index_ == cap) {
            stage2_delay_line_index_ = 0;
        }
    }
}

void HybridAECProcessor::append_with_initial_discard(
    const float* hop,
    size_t hop_len,
    std::vector<float>& dst
) {
    if (dtln_discard_remaining_ >= hop_len) {
        dtln_discard_remaining_ -= hop_len;
        return;
    }
    if (dtln_discard_remaining_ > 0u) {
        dst.insert(dst.end(), hop + dtln_discard_remaining_, hop + hop_len);
        dtln_discard_remaining_ = 0;
        return;
    }
    dst.insert(dst.end(), hop, hop + hop_len);
}

void HybridAECProcessor::compact_queues() {
    if (mic_read_index_ > 4096u) {
        mic_queue_.erase(
            mic_queue_.begin(),
            mic_queue_.begin() + static_cast<ptrdiff_t>(mic_read_index_)
        );
        mic_read_index_ = 0;
    }
    if (ref_read_index_ > 4096u) {
        ref_queue_.erase(
            ref_queue_.begin(),
            ref_queue_.begin() + static_cast<ptrdiff_t>(ref_read_index_)
        );
        ref_read_index_ = 0;
    }
    if (linear_read_index_ > 2048u) {
        linear_queue_.erase(
            linear_queue_.begin(),
            linear_queue_.begin() + static_cast<ptrdiff_t>(linear_read_index_)
        );
        linear_read_index_ = 0;
    }
    if (stage2_ref_read_index_ > 2048u) {
        stage2_ref_queue_.erase(
            stage2_ref_queue_.begin(),
            stage2_ref_queue_.begin() + static_cast<ptrdiff_t>(stage2_ref_read_index_)
        );
        stage2_ref_read_index_ = 0;
    }
}

}  // namespace vm_dsp
