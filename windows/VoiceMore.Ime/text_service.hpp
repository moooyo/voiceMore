#pragma once

#include "com_helpers.hpp"
#include "pipe_client.hpp"
#include "tsf_session_core.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <msctf.h>

#include <atomic>
#include <cstdint>
#include <deque>
#include <functional>
#include <mutex>
#include <string>
#include <unordered_map>

namespace voicemore::ime {

/// COM TSF Speech Text Service DLL entry object.
/// Bridges TSF COM sinks, display attributes, Named Pipe IPC, STA message
/// marshaling, and host crash watchdog to the unit-testable `TsfSessionCore`.
class VoiceMoreTextService final
    : public ITfTextInputProcessorEx,
      public ITfThreadMgrEventSink,
      public ITfCompositionSink,
      public ITfKeyEventSink,
      public ITfDisplayAttributeProvider,
      public ITfTextEditSink,
      private ICompositionHost {
public:
    VoiceMoreTextService();
    ~VoiceMoreTextService() override;

    // IUnknown
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override;
    ULONG STDMETHODCALLTYPE AddRef() override;
    ULONG STDMETHODCALLTYPE Release() override;

    // ITfTextInputProcessor
    HRESULT STDMETHODCALLTYPE Activate(ITfThreadMgr* ptim, TfClientId tid) override;
    HRESULT STDMETHODCALLTYPE Deactivate() override;

    // ITfTextInputProcessorEx
    HRESULT STDMETHODCALLTYPE ActivateEx(
        ITfThreadMgr* ptim,
        TfClientId tid,
        DWORD dwFlags) override;

    // ITfThreadMgrEventSink
    HRESULT STDMETHODCALLTYPE OnInitDocumentMgr(ITfDocumentMgr* pdim) override;
    HRESULT STDMETHODCALLTYPE OnUninitDocumentMgr(ITfDocumentMgr* pdim) override;
    HRESULT STDMETHODCALLTYPE OnSetFocus(
        ITfDocumentMgr* pdimFocus,
        ITfDocumentMgr* pdimPrevFocus) override;
    HRESULT STDMETHODCALLTYPE OnPushContext(ITfContext* pic) override;
    HRESULT STDMETHODCALLTYPE OnPopContext(ITfContext* pic) override;

    // ITfCompositionSink
    HRESULT STDMETHODCALLTYPE OnCompositionTerminated(
        TfEditCookie ecWrite,
        ITfComposition* pComposition) override;

    // ITfKeyEventSink
    HRESULT STDMETHODCALLTYPE OnSetFocus(BOOL fForeground) override;
    HRESULT STDMETHODCALLTYPE OnTestKeyDown(
        ITfContext* pic,
        WPARAM wParam,
        LPARAM lParam,
        BOOL* pfEaten) override;
    HRESULT STDMETHODCALLTYPE OnTestKeyUp(
        ITfContext* pic,
        WPARAM wParam,
        LPARAM lParam,
        BOOL* pfEaten) override;
    HRESULT STDMETHODCALLTYPE OnKeyDown(
        ITfContext* pic,
        WPARAM wParam,
        LPARAM lParam,
        BOOL* pfEaten) override;
    HRESULT STDMETHODCALLTYPE OnKeyUp(
        ITfContext* pic,
        WPARAM wParam,
        LPARAM lParam,
        BOOL* pfEaten) override;
    HRESULT STDMETHODCALLTYPE OnPreservedKey(
        ITfContext* pic,
        REFGUID rguid,
        BOOL* pfEaten) override;

    // ITfDisplayAttributeProvider
    HRESULT STDMETHODCALLTYPE EnumDisplayAttributeInfo(
        IEnumTfDisplayAttributeInfo** ppEnum) override;
    HRESULT STDMETHODCALLTYPE GetDisplayAttributeInfo(
        REFGUID guid,
        ITfDisplayAttributeInfo** ppInfo) override;

    // ITfTextEditSink
    HRESULT STDMETHODCALLTYPE OnEndEdit(
        ITfContext* pic,
        TfEditCookie ecReadOnly,
        ITfEditRecord* pEditRecord) override;

private:
    struct PendingStaEvent {
        enum class Type {
            PipeConnected,
            PipeCommandLine,
            HostProcessExited
        };
        Type type = Type::PipeConnected;
        std::string line;
        std::uint32_t hostPid = 0;
    };

    // ICompositionHost
    [[nodiscard]] bool hasFocusedClient() const override;
    [[nodiscard]] std::string clientAppName() const override;
    [[nodiscard]] bool isReadOnlyOrPassword() const override;
    bool setMarkedText(std::u16string_view text, bool polishStyle) override;
    [[nodiscard]] ClientMarkedProbe probeLiveComposition() const override;
    bool commitComposition(std::u16string_view text) override;
    bool clearComposition() override;
    bool commitAndTrackRange(
        std::string_view trackId,
        std::u16string_view rawText,
        std::size_t* outStartOffset) override;
    [[nodiscard]] std::optional<std::u16string> readTrackedRange(
        std::string_view trackId) const override;
    bool replaceTrackedRange(
        std::string_view trackId,
        std::u16string_view polishedText) override;
    void releaseTrackedRange(std::string_view trackId) override;
    void sendResponse(const PipeResponse& response) override;
    void watchHostProcess(std::uint32_t hostPid) override;

    // STA message window & event marshaling
    bool createMessageWindow();
    void destroyMessageWindow();
    void postStaEvent(PendingStaEvent ev);
    void drainPendingStaEvents();
    static LRESULT CALLBACK MessageWndProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam);

