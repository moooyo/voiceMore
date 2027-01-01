#include "class_factory.hpp"
#include "com_helpers.hpp"
#include "guids.h"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <msctf.h>
#include <objbase.h>

#include <array>
#include <string>

namespace voicemore::ime {

namespace {

constexpr LANGID kSpeechProfileLangId = MAKELANGID(LANG_ENGLISH, SUBLANG_ENGLISH_US);

const std::array<const GUID*, 5> kRegisteredCategories = {
    &GUID_TFCAT_TIP_SPEECH,
    &GUID_TFCAT_DISPLAYATTRIBUTEPROVIDER,
    &GUID_TFCAT_TIPCAP_IMMERSIVESUPPORT,
    &GUID_TFCAT_TIPCAP_UIELEMENTENABLED,
    &GUID_TFCAT_TIPCAP_SYSTRAYSUPPORT
};

struct ScopedComInit {
    bool initialized = false;
    ScopedComInit() noexcept {
        const HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
        initialized = SUCCEEDED(hr);
    }
    ~ScopedComInit() {
        if (initialized) {
            CoUninitialize();
        }
    }
};

std::wstring getDllPath() {
    std::wstring path(MAX_PATH, L'\0');
    for (;;) {
        const DWORD len = GetModuleFileNameW(
            g_hModule, path.data(), static_cast<DWORD>(path.size()));
        if (len == 0) {
            return {};
        }
        if (len < path.size()) {
            path.resize(len);
            return path;
        }
        if (path.size() >= 32768) {
            path.resize(len);
            return path;
        }
        path.resize(path.size() * 2);
    }
}

HRESULT setRegString(HKEY hKey, const wchar_t* valueName, const std::wstring& value) {
    const DWORD cb = static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t));
    const LSTATUS status = RegSetValueExW(
        hKey,
        valueName,
        0,
        REG_SZ,
        reinterpret_cast<const BYTE*>(value.c_str()),
        cb);
    return (status == ERROR_SUCCESS) ? S_OK : HRESULT_FROM_WIN32(status);
}

HRESULT registerComServer(const std::wstring& dllPath) {
    if (dllPath.empty()) {
        return E_FAIL;
    }

    const std::wstring clsidKeyPath = std::wstring(L"CLSID\\") + kVoiceMoreClsidString;
    HKEY hClsidKey = nullptr;
    LSTATUS st = RegCreateKeyExW(
        HKEY_CLASSES_ROOT,
        clsidKeyPath.c_str(),
        0,
        nullptr,
        REG_OPTION_NON_VOLATILE,
        KEY_WRITE,
        nullptr,
        &hClsidKey,
        nullptr);
    if (st != ERROR_SUCCESS) {
        return HRESULT_FROM_WIN32(st);
    }

    HRESULT hr = setRegString(hClsidKey, nullptr, kVoiceMoreServiceName);
    if (SUCCEEDED(hr)) {
        HKEY hInprocKey = nullptr;
        st = RegCreateKeyExW(
            hClsidKey,
            L"InprocServer32",
            0,
            nullptr,
            REG_OPTION_NON_VOLATILE,
            KEY_WRITE,
            nullptr,
            &hInprocKey,
            nullptr);
        if (st == ERROR_SUCCESS) {
            hr = setRegString(hInprocKey, nullptr, dllPath);
            if (SUCCEEDED(hr)) {
                hr = setRegString(hInprocKey, L"ThreadingModel", L"Apartment");
            }
            RegCloseKey(hInprocKey);
        } else {
            hr = HRESULT_FROM_WIN32(st);
        }
    }

    RegCloseKey(hClsidKey);
    return hr;
}

void unregisterComServer() {
    const std::wstring clsidKeyPath = std::wstring(L"CLSID\\") + kVoiceMoreClsidString;
    RegDeleteTreeW(HKEY_CLASSES_ROOT, clsidKeyPath.c_str());
}

HRESULT registerTsfCategories() {
    ComPtr<ITfCategoryMgr> categoryMgr;
    HRESULT hr = CoCreateInstance(
        CLSID_TF_CategoryMgr,
        nullptr,
        CLSCTX_INPROC_SERVER,
        IID_ITfCategoryMgr,
        categoryMgr.putVoid());
    if (FAILED(hr) || !categoryMgr) {
        return FAILED(hr) ? hr : E_FAIL;
    }

    for (const GUID* cat : kRegisteredCategories) {
        hr = categoryMgr->RegisterCategory(
            CLSID_VoiceMoreTextService,
            *cat,
            CLSID_VoiceMoreTextService);
        if (FAILED(hr)) {
            return hr;
        }
    }
    return S_OK;
}

