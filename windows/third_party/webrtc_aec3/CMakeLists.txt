cmake_minimum_required(VERSION 3.20)
project(voicemore_aec3 VERSION 2.1.0 LANGUAGES CXX)

# Builds the optional Stage-1 WebRTC AEC3 Windows DLL (voicemore_aec3.dll) from
# upstream webrtc-audio-processing v2.1 + Abseil 20240722.0 and the shared
# ThirdParty/WebRTCAEC3/src/voicemore_aec3.cpp wrapper via aec3_win_shim.cpp.
#
# Required CMake cache variables when building the DLL:
#   -DWEBRTC_AP_ROOT=<path to webrtc-audio-processing v2.1 checkout>
#   -DWEBRTC_AP_BUILD_DIR=<path to Meson/Ninja MSVC static release build directory>

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

set(WEBRTC_AP_ROOT "" CACHE PATH "Path to upstream webrtc-audio-processing v2.1 source checkout")
set(WEBRTC_AP_BUILD_DIR "" CACHE PATH "Path to Meson+Ninja static release build directory")

if(NOT WEBRTC_AP_ROOT OR NOT WEBRTC_AP_BUILD_DIR)
    message(FATAL_ERROR
        "Set -DWEBRTC_AP_ROOT and -DWEBRTC_AP_BUILD_DIR to build voicemore_aec3.dll. "
        "See BUILD_INFO.json for upstream webrtc-audio-processing v2.1 Windows build steps.")
endif()

set(VOICEMORE_REPO_ROOT "${CMAKE_CURRENT_SOURCE_DIR}/../../..")
set(VOICEMORE_AEC3_INCLUDE "${VOICEMORE_REPO_ROOT}/ThirdParty/WebRTCAEC3/include")

file(GLOB WEBRTC_AP_LIBS
    "${WEBRTC_AP_BUILD_DIR}/webrtc/modules/audio_processing/*webrtc-audio-processing-2*.lib"
    "${WEBRTC_AP_BUILD_DIR}/webrtc/modules/audio_processing/*webrtc-audio-processing-2*.a"
)
file(GLOB_RECURSE ABSEIL_LIBS
    "${WEBRTC_AP_BUILD_DIR}/subprojects/abseil-cpp-20240722.0/*.lib"
    "${WEBRTC_AP_BUILD_DIR}/subprojects/abseil-cpp-20240722.0/*.a"
)

add_library(voicemore_aec3 SHARED
    aec3_win_shim.cpp
    voicemore_aec3.def
)

target_include_directories(voicemore_aec3 PRIVATE
    "${VOICEMORE_AEC3_INCLUDE}"
    "${WEBRTC_AP_ROOT}/webrtc"
    "${WEBRTC_AP_ROOT}/subprojects/abseil-cpp-20240722.0"
)

target_compile_definitions(voicemore_aec3 PRIVATE
    WEBRTC_WIN
    WEBRTC_APM_DEBUG_DUMP=0
    NOMINMAX
    WIN32_LEAN_AND_MEAN
    _CRT_SECURE_NO_WARNINGS
)

if(MSVC)
    target_compile_options(voicemore_aec3 PRIVATE /O2 /fp:precise /utf-8 /MT)
endif()

target_link_libraries(voicemore_aec3 PRIVATE
    ${WEBRTC_AP_LIBS}
    ${ABSEIL_LIBS}
    winmm
)
