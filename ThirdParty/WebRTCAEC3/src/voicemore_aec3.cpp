#include "voicemore_aec3.h"

#include <api/audio/audio_processing.h>
#include <api/audio/echo_canceller3_config.h>
#include <api/audio/echo_control.h>
#include <modules/audio_processing/aec3/echo_canceller3.h>

#include <array>
#include <cstring>
#include <memory>
#include <optional>

namespace {

constexpr int kSampleRateHz = 16000;
constexpr size_t kFrameSamples = 160;  // 10 ms at 16 kHz

class LinearExportAEC3Factory final : public webrtc::EchoControlFactory {
 public:
  std::unique_ptr<webrtc::EchoControl> Create(int sample_rate_hz,
                                              int num_render_channels,
                                              int num_capture_channels) override {
    webrtc::EchoCanceller3Config cfg;
    cfg.filter.export_linear_aec_output = true;
    cfg.echo_removal_control.linear_and_stable_echo_path = true;
    webrtc::EchoCanceller3Config::Validate(&cfg);
    return std::make_unique<webrtc::EchoCanceller3>(
        cfg,
        std::nullopt,
        sample_rate_hz,
        static_cast<size_t>(num_render_channels),
        static_cast<size_t>(num_capture_channels));
  }
};

rtc::scoped_refptr<webrtc::AudioProcessing> build_apm() {
  webrtc::AudioProcessing::Config cfg;
  cfg.pipeline.maximum_internal_processing_rate = kSampleRateHz;
  cfg.pipeline.multi_channel_render = false;
  cfg.pipeline.multi_channel_capture = false;
  cfg.high_pass_filter.enabled = true;
  cfg.echo_canceller.enabled = true;
  cfg.echo_canceller.mobile_mode = false;
  cfg.echo_canceller.export_linear_aec_output = true;
  cfg.noise_suppression.enabled = false;
  cfg.gain_controller1.enabled = false;
  cfg.gain_controller2.enabled = false;

  auto apm = webrtc::AudioProcessingBuilder()
                 .SetConfig(cfg)
                 .SetEchoControlFactory(std::make_unique<LinearExportAEC3Factory>())
                 .Create();

  if (apm) {
    webrtc::StreamConfig sc(kSampleRateHz, 1);
    webrtc::ProcessingConfig pc;
    pc.input_stream() = sc;
    pc.output_stream() = sc;
    pc.reverse_input_stream() = sc;
    pc.reverse_output_stream() = sc;
    apm->Initialize(pc);
  }
  return apm;
}

}  // namespace

struct VoiceMoreAEC3 {
  rtc::scoped_refptr<webrtc::AudioProcessing> apm;
  webrtc::StreamConfig stream_cfg{kSampleRateHz, 1};
  std::array<float, kFrameSamples> render_in{};
  std::array<float, kFrameSamples> render_out{};
  std::array<float, kFrameSamples> capture_in{};
  std::array<float, kFrameSamples> capture_out{};
  std::array<float, kFrameSamples> linear_out{};
};

extern "C" {

VoiceMoreAEC3* voicemore_aec3_create(void) {
  auto* inst = new VoiceMoreAEC3();
  inst->apm = build_apm();
  if (!inst->apm) {
    delete inst;
    return nullptr;
  }
  return inst;
}

void voicemore_aec3_destroy(VoiceMoreAEC3* handle) {
  delete handle;
}

void voicemore_aec3_reset(VoiceMoreAEC3* handle) {
  if (!handle) return;
  handle->apm = build_apm();
}

int32_t voicemore_aec3_process_frame(
    VoiceMoreAEC3* handle,
    const float* ref_160,
    const float* mic_160,
    float* out_linear_160
) {
  if (!handle || !handle->apm || !ref_160 || !mic_160 || !out_linear_160) {
    return -1;
  }

  std::memcpy(handle->render_in.data(), ref_160, kFrameSamples * sizeof(float));
  std::memcpy(handle->capture_in.data(), mic_160, kFrameSamples * sizeof(float));

  const float* render_in_ptrs[1] = {handle->render_in.data()};
  float* render_out_ptrs[1] = {handle->render_out.data()};
  const float* capture_in_ptrs[1] = {handle->capture_in.data()};
  float* capture_out_ptrs[1] = {handle->capture_out.data()};

  handle->apm->ProcessReverseStream(
      render_in_ptrs, handle->stream_cfg, handle->stream_cfg, render_out_ptrs);
  handle->apm->ProcessStream(
      capture_in_ptrs, handle->stream_cfg, handle->stream_cfg, capture_out_ptrs);

  if (handle->apm->GetLinearAecOutput(
          rtc::ArrayView<std::array<float, kFrameSamples>>(&handle->linear_out, 1))) {
    std::memcpy(out_linear_160, handle->linear_out.data(), kFrameSamples * sizeof(float));
  } else {
    std::memcpy(out_linear_160, handle->capture_out.data(), kFrameSamples * sizeof(float));
  }

  auto stats = handle->apm->GetStatistics();
  return stats.delay_ms ? static_cast<int32_t>(*stats.delay_ms) : 0;
}

}  // extern "C"
