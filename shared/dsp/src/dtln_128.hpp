#pragma once

#include "fft512.hpp"
#include "safetensors_loader.hpp"

#include <array>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace vm_dsp {

struct DTLN128State {
    static constexpr size_t kBlockLen = 512;
    static constexpr size_t kBlockShift = 128;
    static constexpr size_t kFftBins = 257;
    static constexpr size_t kHiddenSize = 128;

    // Rolling STFT input/output overlap-add buffers
    std::array<float, kBlockLen> in_buffer{};
    std::array<float, kBlockLen> lpb_buffer{};
    std::array<float, kBlockLen> out_buffer{};

    // Stage 1 LSTM states
    std::array<float, kHiddenSize> s1_h1{};
    std::array<float, kHiddenSize> s1_c1{};
    std::array<float, kHiddenSize> s1_h2{};
    std::array<float, kHiddenSize> s1_c2{};

    // Stage 2 LSTM states
    std::array<float, kHiddenSize> s2_h1{};
    std::array<float, kHiddenSize> s2_c1{};
    std::array<float, kHiddenSize> s2_h2{};
    std::array<float, kHiddenSize> s2_c2{};

    // Pre-allocated FFT & neural scratch buffers (zero heap allocations in process_hop)
    FFT512::Scratch fft_scratch{};
    std::array<float, kFftBins> in_re{};
    std::array<float, kFftBins> in_im{};
    std::array<float, kFftBins> lpb_re{};
    std::array<float, kFftBins> lpb_im{};
    std::array<float, kFftBins> in_mag{};
    std::array<float, kFftBins> lpb_mag{};
    std::array<float, kFftBins * 2> s1_concat{};
    std::array<float, kHiddenSize * 4> gates{};
    std::array<float, kHiddenSize * 4> wh_gates{};
    std::array<float, kFftBins> s1_mask{};
    std::array<float, kBlockLen> est_time{};
    std::array<float, kBlockLen> enc_in{};
    std::array<float, kBlockLen> enc_lpb{};
    std::array<float, kBlockLen * 2> s2_concat{};
    std::array<float, kBlockLen> s2_mask{};
    std::array<float, kBlockLen> masked_enc{};
    std::array<float, kBlockLen> out_block{};

    void reset() noexcept;
};

class DTLN128Engine {
public:
    static constexpr int kSampleRate = 16000;
    static constexpr size_t kBlockLen = DTLN128State::kBlockLen;
    static constexpr size_t kBlockShift = DTLN128State::kBlockShift;
    static constexpr size_t kFftBins = DTLN128State::kFftBins;
    static constexpr size_t kHiddenSize = DTLN128State::kHiddenSize;
    static constexpr float kNormEps = 1e-7f;

    bool load_from_file(const char* utf8_path, std::string* err = nullptr);
    bool load_from_memory(const uint8_t* data, size_t byte_len, std::string* err = nullptr);

    // Processes one 128-sample (8 ms) hop. Performs zero heap allocations.
    void process_hop(
        const float* near_hop,
        const float* ref_hop,
        float* out_hop,
        DTLN128State& state
    ) const noexcept;

    // Evaluates a complete 16 kHz utterance offline (384-sample leading/trailing zero padding).
    void process_offline(
        const float* near_samples,
        const float* ref_samples,
        size_t sample_count,
        float* out_samples
    ) const;

private:
    bool load_tensors(const TensorMap& tensors, std::string* err);

    static void log_power_layer_norm(
        const float* mag,
        size_t n,
        const float* gamma,
        const float* beta,
        float* dst
    ) noexcept;

    static void layer_norm(
        const float* src,
        size_t n,
        const float* gamma,
        const float* beta,
        float* dst
    ) noexcept;

    static void step_lstm(
        const float* x,
        size_t x_count,
        float* h,
        float* c,
        const float* wx,
        const float* wh,
        const float* bias,
        float* gates,
        float* wh_gates
    ) noexcept;

    static void apply_sigmoid_in_place(float* values, size_t n) noexcept;

    FFT512 fft_{};

    // Stage 1 weights (row-major [outDim, inDim])
    std::vector<float> s1_ln_in_gamma_;    // [257]
    std::vector<float> s1_ln_in_beta_;     // [257]
    std::vector<float> s1_ln_lpb_gamma_;   // [257]
    std::vector<float> s1_ln_lpb_beta_;    // [257]
    std::vector<float> s1_lstm1_wx_;       // [512, 514]
    std::vector<float> s1_lstm1_wh_;       // [512, 128]
    std::vector<float> s1_lstm1_b_;        // [512]
    std::vector<float> s1_lstm2_wx_;       // [512, 128]
    std::vector<float> s1_lstm2_wh_;       // [512, 128]
    std::vector<float> s1_lstm2_b_;        // [512]
    std::vector<float> s1_dense_w_;        // [257, 128]
    std::vector<float> s1_dense_b_;        // [257]

    // Stage 2 weights
    std::vector<float> s2_enc_w_;          // [512, 512]
    std::vector<float> s2_ln_in_gamma_;    // [512]
    std::vector<float> s2_ln_in_beta_;     // [512]
    std::vector<float> s2_ln_lpb_gamma_;   // [512]
    std::vector<float> s2_ln_lpb_beta_;    // [512]
    std::vector<float> s2_lstm1_wx_;       // [512, 1024]
    std::vector<float> s2_lstm1_wh_;       // [512, 128]
    std::vector<float> s2_lstm1_b_;        // [512]
    std::vector<float> s2_lstm2_wx_;       // [512, 128]
    std::vector<float> s2_lstm2_wh_;       // [512, 128]
    std::vector<float> s2_lstm2_b_;        // [512]
    std::vector<float> s2_dense_w_;        // [512, 128]
    std::vector<float> s2_dense_b_;        // [512]
    std::vector<float> s2_dec_w_;          // [512, 512]
};

}  // namespace vm_dsp