    // TSF sink & edit session helpers
    void initDisplayAttributeAtoms();
    void adviseThreadMgrSink();
    void unadviseThreadMgrSink();
    void adviseKeyEventSink();
    void unadviseKeyEventSink();
    void adviseTextEditSink(ITfContext* pContext);
    void unadviseTextEditSink();
    void attachFocusedDocumentMgr(ITfDocumentMgr* pdimFocus);

    bool runEditSession(
        DWORD flags,
        std::function<HRESULT(TfEditCookie)> fn) const;
    static std::optional<std::u16string> readRangeText(TfEditCookie ec, ITfRange* pRange);
    static void applyDisplayAttribute(
        ITfContext* pContext,
        TfEditCookie ec,
        ITfRange* pRange,
        TfGuidAtom atom);
    static void clearDisplayAttribute(
        ITfContext* pContext,
        TfEditCookie ec,
        ITfRange* pRange);
    static void collapseSelectionToRangeEnd(
        ITfContext* pContext,
        TfEditCookie ec,
        ITfRange* pRange);
    static std::string queryCurrentProcessExeName();

    // Host crash watchdog
    void clearHostWatchdog();
    static VOID CALLBACK HostProcessWaitCallback(PVOID lpParameter, BOOLEAN timerOrWaitFired);

    std::atomic<ULONG> refCount_{1};

    ComPtr<ITfThreadMgr> threadMgr_;
    TfClientId clientId_ = TF_CLIENTID_NULL;
    DWORD threadMgrSinkCookie_ = TF_INVALID_COOKIE;
    DWORD textEditSinkCookie_ = TF_INVALID_COOKIE;
    bool keyEventSinkAdvised_ = false;
    bool isForeground_ = true;

    ComPtr<ITfDocumentMgr> focusedDocMgr_;
    ComPtr<ITfContext> focusedContext_;
    ComPtr<ITfContext> textEditSinkContext_;
    ComPtr<ITfComposition> activeComposition_;
    std::unordered_map<std::string, ComPtr<ITfRange>> trackedTfRanges_;

    TfGuidAtom draftAttrAtom_ = TF_INVALID_GUIDATOM;
    TfGuidAtom polishAttrAtom_ = TF_INVALID_GUIDATOM;

    std::string currentExeName_;
    mutable bool isInternalEdit_ = false;

    std::atomic<HWND> messageHwnd_{nullptr};
    std::mutex staQueueMutex_;
    std::deque<PendingStaEvent> staQueue_;

    HANDLE hostProcessHandle_ = nullptr;
    HANDLE hostWaitHandle_ = nullptr;
    std::atomic<std::uint32_t> watchedHostPid_{0};

    PipeClient pipeClient_;
    TsfSessionCore core_;
};

} // namespace voicemore::ime
