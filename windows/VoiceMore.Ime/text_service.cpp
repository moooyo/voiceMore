#include "text_service.hpp"
#include "class_factory.hpp"
#include "display_attr.hpp"
#include "guids.h"

#include <oleauto.h>

#include <algorithm>
#include <array>
#include <cwctype>
#include <new>
#include <utility>

namespace voicemore::ime {

namespace {

constexpr UINT WM_VOICEMORE_DRAIN_QUEUE = WM_APP + 1;
constexpr wchar_t kMsgWindowClassName[] = L"VoiceMoreTsfMessageWindow";

class LambdaEditSession final : public ITfEditSession {
public:
    explicit LambdaEditSession(std::function<HRESULT(TfEditCookie)> fn)
        : fn_(std::move(fn)) {}

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override {
        if (ppvObject == nullptr) {
            return E_POINTER;
        }
        *ppvObject = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_ITfEditSession)) {
            *ppvObject = static_cast<ITfEditSession*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    ULONG STDMETHODCALLTYPE AddRef() override {
        return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
    }

    ULONG STDMETHODCALLTYPE Release() override {
        const ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
        if (count == 0) {
            delete this;
        }
        return count;
    }

    HRESULT STDMETHODCALLTYPE DoEditSession(TfEditCookie ec) override {
        return fn_ ? fn_(ec) : S_OK;
    }

private:
    std::atomic<ULONG> refCount_{1};
    std::function<HRESULT(TfEditCookie)> fn_;
};

struct ScopedBoolGuard {
    bool& flag;
    bool prev;
    explicit ScopedBoolGuard(bool& f) noexcept : flag(f), prev(f) { flag = true; }
    ~ScopedBoolGuard() { flag = prev; }
};

bool isPasswordEditWindow(HWND hwnd) noexcept {
    if (hwnd == nullptr || !IsWindow(hwnd)) {
        return false;
    }
    const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    if ((style & ES_PASSWORD) == 0) {
        return false;
    }
    wchar_t className[64]{};
    const int len = GetClassNameW(hwnd, className, static_cast<int>(std::size(className)));
    if (len <= 0) {
        return false;
    }
    std::wstring lower(className, static_cast<std::size_t>(len));
    std::transform(lower.begin(), lower.end(), lower.begin(), [](wchar_t ch) {
        return static_cast<wchar_t>(std::towlower(ch));
    });
    return lower == L"edit" || lower.find(L"richedit") != std::wstring::npos;
}

} // namespace

VoiceMoreTextService::VoiceMoreTextService()
    : core_(*this) {
    DllAddRef();
}

VoiceMoreTextService::~VoiceMoreTextService() {
    clearHostWatchdog();
    pipeClient_.stop();
    destroyMessageWindow();
    DllRelease();
}

// ============================================================================
// IUnknown
// ============================================================================

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::QueryInterface(
    REFIID riid,
    void** ppvObject) {
    if (ppvObject == nullptr) {
        return E_POINTER;
    }
    *ppvObject = nullptr;

    if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_ITfTextInputProcessorEx)) {
        *ppvObject = static_cast<ITfTextInputProcessorEx*>(this);
    } else if (IsEqualIID(riid, IID_ITfTextInputProcessor)) {
        *ppvObject = static_cast<ITfTextInputProcessor*>(this);
    } else if (IsEqualIID(riid, IID_ITfThreadMgrEventSink)) {
        *ppvObject = static_cast<ITfThreadMgrEventSink*>(this);
    } else if (IsEqualIID(riid, IID_ITfCompositionSink)) {
        *ppvObject = static_cast<ITfCompositionSink*>(this);
    } else if (IsEqualIID(riid, IID_ITfKeyEventSink)) {
        *ppvObject = static_cast<ITfKeyEventSink*>(this);
    } else if (IsEqualIID(riid, IID_ITfDisplayAttributeProvider)) {
        *ppvObject = static_cast<ITfDisplayAttributeProvider*>(this);
    } else if (IsEqualIID(riid, IID_ITfTextEditSink)) {
        *ppvObject = static_cast<ITfTextEditSink*>(this);
    } else {
        return E_NOINTERFACE;
    }

    AddRef();
    return S_OK;
}

ULONG STDMETHODCALLTYPE VoiceMoreTextService::AddRef() {
    return refCount_.fetch_add(1, std::memory_order_relaxed) + 1;
}

ULONG STDMETHODCALLTYPE VoiceMoreTextService::Release() {
    const ULONG count = refCount_.fetch_sub(1, std::memory_order_acq_rel) - 1;
    if (count == 0) {
        delete this;
    }
    return count;
}