void unregisterTsfCategories() {
    ComPtr<ITfCategoryMgr> categoryMgr;
    if (SUCCEEDED(CoCreateInstance(
            CLSID_TF_CategoryMgr,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_ITfCategoryMgr,
            categoryMgr.putVoid())) &&
        categoryMgr) {
        for (const GUID* cat : kRegisteredCategories) {
            categoryMgr->UnregisterCategory(
                CLSID_VoiceMoreTextService,
                *cat,
                CLSID_VoiceMoreTextService);
        }
    }
}

HRESULT registerTsfSpeechProfile(const std::wstring& dllPath) {
    ComPtr<ITfInputProcessorProfiles> profiles;
    HRESULT hr = CoCreateInstance(
        CLSID_TF_InputProcessorProfiles,
        nullptr,
        CLSCTX_INPROC_SERVER,
        IID_ITfInputProcessorProfiles,
        profiles.putVoid());
    if (FAILED(hr) || !profiles) {
        return FAILED(hr) ? hr : E_FAIL;
    }

    hr = profiles->Register(CLSID_VoiceMoreTextService);
    if (FAILED(hr)) {
        return hr;
    }

    const std::wstring desc(kVoiceMoreProfileDesc);
    ComPtr<ITfInputProcessorProfileMgr> profileMgr;
    if (SUCCEEDED(profiles->QueryInterface(
            IID_ITfInputProcessorProfileMgr, profileMgr.putVoid())) &&
        profileMgr) {
        hr = profileMgr->RegisterProfile(
            CLSID_VoiceMoreTextService,
            kSpeechProfileLangId,
            GUID_VoiceMoreProfile,
            desc.c_str(),
            static_cast<ULONG>(desc.size()),
            dllPath.c_str(),
            static_cast<ULONG>(dllPath.size()),
            0,
            nullptr,
            0,
            TRUE,
            0);
    } else {
        hr = profiles->AddLanguageProfile(
            CLSID_VoiceMoreTextService,
            kSpeechProfileLangId,
            GUID_VoiceMoreProfile,
            desc.c_str(),
            static_cast<ULONG>(desc.size()),
            dllPath.c_str(),
            static_cast<ULONG>(dllPath.size()),
            0);
    }

    return hr;
}

void unregisterTsfSpeechProfile() {
    ComPtr<ITfInputProcessorProfiles> profiles;
    if (SUCCEEDED(CoCreateInstance(
            CLSID_TF_InputProcessorProfiles,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_ITfInputProcessorProfiles,
            profiles.putVoid())) &&
        profiles) {
        ComPtr<ITfInputProcessorProfileMgr> profileMgr;
        if (SUCCEEDED(profiles->QueryInterface(
                IID_ITfInputProcessorProfileMgr, profileMgr.putVoid())) &&
            profileMgr) {
            profileMgr->UnregisterProfile(
                CLSID_VoiceMoreTextService,
                kSpeechProfileLangId,
                GUID_VoiceMoreProfile,
                0);
        } else {
            profiles->RemoveLanguageProfile(
                CLSID_VoiceMoreTextService,
                kSpeechProfileLangId,
                GUID_VoiceMoreProfile);
        }
        profiles->Unregister(CLSID_VoiceMoreTextService);
    }
}

} // namespace

} // namespace voicemore::ime

STDAPI DllUnregisterServer();

STDAPI DllRegisterServer() {
    using namespace voicemore::ime;

    const std::wstring dllPath = getDllPath();
    HRESULT hr = registerComServer(dllPath);
    if (FAILED(hr)) {
        return hr;
    }

    ScopedComInit comInit;

    // Register strictly under GUID_TFCAT_TIP_SPEECH (never GUID_TFCAT_TIP_KEYBOARD)
    // so the user's keyboard layout and Chinese/English IME state are untouched.
    hr = registerTsfSpeechProfile(dllPath);
    if (FAILED(hr)) {
        DllUnregisterServer();
        return hr;
    }

    hr = registerTsfCategories();
    if (FAILED(hr)) {
        DllUnregisterServer();
        return hr;
    }

    return S_OK;
}

STDAPI DllUnregisterServer() {
    using namespace voicemore::ime;

    ScopedComInit comInit;
    unregisterTsfCategories();
    unregisterTsfSpeechProfile();
    unregisterComServer();
    return S_OK;
}
