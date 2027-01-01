#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <unknwn.h>

#include <atomic>

namespace voicemore::ime {

extern HINSTANCE g_hModule;

void DllAddRef() noexcept;
void DllRelease() noexcept;
long DllRefCount() noexcept;

class VoiceMoreClassFactory final : public IClassFactory {
public:
    VoiceMoreClassFactory() noexcept;
    ~VoiceMoreClassFactory();

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override;
    ULONG STDMETHODCALLTYPE AddRef() override;
    ULONG STDMETHODCALLTYPE Release() override;

    // IClassFactory
    HRESULT STDMETHODCALLTYPE CreateInstance(
        IUnknown* pUnkOuter,
        REFIID riid,
        void** ppvObject) override;
    HRESULT STDMETHODCALLTYPE LockServer(BOOL fLock) override;

private:
    std::atomic<ULONG> refCount_{1};
};

} // namespace voicemore::ime