// ============================================================================
// ITfTextInputProcessor / ITfTextInputProcessorEx
// ============================================================================

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::Activate(
    ITfThreadMgr* ptim,
    TfClientId tid) {
    return ActivateEx(ptim, tid, 0);
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::ActivateEx(
    ITfThreadMgr* ptim,
    TfClientId tid,
    DWORD /*dwFlags*/) {
    if (ptim == nullptr) {
        return E_INVALIDARG;
    }

    threadMgr_.reset(ptim);
    threadMgr_->AddRef();
    clientId_ = tid;
    currentExeName_ = queryCurrentProcessExeName();
    isForeground_ = true;

    initDisplayAttributeAtoms();

    if (!createMessageWindow()) {
        Deactivate();
        return E_FAIL;
    }

    adviseThreadMgrSink();
    adviseKeyEventSink();

    ComPtr<ITfDocumentMgr> initialDocMgr;
    if (SUCCEEDED(threadMgr_->GetFocus(initialDocMgr.put())) && initialDocMgr) {
        attachFocusedDocumentMgr(initialDocMgr.get());
    }

    PipeClientCallbacks cbs;
    cbs.onConnected = [this]() {
        PendingStaEvent ev;
        ev.type = PendingStaEvent::Type::PipeConnected;
        postStaEvent(std::move(ev));
    };
    cbs.onLineReceived = [this](std::string line) {
        PendingStaEvent ev;
        ev.type = PendingStaEvent::Type::PipeCommandLine;
        ev.line = std::move(line);
        postStaEvent(std::move(ev));
    };
    pipeClient_.start(std::move(cbs));

    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::Deactivate() {
    clearHostWatchdog();
    pipeClient_.stop();
    destroyMessageWindow();

    {
        std::lock_guard<std::mutex> lock(staQueueMutex_);
        staQueue_.clear();
    }

    unadviseTextEditSink();
    unadviseKeyEventSink();
    unadviseThreadMgrSink();

    activeComposition_.reset();
    trackedTfRanges_.clear();
    core_.reset();
    focusedContext_.reset();
    focusedDocMgr_.reset();
    threadMgr_.reset();
    clientId_ = TF_CLIENTID_NULL;
    draftAttrAtom_ = TF_INVALID_GUIDATOM;
    polishAttrAtom_ = TF_INVALID_GUIDATOM;

    return S_OK;
}

// ============================================================================
// ITfThreadMgrEventSink
// ============================================================================

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnInitDocumentMgr(ITfDocumentMgr* /*pdim*/) {
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnUninitDocumentMgr(ITfDocumentMgr* /*pdim*/) {
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnSetFocus(
    ITfDocumentMgr* pdimFocus,
    ITfDocumentMgr* /*pdimPrevFocus*/) {
    // Pure teardown without synchronous RequestEditSession during focus loss.
    const bool hadFocused = static_cast<bool>(focusedContext_);
    unadviseTextEditSink();
    activeComposition_.reset();
    focusedContext_.reset();
    focusedDocMgr_.reset();

    if (hadFocused) {
        core_.onFocusLost();
    }
    trackedTfRanges_.clear();

    if (pdimFocus != nullptr) {
        attachFocusedDocumentMgr(pdimFocus);
    }

    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnPushContext(ITfContext* /*pic*/) {
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnPopContext(ITfContext* /*pic*/) {
    return S_OK;
}

// ============================================================================
// ITfCompositionSink
// ============================================================================

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnCompositionTerminated(
    TfEditCookie /*ecWrite*/,
    ITfComposition* pComposition) {
    // Never request synchronous edit sessions inside OnCompositionTerminated.
    if (pComposition == nullptr || pComposition == activeComposition_.get()) {
        activeComposition_.reset();
    }
    core_.onCompositionTerminatedExternally();
    return S_OK;
}

// ============================================================================
// ITfKeyEventSink
// ============================================================================

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnSetFocus(BOOL fForeground) {
    isForeground_ = (fForeground != FALSE);
    if (!isForeground_) {
        // Pure teardown — never invoke RequestEditSession inside OnSetFocus(FALSE).
        activeComposition_.reset();
        core_.onFocusLost();
        trackedTfRanges_.clear();
    } else {
        core_.onFocusGained();
    }
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnTestKeyDown(
    ITfContext* /*pic*/,
    WPARAM wParam,
    LPARAM /*lParam*/,
    BOOL* pfEaten) {
    if (pfEaten == nullptr) {
        return E_INVALIDARG;
    }
    *pfEaten = FALSE;

    if (!core_.hasActiveComposition()) {
        return S_OK;
    }

    const std::uint32_t vk = static_cast<std::uint32_t>(wParam);
    if (TsfSessionCore::isPureModifierKey(vk)) {
        return S_OK;
    }

    // Query-only callback: never mutate document/composition state inside OnTestKeyDown.
    // Returning TRUE asks TSF to invoke OnKeyDown, which commits/clears the draft safely
    // and returns FALSE for non-Esc keys so the target application still receives the key.
    *pfEaten = TRUE;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnTestKeyUp(
    ITfContext* /*pic*/,
    WPARAM /*wParam*/,
    LPARAM /*lParam*/,
    BOOL* pfEaten) {
    if (pfEaten == nullptr) {
        return E_INVALIDARG;
    }
    *pfEaten = FALSE;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnKeyDown(
    ITfContext* /*pic*/,
    WPARAM wParam,
    LPARAM /*lParam*/,
    BOOL* pfEaten) {
    if (pfEaten == nullptr) {
        return E_INVALIDARG;
    }
    const bool eaten = core_.onKeyDown(static_cast<std::uint32_t>(wParam));
    *pfEaten = eaten ? TRUE : FALSE;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnKeyUp(
    ITfContext* /*pic*/,
    WPARAM /*wParam*/,
    LPARAM /*lParam*/,
    BOOL* pfEaten) {
    if (pfEaten == nullptr) {
        return E_INVALIDARG;
    }
    *pfEaten = FALSE;
    return S_OK;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnPreservedKey(
    ITfContext* /*pic*/,
    REFGUID /*rguid*/,
    BOOL* pfEaten) {
    if (pfEaten == nullptr) {
        return E_INVALIDARG;
    }
    *pfEaten = FALSE;
    return S_OK;
}

// ============================================================================
// ITfDisplayAttributeProvider
// ============================================================================

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::EnumDisplayAttributeInfo(
    IEnumTfDisplayAttributeInfo** ppEnum) {
    if (ppEnum == nullptr) {
        return E_INVALIDARG;
    }
    *ppEnum = new (std::nothrow) VoiceMoreEnumDisplayAttributeInfo(0);
    return (*ppEnum != nullptr) ? S_OK : E_OUTOFMEMORY;
}

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::GetDisplayAttributeInfo(
    REFGUID guid,
    ITfDisplayAttributeInfo** ppInfo) {
    if (ppInfo == nullptr) {
        return E_INVALIDARG;
    }
    *ppInfo = nullptr;

    if (IsEqualGUID(guid, GUID_VoiceMoreDisplayAttrDraft)) {
        *ppInfo = new (std::nothrow) VoiceMoreDisplayAttributeInfo(
            GUID_VoiceMoreDisplayAttrDraft,
            kVoiceMoreDraftAttrDesc,
            VoiceMoreDisplayAttributeInfo::makeDraftDefaultAttribute());
        return (*ppInfo != nullptr) ? S_OK : E_OUTOFMEMORY;
    }
    if (IsEqualGUID(guid, GUID_VoiceMoreDisplayAttrPolish)) {
        *ppInfo = new (std::nothrow) VoiceMoreDisplayAttributeInfo(
            GUID_VoiceMoreDisplayAttrPolish,
            kVoiceMorePolishAttrDesc,
            VoiceMoreDisplayAttributeInfo::makePolishDefaultAttribute());
        return (*ppInfo != nullptr) ? S_OK : E_OUTOFMEMORY;
    }
    return E_INVALIDARG;
}

// ============================================================================
// ITfTextEditSink
// ============================================================================

HRESULT STDMETHODCALLTYPE VoiceMoreTextService::OnEndEdit(
    ITfContext* /*pic*/,
    TfEditCookie ecReadOnly,
    ITfEditRecord* pEditRecord) {
    if (isInternalEdit_ || pEditRecord == nullptr || trackedTfRanges_.empty()) {
        return S_OK;
    }

    ComPtr<IEnumTfRanges> enumRanges;
    if (FAILED(pEditRecord->GetTextAndPropertyUpdates(
            TF_GTP_INCL_TEXT, nullptr, 0, enumRanges.put())) ||
        !enumRanges) {
        return S_OK;
    }

    ITfRange* rawChanged = nullptr;
    ULONG fetched = 0;
    while (enumRanges->Next(1, &rawChanged, &fetched) == S_OK && fetched == 1) {
        ComPtr<ITfRange> changed(rawChanged);
        rawChanged = nullptr;

        BOOL changedEmpty = FALSE;
        changed->IsEmpty(ecReadOnly, &changedEmpty);

        for (const auto& kv : trackedTfRanges_) {
            const std::string& trackId = kv.first;
            ITfRange* tracked = kv.second.get();
            if (tracked == nullptr) {
                continue;
            }
            const TrackedRangeEntry* entry = core_.trackedRanges().find(trackId);
            if (entry == nullptr || entry->modified) {
                continue;
            }

            LONG cmpStartEnd = 0;
            LONG cmpEndStart = 0;
            LONG cmpStartStart = 0;
            if (FAILED(changed->CompareStart(ecReadOnly, tracked, TF_ANCHOR_END, &cmpStartEnd)) ||
                FAILED(changed->CompareEnd(ecReadOnly, tracked, TF_ANCHOR_START, &cmpEndStart)) ||
                FAILED(changed->CompareStart(ecReadOnly, tracked, TF_ANCHOR_START, &cmpStartStart))) {
                continue;
            }

            bool overlaps = false;
            if (!changedEmpty) {
                overlaps = (cmpStartEnd < 0 && cmpEndStart > 0);
            } else {
                // Collapsed edit record (e.g., deletion) inside the tracked span.
                overlaps = (cmpStartStart > 0 && cmpStartEnd < 0);
            }

            if (overlaps) {
                core_.onTrackedRangeEditedExternally(trackId);
            } else if (cmpStartEnd <= 0 && cmpEndStart >= 0) {
                // Boundary touch: verify live text still matches expected raw text.
                const auto live = readRangeText(ecReadOnly, tracked);
                if (!live.has_value() || !matchesTrackedRangeText(entry->expectedText, *live)) {
                    core_.onTrackedRangeEditedExternally(trackId);
                }
            }
        }
    }

    return S_OK;
}

// ============================================================================
// ICompositionHost implementation
// ============================================================================

bool VoiceMoreTextService::hasFocusedClient() const {
    return static_cast<bool>(focusedContext_) && isForeground_;
}

std::string VoiceMoreTextService::clientAppName() const {
    return currentExeName_;
}

bool VoiceMoreTextService::isReadOnlyOrPassword() const {
    if (!focusedContext_) {
        return true;
    }

    TF_STATUS status{};
    if (SUCCEEDED(focusedContext_->GetStatus(&status))) {
        if ((status.dwStaticFlags & TS_SD_READONLY) != 0 ||
            (status.dwDynamicFlags & TS_SD_READONLY) != 0) {
            return true;
        }
    }

    HWND focusHwnd = GetFocus();
    if (focusHwnd == nullptr) {
        ComPtr<ITfContextView> activeView;
        if (SUCCEEDED(focusedContext_->GetActiveView(activeView.put())) && activeView) {
            activeView->GetWnd(&focusHwnd);
        }
    }
    if (isPasswordEditWindow(focusHwnd)) {
        return true;
    }

    return false;
}

bool VoiceMoreTextService::setMarkedText(std::u16string_view text, bool polishStyle) {
    if (!focusedContext_) {
        return false;
    }

    if (text.empty()) {
        if (!activeComposition_) {
            return true;
        }
        return clearComposition();
    }

    const TfGuidAtom attrAtom = polishStyle ? polishAttrAtom_ : draftAttrAtom_;
    return runEditSession(TF_ES_SYNC | TF_ES_READWRITE, [&](TfEditCookie ec) -> HRESULT {
        if (!activeComposition_) {
            ComPtr<ITfInsertAtSelection> insertAtSel;
            ComPtr<ITfContextComposition> ctxComp;
            if (FAILED(focusedContext_->QueryInterface(
                    IID_ITfInsertAtSelection, insertAtSel.putVoid())) ||
                FAILED(focusedContext_->QueryInterface(
                    IID_ITfContextComposition, ctxComp.putVoid()))) {
                return E_NOINTERFACE;
            }

            ComPtr<ITfRange> insertRange;
            HRESULT hr = insertAtSel->InsertTextAtSelection(
                ec, TF_IAS_QUERYONLY, nullptr, 0, insertRange.put());
            if (FAILED(hr) || !insertRange) {
                hr = insertAtSel->InsertTextAtSelection(
                    ec, 0, L"", 0, insertRange.put());
                if (FAILED(hr) || !insertRange) {
                    return FAILED(hr) ? hr : E_FAIL;
                }
            }

            hr = ctxComp->StartComposition(
                ec,
                insertRange.get(),
                static_cast<ITfCompositionSink*>(this),
                activeComposition_.put());
            if (FAILED(hr) || !activeComposition_) {
                return FAILED(hr) ? hr : E_FAIL;
            }
        }

        ComPtr<ITfRange> compRange;
        HRESULT hr = activeComposition_->GetRange(compRange.put());
        if (FAILED(hr) || !compRange) {
            return FAILED(hr) ? hr : E_FAIL;
        }

        const wchar_t* wPtr = reinterpret_cast<const wchar_t*>(text.data());
        const LONG cch = static_cast<LONG>(text.size());
        hr = compRange->SetText(ec, 0, cch > 0 ? wPtr : L"", cch);
        if (FAILED(hr)) {
            return hr;
        }

        if (cch > 0) {
            applyDisplayAttribute(focusedContext_.get(), ec, compRange.get(), attrAtom);
        } else {
            clearDisplayAttribute(focusedContext_.get(), ec, compRange.get());
        }

        collapseSelectionToRangeEnd(focusedContext_.get(), ec, compRange.get());
        return S_OK;
    });
}

ClientMarkedProbe VoiceMoreTextService::probeLiveComposition() const {
    ClientMarkedProbe probe{};
    if (!focusedContext_ || !activeComposition_) {
        return probe;
    }

    runEditSession(TF_ES_SYNC | TF_ES_READ, [&](TfEditCookie ec) -> HRESULT {
        if (!activeComposition_) {
            return S_OK;
        }
        ComPtr<ITfRange> compRange;
        if (FAILED(activeComposition_->GetRange(compRange.put())) || !compRange) {
            return S_OK;
        }
        BOOL isEmpty = FALSE;
        if (SUCCEEDED(compRange->IsEmpty(ec, &isEmpty)) && isEmpty) {
            probe.hasLiveComposition = false;
            return S_OK;
        }
        probe.hasLiveComposition = true;
        probe.textAtComposition = readRangeText(ec, compRange.get());
        return S_OK;
    });

    return probe;
}

bool VoiceMoreTextService::commitComposition(std::u16string_view text) {
    if (!focusedContext_) {
        return false;
    }

    return runEditSession(TF_ES_SYNC | TF_ES_READWRITE, [&](TfEditCookie ec) -> HRESULT {
        const wchar_t* wPtr = reinterpret_cast<const wchar_t*>(text.data());
        const LONG cch = static_cast<LONG>(text.size());

        if (activeComposition_) {
            ComPtr<ITfRange> compRange;
            HRESULT hr = activeComposition_->GetRange(compRange.put());
            if (FAILED(hr) || !compRange) {
                activeComposition_.reset();
                return FAILED(hr) ? hr : E_FAIL;
            }
            clearDisplayAttribute(focusedContext_.get(), ec, compRange.get());
            hr = compRange->SetText(ec, 0, cch > 0 ? wPtr : L"", cch);
            if (FAILED(hr)) {
                return hr;
            }
            collapseSelectionToRangeEnd(focusedContext_.get(), ec, compRange.get());
            activeComposition_->EndComposition(ec);
            activeComposition_.reset();
            return S_OK;
        }

        ComPtr<ITfInsertAtSelection> insertAtSel;
        HRESULT hr = focusedContext_->QueryInterface(
            IID_ITfInsertAtSelection, insertAtSel.putVoid());
        if (FAILED(hr) || !insertAtSel) {
            return FAILED(hr) ? hr : E_NOINTERFACE;
        }
        ComPtr<ITfRange> insertedRange;
        hr = insertAtSel->InsertTextAtSelection(
            ec, 0, cch > 0 ? wPtr : L"", cch, insertedRange.put());
        if (FAILED(hr)) {
            return hr;
        }
        if (insertedRange) {
            collapseSelectionToRangeEnd(focusedContext_.get(), ec, insertedRange.get());
        }
        return S_OK;
    });
}

bool VoiceMoreTextService::clearComposition() {
    if (!focusedContext_) {
        activeComposition_.reset();
        return false;
    }
    if (!activeComposition_) {
        return true;
    }

    return runEditSession(TF_ES_SYNC | TF_ES_READWRITE, [&](TfEditCookie ec) -> HRESULT {
        if (!activeComposition_) {
            return S_OK;
        }
        ComPtr<ITfRange> compRange;
        if (SUCCEEDED(activeComposition_->GetRange(compRange.put())) && compRange) {
            clearDisplayAttribute(focusedContext_.get(), ec, compRange.get());
            compRange->SetText(ec, 0, L"", 0);
            collapseSelectionToRangeEnd(focusedContext_.get(), ec, compRange.get());
        }
        activeComposition_->EndComposition(ec);
        activeComposition_.reset();
        return S_OK;
    });
}

bool VoiceMoreTextService::commitAndTrackRange(
    std::string_view trackId,
    std::u16string_view rawText,
    std::size_t* outStartOffset) {
    if (outStartOffset != nullptr) {
        *outStartOffset = 0;
    }
    if (!focusedContext_ || trackId.empty() || rawText.empty()) {
        return false;
    }

    ComPtr<ITfRange> trackedClone;
    const bool ok = runEditSession(TF_ES_SYNC | TF_ES_READWRITE, [&](TfEditCookie ec) -> HRESULT {
        const wchar_t* wPtr = reinterpret_cast<const wchar_t*>(rawText.data());
        const LONG cch = static_cast<LONG>(rawText.size());
        ComPtr<ITfRange> committedRange;

        if (activeComposition_) {
            HRESULT hr = activeComposition_->GetRange(committedRange.put());
            if (FAILED(hr) || !committedRange) {
                activeComposition_.reset();
                return FAILED(hr) ? hr : E_FAIL;
            }
            clearDisplayAttribute(focusedContext_.get(), ec, committedRange.get());
            hr = committedRange->SetText(ec, 0, wPtr, cch);
            if (FAILED(hr)) {
                return hr;
            }
            hr = committedRange->Clone(trackedClone.put());
            if (SUCCEEDED(hr) && trackedClone) {
                // Anchor start forward and end backward so adjacent edits (such
                // as dictating Sentence 2 immediately after Sentence 1) never
                // expand this tracked range.
                trackedClone->SetGravity(ec, TF_GRAVITY_FORWARD, TF_GRAVITY_BACKWARD);
            }
            collapseSelectionToRangeEnd(focusedContext_.get(), ec, committedRange.get());
            activeComposition_->EndComposition(ec);
            activeComposition_.reset();
            return S_OK;
        }

        ComPtr<ITfInsertAtSelection> insertAtSel;
        HRESULT hr = focusedContext_->QueryInterface(
            IID_ITfInsertAtSelection, insertAtSel.putVoid());
        if (FAILED(hr) || !insertAtSel) {
            return FAILED(hr) ? hr : E_NOINTERFACE;
        }
        hr = insertAtSel->InsertTextAtSelection(ec, 0, wPtr, cch, committedRange.put());
        if (FAILED(hr) || !committedRange) {
            return FAILED(hr) ? hr : E_FAIL;
        }
        if (SUCCEEDED(committedRange->Clone(trackedClone.put())) && trackedClone) {
            trackedClone->SetGravity(ec, TF_GRAVITY_FORWARD, TF_GRAVITY_BACKWARD);
        }
        collapseSelectionToRangeEnd(focusedContext_.get(), ec, committedRange.get());
        return S_OK;
    });

    if (ok && trackedClone) {
        trackedTfRanges_[std::string(trackId)] = std::move(trackedClone);
        return true;
    }
    return false;
}

std::optional<std::u16string> VoiceMoreTextService::readTrackedRange(
    std::string_view trackId) const {
    if (!focusedContext_) {
        return std::nullopt;
    }
    auto it = trackedTfRanges_.find(std::string(trackId));
    if (it == trackedTfRanges_.end() || !it->second) {
        return std::nullopt;
    }

    ITfRange* pRange = it->second.get();
    std::optional<std::u16string> result;
    runEditSession(TF_ES_SYNC | TF_ES_READ, [&](TfEditCookie ec) -> HRESULT {
        result = readRangeText(ec, pRange);
        return S_OK;
    });
    return result;
}

bool VoiceMoreTextService::replaceTrackedRange(
    std::string_view trackId,
    std::u16string_view polishedText) {
    auto it = trackedTfRanges_.find(std::string(trackId));
    if (it == trackedTfRanges_.end()) {
        return false;
    }
    ComPtr<ITfRange> pRange = std::move(it->second);
    trackedTfRanges_.erase(it);

    if (!focusedContext_ || !pRange) {
        return false;
    }

    return runEditSession(TF_ES_SYNC | TF_ES_READWRITE, [&](TfEditCookie ec) -> HRESULT {
        const wchar_t* wPtr = reinterpret_cast<const wchar_t*>(polishedText.data());
        const LONG cch = static_cast<LONG>(polishedText.size());
        return pRange->SetText(ec, 0, cch > 0 ? wPtr : L"", cch);
    });
}

void VoiceMoreTextService::releaseTrackedRange(std::string_view trackId) {
    trackedTfRanges_.erase(std::string(trackId));
}

void VoiceMoreTextService::sendResponse(const PipeResponse& response) {
    pipeClient_.sendLine(serializeResponseLine(response));
}

void VoiceMoreTextService::watchHostProcess(std::uint32_t hostPid) {
    if (hostPid == 0 || hostPid == watchedHostPid_.load(std::memory_order_acquire)) {
        return;
    }

    clearHostWatchdog();

    HANDLE hProc = OpenProcess(SYNCHRONIZE, FALSE, static_cast<DWORD>(hostPid));
    if (hProc == nullptr) {
        return;
    }

    // Publish watchedHostPid_ before RegisterWaitForSingleObject so an immediate
    // callback (if the host already exited) observes the exact PID without a race.
    watchedHostPid_.store(hostPid, std::memory_order_release);

    HANDLE hWait = nullptr;
    if (!RegisterWaitForSingleObject(
            &hWait,
            hProc,
            &VoiceMoreTextService::HostProcessWaitCallback,
            this,
            INFINITE,
            WT_EXECUTEONLYONCE)) {
        watchedHostPid_.store(0, std::memory_order_release);
        CloseHandle(hProc);
        return;
    }

    hostProcessHandle_ = hProc;
    hostWaitHandle_ = hWait;
}

// ============================================================================
// Hidden STA HWND_MESSAGE Window & Watchdog
// ============================================================================

bool VoiceMoreTextService::createMessageWindow() {
    WNDCLASSEXW wc{};
    wc.cbSize = sizeof(wc);
    wc.lpfnWndProc = &VoiceMoreTextService::MessageWndProc;
    wc.hInstance = g_hModule;
    wc.lpszClassName = kMsgWindowClassName;

    if (RegisterClassExW(&wc) == 0 && GetLastError() != ERROR_CLASS_ALREADY_EXISTS) {
        return false;
    }

    HWND hwnd = CreateWindowExW(
        0,
        kMsgWindowClassName,
        nullptr,
        0,
        0, 0, 0, 0,
        HWND_MESSAGE,
        nullptr,
        g_hModule,
        this);
    if (hwnd == nullptr) {
        return false;
    }

    messageHwnd_.store(hwnd, std::memory_order_release);
    return true;
}

void VoiceMoreTextService::destroyMessageWindow() {
    HWND hwnd = messageHwnd_.exchange(nullptr, std::memory_order_acq_rel);
    if (hwnd != nullptr) {
        DestroyWindow(hwnd);
    }
}

void VoiceMoreTextService::postStaEvent(PendingStaEvent ev) {
    HWND hwnd = nullptr;
    {
        std::lock_guard<std::mutex> lock(staQueueMutex_);
        if (staQueue_.size() >= 256) {
            staQueue_.pop_front();
        }
        staQueue_.push_back(std::move(ev));
        hwnd = messageHwnd_.load(std::memory_order_acquire);
    }
    if (hwnd != nullptr) {
        PostMessageW(hwnd, WM_VOICEMORE_DRAIN_QUEUE, 0, 0);
    }
}

void VoiceMoreTextService::drainPendingStaEvents() {
    std::deque<PendingStaEvent> batch;
    {
        std::lock_guard<std::mutex> lock(staQueueMutex_);
        batch.swap(staQueue_);
    }

    for (const auto& ev : batch) {
        switch (ev.type) {
        case PendingStaEvent::Type::PipeConnected:
            core_.onFocusGained();
            break;
        case PendingStaEvent::Type::PipeCommandLine: {
            PipeCommand cmd;
            if (parseCommandLine(ev.line, cmd)) {
                core_.handleCommand(cmd);
            }
            break;
        }
        case PendingStaEvent::Type::HostProcessExited:
            if (ev.hostPid != 0 && ev.hostPid == watchedHostPid_.load(std::memory_order_acquire)) {
                clearHostWatchdog();
                core_.onHostProcessExited();
            }
            break;
        }
    }
}

LRESULT CALLBACK VoiceMoreTextService::MessageWndProc(
    HWND hwnd,
    UINT msg,
    WPARAM wParam,
    LPARAM lParam) {
    if (msg == WM_NCCREATE) {
        const auto* cs = reinterpret_cast<const CREATESTRUCTW*>(lParam);
        SetWindowLongPtrW(
            hwnd,
            GWLP_USERDATA,
            reinterpret_cast<LONG_PTR>(cs->lpCreateParams));
        return TRUE;
    }

    auto* self = reinterpret_cast<VoiceMoreTextService*>(
        GetWindowLongPtrW(hwnd, GWLP_USERDATA));
    if (self != nullptr && msg == WM_VOICEMORE_DRAIN_QUEUE) {
        self->drainPendingStaEvents();
        return 0;
    }

    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

void VoiceMoreTextService::clearHostWatchdog() {
    if (hostWaitHandle_ != nullptr) {
        UnregisterWaitEx(hostWaitHandle_, INVALID_HANDLE_VALUE);
        hostWaitHandle_ = nullptr;
    }
    if (hostProcessHandle_ != nullptr) {
        CloseHandle(hostProcessHandle_);
        hostProcessHandle_ = nullptr;
    }
    watchedHostPid_.store(0, std::memory_order_release);
}

VOID CALLBACK VoiceMoreTextService::HostProcessWaitCallback(
    PVOID lpParameter,
    BOOLEAN /*timerOrWaitFired*/) {
    auto* self = static_cast<VoiceMoreTextService*>(lpParameter);
    if (self == nullptr) {
        return;
    }
    PendingStaEvent ev;
    ev.type = PendingStaEvent::Type::HostProcessExited;
    ev.hostPid = self->watchedHostPid_.load(std::memory_order_acquire);
    self->postStaEvent(std::move(ev));
}

// ============================================================================
// TSF Helpers
// ============================================================================

void VoiceMoreTextService::initDisplayAttributeAtoms() {
    ComPtr<ITfCategoryMgr> categoryMgr;
    if (SUCCEEDED(CoCreateInstance(
            CLSID_TF_CategoryMgr,
            nullptr,
            CLSCTX_INPROC_SERVER,
            IID_ITfCategoryMgr,
            categoryMgr.putVoid())) &&
        categoryMgr) {
        categoryMgr->RegisterGUID(GUID_VoiceMoreDisplayAttrDraft, &draftAttrAtom_);
        categoryMgr->RegisterGUID(GUID_VoiceMoreDisplayAttrPolish, &polishAttrAtom_);
    }
}

void VoiceMoreTextService::adviseThreadMgrSink() {
    if (!threadMgr_) {
        return;
    }
    ComPtr<ITfSource> source;
    if (SUCCEEDED(threadMgr_->QueryInterface(IID_ITfSource, source.putVoid())) && source) {
        source->AdviseSink(
            IID_ITfThreadMgrEventSink,
            static_cast<ITfThreadMgrEventSink*>(this),
            &threadMgrSinkCookie_);
    }
}

void VoiceMoreTextService::unadviseThreadMgrSink() {
    if (!threadMgr_ || threadMgrSinkCookie_ == TF_INVALID_COOKIE) {
        return;
    }
    ComPtr<ITfSource> source;
    if (SUCCEEDED(threadMgr_->QueryInterface(IID_ITfSource, source.putVoid())) && source) {
        source->UnadviseSink(threadMgrSinkCookie_);
    }
    threadMgrSinkCookie_ = TF_INVALID_COOKIE;
}

void VoiceMoreTextService::adviseKeyEventSink() {
    if (!threadMgr_ || keyEventSinkAdvised_) {
        return;
    }
    ComPtr<ITfKeystrokeMgr> keyMgr;
    if (SUCCEEDED(threadMgr_->QueryInterface(IID_ITfKeystrokeMgr, keyMgr.putVoid())) && keyMgr) {
        if (SUCCEEDED(keyMgr->AdviseKeyEventSink(
                clientId_, static_cast<ITfKeyEventSink*>(this), TRUE))) {
            keyEventSinkAdvised_ = true;
        }
    }
}

void VoiceMoreTextService::unadviseKeyEventSink() {
    if (!threadMgr_ || !keyEventSinkAdvised_) {
        return;
    }
    ComPtr<ITfKeystrokeMgr> keyMgr;
    if (SUCCEEDED(threadMgr_->QueryInterface(IID_ITfKeystrokeMgr, keyMgr.putVoid())) && keyMgr) {
        keyMgr->UnadviseKeyEventSink(clientId_);
    }
    keyEventSinkAdvised_ = false;
}

void VoiceMoreTextService::adviseTextEditSink(ITfContext* pContext) {
    unadviseTextEditSink();
    if (pContext == nullptr) {
        return;
    }
    ComPtr<ITfSource> source;
    if (SUCCEEDED(pContext->QueryInterface(IID_ITfSource, source.putVoid())) && source) {
        if (SUCCEEDED(source->AdviseSink(
                IID_ITfTextEditSink,
                static_cast<ITfTextEditSink*>(this),
                &textEditSinkCookie_))) {
            textEditSinkContext_.reset(pContext);
            textEditSinkContext_->AddRef();
        }
    }
}

void VoiceMoreTextService::unadviseTextEditSink() {
    if (!textEditSinkContext_ || textEditSinkCookie_ == TF_INVALID_COOKIE) {
        textEditSinkContext_.reset();
        textEditSinkCookie_ = TF_INVALID_COOKIE;
        return;
    }
    ComPtr<ITfSource> source;
    if (SUCCEEDED(textEditSinkContext_->QueryInterface(IID_ITfSource, source.putVoid())) && source) {
        source->UnadviseSink(textEditSinkCookie_);
    }
    textEditSinkCookie_ = TF_INVALID_COOKIE;
    textEditSinkContext_.reset();
}

void VoiceMoreTextService::attachFocusedDocumentMgr(ITfDocumentMgr* pdimFocus) {
    if (pdimFocus == nullptr) {
        return;
    }
    ComPtr<ITfContext> topCtx;
    if (FAILED(pdimFocus->GetTop(topCtx.put())) || !topCtx) {
        return;
    }
    focusedDocMgr_.reset(pdimFocus);
    focusedDocMgr_->AddRef();
    focusedContext_ = std::move(topCtx);
    adviseTextEditSink(focusedContext_.get());
    core_.onFocusGained();
}

bool VoiceMoreTextService::runEditSession(
    DWORD flags,
    std::function<HRESULT(TfEditCookie)> fn) const {
    if (!focusedContext_ || clientId_ == TF_CLIENTID_NULL) {
        return false;
    }
    auto* session = new (std::nothrow) LambdaEditSession([this, f = std::move(fn)](TfEditCookie ec) {
        ScopedBoolGuard guard(isInternalEdit_);
        return f(ec);
    });
    if (session == nullptr) {
        return false;
    }

    HRESULT hrSession = E_FAIL;
    const HRESULT hr = focusedContext_->RequestEditSession(
        clientId_, session, flags, &hrSession);
    session->Release();
    return SUCCEEDED(hr) && SUCCEEDED(hrSession);
}

std::optional<std::u16string> VoiceMoreTextService::readRangeText(
    TfEditCookie ec,
    ITfRange* pRange) {
    if (pRange == nullptr) {
        return std::nullopt;
    }
    ComPtr<ITfRange> cursor;
    if (FAILED(pRange->Clone(cursor.put())) || !cursor) {
        return std::nullopt;
    }

    std::u16string out;
    std::array<wchar_t, 512> buf{};
    for (;;) {
        ULONG fetched = 0;
        const HRESULT hr = cursor->GetText(
            ec,
            TF_TF_MOVESTART,
            buf.data(),
            static_cast<ULONG>(buf.size()),
            &fetched);
        if (FAILED(hr)) {
            return std::nullopt;
        }
        if (fetched == 0) {
            break;
        }
        out.append(reinterpret_cast<const char16_t*>(buf.data()), fetched);
        if (out.size() > 65536) {
            break;
        }
    }
    return out;
}

void VoiceMoreTextService::applyDisplayAttribute(
    ITfContext* pContext,
    TfEditCookie ec,
    ITfRange* pRange,
    TfGuidAtom atom) {
    if (pContext == nullptr || pRange == nullptr || atom == TF_INVALID_GUIDATOM) {
        return;
    }
    ComPtr<ITfProperty> prop;
    if (SUCCEEDED(pContext->GetProperty(GUID_PROP_ATTRIBUTE, prop.put())) && prop) {
        VARIANT var;
        VariantInit(&var);
        var.vt = VT_I4;
        var.lVal = static_cast<LONG>(atom);
        prop->SetValue(ec, pRange, &var);
    }
}

void VoiceMoreTextService::clearDisplayAttribute(
    ITfContext* pContext,
    TfEditCookie ec,
    ITfRange* pRange) {
    if (pContext == nullptr || pRange == nullptr) {
        return;
    }
    ComPtr<ITfProperty> prop;
    if (SUCCEEDED(pContext->GetProperty(GUID_PROP_ATTRIBUTE, prop.put())) && prop) {
        prop->Clear(ec, pRange);
    }
}

void VoiceMoreTextService::collapseSelectionToRangeEnd(
    ITfContext* pContext,
    TfEditCookie ec,
    ITfRange* pRange) {
    if (pContext == nullptr || pRange == nullptr) {
        return;
    }
    ComPtr<ITfRange> endRange;
    if (FAILED(pRange->Clone(endRange.put())) || !endRange) {
        return;
    }
    if (FAILED(endRange->Collapse(ec, TF_ANCHOR_END))) {
        return;
    }
    TF_SELECTION sel{};
    sel.range = endRange.get();
    sel.style.ase = TF_AE_NONE;
    sel.style.fInterimChar = FALSE;
    pContext->SetSelection(ec, 1, &sel);
}

std::string VoiceMoreTextService::queryCurrentProcessExeName() {
    std::wstring path(MAX_PATH, L'\0');
    for (;;) {
        const DWORD len = GetModuleFileNameW(
            nullptr, path.data(), static_cast<DWORD>(path.size()));
        if (len == 0) {
            return {};
        }
        if (len < path.size()) {
            path.resize(len);
            break;
        }
        if (path.size() >= 32768) {
            path.resize(len);
            break;
        }
        path.resize(path.size() * 2);
    }

    const std::size_t slash = path.find_last_of(L"\\/");
    const std::wstring_view fileName =
        (slash == std::wstring::npos) ? std::wstring_view(path) : std::wstring_view(path).substr(slash + 1);
    return utf16ToUtf8(std::u16string_view(
        reinterpret_cast<const char16_t*>(fileName.data()), fileName.size()));
}

} // namespace voicemore::ime
