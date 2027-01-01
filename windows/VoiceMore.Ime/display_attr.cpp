#include "display_attr.hpp"
#include "class_factory.hpp"
#include "guids.h"

#include <oleauto.h>
#include <new>

namespace voicemore::ime {

TF_DISPLAYATTRIBUTE VoiceMoreDisplayAttributeInfo::makeDraftDefaultAttribute() noexcept {
    TF_DISPLAYATTRIBUTE da{};
    da.crText.type = TF_CT_NONE;
    da.crBk.type = TF_CT_NONE;
    da.lsStyle = TF_LS_DOT;
    da.fBoldLine = FALSE;
    da.crLine.type = TF_CT_NONE;
    da.bAttr = TF_ATTR_INPUT;
    return da;
}

TF_DISPLAYATTRIBUTE VoiceMoreDisplayAttributeInfo::makePolishDefaultAttribute() noexcept {
    TF_DISPLAYATTRIBUTE da{};
    da.crText.type = TF_CT_NONE;
    da.crBk.type = TF_CT_NONE;
    da.lsStyle = TF_LS_SOLID;
    da.fBoldLine = FALSE;
    da.crLine.type = TF_CT_NONE;
    da.bAttr = TF_ATTR_TARGET_CONVERTED;
    return da;
}

VoiceMoreDisplayAttributeInfo::VoiceMoreDisplayAttributeInfo(
    const GUID& guid,
    const wchar_t* description,
    const TF_DISPLAYATTRIBUTE& defaultAttr) noexcept
    : guid_(guid),
      description_(description),
      defaultAttr_(defaultAttr),
      currentAttr_(defaultAttr) {
    DllAddRef();
}

VoiceMoreDisplayAttributeInfo::~VoiceMoreDisplayAttributeInfo() {
    DllRelease();
}

HRESULT STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::QueryInterface(
    REFIID riid,
    void** ppvObject) {
    if (ppvObject == nullptr) {
        return E_POINTER;
    }
    *ppvObject = nullptr;
    if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_ITfDisplayAttributeInfo)) {
        *ppvObject = static_cast<ITfDisplayAttributeInfo*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

ULONG STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::AddRef() {
    return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
}

ULONG STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::Release() {
    const ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) {
        delete this;
    }
    return count;
}

HRESULT STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::GetGUID(GUID* pguid) {
    if (pguid == nullptr) {
        return E_INVALIDARG;
    }
    *pguid = guid_;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::GetDescription(BSTR* pbstrDesc) {
    if (pbstrDesc == nullptr) {
        return E_INVALIDARG;
    }
    *pbstrDesc = SysAllocString(description_ != nullptr ? description_ : L"");
    return (*pbstrDesc != nullptr) ? S_OK : E_OUTOFMEMORY;
}

HRESULT STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::GetAttributeInfo(
    TF_DISPLAYATTRIBUTE* pda) {
    if (pda == nullptr) {
        return E_INVALIDARG;
    }
    *pda = currentAttr_;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::SetAttributeInfo(
    const TF_DISPLAYATTRIBUTE* pda) {
    if (pda == nullptr) {
        return E_INVALIDARG;
    }
    currentAttr_ = *pda;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreDisplayAttributeInfo::Reset() {
    currentAttr_ = defaultAttr_;
    return S_OK;
}

// ============================================================================
// VoiceMoreEnumDisplayAttributeInfo
// ============================================================================

VoiceMoreEnumDisplayAttributeInfo::VoiceMoreEnumDisplayAttributeInfo(
    std::size_t index) noexcept
    : index_(index) {
    DllAddRef();
}

VoiceMoreEnumDisplayAttributeInfo::~VoiceMoreEnumDisplayAttributeInfo() {
    DllRelease();
}

HRESULT STDMETHODCALLTYPE VoiceMoreEnumDisplayAttributeInfo::QueryInterface(
    REFIID riid,
    void** ppvObject) {
    if (ppvObject == nullptr) {
        return E_POINTER;
    }
    *ppvObject = nullptr;
    if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IEnumTfDisplayAttributeInfo)) {
        *ppvObject = static_cast<IEnumTfDisplayAttributeInfo*>(this);
        AddRef();
        return S_OK;
    }
    return E_NOINTERFACE;
}

ULONG STDMETHODCALLTYPE VoiceMoreEnumDisplayAttributeInfo::AddRef() {
    return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
}

ULONG STDMETHODCALLTYPE VoiceMoreEnumDisplayAttributeInfo::Release() {
    const ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) {
        delete this;
    }
    return count;
}

HRESULT STDMETHODCALLTYPE VoiceMoreEnumDisplayAttributeInfo::Clone(
    IEnumTfDisplayAttributeInfo** ppEnum) {
    if (ppEnum == nullptr) {
        return E_INVALIDARG;
    }
    *ppEnum = new (std::nothrow) VoiceMoreEnumDisplayAttributeInfo(index_);
    return (*ppEnum != nullptr) ? S_OK : E_OUTOFMEMORY;
}

HRESULT STDMETHODCALLTYPE VoiceMoreEnumDisplayAttributeInfo::Next(
    ULONG ulCount,
    ITfDisplayAttributeInfo** rgInfo,
    ULONG* pcFetched) {
    if (pcFetched != nullptr) {
        *pcFetched = 0;
    }
    if (ulCount == 0) {
        return S_OK;
    }
    if (rgInfo == nullptr) {
        return E_INVALIDARG;
    }

    ULONG fetched = 0;
    while (fetched < ulCount && index_ < kAttributeCount) {
        ITfDisplayAttributeInfo* item = nullptr;
        if (index_ == 0) {
            item = new (std::nothrow) VoiceMoreDisplayAttributeInfo(
                GUID_VoiceMoreDisplayAttrDraft,
                kVoiceMoreDraftAttrDesc,
                VoiceMoreDisplayAttributeInfo::makeDraftDefaultAttribute());
        } else if (index_ == 1) {
            item = new (std::nothrow) VoiceMoreDisplayAttributeInfo(
                GUID_VoiceMoreDisplayAttrPolish,
                kVoiceMorePolishAttrDesc,
                VoiceMoreDisplayAttributeInfo::makePolishDefaultAttribute());
        }
        if (item == nullptr) {
            for (ULONG i = 0; i < fetched; ++i) {
                rgInfo[i]->Release();
                rgInfo[i] = nullptr;
            }
            return E_OUTOFMEMORY;
        }
        rgInfo[fetched++] = item;
        ++index_;
    }

    if (pcFetched != nullptr) {
        *pcFetched = fetched;
    }
    return (fetched == ulCount) ? S_OK : S_FALSE;
}

HRESULT STDMETHODCALLTYPE VoiceMoreEnumDisplayAttributeInfo::Reset() {
    index_ = 0;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreEnumDisplayAttributeInfo::Skip(ULONG ulCount) {
    if (index_ + ulCount > kAttributeCount) {
        index_ = kAttributeCount;
        return S_FALSE;
    }
    index_ += ulCount;
    return S_OK;
}

} // namespace voicemore::ime
