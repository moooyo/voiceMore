#include "class_factory.hpp"
#include "guids.h"

#include <atomic>
#include <new>

namespace voicemore::ime {

HINSTANCE g_hModule = nullptr;

namespace {
std::atomic<long> g_dllRefCount{0};
} // namespace

void DllAddRef() noexcept {
    g_dllRefCount.fetch_add(1, std::memory_order_relaxed);
}

void DllRelease() noexcept {
    g_dllRefCount.fetch_sub(1, std::memory_order_acq_rel);
}

long DllRefCount() noexcept {
    return g_dllRefCount.load(std::memory_order_acquire);
}

} // namespace voicemore::ime

BOOL WINAPI DllMain(HINSTANCE hInstance, DWORD dwReason, LPVOID /*lpReserved*/) {
    if (dwReason == DLL_PROCESS_ATTACH) {
        voicemore::ime::g_hModule = hInstance;
        DisableThreadLibraryCalls(hInstance);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv) {
    if (ppv == nullptr) {
        return E_POINTER;
    }
    *ppv = nullptr;

    if (!IsEqualCLSID(rclsid, voicemore::ime::CLSID_VoiceMoreTextService)) {
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    auto* factory = new (std::nothrow) voicemore::ime::VoiceMoreClassFactory();
    if (factory == nullptr) {
        return E_OUTOFMEMORY;
    }

    const HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

STDAPI DllCanUnloadNow() {
    return (voicemore::ime::DllRefCount() == 0) ? S_OK : S_FALSE;
}
