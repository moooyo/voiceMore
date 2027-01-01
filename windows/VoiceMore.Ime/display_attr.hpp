#pragma once

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <msctf.h>

#include <atomic>
#include <cstddef>

namespace voicemore::ime {

/// ITfDisplayAttributeInfo implementation providing Voice More's dotted
/// underline for live dictation drafts (`TF_LS_DOT`) and solid underline for
/// polish-transition spans.
class VoiceMoreDisplayAttributeInfo final : public ITfDisplayAttributeInfo {
public:
    VoiceMoreDisplayAttributeInfo(
        const GUID& guid,
        const wchar_t* description,
        const TF_DISPLAYATTRIBUTE& defaultAttr) noexcept;
    ~VoiceMoreDisplayAttributeInfo();

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override;
    ULONG STDMETHODCALLTYPE AddRef() override;
    ULONG STDMETHODCALLTYPE Release() override;

    // ITfDisplayAttributeInfo
    HRESULT STDMETHODCALLTYPE GetGUID(GUID* pguid) override;
    HRESULT STDMETHODCALLTYPE GetDescription(BSTR* pbstrDesc) override;
    HRESULT STDMETHODCALLTYPE GetAttributeInfo(TF_DISPLAYATTRIBUTE* pda) override;
    HRESULT STDMETHODCALLTYPE SetAttributeInfo(const TF_DISPLAYATTRIBUTE* pda) override;
    HRESULT STDMETHODCALLTYPE Reset() override;

    static TF_DISPLAYATTRIBUTE makeDraftDefaultAttribute() noexcept;
    static TF_DISPLAYATTRIBUTE makePolishDefaultAttribute() noexcept;

private:
    std::atomic<ULONG> refCount_{1};
    GUID guid_;
    const wchar_t* description_;
    TF_DISPLAYATTRIBUTE defaultAttr_;
    TF_DISPLAYATTRIBUTE currentAttr_;
};

/// Enumerator over Voice More's registered display attributes.
class VoiceMoreEnumDisplayAttributeInfo final : public IEnumTfDisplayAttributeInfo {
public:
    explicit VoiceMoreEnumDisplayAttributeInfo(std::size_t index = 0) noexcept;
    ~VoiceMoreEnumDisplayAttributeInfo();

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override;
    ULONG STDMETHODCALLTYPE AddRef() override;
    ULONG STDMETHODCALLTYPE Release() override;

    // IEnumTfDisplayAttributeInfo
    HRESULT STDMETHODCALLTYPE Clone(IEnumTfDisplayAttributeInfo** ppEnum) override;
    HRESULT STDMETHODCALLTYPE Next(
        ULONG ulCount,
        ITfDisplayAttributeInfo** rgInfo,
        ULONG* pcFetched) override;
    HRESULT STDMETHODCALLTYPE Reset() override;
    HRESULT STDMETHODCALLTYPE Skip(ULONG ulCount) override;

private:
    static constexpr std::size_t kAttributeCount = 2;

    std::atomic<ULONG> refCount_{1};
    std::size_t index_;
};

} // namespace voicemore::ime
