cmake_minimum_required(VERSION 3.20)
project(voicemore_dsp VERSION 1.0.0 LANGUAGES CXX)

option(VM_DSP_BUILD_SHARED "Build voicemore_dsp as a shared library" ON)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

set(VM_DSP_COMMON_SOURCES
    src/safetensors_loader.cpp
    src/fft512.cpp
    src/silero_vad.cpp
    src/dtln_128.cpp
    src/hybrid_aec.cpp
    src/audio_processing.cpp
    src/sound_feedback.cpp
    src/voicemore_dsp_api.cpp
)

if(APPLE)
    list(APPEND VM_DSP_COMMON_SOURCES src/math_kernels_apple.cpp)
else()
    list(APPEND VM_DSP_COMMON_SOURCES src/math_kernels.cpp)
endif()

if(VM_DSP_BUILD_SHARED)
    add_library(voicemore_dsp SHARED ${VM_DSP_COMMON_SOURCES})
    target_compile_definitions(voicemore_dsp PRIVATE VM_DSP_BUILD_DLL)
else()
    add_library(voicemore_dsp STATIC ${VM_DSP_COMMON_SOURCES})
    target_compile_definitions(voicemore_dsp PUBLIC VM_DSP_STATIC)
endif()

target_include_directories(voicemore_dsp
    PUBLIC
        $<BUILD_INTERFACE:${CMAKE_CURRENT_SOURCE_DIR}/include>
    PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR}/src
)

if(MSVC)
    target_compile_options(voicemore_dsp PRIVATE /W4 /fp:precise /GR- /utf-8)
    target_compile_definitions(voicemore_dsp PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN _CRT_SECURE_NO_WARNINGS)
else()
    target_compile_options(voicemore_dsp PRIVATE -Wall -Wextra -fno-rtti -fvisibility=hidden)
endif()

if(APPLE)
    target_link_libraries(voicemore_dsp PRIVATE "-framework Accelerate")
endif()
