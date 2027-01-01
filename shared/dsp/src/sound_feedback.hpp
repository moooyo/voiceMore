#pragma once

#include "voicemore_dsp.h"

#include <cstddef>
#include <cstdint>

namespace vm_dsp {

bool generate_sound_feedback_wav(
    vm_sound_event_t event,
    uint8_t* out_wav,
    size_t out_capacity,
    size_t& out_written
) noexcept;

}  // namespace vm_dsp
