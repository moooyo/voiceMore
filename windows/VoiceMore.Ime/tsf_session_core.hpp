#pragma once

#include "json_protocol.hpp"
#include "live_draft_guard.hpp"

#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>

namespace voicemore::ime {

struct ClientMarkedProbe {
    bool hasLiveComposition = false;
    std::optional<std::u16string> textAtComposition;
};

/// Abstract composition host isolating pure TSF session controller logic from
/// COM/TSF APIs so `TsfSessionCore` is 100% unit-testable without UAC.
class ICompositionHost {
public:
    virtual ~ICompositionHost() = default;

    [[nodiscard]] virtual bool hasFocusedClient() const = 0;
    [[nodiscard]] virtual std::string clientAppName() const = 0;
    [[nodiscard]] virtual bool isReadOnlyOrPassword() const = 0;

    virtual bool setMarkedText(std::u16string_view text, bool polishStyle) = 0;
    [[nodiscard]] virtual ClientMarkedProbe probeLiveComposition() const = 0;
    virtual bool commitComposition(std::u16string_view text) = 0;
    virtual bool clearComposition() = 0;

    /// Commits raw text and pins a tracked range for next-sentence queueing.
    virtual bool commitAndTrackRange(
        std::string_view trackId,
        std::u16string_view rawText,
        std::size_t* outStartOffset) = 0;

    /// Reads the live text currently inside a tracked range.
    [[nodiscard]] virtual std::optional<std::u16string> readTrackedRange(
        std::string_view trackId) const = 0;

    /// Atomically replaces an unmodified tracked range with polished text and
    /// releases its range handle.
    virtual bool replaceTrackedRange(
        std::string_view trackId,
        std::u16string_view polishedText) = 0;

    /// Releases a tracked range handle without performing any document edit.
    virtual void releaseTrackedRange(std::string_view trackId) = 0;

    virtual void sendResponse(const PipeResponse& response) = 0;
    virtual void watchHostProcess(std::uint32_t hostPid) = 0;
};

/// Pure TSF dictation session controller implementing all safety invariants:
/// - FIFO-32 ended-session rejection
/// - Monotonic updateMarked sequence numbers
/// - Client target app verification and read-only/password guard
/// - Live marked-substring cross-check before atomic commit
/// - Esc cancel / user-key safe commit & interrupt
/// - Re-entrancy-free focus-loss and external-termination teardown
/// - Next-sentence queueing tracked-range replacement guard
/// - Host crash watchdog cleanup
class TsfSessionCore {
public:
    explicit TsfSessionCore(ICompositionHost& host) noexcept : host_(host) {}

    bool handleCommand(const PipeCommand& cmd);

    void onFocusGained();
    void onFocusLost();
    void onCompositionTerminatedExternally();

    /// Handles a key-down event from `ITfKeyEventSink`.
    /// Returns true if the key should be consumed (Esc during active draft),
    /// false if the key should pass through to the target application.
    [[nodiscard]] bool onKeyDown(std::uint32_t vkCode);

    void onTrackedRangeEditedExternally(std::string_view trackId);
    void onExternalDocumentEdit(std::size_t editStart, std::size_t oldLen, std::size_t newLen);
    void onHostProcessExited();

    /// Resets all in-memory session, ended-session, and tracked-range state on TSF Deactivate.
    void reset();

    [[nodiscard]] static bool isPureModifierKey(std::uint32_t vkCode) noexcept;

    [[nodiscard]] bool hasActiveComposition() const noexcept {
        return hasActiveComposition_ || !currentMarkedText_.empty();
    }
    [[nodiscard]] const std::string& activeSessionId() const noexcept {
        return activeSessionId_;
    }
    [[nodiscard]] const std::u16string& currentMarkedText() const noexcept {
        return currentMarkedText_;
    }
    [[nodiscard]] bool isSessionEnded(std::string_view sessionId) const {
        return endedSessions_.isEnded(sessionId);
    }
    [[nodiscard]] const TrackedRangeState& trackedRanges() const noexcept {
        return trackedRanges_;
    }

private:
    bool handlePing(const PipeCommand& cmd);
    bool handleUpdateMarked(const PipeCommand& cmd);
    bool handleCommit(const PipeCommand& cmd);
    bool handleCommitCurrent(const PipeCommand& cmd);
    bool handleCancel(const PipeCommand& cmd);
    bool handleTrackCommit(const PipeCommand& cmd);
    bool handleReplaceTracked(const PipeCommand& cmd);

    bool isLiveDraftSafe(std::u16string_view expectedText, bool verifiedLiveSub) const;
    void resetActiveSessionState() noexcept;
    void releaseAllTrackedRanges();

    void sendAck(
        std::string_view sessionId,
        std::string_view ackKind,
        bool ok,
        std::string_view trackId = {});
    void sendUserInterrupted(std::string_view sessionId);
    void sendReady(bool hasClient, std::string_view clientApp);

    ICompositionHost& host_;
    EndedSessionTracker endedSessions_{32};
    MonotonicSeqGuard seqGuard_{};
    TrackedRangeState trackedRanges_{16};

    std::string activeSessionId_;
    std::u16string currentMarkedText_;
    bool clientVerifiedLiveSubstring_ = false;
    bool hasActiveComposition_ = false;
};

} // namespace voicemore::ime
