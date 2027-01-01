#include "voicemore_dsp.h"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <string>
#include <vector>

namespace {

constexpr double kPi = 3.141592653589793238462643383279502884;

int g_passed = 0;
int g_failed = 0;

void report_fail(const char* test_name, const char* expr, const std::string& detail = "") {
    ++g_failed;
    if (detail.empty()) {
        std::fprintf(stderr, "  [FAIL] %s: %s\n", test_name, expr);
    } else {
        std::fprintf(stderr, "  [FAIL] %s: %s (%s)\n", test_name, expr, detail.c_str());
    }
}

#define CHECK(test_name, cond) \
    do { \
        if (!(cond)) { \
            report_fail(test_name, #cond); \
            return; \
        } \
    } while (0)

#define CHECK_NEAR(test_name, actual, expected, tol) \
    do { \
        const double _a = static_cast<double>(actual); \
        const double _e = static_cast<double>(expected); \
        const double _t = static_cast<double>(tol); \
        if (!std::isfinite(_a) || std::fabs(_a - _e) > _t) { \
            char _buf[160]; \
            std::snprintf(_buf, sizeof(_buf), "actual=%.8f expected=%.8f diff=%.8f tol=%.8f", _a, _e, std::fabs(_a - _e), _t); \
            report_fail(test_name, #actual " ~= " #expected, _buf); \
            return; \
        } \
    } while (0)

uint16_t read_u16_le(const uint8_t* p) {
    return static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8);
}

uint32_t read_u32_le(const uint8_t* p) {
    return static_cast<uint32_t>(p[0]) |
           (static_cast<uint32_t>(p[1]) << 8) |
           (static_cast<uint32_t>(p[2]) << 16) |
           (static_cast<uint32_t>(p[3]) << 24);
}

std::string resolve_resources_dir(int argc, char** argv) {
    if (argc >= 2 && argv[1] && argv[1][0] != '\0') {
        return std::string(argv[1]);
    }
    namespace fs = std::filesystem;
    const std::vector<fs::path> candidates = {
        fs::path("D:/Code/voiceMore/Resources"),
        fs::current_path() / "Resources",
        fs::path(argv[0]).parent_path() / ".." / ".." / ".." / ".." / ".." / "Resources",
        fs::path(argv[0]).parent_path() / ".." / ".." / ".." / ".." / "Resources",
    };
    for (const auto& c : candidates) {
        std::error_code ec;
        if (fs::exists(c / "silero_vad_16k.safetensors", ec) &&
            fs::exists(c / "dtln_aec_128.safetensors", ec)) {
            return fs::weakly_canonical(c, ec).string();
        }
    }
    return "D:/Code/voiceMore/Resources";
}

// ============================================================================
// Test A: ABI Version
// ============================================================================
void test_abi_version() {
    const char* kName = "test_abi_version";
    CHECK(kName, vm_dsp_abi_version() == 1u);
    ++g_passed;
    std::printf("[PASS] %s (abi_version=%u)\n", kName, vm_dsp_abi_version());
}

// ============================================================================
// Test B: SileroVAD against exact macOS Swift reference probabilities
// ============================================================================
void test_silero_vad_reference(const std::string& resources_dir) {
    const char* kName = "test_silero_vad_reference";
    const std::string path = resources_dir + "/silero_vad_16k.safetensors";

    vm_silero_vad_engine_t* engine = vm_silero_vad_create_from_file(path.c_str());
    CHECK(kName, engine != nullptr);

    vm_silero_vad_state_t* state = vm_silero_vad_state_create();
    CHECK(kName, state != nullptr);

    // Invalid frame length must return error
    float dummy_prob = -1.0f;
    std::array<float, 512> zero_frame{};
    CHECK(kName, vm_silero_vad_feed(engine, state, zero_frame.data(), 256u, &dummy_prob) == VM_DSP_ERR_INVALID_ARG);

    // 1. Silence frames: exact FP32 reference probabilities from VoiceMoreTests.swift (tol <= 1e-4)
    const float expected_silence[4] = {0.012012f, 0.007817f, 0.005424f, 0.004970f};
    double max_silence_err = 0.0;
    for (int i = 0; i < 4; ++i) {
        float prob = 0.0f;
        CHECK(kName, vm_silero_vad_feed(engine, state, zero_frame.data(), 512u, &prob) == VM_DSP_OK);
        max_silence_err = (std::max)(max_silence_err, std::fabs(static_cast<double>(prob) - expected_silence[i]));
        CHECK_NEAR(kName, prob, expected_silence[i], 1e-4);
    }

    // 2. Deterministic multi-harmonic formant wave: exact FP32 reference from VoiceMoreTests.swift (tol <= 1e-4)
    vm_silero_vad_state_reset(state);
    const float expected_formant[6] = {0.046849f, 0.079855f, 0.023970f, 0.016314f, 0.010660f, 0.007647f};
    double max_formant_err = 0.0;
    std::array<float, 512> frame{};
    for (int fi = 0; fi < 6; ++fi) {
        for (int n = 0; n < 512; ++n) {
            const double t = static_cast<double>(fi * 512 + n) / 16000.0;
            frame[static_cast<size_t>(n)] = static_cast<float>(
                0.25 * std::sin(2.0 * kPi * 180.0 * t) +
                0.15 * std::sin(2.0 * kPi * 540.0 * t) +
                0.10 * std::sin(2.0 * kPi * 1260.0 * t)
            );
        }
        float prob = 0.0f;
        CHECK(kName, vm_silero_vad_feed(engine, state, frame.data(), 512u, &prob) == VM_DSP_OK);
        max_formant_err = (std::max)(max_formant_err, std::fabs(static_cast<double>(prob) - expected_formant[fi]));
        CHECK_NEAR(kName, prob, expected_formant[fi], 1e-4);
    }

    vm_silero_vad_state_destroy(state);
    vm_silero_vad_destroy(engine);
    ++g_passed;
    std::printf("[PASS] %s (max_silence_err=%.2e, max_formant_err=%.2e)\n", kName, max_silence_err, max_formant_err);
}

// ============================================================================
// Test C: DTLN-128 against exact 1600-sample TFLite / Swift reference output
// ============================================================================
void test_dtln128_reference(const std::string& resources_dir) {
    const char* kName = "test_dtln128_reference";
    const std::string path = resources_dir + "/dtln_aec_128.safetensors";

    vm_dtln128_engine_t* engine = vm_dtln128_create_from_file(path.c_str());
    CHECK(kName, engine != nullptr);

    constexpr size_t kN = 1600;
    std::vector<float> ref(kN, 0.0f);
    std::vector<float> near_sig(kN, 0.0f);
    for (size_t i = 0; i < kN; ++i) {
        const double t = static_cast<double>(i) / 16000.0;
        ref[i] = static_cast<float>(0.30 * std::sin(2.0 * kPi * 220.0 * t) + 0.15 * std::sin(2.0 * kPi * 660.0 * t));
    }
    for (size_t i = 0; i < kN; ++i) {
        const double t = static_cast<double>(i) / 16000.0;
        const float echo = (i >= 128u) ? (0.35f * ref[i - 128u]) : 0.0f;
        near_sig[i] = static_cast<float>(0.20 * std::sin(2.0 * kPi * 440.0 * t)) + echo;
    }

    std::vector<float> output(kN, 0.0f);
    CHECK(kName, vm_dtln128_process_offline(engine, near_sig.data(), ref.data(), kN, output.data()) == VM_DSP_OK);

    for (size_t i = 0; i < kN; ++i) {
        CHECK(kName, std::isfinite(output[i]));
    }

    struct RefPoint { size_t idx; float val; };
    const RefPoint expected[] = {
        {0, 0.000682f}, {200, -0.000232f}, {400, 0.008344f}, {600, -0.006600f},
        {800, 0.006021f}, {1000, -0.006611f}, {1200, 0.002512f}, {1400, -0.000214f},
    };
    double max_err = 0.0;
    for (const auto& pt : expected) {
        max_err = (std::max)(max_err, std::fabs(static_cast<double>(output[pt.idx]) - pt.val));
        CHECK_NEAR(kName, output[pt.idx], pt.val, 5e-4);
    }

    double sum_sq = 0.0;
    for (float s : output) {
        sum_sq += static_cast<double>(s) * static_cast<double>(s);
    }
    const double rms = std::sqrt(sum_sq / static_cast<double>(kN));
    CHECK_NEAR(kName, rms, 0.011407, 5e-4);

    // Also verify streaming vm_dtln128_process_hop executes cleanly with reset
    vm_dtln128_state_t* state = vm_dtln128_state_create();
    CHECK(kName, state != nullptr);
    std::array<float, 128> hop_out{};
    CHECK(kName, vm_dtln128_process_hop(engine, state, near_sig.data(), ref.data(), hop_out.data()) == VM_DSP_OK);
    for (float s : hop_out) {
        CHECK(kName, std::isfinite(s));
    }
    vm_dtln128_state_reset(state);
    vm_dtln128_state_destroy(state);

    vm_dtln128_destroy(engine);
    ++g_passed;
    std::printf("[PASS] %s (max_pt_err=%.2e, rms=%.6f vs 0.011407)\n", kName, max_err, rms);
}

// ============================================================================
// Test D: HybridAEC (silence bypass, mock AEC3 vtable, Stage-2 echo suppression, flush length invariance)
// ============================================================================
struct MockAec3State {
    int create_count = 0;
    int destroy_count = 0;
    int reset_count = 0;
    int process_count = 0;
    int32_t reported_delay_ms = 39; // > 28 ms -> exercises Stage-2 circular delay line (extraDelayMs = 23 > 12)
    float attenuation = 0.4f;       // Simulates Stage-1 linear partial cancellation leaving residual echo for Stage-2
};

MockAec3State g_mock_aec3;

void* mock_aec3_create() {
    ++g_mock_aec3.create_count;
    return &g_mock_aec3;
}

void mock_aec3_destroy(void* handle) {
    if (handle == &g_mock_aec3) {
        ++g_mock_aec3.destroy_count;
    }
}

void mock_aec3_reset(void* handle) {
    if (handle == &g_mock_aec3) {
        ++g_mock_aec3.reset_count;
    }
}

int32_t mock_aec3_process_frame(
    void* handle,
    const float* /*ref_160*/,
    const float* mic_160,
    float* out_linear_160
) {
    auto* st = static_cast<MockAec3State*>(handle);
    ++st->process_count;
    for (int i = 0; i < 160; ++i) {
        out_linear_160[i] = mic_160[i] * st->attenuation;
    }
    return st->reported_delay_ms;
}

void test_hybrid_aec(const std::string& resources_dir) {
    const char* kName = "test_hybrid_aec";
    const std::string path = resources_dir + "/dtln_aec_128.safetensors";
    vm_dtln128_engine_t* dtln = vm_dtln128_create_from_file(path.c_str());
    CHECK(kName, dtln != nullptr);

    // 1. Smart digital-silence bypass: bit-exact passthrough (3337 samples, non-multiple of 160 or 128)
    {
        vm_hybrid_aec_t* proc = vm_hybrid_aec_create(dtln, nullptr);
        CHECK(kName, proc != nullptr);

        constexpr size_t kLen = 3337;
        std::vector<float> raw_mic(kLen);
        std::vector<float> silent_ref(kLen, 0.0f);
        for (size_t i = 0; i < kLen; ++i) {
            raw_mic[i] = static_cast<float>(0.25 * std::sin(2.0 * kPi * 300.0 * static_cast<double>(i) / 16000.0));
        }

        std::vector<float> bypassed(kLen, 0.0f);
        CHECK(kName, vm_hybrid_aec_process_offline(proc, raw_mic.data(), silent_ref.data(), kLen, bypassed.data()) == VM_DSP_OK);
        CHECK(kName, vm_hybrid_aec_has_seen_audible_ref(proc) == 0);
        for (size_t i = 0; i < kLen; ++i) {
            CHECK(kName, bypassed[i] == raw_mic[i]); // Bit-exact passthrough
        }
        vm_hybrid_aec_destroy(proc);
    }

    // 2. Missing-reference fail-open at >= 640 samples
    {
        vm_hybrid_aec_t* proc = vm_hybrid_aec_create(dtln, nullptr);
        CHECK(kName, proc != nullptr);

        std::vector<float> mic_chunk(700);
        for (size_t i = 0; i < mic_chunk.size(); ++i) {
            mic_chunk[i] = static_cast<float>(0.15 * std::sin(2.0 * kPi * 400.0 * static_cast<double>(i) / 16000.0));
        }
        std::vector<float> out(700, 0.0f);
        size_t written = 0;
        CHECK(kName, vm_hybrid_aec_push_mic_and_process(proc, mic_chunk.data(), mic_chunk.size(), 1000000ULL, out.data(), out.size(), &written) == VM_DSP_OK);
        CHECK(kName, written == mic_chunk.size());
        for (size_t i = 0; i < mic_chunk.size(); ++i) {
            CHECK(kName, out[i] == mic_chunk[i]);
        }

        // Late-arriving reference after fail-open must align with the advanced mic timeline
        // rather than inserting a stale 200 ms zero-pad delay.
        const uint64_t next_ns = 1000000ULL + (static_cast<uint64_t>(mic_chunk.size()) * 1000000000ULL) / 16000ULL;
        std::vector<float> late_ref(3200, 0.0f);
        std::vector<float> late_mic(3200, 0.0f);
        for (size_t i = 0; i < late_ref.size(); ++i) {
            const float s = static_cast<float>(0.25 * std::sin(2.0 * kPi * 350.0 * static_cast<double>(i) / 16000.0));
            late_ref[i] = s;
            late_mic[i] = 0.4f * s;
        }
        CHECK(kName, vm_hybrid_aec_push_reference(proc, late_ref.data(), late_ref.size(), next_ns) == VM_DSP_OK);
        std::vector<float> late_out(4096, 0.0f);
        size_t late_written = 0;
        CHECK(kName, vm_hybrid_aec_push_mic_and_process(proc, late_mic.data(), late_mic.size(), next_ns, late_out.data(), late_out.size(), &late_written) == VM_DSP_OK);
        CHECK(kName, vm_hybrid_aec_has_seen_audible_ref(proc) == 1);
        vm_hybrid_aec_destroy(proc);
    }

    // 3. Mock AEC3 vtable invocation + >28ms Stage-2 delay line + Stage-2 echo suppression + streaming flush length invariance
    {
        g_mock_aec3 = MockAec3State{};
        vm_aec3_vtable_t vtable{};
        vtable.create = &mock_aec3_create;
        vtable.destroy = &mock_aec3_destroy;
        vtable.reset = &mock_aec3_reset;
        vtable.process_frame = &mock_aec3_process_frame;

        vm_hybrid_aec_t* proc = vm_hybrid_aec_create(dtln, &vtable);
        CHECK(kName, proc != nullptr);
        CHECK(kName, g_mock_aec3.create_count == 1);

        // 2.5 s broadband modulated noise, intentionally non-multiple of 160 and 128
        constexpr size_t kTotal = 40337;
        std::vector<float> ref(kTotal, 0.0f);
        uint64_t rng = 0x123456789ABCDEF0ULL;
        for (size_t i = 0; i < kTotal; ++i) {
            rng = rng * 6364136223846793005ULL + 1442695040888963407ULL;
            const int32_t s32 = static_cast<int32_t>(rng >> 33);
            const float u = static_cast<float>(s32) / static_cast<float>(2147483647);
            const float env = static_cast<float>(0.5 + 0.5 * std::sin(2.0 * kPi * 3.5 * static_cast<double>(i) / 16000.0));
            ref[i] = u * 0.25f * env;
        }
        // Delay matching mock_aec3's reported 39 ms delay (extraDelayMs = 23 -> 368 samples shifted in Stage-2)
        constexpr size_t kLag = 368;
        std::vector<float> echo_mic(kTotal, 0.0f);
        for (size_t i = kLag; i < kTotal; ++i) {
            echo_mic[i] = 0.45f * ref[i - kLag];
        }

        // Stream in irregular chunks (320 samples = 20 ms) and flush to verify exact length invariance
        std::vector<float> cleaned;
        cleaned.reserve(kTotal);
        std::vector<float> chunk_out(4096);
        constexpr size_t kChunk = 320;
        uint64_t host_ns = 1000000ULL;
        for (size_t off = 0; off < kTotal; off += kChunk) {
            const size_t n = (std::min)(kChunk, kTotal - off);
            CHECK(kName, vm_hybrid_aec_push_reference(proc, ref.data() + off, n, host_ns) == VM_DSP_OK);
            size_t written = 0;
            int32_t status = vm_hybrid_aec_push_mic_and_process(
                proc, echo_mic.data() + off, n, host_ns, chunk_out.data(), chunk_out.size(), &written);
            CHECK(kName, status == VM_DSP_OK || status == VM_DSP_STATUS_MORE_DATA);
            cleaned.insert(cleaned.end(), chunk_out.begin(), chunk_out.begin() + static_cast<ptrdiff_t>(written));
            while (status == VM_DSP_STATUS_MORE_DATA) {
                status = vm_hybrid_aec_drain_output(proc, chunk_out.data(), chunk_out.size(), &written);
                CHECK(kName, status == VM_DSP_OK || status == VM_DSP_STATUS_MORE_DATA);
                cleaned.insert(cleaned.end(), chunk_out.begin(), chunk_out.begin() + static_cast<ptrdiff_t>(written));
            }
            host_ns += static_cast<uint64_t>(n) * 62500ULL; // 16 kHz = 62.5 us/sample
        }
        {
            size_t written = 0;
            int32_t status = vm_hybrid_aec_flush(proc, chunk_out.data(), chunk_out.size(), &written);
            CHECK(kName, status == VM_DSP_OK || status == VM_DSP_STATUS_MORE_DATA);
            cleaned.insert(cleaned.end(), chunk_out.begin(), chunk_out.begin() + static_cast<ptrdiff_t>(written));
            while (status == VM_DSP_STATUS_MORE_DATA) {
                status = vm_hybrid_aec_drain_output(proc, chunk_out.data(), chunk_out.size(), &written);
                CHECK(kName, status == VM_DSP_OK || status == VM_DSP_STATUS_MORE_DATA);
                cleaned.insert(cleaned.end(), chunk_out.begin(), chunk_out.begin() + static_cast<ptrdiff_t>(written));
            }
        }

        CHECK(kName, cleaned.size() == kTotal);
        CHECK(kName, vm_hybrid_aec_has_seen_audible_ref(proc) == 1);
        CHECK(kName, g_mock_aec3.process_count == static_cast<int>((kTotal + 159u) / 160u));
        for (float s : cleaned) {
            CHECK(kName, std::isfinite(s));
        }

        // Measure echo attenuation in converged second half (1.0 s .. 2.5 s)
        double in_sq = 0.0;
        double out_sq = 0.0;
        for (size_t i = 16000u; i < kTotal; ++i) {
            in_sq += static_cast<double>(echo_mic[i]) * echo_mic[i];
            out_sq += static_cast<double>(cleaned[i]) * cleaned[i];
        }
        const double in_rms = std::sqrt(in_sq / static_cast<double>(kTotal - 16000u));
        const double out_rms = std::sqrt(out_sq / static_cast<double>(kTotal - 16000u));
        const double supp_db = 20.0 * std::log10((std::max)(out_rms, 1e-9) / (std::max)(in_rms, 1e-9));
        CHECK(kName, supp_db < -15.0);

        // Verify reset invokes vtable.reset
        vm_hybrid_aec_reset(proc);
        CHECK(kName, g_mock_aec3.reset_count == 1);
        CHECK(kName, vm_hybrid_aec_has_seen_audible_ref(proc) == 0);

        vm_hybrid_aec_destroy(proc);
        CHECK(kName, g_mock_aec3.destroy_count == 1);

        // 4. Null vtable (Stage-2 DTLN-128 direct passthrough) echo suppression on aligned 8 ms echo
        vm_hybrid_aec_t* s2_only = vm_hybrid_aec_create(dtln, nullptr);
        CHECK(kName, s2_only != nullptr);
        std::vector<float> echo_8ms(kTotal, 0.0f);
        for (size_t i = 128u; i < kTotal; ++i) {
            echo_8ms[i] = 0.45f * ref[i - 128u];
        }
        std::vector<float> s2_out(kTotal, 0.0f);
        CHECK(kName, vm_hybrid_aec_process_offline(s2_only, echo_8ms.data(), ref.data(), kTotal, s2_out.data()) == VM_DSP_OK);
        double s2_in_sq = 0.0;
        double s2_out_sq = 0.0;
        for (size_t i = 16000u; i < kTotal; ++i) {
            s2_in_sq += static_cast<double>(echo_8ms[i]) * echo_8ms[i];
            s2_out_sq += static_cast<double>(s2_out[i]) * s2_out[i];
        }
        const double s2_supp_db = 20.0 * std::log10(
            (std::max)(std::sqrt(s2_out_sq / static_cast<double>(kTotal - 16000u)), 1e-9) /
            (std::max)(std::sqrt(s2_in_sq / static_cast<double>(kTotal - 16000u)), 1e-9)
        );
        CHECK(kName, s2_supp_db < -15.0);
        vm_hybrid_aec_destroy(s2_only);

        std::printf("[PASS] %s (mock_vtable_supp=%.2f dB, stage2_only_supp=%.2f dB, frames=%d)\n",
                    kName, supp_db, s2_supp_db, g_mock_aec3.process_count);
    }

    vm_dtln128_destroy(dtln);
    ++g_passed;
}

// ============================================================================
// Test E: AudioProcessing utilities
// ============================================================================
void test_audio_processing() {
    const char* kName = "test_audio_processing";

    // 1. trimSilence
    {
        // 1 s silence + 0.5 s speech (amp 0.2) + 1 s silence at 16 kHz = 40000 samples
        std::vector<float> buf(40000, 0.0f);
        for (size_t i = 16000; i < 24000; ++i) {
            buf[i] = 0.2f * static_cast<float>(std::sin(2.0 * kPi * 440.0 * static_cast<double>(i) / 16000.0));
        }
        size_t start = 0, len = 0;
        CHECK(kName, vm_audio_trim_silence_bounds(buf.data(), buf.size(), 16000, 0.008f, 20, 120, &start, &len) == VM_DSP_OK);
        // Pad = 120 ms = 1920 samples -> [16000 - 1920, 24000 + 1920) = [14080, 25920), length = 11840
        CHECK(kName, start == 14080u);
        CHECK(kName, len == 11840u);

        std::vector<float> trimmed(len);
        size_t written = 0;
        CHECK(kName, vm_audio_trim_silence(buf.data(), buf.size(), 16000, 0.008f, 20, 120, trimmed.data(), trimmed.size(), &written) == VM_DSP_OK);
        CHECK(kName, written == len);
        CHECK(kName, trimmed[1920] == buf[16000]);

        // Pure silence -> length 0
        std::vector<float> silence(8000, 0.0f);
        CHECK(kName, vm_audio_trim_silence_bounds(silence.data(), silence.size(), 16000, 0.008f, 20, 120, &start, &len) == VM_DSP_OK);
        CHECK(kName, len == 0u);
    }

    // 2. applyWhisperGain
    {
        float samples[4] = {-0.5f, 0.0f, 0.1f, 0.8f};
        vm_audio_apply_whisper_gain(samples, 4, 4.0f);
        CHECK_NEAR(kName, samples[0], std::tanh(-2.0f), 1e-6);
        CHECK_NEAR(kName, samples[1], 0.0f, 1e-6);
        CHECK_NEAR(kName, samples[2], std::tanh(0.4f), 1e-6);
        CHECK_NEAR(kName, samples[3], std::tanh(3.2f), 1e-6);

        // gain <= 1.0 must be no-op
        float unchanged[2] = {0.25f, -0.25f};
        vm_audio_apply_whisper_gain(unchanged, 2, 1.0f);
        CHECK(kName, unchanged[0] == 0.25f && unchanged[1] == -0.25f);
    }

    // 3. normalizeForASR
    {
        // Quiet audio (peak = 0.05) -> gain = min(4.0, 0.50/0.05) = 4.0 -> peak = 0.20
        float quiet[3] = {0.025f, -0.05f, 0.01f};
        float norm_out[3] = {};
        CHECK(kName, vm_audio_normalize_for_asr(quiet, 3, 0.015f, 0.50f, 4.0f, norm_out) == VM_DSP_OK);
        CHECK_NEAR(kName, norm_out[0], 0.10f, 1e-6);
        CHECK_NEAR(kName, norm_out[1], -0.20f, 1e-6);
        CHECK_NEAR(kName, norm_out[2], 0.04f, 1e-6);

        // Below min_peak (0.01 < 0.015) -> untouched (in-place)
        float tiny[2] = {0.01f, -0.005f};
        CHECK(kName, vm_audio_normalize_for_asr(tiny, 2, 0.015f, 0.50f, 4.0f, tiny) == VM_DSP_OK);
        CHECK(kName, tiny[0] == 0.01f && tiny[1] == -0.005f);

        // Already near target (peak = 0.49 -> gain = 1.02 <= 1.05) -> untouched
        float loud[2] = {0.49f, -0.20f};
        float loud_out[2] = {};
        CHECK(kName, vm_audio_normalize_for_asr(loud, 2, 0.015f, 0.50f, 4.0f, loud_out) == VM_DSP_OK);
        CHECK(kName, loud_out[0] == 0.49f && loud_out[1] == -0.20f);
    }

    // 4. computeNormalizedLevel
    {
        float silent[16] = {};
        CHECK_NEAR(kName, vm_audio_compute_normalized_level(silent, 16), 0.0f, 1e-6);
        float full[4] = {1.0f, -1.0f, 1.0f, -1.0f};
        CHECK_NEAR(kName, vm_audio_compute_normalized_level(full, 4), 1.0f, 1e-6);
        // RMS = 0.1 -> -20 dB -> (-20 + 50) / 42 = 30/42
        float mid[4] = {0.1f, -0.1f, 0.1f, -0.1f};
        CHECK_NEAR(kName, vm_audio_compute_normalized_level(mid, 4), 30.0f / 42.0f, 1e-5);
    }

    // 5. WAV PCM16 encoding
    {
        const float pcm_in[5] = {-1.5f, -1.0f, 0.0f, 0.5f, 1.5f};
        const size_t expected_bytes = vm_audio_wav_pcm16_byte_size(5);
        CHECK(kName, expected_bytes == 54u);

        size_t queried = 0;
        CHECK(kName, vm_audio_encode_wav_pcm16(pcm_in, 5, 16000, nullptr, 0, &queried) == VM_DSP_OK);
        CHECK(kName, queried == 54u);

        std::vector<uint8_t> wav(54u, 0);
        size_t written = 0;
        CHECK(kName, vm_audio_encode_wav_pcm16(pcm_in, 5, 16000, wav.data(), wav.size(), &written) == VM_DSP_OK);
        CHECK(kName, written == 54u);
        CHECK(kName, std::memcmp(wav.data() + 0, "RIFF", 4) == 0);
        CHECK(kName, read_u32_le(wav.data() + 4) == 46u);
        CHECK(kName, std::memcmp(wav.data() + 8, "WAVE", 4) == 0);
        CHECK(kName, std::memcmp(wav.data() + 12, "fmt ", 4) == 0);
        CHECK(kName, read_u32_le(wav.data() + 16) == 16u);
        CHECK(kName, read_u16_le(wav.data() + 20) == 1u);
        CHECK(kName, read_u16_le(wav.data() + 22) == 1u);
        CHECK(kName, read_u32_le(wav.data() + 24) == 16000u);
        CHECK(kName, read_u32_le(wav.data() + 28) == 32000u);
        CHECK(kName, read_u16_le(wav.data() + 32) == 2u);
        CHECK(kName, read_u16_le(wav.data() + 34) == 16u);
        CHECK(kName, std::memcmp(wav.data() + 36, "data", 4) == 0);
        CHECK(kName, read_u32_le(wav.data() + 40) == 10u);

        CHECK(kName, static_cast<int16_t>(read_u16_le(wav.data() + 44)) == -32767);
        CHECK(kName, static_cast<int16_t>(read_u16_le(wav.data() + 46)) == -32767);
        CHECK(kName, static_cast<int16_t>(read_u16_le(wav.data() + 48)) == 0);
        CHECK(kName, static_cast<int16_t>(read_u16_le(wav.data() + 50)) == 16384);
        CHECK(kName, static_cast<int16_t>(read_u16_le(wav.data() + 52)) == 32767);

        // Overflow guard: sample_count exceeding RIFF 32-bit chunk limit must return 0 / error.
        const size_t overflow_count = static_cast<size_t>(0x80000000ULL);
        CHECK(kName, vm_audio_wav_pcm16_byte_size(overflow_count) == 0u);
        size_t overflow_written = 123u;
        CHECK(kName, vm_audio_encode_wav_pcm16(pcm_in, overflow_count, 16000, wav.data(), wav.size(), &overflow_written) != VM_DSP_OK);
        CHECK(kName, overflow_written == 0u);
    }

    // 6. Resampling: 48 kHz stereo -> 16 kHz mono (passband accuracy + anti-aliasing)
    {
        constexpr size_t kInFrames = 48000;
        std::vector<float> stereo_48k(kInFrames * 2u);
        for (size_t i = 0; i < kInFrames; ++i) {
            const double t = static_cast<double>(i) / 48000.0;
            const float sig = static_cast<float>(0.6 * std::sin(2.0 * kPi * 1000.0 * t));
            // Left = sig + 0.1, Right = sig - 0.1 -> mono average = sig
            stereo_48k[i * 2u + 0u] = sig + 0.1f;
            stereo_48k[i * 2u + 1u] = sig - 0.1f;
        }
        const size_t cap = vm_audio_resample_output_capacity(kInFrames, 48000, 16000);
        CHECK(kName, cap == 16000u);
        std::vector<float> out_16k(cap, 0.0f);
        size_t written = 0;
        CHECK(kName, vm_audio_resample_to_16k_mono(stereo_48k.data(), kInFrames, 48000, 2, out_16k.data(), out_16k.size(), &written) == VM_DSP_OK);
        CHECK(kName, written == 16000u);

        // Verify interior [100..15900] matches 0.6 * sin(2*pi*1000*t) closely
        double max_sine_err = 0.0;
        for (size_t i = 100; i < 15900; ++i) {
            const double t = static_cast<double>(i) / 16000.0;
            const double expected = 0.6 * std::sin(2.0 * kPi * 1000.0 * t);
            max_sine_err = (std::max)(max_sine_err, std::fabs(static_cast<double>(out_16k[i]) - expected));
        }
        CHECK(kName, max_sine_err < 1e-3);

        // Verify 12 kHz tone at 48 kHz (above 8 kHz Nyquist of 16 kHz) is strongly attenuated
        std::vector<float> alias_48k(4800);
        for (size_t i = 0; i < alias_48k.size(); ++i) {
            alias_48k[i] = static_cast<float>(std::sin(2.0 * kPi * 12000.0 * static_cast<double>(i) / 48000.0));
        }
        std::vector<float> alias_out(1600);
        CHECK(kName, vm_audio_resample_to_16k_mono(alias_48k.data(), alias_48k.size(), 48000, 1, alias_out.data(), alias_out.size(), &written) == VM_DSP_OK);
        CHECK(kName, written == 1600u);
        double alias_sq = 0.0;
        for (size_t i = 50; i < 1550; ++i) {
            alias_sq += static_cast<double>(alias_out[i]) * alias_out[i];
        }
        const double alias_rms = std::sqrt(alias_sq / 1500.0);
        CHECK(kName, alias_rms < 1e-2);

        // Also check 44.1 kHz -> 16 kHz exact frame count
        std::vector<float> mono_44k(44100, 0.5f);
        std::vector<float> out_from_44k(16000, 0.0f);
        CHECK(kName, vm_audio_resample_to_16k_mono(mono_44k.data(), mono_44k.size(), 44100, 1, out_from_44k.data(), out_from_44k.size(), &written) == VM_DSP_OK);
        CHECK(kName, written == 16000u);
        CHECK_NEAR(kName, out_from_44k[8000], 0.5f, 1e-5);
    }

    ++g_passed;
    std::printf("[PASS] %s\n", kName);
}

// ============================================================================
// Test F: SoundFeedback synthesis for all 5 events
// ============================================================================
void test_sound_feedback() {
    const char* kName = "test_sound_feedback";

    struct EventSpec {
        vm_sound_event_t ev;
        const char* label;
        size_t expected_bytes;
    };
    const EventSpec specs[] = {
        {VM_SOUND_RECORDING_START,  "recordingStart",  44u + 3748u * 2u},
        {VM_SOUND_RECORDING_LOCKED, "recordingLocked", 44u + (2425u + 1102u + 2866u) * 2u},
        {VM_SOUND_RECORDING_COMMIT, "recordingCommit", 44u + 3528u * 2u},
        {VM_SOUND_RECORDING_CANCEL, "recordingCancel", 44u + 3528u * 2u},
        {VM_SOUND_ERROR,            "error",           44u + (3087u + 1323u + 3969u) * 2u},
    };

    for (const auto& sp : specs) {
        size_t queried = 0;
        CHECK(kName, vm_sound_feedback_generate_wav(sp.ev, nullptr, 0, &queried) == VM_DSP_OK);
        CHECK(kName, queried == sp.expected_bytes);

        std::vector<uint8_t> wav(queried, 0);
        size_t written = 0;
        CHECK(kName, vm_sound_feedback_generate_wav(sp.ev, wav.data(), wav.size(), &written) == VM_DSP_OK);
        CHECK(kName, written == sp.expected_bytes);

        // Validate 44-byte RIFF/WAVE PCM16 mono 44.1 kHz header
        CHECK(kName, std::memcmp(wav.data() + 0, "RIFF", 4) == 0);
        CHECK(kName, read_u32_le(wav.data() + 4) == static_cast<uint32_t>(sp.expected_bytes - 8u));
        CHECK(kName, std::memcmp(wav.data() + 8, "WAVE", 4) == 0);
        CHECK(kName, std::memcmp(wav.data() + 12, "fmt ", 4) == 0);
        CHECK(kName, read_u32_le(wav.data() + 16) == 16u);
        CHECK(kName, read_u16_le(wav.data() + 20) == 1u);
        CHECK(kName, read_u16_le(wav.data() + 22) == 1u);
        CHECK(kName, read_u32_le(wav.data() + 24) == 44100u);
        CHECK(kName, read_u32_le(wav.data() + 28) == 88200u);
        CHECK(kName, read_u16_le(wav.data() + 32) == 2u);
        CHECK(kName, read_u16_le(wav.data() + 34) == 16u);
        CHECK(kName, std::memcmp(wav.data() + 36, "data", 4) == 0);
        CHECK(kName, read_u32_le(wav.data() + 40) == static_cast<uint32_t>(sp.expected_bytes - 44u));

        // Verify non-zero audio energy
        int32_t max_abs = 0;
        for (size_t off = 44u; off + 2u <= wav.size(); off += 2u) {
            const int16_t s = static_cast<int16_t>(read_u16_le(wav.data() + off));
            const int32_t a = std::abs(static_cast<int32_t>(s));
            if (a > max_abs) max_abs = a;
        }
        CHECK(kName, max_abs > 1000);
    }

    // Invalid event must fail cleanly
    size_t bad_written = 999u;
    CHECK(kName, vm_sound_feedback_generate_wav(static_cast<vm_sound_event_t>(99), nullptr, 0, &bad_written) == VM_DSP_ERR_INVALID_ARG);
    CHECK(kName, bad_written == 0u);

    ++g_passed;
    std::printf("[PASS] %s (all 5 events verified)\n", kName);
}

}  // namespace

int main(int argc, char** argv) {
    const std::string resources_dir = resolve_resources_dir(argc, argv);
    std::printf("VoiceMore.NativeDSP.Tests (resources=%s)\n", resources_dir.c_str());

    test_abi_version();
    test_silero_vad_reference(resources_dir);
    test_dtln128_reference(resources_dir);
    test_hybrid_aec(resources_dir);
    test_audio_processing();
    test_sound_feedback();

    std::printf("\nSummary: %d passed, %d failed\n", g_passed, g_failed);
    return g_failed == 0 ? 0 : 1;
}
