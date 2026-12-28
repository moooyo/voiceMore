#ifndef VOICEMORE_AEC3_H
#define VOICEMORE_AEC3_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define VOICEMORE_AEC3_EXPORT __attribute__((visibility("default")))

/// Opaque handle to a 16 kHz mono WebRTC AEC3 Stage-1 linear echo canceller.
typedef struct VoiceMoreAEC3 VoiceMoreAEC3;

/// Creates a 16 kHz mono WebRTC AEC3 instance configured to export the
/// Stage-1 linear adaptive filter output (with 80 Hz high-pass filtering).
VOICEMORE_AEC3_EXPORT VoiceMoreAEC3* voicemore_aec3_create(void);

/// Destroys a previously created instance. Safe to call with NULL.
VOICEMORE_AEC3_EXPORT void voicemore_aec3_destroy(VoiceMoreAEC3* handle);

/// Resets internal adaptive filter and delay estimator state between utterances.
VOICEMORE_AEC3_EXPORT void voicemore_aec3_reset(VoiceMoreAEC3* handle);

/// Processes one 10 ms frame (160 samples at 16 kHz) of far-end reference audio
/// and near-end microphone audio, writing 160 samples of Stage-1 pure linear
/// echo-cancelled audio (in [-1, 1]) into `out_linear_160`.
/// Returns the current render-buffer delay estimate in milliseconds (>= 0),
/// or -1 on invalid arguments.
VOICEMORE_AEC3_EXPORT int32_t voicemore_aec3_process_frame(
    VoiceMoreAEC3* handle,
    const float* ref_160,
    const float* mic_160,
    float* out_linear_160
);

#ifdef __cplusplus
}
#endif

#endif  // VOICEMORE_AEC3_H
