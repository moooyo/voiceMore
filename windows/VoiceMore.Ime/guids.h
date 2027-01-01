#pragma once

#include <guiddef.h>

namespace voicemore::ime {

// {E4A9C172-53B8-4D6F-A219-8F3C6E104B51}
inline constexpr GUID CLSID_VoiceMoreTextService = {
    0xe4a9c172, 0x53b8, 0x4d6f,
    { 0xa2, 0x19, 0x8f, 0x3c, 0x6e, 0x10, 0x4b, 0x51 }
};

// {91D3F648-2C7E-4A95-8B41-6E0F5D23C8A2}
inline constexpr GUID GUID_VoiceMoreProfile = {
    0x91d3f648, 0x2c7e, 0x4a95,
    { 0x8b, 0x41, 0x6e, 0x0f, 0x5d, 0x23, 0xc8, 0xa2 }
};

// {3C8B2E15-9A41-4F72-B630-4D19E7A85C03}
inline constexpr GUID GUID_VoiceMoreDisplayAttrDraft = {
    0x3c8b2e15, 0x9a41, 0x4f72,
    { 0xb6, 0x30, 0x4d, 0x19, 0xe7, 0xa8, 0x5c, 0x03 }
};

// {6F21D8A4-7E39-4C18-95B2-1A7C4E90DF04}
inline constexpr GUID GUID_VoiceMoreDisplayAttrPolish = {
    0x6f21d8a4, 0x7e39, 0x4c18,
    { 0x95, 0xb2, 0x1a, 0x7c, 0x4e, 0x90, 0xdf, 0x04 }
};

inline constexpr wchar_t kVoiceMoreClsidString[] = L"{E4A9C172-53B8-4D6F-A219-8F3C6E104B51}";
inline constexpr wchar_t kVoiceMoreServiceName[] = L"Voice More Speech Text Service";
inline constexpr wchar_t kVoiceMoreProfileDesc[] = L"Voice More Live Dictation";
inline constexpr wchar_t kVoiceMoreDraftAttrDesc[] = L"Voice More Draft Underline";
inline constexpr wchar_t kVoiceMorePolishAttrDesc[] = L"Voice More Polish Underline";

} // namespace voicemore::ime
