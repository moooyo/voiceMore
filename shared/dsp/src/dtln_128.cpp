#include "dtln_128.hpp"

#include "math_kernels.hpp"
#include "safetensors_loader.hpp"

#include <cmath>
#include <cstring>

namespace vm_dsp {

void DTLN128State::reset() noexcept {
    in_buffer.fill(0.0f);
    lpb_buffer.fill(0.0f);
    out_buffer.fill(0.0f);
    s1_h1.fill(0.0f);
    s1_c1.fill(0.0f);
    s1_h2.fill(0.0f);
    s1_c2.fill(0.0f);
    s2_h1.fill(0.0f);
    s2_c1.fill(0.0f);
    s2_h2.fill(0.0f);
    s2_c2.fill(0.0f);
}

namespace {

bool require_dtln_tensor(
    const TensorMap& tensors,
    const char* key,
    size_t expected_count,
    std::vector<float>& dst,
    std::string* err
) {
    const auto it = tensors.find(key);
    if (it == tensors.end() || it->second.values.size() != expected_count) {
        if (err) {
            *err = std::string("Missing or malformed DTLN-128 tensor: ") + key;
        }
        return false;
    }
    dst = it->second.values;
    return true;
}

}  // namespace

bool DTLN128Engine::load_tensors(const TensorMap& tensors, std::string* err) {
    return require_dtln_tensor(tensors, "s1.ln_in.gamma", 257, s1_ln_in_gamma_, err) &&
           require_dtln_tensor(tensors, "s1.ln_in.beta", 257, s1_ln_in_beta_, err) &&
           require_dtln_tensor(tensors, "s1.ln_lpb.gamma", 257, s1_ln_lpb_gamma_, err) &&
           require_dtln_tensor(tensors, "s1.ln_lpb.beta", 257, s1_ln_lpb_beta_, err) &&
           require_dtln_tensor(tensors, "s1.lstm1.Wx", 512 * 514, s1_lstm1_wx_, err) &&
           require_dtln_tensor(tensors, "s1.lstm1.Wh", 512 * 128, s1_lstm1_wh_, err) &&
           require_dtln_tensor(tensors, "s1.lstm1.b", 512, s1_lstm1_b_, err) &&
           require_dtln_tensor(tensors, "s1.lstm2.Wx", 512 * 128, s1_lstm2_wx_, err) &&
           require_dtln_tensor(tensors, "s1.lstm2.Wh", 512 * 128, s1_lstm2_wh_, err) &&
           require_dtln_tensor(tensors, "s1.lstm2.b", 512, s1_lstm2_b_, err) &&
           require_dtln_tensor(tensors, "s1.dense.W", 257 * 128, s1_dense_w_, err) &&
           require_dtln_tensor(tensors, "s1.dense.b", 257, s1_dense_b_, err) &&
           require_dtln_tensor(tensors, "s2.enc.W", 512 * 512, s2_enc_w_, err) &&
           require_dtln_tensor(tensors, "s2.ln_in.gamma", 512, s2_ln_in_gamma_, err) &&
           require_dtln_tensor(tensors, "s2.ln_in.beta", 512, s2_ln_in_beta_, err) &&
           require_dtln_tensor(tensors, "s2.ln_lpb.gamma", 512, s2_ln_lpb_gamma_, err) &&
           require_dtln_tensor(tensors, "s2.ln_lpb.beta", 512, s2_ln_lpb_beta_, err) &&
           require_dtln_tensor(tensors, "s2.lstm1.Wx", 512 * 1024, s2_lstm1_wx_, err) &&
           require_dtln_tensor(tensors, "s2.lstm1.Wh", 512 * 128, s2_lstm1_wh_, err) &&
           require_dtln_tensor(tensors, "s2.lstm1.b", 512, s2_lstm1_b_, err) &&
           require_dtln_tensor(tensors, "s2.lstm2.Wx", 512 * 128, s2_lstm2_wx_, err) &&
           require_dtln_tensor(tensors, "s2.lstm2.Wh", 512 * 128, s2_lstm2_wh_, err) &&
           require_dtln_tensor(tensors, "s2.lstm2.b", 512, s2_lstm2_b_, err) &&
           require_dtln_tensor(tensors, "s2.dense.W", 512 * 128, s2_dense_w_, err) &&
           require_dtln_tensor(tensors, "s2.dense.b", 512, s2_dense_b_, err) &&
           require_dtln_tensor(tensors, "s2.dec.W", 512 * 512, s2_dec_w_, err);
}

bool DTLN128Engine::load_from_file(const char* utf8_path, std::string* err) {
    TensorMap tensors;
    if (!parse_safetensors_file(utf8_path, tensors, err)) {
        return false;
    }
    return load_tensors(tensors, err);
}

bool DTLN128Engine::load_from_memory(const uint8_t* data, size_t byte_len, std::string* err) {
    TensorMap tensors;
    if (!parse_safetensors_memory(data, byte_len, tensors, err)) {
        return false;
    }
    return load_tensors(tensors, err);
}

void DTLN128Engine::log_power_layer_norm(
    const float* mag,
    size_t n,
    const float* gamma,
    const float* beta,
    float* dst
) noexcept {
    double sum = 0.0;
    for (size_t i = 0; i < n; ++i) {
        const float v = std::log(mag[i] * mag[i] + kNormEps);
        dst[i] = v;
        sum += static_cast<double>(v);
    }
    const double mean = sum / static_cast<double>(n);
    double var_sum = 0.0;
    for (size_t i = 0; i < n; ++i) {
        const double d = static_cast<double>(dst[i]) - mean;
        dst[i] = static_cast<float>(d);
        var_sum += d * d;
    }
    const float inv_std = static_cast<float>(1.0 / std::sqrt(var_sum / static_cast<double>(n) + static_cast<double>(kNormEps)));
    for (size_t i = 0; i < n; ++i) {
        dst[i] = dst[i] * inv_std * gamma[i] + beta[i];
    }
}

void DTLN128Engine::layer_norm(
    const float* src,
    size_t n,
    const float* gamma,
    const float* beta,
    float* dst
) noexcept {
    double sum = 0.0;
    for (size_t i = 0; i < n; ++i) {
        sum += static_cast<double>(src[i]);
    }
    const double mean = sum / static_cast<double>(n);
    double var_sum = 0.0;
    for (size_t i = 0; i < n; ++i) {
        const double d = static_cast<double>(src[i]) - mean;
        dst[i] = static_cast<float>(d);
        var_sum += d * d;
    }
    const float inv_std = static_cast<float>(1.0 / std::sqrt(var_sum / static_cast<double>(n) + static_cast<double>(kNormEps)));
    for (size_t i = 0; i < n; ++i) {
        dst[i] = dst[i] * inv_std * gamma[i] + beta[i];
    }
}

void DTLN128Engine::step_lstm(
    const float* x,
    size_t x_count,
    float* h,
    float* c,
    const float* wx,
    const float* wh,
    const float* bias,
    float* gates,
    float* wh_gates
) noexcept {
    constexpr size_t kGateCount = kHiddenSize * 4u;
    gemv(wx, x, gates, kGateCount, x_count);
    gemv(wh, h, wh_gates, kGateCount, kHiddenSize);
    vec_add(gates, wh_gates, gates, kGateCount);
    vec_add(gates, bias, gates, kGateCount);

    // Gate order verified against DTLN-aec TFLite graph: [i, f, g, o]
    for (size_t k = 0; k < kHiddenSize; ++k) {
        const float i_gate = 1.0f / (1.0f + std::exp(-gates[k]));
        const float f_gate = 1.0f / (1.0f + std::exp(-gates[kHiddenSize + k]));
        const float g_gate = std::tanh(gates[kHiddenSize * 2u + k]);
        const float o_gate = 1.0f / (1.0f + std::exp(-gates[kHiddenSize * 3u + k]));
        const float c_new = f_gate * c[k] + i_gate * g_gate;
        c[k] = c_new;
        h[k] = o_gate * std::tanh(c_new);
    }
}

void DTLN128Engine::apply_sigmoid_in_place(float* values, size_t n) noexcept {
    for (size_t i = 0; i < n; ++i) {
        values[i] = 1.0f / (1.0f + std::exp(-values[i]));
    }
}

void DTLN128Engine::process_hop(
    const float* near_hop,
    const float* ref_hop,
    float* out_hop,
    DTLN128State& state
) const noexcept {
    constexpr size_t kShift = kBlockShift;
    constexpr size_t kKeep = kBlockLen - kShift;  // 384

    // Shift rolling 512-sample input buffers by 128 samples
    std::memmove(state.in_buffer.data(), state.in_buffer.data() + kShift, kKeep * sizeof(float));
    std::memcpy(state.in_buffer.data() + kKeep, near_hop, kShift * sizeof(float));

    std::memmove(state.lpb_buffer.data(), state.lpb_buffer.data() + kShift, kKeep * sizeof(float));
    std::memcpy(state.lpb_buffer.data() + kKeep, ref_hop, kShift * sizeof(float));

    // 1. Forward 512-point real FFT on near and ref blocks
    fft_.forward(state.in_buffer.data(), state.in_re.data(), state.in_im.data(), state.in_mag.data(), state.fft_scratch);
    fft_.forward(state.lpb_buffer.data(), state.lpb_re.data(), state.lpb_im.data(), state.lpb_mag.data(), state.fft_scratch);

    // 2. Stage 1: log(mag^2 + eps) -> Instant LayerNorm -> concat[514] -> 2x LSTM(128) -> Dense(257) -> sigmoid
    log_power_layer_norm(state.in_mag.data(), kFftBins, s1_ln_in_gamma_.data(), s1_ln_in_beta_.data(), state.s1_concat.data());
    log_power_layer_norm(state.lpb_mag.data(), kFftBins, s1_ln_lpb_gamma_.data(), s1_ln_lpb_beta_.data(), state.s1_concat.data() + kFftBins);

    step_lstm(
        state.s1_concat.data(), 514u,
        state.s1_h1.data(), state.s1_c1.data(),
        s1_lstm1_wx_.data(), s1_lstm1_wh_.data(), s1_lstm1_b_.data(),
        state.gates.data(), state.wh_gates.data()
    );
    step_lstm(
        state.s1_h1.data(), 128u,
        state.s1_h2.data(), state.s1_c2.data(),
        s1_lstm2_wx_.data(), s1_lstm2_wh_.data(), s1_lstm2_b_.data(),
        state.gates.data(), state.wh_gates.data()
    );

    gemv_add_bias(s1_dense_w_.data(), state.s1_h2.data(), s1_dense_b_.data(), state.s1_mask.data(), kFftBins, 128u);
    apply_sigmoid_in_place(state.s1_mask.data(), kFftBins);

    // 3. Apply Stage-1 frequency mask and inverse real FFT -> est_time[512]
    for (size_t k = 0; k < kFftBins; ++k) {
        const float m = state.s1_mask[k];
        state.in_re[k] *= m;
        state.in_im[k] *= m;
    }
    fft_.inverse(state.in_re.data(), state.in_im.data(), state.est_time.data(), state.fft_scratch);

    // 4. Stage 2: Shared encoder -> Instant LayerNorm -> concat[1024] -> 2x LSTM(128) -> Dense(512) -> sigmoid -> mask -> decoder
    gemv(s2_enc_w_.data(), state.est_time.data(), state.enc_in.data(), kBlockLen, kBlockLen);
    gemv(s2_enc_w_.data(), state.lpb_buffer.data(), state.enc_lpb.data(), kBlockLen, kBlockLen);

    layer_norm(state.enc_in.data(), kBlockLen, s2_ln_in_gamma_.data(), s2_ln_in_beta_.data(), state.s2_concat.data());
    layer_norm(state.enc_lpb.data(), kBlockLen, s2_ln_lpb_gamma_.data(), s2_ln_lpb_beta_.data(), state.s2_concat.data() + kBlockLen);

    step_lstm(
        state.s2_concat.data(), 1024u,
        state.s2_h1.data(), state.s2_c1.data(),
        s2_lstm1_wx_.data(), s2_lstm1_wh_.data(), s2_lstm1_b_.data(),
        state.gates.data(), state.wh_gates.data()
    );
    step_lstm(
        state.s2_h1.data(), 128u,
        state.s2_h2.data(), state.s2_c2.data(),
        s2_lstm2_wx_.data(), s2_lstm2_wh_.data(), s2_lstm2_b_.data(),
        state.gates.data(), state.wh_gates.data()
    );

    gemv_add_bias(s2_dense_w_.data(), state.s2_h2.data(), s2_dense_b_.data(), state.s2_mask.data(), kBlockLen, 128u);
    apply_sigmoid_in_place(state.s2_mask.data(), kBlockLen);

    vec_mul(state.enc_in.data(), state.s2_mask.data(), state.masked_enc.data(), kBlockLen);
    gemv(s2_dec_w_.data(), state.masked_enc.data(), state.out_block.data(), kBlockLen, kBlockLen);

    // 5. Overlap-add and emit leading 128 samples
    float* out_buf = state.out_buffer.data();
    std::memmove(out_buf, out_buf + kShift, kKeep * sizeof(float));
    std::memset(out_buf + kKeep, 0, kShift * sizeof(float));
    vec_add(out_buf, state.out_block.data(), out_buf, kBlockLen);
    std::memcpy(out_hop, out_buf, kShift * sizeof(float));
}

void DTLN128Engine::process_offline(
    const float* near_samples,
    const float* ref_samples,
    size_t sample_count,
    float* out_samples
) const {
    if (sample_count == 0u || !near_samples || !ref_samples || !out_samples) {
        return;
    }

    constexpr size_t kPadCount = kBlockLen - kBlockShift;  // 384 samples
    const size_t padded_len = kPadCount + sample_count + kPadCount;
    std::vector<float> near_padded(padded_len, 0.0f);
    std::vector<float> ref_padded(padded_len, 0.0f);
    std::memcpy(near_padded.data() + kPadCount, near_samples, sample_count * sizeof(float));
    std::memcpy(ref_padded.data() + kPadCount, ref_samples, sample_count * sizeof(float));

    DTLN128State state;
    const size_t num_blocks = (padded_len - kPadCount) / kBlockShift;
    std::vector<float> out_all(padded_len, 0.0f);

    for (size_t idx = 0; idx < num_blocks; ++idx) {
        const size_t off = idx * kBlockShift;
        process_hop(
            near_padded.data() + off,
            ref_padded.data() + off,
            out_all.data() + off,
            state
        );
    }

    std::memcpy(out_samples, out_all.data() + kPadCount, sample_count * sizeof(float));
    const float peak = vec_max_abs(out_samples, sample_count);
    if (peak > 1.0f) {
        const float scale = 0.99f / peak;
        for (size_t i = 0; i < sample_count; ++i) {
            out_samples[i] *= scale;
        }
    }
}

}  // namespace vm_dsp
