#include "silero_vad.hpp"

#include "math_kernels.hpp"
#include "safetensors_loader.hpp"

#include <cmath>
#include <cstring>

namespace vm_dsp {

void SileroVADState::reset() noexcept {
    context.fill(0.0f);
    hidden.fill(0.0f);
    cell.fill(0.0f);
    has_lstm_state = false;
}

namespace {

bool require_tensor(
    const TensorMap& tensors,
    const char* key,
    size_t expected_count,
    const std::vector<float>** out_values,
    std::string* err
) {
    const auto it = tensors.find(key);
    if (it == tensors.end() || it->second.values.size() != expected_count) {
        if (err) {
            *err = std::string("Missing or malformed Silero VAD tensor: ") + key;
        }
        return false;
    }
    *out_values = &it->second.values;
    return true;
}

}  // namespace

bool SileroVADEngine::load_from_file(const char* utf8_path, std::string* err) {
    TensorMap tensors;
    if (!parse_safetensors_file(utf8_path, tensors, err)) {
        return false;
    }
    const std::vector<float>* stft_w = nullptr;
    const std::vector<float>* c1_w = nullptr;
    const std::vector<float>* c1_b = nullptr;
    const std::vector<float>* c2_w = nullptr;
    const std::vector<float>* c2_b = nullptr;
    const std::vector<float>* c3_w = nullptr;
    const std::vector<float>* c3_b = nullptr;
    const std::vector<float>* c4_w = nullptr;
    const std::vector<float>* c4_b = nullptr;
    const std::vector<float>* wx = nullptr;
    const std::vector<float>* wh = nullptr;
    const std::vector<float>* l_bias = nullptr;
    const std::vector<float>* f_w = nullptr;
    const std::vector<float>* f_b = nullptr;

    if (!require_tensor(tensors, "vad_16k.stft_conv.weight", 258 * 256, &stft_w, err) ||
        !require_tensor(tensors, "vad_16k.conv1.weight", 128 * 3 * 129, &c1_w, err) ||
        !require_tensor(tensors, "vad_16k.conv1.bias", 128, &c1_b, err) ||
        !require_tensor(tensors, "vad_16k.conv2.weight", 64 * 3 * 128, &c2_w, err) ||
        !require_tensor(tensors, "vad_16k.conv2.bias", 64, &c2_b, err) ||
        !require_tensor(tensors, "vad_16k.conv3.weight", 64 * 3 * 64, &c3_w, err) ||
        !require_tensor(tensors, "vad_16k.conv3.bias", 64, &c3_b, err) ||
        !require_tensor(tensors, "vad_16k.conv4.weight", 128 * 3 * 64, &c4_w, err) ||
        !require_tensor(tensors, "vad_16k.conv4.bias", 128, &c4_b, err) ||
        !require_tensor(tensors, "vad_16k.lstm.Wx", 512 * 128, &wx, err) ||
        !require_tensor(tensors, "vad_16k.lstm.Wh", 512 * 128, &wh, err) ||
        !require_tensor(tensors, "vad_16k.lstm.bias", 512, &l_bias, err) ||
        !require_tensor(tensors, "vad_16k.final_conv.weight", 128, &f_w, err) ||
        !require_tensor(tensors, "vad_16k.final_conv.bias", 1, &f_b, err)) {
        return false;
    }

    stft_weight_t_  = transpose_matrix(*stft_w, 258, 256);
    conv1_weight_t_ = transpose_matrix(*c1_w, 128, 387);
    conv1_bias_     = *c1_b;
    conv2_weight_t_ = transpose_matrix(*c2_w, 64, 384);
    conv2_bias_     = *c2_b;
    conv3_weight_t_ = transpose_matrix(*c3_w, 64, 192);
    conv3_bias_     = *c3_b;
    conv4_weight_t_ = transpose_matrix(*c4_w, 128, 192);
    conv4_bias_     = *c4_b;
    lstm_wx_t_      = transpose_matrix(*wx, 512, 128);
    lstm_wh_t_      = transpose_matrix(*wh, 512, 128);
    lstm_bias_      = *l_bias;
    final_weight_   = *f_w;
    final_bias_     = (*f_b)[0];
    return true;
}

bool SileroVADEngine::load_from_memory(const uint8_t* data, size_t byte_len, std::string* err) {
    TensorMap tensors;
    if (!parse_safetensors_memory(data, byte_len, tensors, err)) {
        return false;
    }
    const std::vector<float>* stft_w = nullptr;
    const std::vector<float>* c1_w = nullptr;
    const std::vector<float>* c1_b = nullptr;
    const std::vector<float>* c2_w = nullptr;
    const std::vector<float>* c2_b = nullptr;
    const std::vector<float>* c3_w = nullptr;
    const std::vector<float>* c3_b = nullptr;
    const std::vector<float>* c4_w = nullptr;
    const std::vector<float>* c4_b = nullptr;
    const std::vector<float>* wx = nullptr;
    const std::vector<float>* wh = nullptr;
    const std::vector<float>* l_bias = nullptr;
    const std::vector<float>* f_w = nullptr;
    const std::vector<float>* f_b = nullptr;

    if (!require_tensor(tensors, "vad_16k.stft_conv.weight", 258 * 256, &stft_w, err) ||
        !require_tensor(tensors, "vad_16k.conv1.weight", 128 * 3 * 129, &c1_w, err) ||
        !require_tensor(tensors, "vad_16k.conv1.bias", 128, &c1_b, err) ||
        !require_tensor(tensors, "vad_16k.conv2.weight", 64 * 3 * 128, &c2_w, err) ||
        !require_tensor(tensors, "vad_16k.conv2.bias", 64, &c2_b, err) ||
        !require_tensor(tensors, "vad_16k.conv3.weight", 64 * 3 * 64, &c3_w, err) ||
        !require_tensor(tensors, "vad_16k.conv3.bias", 64, &c3_b, err) ||
        !require_tensor(tensors, "vad_16k.conv4.weight", 128 * 3 * 64, &c4_w, err) ||
        !require_tensor(tensors, "vad_16k.conv4.bias", 128, &c4_b, err) ||
        !require_tensor(tensors, "vad_16k.lstm.Wx", 512 * 128, &wx, err) ||
        !require_tensor(tensors, "vad_16k.lstm.Wh", 512 * 128, &wh, err) ||
        !require_tensor(tensors, "vad_16k.lstm.bias", 512, &l_bias, err) ||
        !require_tensor(tensors, "vad_16k.final_conv.weight", 128, &f_w, err) ||
        !require_tensor(tensors, "vad_16k.final_conv.bias", 1, &f_b, err)) {
        return false;
    }

    stft_weight_t_  = transpose_matrix(*stft_w, 258, 256);
    conv1_weight_t_ = transpose_matrix(*c1_w, 128, 387);
    conv1_bias_     = *c1_b;
    conv2_weight_t_ = transpose_matrix(*c2_w, 64, 384);
    conv2_bias_     = *c2_b;
    conv3_weight_t_ = transpose_matrix(*c3_w, 64, 192);
    conv3_bias_     = *c3_b;
    conv4_weight_t_ = transpose_matrix(*c4_w, 128, 192);
    conv4_bias_     = *c4_b;
    lstm_wx_t_      = transpose_matrix(*wx, 512, 128);
    lstm_wh_t_      = transpose_matrix(*wh, 512, 128);
    lstm_bias_      = *l_bias;
    final_weight_   = *f_w;
    final_bias_     = (*f_b)[0];
    return true;
}

void SileroVADEngine::conv1d_relu(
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
) noexcept {
    const size_t out_length = (length + 2u * pad - kernel_size) / stride + 1u;
    const size_t col_width = kernel_size * in_channels;
    std::memset(cols_scratch, 0, out_length * col_width * sizeof(float));

    for (size_t t = 0; t < out_length; ++t) {
        const ptrdiff_t in_base = static_cast<ptrdiff_t>(t * stride) - static_cast<ptrdiff_t>(pad);
        float* dst_row = cols_scratch + t * col_width;
        for (size_t k = 0; k < kernel_size; ++k) {
            const ptrdiff_t pos = in_base + static_cast<ptrdiff_t>(k);
            if (pos >= 0 && static_cast<size_t>(pos) < length) {
                std::memcpy(
                    dst_row + k * in_channels,
                    input + static_cast<size_t>(pos) * in_channels,
                    in_channels * sizeof(float)
                );
            }
        }
    }

    gemm_nn(cols_scratch, weight_t, out, out_length, out_channels, col_width);

    for (size_t t = 0; t < out_length; ++t) {
        float* row = out + t * out_channels;
        for (size_t c = 0; c < out_channels; ++c) {
            const float v = row[c] + bias[c];
            row[c] = v > 0.0f ? v : 0.0f;
        }
    }
}

float SileroVADEngine::feed(const float* frame_512, SileroVADState& state) const noexcept {
    // 1. Prepend 64-sample context (576 samples) and right reflect-pad by 64 samples (640 samples).
    float* window = state.window.data();
    std::memcpy(window, state.context.data(), kContextSize * sizeof(float));
    std::memcpy(window + kContextSize, frame_512, kFrameSize * sizeof(float));

    constexpr size_t kBaseLen = kContextSize + kFrameSize;  // 576
    for (size_t i = 0; i < kReflectPad; ++i) {
        window[kBaseLen + i] = window[kBaseLen - 2u - i];
    }

    // Update rolling context to the last 64 samples of the current frame.
    std::memcpy(state.context.data(), frame_512 + (kFrameSize - kContextSize), kContextSize * sizeof(float));

    // 2. STFT conv1d: 4 windows of 256 samples (stride 128) -> [4, 258] -> magnitude [4, 129].
    float* stft_cols = state.stft_cols.data();
    for (size_t t = 0; t < 4u; ++t) {
        std::memcpy(stft_cols + t * 256u, window + t * 128u, 256u * sizeof(float));
    }
    gemm_nn(stft_cols, stft_weight_t_.data(), state.stft_out.data(), 4u, 258u, 256u);

    float* mag = state.mag.data();
    for (size_t t = 0; t < 4u; ++t) {
        const float* src = state.stft_out.data() + t * 258u;
        float* dst = mag + t * 129u;
        for (size_t f = 0; f < 129u; ++f) {
            const float re = src[f];
            const float im = src[129u + f];
            dst[f] = std::sqrt(re * re + im * im);
        }
    }

    // 3. Four Conv1d + ReLU blocks: [4,129] -> [4,128] -> [2,64] -> [1,64] -> [1,128].
    conv1d_relu(
        mag, 4u, 129u,
        conv1_weight_t_.data(), conv1_bias_.data(), 128u,
        3u, 1u, 1u,
        state.conv_cols.data(), state.h1.data()
    );
    conv1d_relu(
        state.h1.data(), 4u, 128u,
        conv2_weight_t_.data(), conv2_bias_.data(), 64u,
        3u, 2u, 1u,
        state.conv_cols.data(), state.h2.data()
    );
    conv1d_relu(
        state.h2.data(), 2u, 64u,
        conv3_weight_t_.data(), conv3_bias_.data(), 64u,
        3u, 2u, 1u,
        state.conv_cols.data(), state.h3.data()
    );
    conv1d_relu(
        state.h3.data(), 1u, 64u,
        conv4_weight_t_.data(), conv4_bias_.data(), 128u,
        3u, 1u, 1u,
        state.conv_cols.data(), state.h4.data()
    );

    // 4. Single-step LSTM (128 -> 128), gates ordered [i, f, g, o].
    gemm_nn(state.h4.data(), lstm_wx_t_.data(), state.wx_out.data(), 1u, 512u, 128u);
    vec_add(state.wx_out.data(), lstm_bias_.data(), state.ifgo.data(), 512u);

    if (state.has_lstm_state) {
        gemm_nn(state.hidden.data(), lstm_wh_t_.data(), state.hh.data(), 1u, 512u, 128u);
        vec_add(state.ifgo.data(), state.hh.data(), state.ifgo.data(), 512u);
    }

    const float* ifgo = state.ifgo.data();
    for (size_t j = 0; j < kHiddenSize; ++j) {
        const float gi = 1.0f / (1.0f + std::exp(-ifgo[j]));
        const float gf = 1.0f / (1.0f + std::exp(-ifgo[128u + j]));
        const float gg = std::tanh(ifgo[256u + j]);
        const float go = 1.0f / (1.0f + std::exp(-ifgo[384u + j]));

        const float next_cell = state.has_lstm_state
            ? (gf * state.cell[j] + gi * gg)
            : (gi * gg);
        const float next_hidden = go * std::tanh(next_cell);
        state.cell[j] = next_cell;
        state.hidden[j] = next_hidden;
    }
    state.has_lstm_state = true;

    // 5. Final 1x1 conv on ReLU(hidden) + sigmoid.
    for (size_t j = 0; j < kHiddenSize; ++j) {
        const float h = state.hidden[j];
        state.relu_hidden[j] = h > 0.0f ? h : 0.0f;
    }
    const float logit = dot_product(state.relu_hidden.data(), final_weight_.data(), kHiddenSize) + final_bias_;
    return 1.0f / (1.0f + std::exp(-logit));
}

}  // namespace vm_dsp
