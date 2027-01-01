#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace vm_dsp {

struct SileroVADState {
    static constexpr size_t kContextSize = 64;
    static constexpr size_t kHiddenSize = 128;

    std::array<float, kContextSize> context{};
    std::array<float, kHiddenSize> hidden{};
    std::array<float, kHiddenSize> cell{};
    bool has_lstm_state = false;

    // Pre-allocated inference scratch buffers so feed() performs zero heap allocations.
    std::array<float, 640> window{};
    std::array<float, 4 * 256> stft_cols{};
    std::array<float, 4 * 258> stft_out{};
    std::array<float, 4 * 129> mag{};
    std::array<float, 4 * 387> conv_cols{};
    std::array<float, 4 * 128> h1{};
    std::array<float, 2 * 64> h2{};
    std::array<float, 1 * 64> h3{};
    std::array<float, 1 * 128> h4{};
    std::array<float, 512> wx_out{};
    std::array<float, 512> ifgo{};
    std::array<float, 512> hh{};
    std::array<float, kHiddenSize> relu_hidden{};

    void reset() noexcept;
};

class SileroVADEngine {
public:
    static constexpr int kSampleRate = 16000;
    static constexpr size_t kFrameSize = 512;
    static constexpr size_t kContextSize = 64;
    static constexpr size_t kReflectPad = 64;
    static constexpr size_t kHiddenSize = 128;

    bool load_from_file(const char* utf8_path, std::string* err = nullptr);
    bool load_from_memory(const uint8_t* data, size_t byte_len, std::string* err = nullptr);

    // Evaluates one 512-sample (32 ms) 16 kHz mono frame and advances state.
    // Returns speech probability in (0, 1). Performs zero heap allocations.
    float feed(const float* frame_512, SileroVADState& state) const noexcept;

private:
    static void conv1d_relu(
        const float* input,
        size_t length,
        size_t in_channels,
        const float* weight_t,
        const float* bias,
        size_t out_channels,
        size_t kernel_size,
        size_t stride,
        size_t pad,
        float* cols_scratch,
        float* out
    ) noexcept;

    // Pre-transposed weights [inDim, outC] matching SileroVADEngine.swift
    std::vector<float> stft_weight_t_;   // [256, 258]
    std::vector<float> conv1_weight_t_;  // [387, 128]
    std::vector<float> conv1_bias_;      // [128]
    std::vector<float> conv2_weight_t_;  // [384, 64]
    std::vector<float> conv2_bias_;      // [64]
    std::vector<float> conv3_weight_t_;  // [192, 64]
    std::vector<float> conv3_bias_;      // [64]
    std::vector<float> conv4_weight_t_;  // [192, 128]
    std::vector<float> conv4_bias_;      // [128]
    std::vector<float> lstm_wx_t_;       // [128, 512]
    std::vector<float> lstm_wh_t_;       // [128, 512]
    std::vector<float> lstm_bias_;       // [512]
    std::vector<float> final_weight_;    // [128]
    float final_bias_ = 0.0f;
};

}  // namespace vm_dsp
