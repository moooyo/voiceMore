#include "tsf_session_core.hpp"

namespace voicemore::ime {

namespace {

constexpr std::uint32_t kVkShift    = 0x10;
constexpr std::uint32_t kVkControl  = 0x11;
constexpr std::uint32_t kVkMenu     = 0x12;
constexpr std::uint32_t kVkCapital  = 0x14;
constexpr std::uint32_t kVkEscape   = 0x1B;
constexpr std::uint32_t kVkLWin     = 0x5B;
constexpr std::uint32_t kVkRWin     = 0x5C;
constexpr std::uint32_t kVkNumLock  = 0x90;
constexpr std::uint32_t kVkScroll   = 0x91;
constexpr std::uint32_t kVkLShift   = 0xA0;
constexpr std::uint32_t kVkRShift   = 0xA1;
constexpr std::uint32_t kVkLControl = 0xA2;
constexpr std::uint32_t kVkRControl = 0xA3;
constexpr std::uint32_t kVkLMenu    = 0xA4;
constexpr std::uint32_t kVkRMenu    = 0xA5;

} // namespace

bool TsfSessionCore::isPureModifierKey(std::uint32_t vkCode) noexcept {
    switch (vkCode) {
    case kVkShift:
    case kVkControl:
    case kVkMenu:
    case kVkCapital:
    case kVkLWin:
    case kVkRWin:
    case kVkNumLock:
    case kVkScroll:
    case kVkLShift:
    case kVkRShift:
    case kVkLControl:
    case kVkRControl:
    case kVkLMenu:
    case kVkRMenu:
        return true;
    default:
        return false;
    }
}

bool TsfSessionCore::handleCommand(const PipeCommand& cmd) {
    if (cmd.hostPid > 0) {
        host_.watchHostProcess(cmd.hostPid);
    }

    switch (cmd.kind) {
    case CommandKind::Ping:           return handlePing(cmd);
    case CommandKind::UpdateMarked:   return handleUpdateMarked(cmd);
    case CommandKind::Commit:         return handleCommit(cmd);
    case CommandKind::CommitCurrent:  return handleCommitCurrent(cmd);
    case CommandKind::Cancel:         return handleCancel(cmd);
    case CommandKind::TrackCommit:    return handleTrackCommit(cmd);
    case CommandKind::ReplaceTracked: return handleReplaceTracked(cmd);
    case CommandKind::Unknown:
    default:
        return false;
    }
}

bool TsfSessionCore::handlePing(const PipeCommand& cmd) {
    const bool ready = host_.hasFocusedClient() && !host_.isReadOnlyOrPassword();
    PipeResponse resp;
    resp.kind = ResponseKind::Pong;
    resp.sessionId = cmd.sessionId;
    resp.hasClient = ready;
    resp.clientApp = ready ? host_.clientAppName() : std::string{};
    host_.sendResponse(resp);
    return true;
}

bool TsfSessionCore::handleUpdateMarked(const PipeCommand& cmd) {
    if (cmd.sessionId.empty() || endedSessions_.isEnded(cmd.sessionId)) {
        sendAck(cmd.sessionId, "updateMarked", false);
        return false;
    }

    if (!host_.hasFocusedClient() || host_.isReadOnlyOrPassword()) {
        sendAck(cmd.sessionId, "updateMarked", false);
        return false;
    }

    const std::string clientApp = host_.clientAppName();
    if (!matchesClientTarget(cmd.targetApp, clientApp, /*caseInsensitive=*/true)) {
        endedSessions_.markEnded(cmd.sessionId);
        sendAck(cmd.sessionId, "updateMarked", false);
        return false;
    }

    if (activeSessionId_ != cmd.sessionId) {
        if (!activeSessionId_.empty()) {
            endedSessions_.markEnded(activeSessionId_);
        }
        resetActiveSessionState();
        activeSessionId_ = cmd.sessionId;
    }

    if (!seqGuard_.accept(cmd.seq)) {
        sendAck(cmd.sessionId, "updateMarked", false);
        return false;
    }

    if (!host_.setMarkedText(cmd.text, cmd.polishStyle)) {
        sendAck(cmd.sessionId, "updateMarked", false);
        return false;
    }

    currentMarkedText_ = cmd.text;
    hasActiveComposition_ = !cmd.text.empty();

    if (!clientVerifiedLiveSubstring_ && !cmd.text.empty()) {
        const ClientMarkedProbe probe = host_.probeLiveComposition();
        if (probe.hasLiveComposition &&
            probe.textAtComposition.has_value() &&
            matchesClientMarkedSubstring(cmd.text, *probe.textAtComposition)) {
            clientVerifiedLiveSubstring_ = true;
        }
    }

    sendAck(cmd.sessionId, "updateMarked", true);
    return true;
}

bool TsfSessionCore::handleCommit(const PipeCommand& cmd) {
    if (cmd.sessionId.empty() ||
        endedSessions_.isEnded(cmd.sessionId) ||
        (!activeSessionId_.empty() && activeSessionId_ != cmd.sessionId)) {
        sendAck(cmd.sessionId, "commit", false);
        return false;
    }

    if (!host_.hasFocusedClient() || host_.isReadOnlyOrPassword()) {
        endedSessions_.markEnded(cmd.sessionId);
        resetActiveSessionState();
        sendAck(cmd.sessionId, "commit", false);
        return false;
    }

    const std::string clientApp = host_.clientAppName();
    if (!matchesClientTarget(cmd.targetApp, clientApp, /*caseInsensitive=*/true)) {
        endedSessions_.markEnded(cmd.sessionId);
        if (activeSessionId_ == cmd.sessionId) {
            resetActiveSessionState();
        }
        sendAck(cmd.sessionId, "commit", false);
        return false;
    }

    if (!currentMarkedText_.empty()) {
        if (!isLiveDraftSafe(currentMarkedText_, clientVerifiedLiveSubstring_)) {
            endedSessions_.markEnded(cmd.sessionId);
            resetActiveSessionState();
            sendAck(cmd.sessionId, "commit", false);
            return false;
        }
    }

    endedSessions_.markEnded(cmd.sessionId);
    resetActiveSessionState();

    const bool ok = host_.commitComposition(cmd.text);
    sendAck(cmd.sessionId, "commit", ok);
    return ok;
}

bool TsfSessionCore::handleCommitCurrent(const PipeCommand& cmd) {
    if (cmd.sessionId.empty() ||
        endedSessions_.isEnded(cmd.sessionId) ||
        (!activeSessionId_.empty() && activeSessionId_ != cmd.sessionId)) {
        sendAck(cmd.sessionId, "commitCurrent", false);
        return false;
    }

    if (host_.hasFocusedClient()) {
        const std::string clientApp = host_.clientAppName();
        if (!matchesClientTarget(cmd.targetApp, clientApp, /*caseInsensitive=*/true)) {
            endedSessions_.markEnded(cmd.sessionId);
            if (activeSessionId_ == cmd.sessionId) {
                resetActiveSessionState();
            }
            sendAck(cmd.sessionId, "commitCurrent", false);
            return false;
        }
    }

    endedSessions_.markEnded(cmd.sessionId);
    const std::u16string text = std::move(currentMarkedText_);
    const bool verifiedSub = clientVerifiedLiveSubstring_;
    resetActiveSessionState();

    if (text.empty()) {
        sendAck(cmd.sessionId, "commitCurrent", true);
        return true;
    }

    if (!host_.hasFocusedClient() || host_.isReadOnlyOrPassword()) {
        sendAck(cmd.sessionId, "commitCurrent", false);
        return false;
    }

    if (!isLiveDraftSafe(text, verifiedSub)) {
        sendAck(cmd.sessionId, "commitCurrent", true);
        return true;
    }

    const bool ok = host_.commitComposition(text);
    sendAck(cmd.sessionId, "commitCurrent", ok);
    return ok;
}

bool TsfSessionCore::handleCancel(const PipeCommand& cmd) {
    if (!activeSessionId_.empty() &&
        !cmd.sessionId.empty() &&
        cmd.sessionId != activeSessionId_) {
        return false;
    }

    if (host_.hasFocusedClient()) {
        const std::string clientApp = host_.clientAppName();
        if (!matchesClientTarget(cmd.targetApp, clientApp, /*caseInsensitive=*/true)) {
            if (!cmd.sessionId.empty()) {
                endedSessions_.markEnded(cmd.sessionId);
            }
            sendAck(cmd.sessionId, "cancel", false);
            return false;
        }
    }

    if (!cmd.sessionId.empty()) {
        endedSessions_.markEnded(cmd.sessionId);
    }
    if (!activeSessionId_.empty()) {
        endedSessions_.markEnded(activeSessionId_);
    }

    const std::u16string text = std::move(currentMarkedText_);
    const bool verifiedSub = clientVerifiedLiveSubstring_;
    const bool wasComposing = hasActiveComposition_ || !text.empty();
    resetActiveSessionState();

    if (wasComposing && host_.hasFocusedClient() && !host_.isReadOnlyOrPassword()) {
        if (text.empty() || isLiveDraftSafe(text, verifiedSub)) {
            host_.clearComposition();
        }
    }

    sendAck(cmd.sessionId, "cancel", true);
    return true;
}

bool TsfSessionCore::handleTrackCommit(const PipeCommand& cmd) {
    const std::string& trackKey = !cmd.trackId.empty() ? cmd.trackId : cmd.sessionId;
    if (cmd.sessionId.empty() ||
        trackKey.empty() ||
        endedSessions_.isEnded(cmd.sessionId) ||
        (!activeSessionId_.empty() && activeSessionId_ != cmd.sessionId)) {
        sendAck(cmd.sessionId, "trackCommit", false, trackKey);
        return false;
    }

    if (!host_.hasFocusedClient() || host_.isReadOnlyOrPassword()) {
        endedSessions_.markEnded(cmd.sessionId);
        resetActiveSessionState();
        sendAck(cmd.sessionId, "trackCommit", false, trackKey);
        return false;
    }

    const std::string clientApp = host_.clientAppName();
    if (!matchesClientTarget(cmd.targetApp, clientApp, /*caseInsensitive=*/true)) {
        endedSessions_.markEnded(cmd.sessionId);
        if (activeSessionId_ == cmd.sessionId) {
            resetActiveSessionState();
        }
        sendAck(cmd.sessionId, "trackCommit", false, trackKey);
        return false;
    }

    const std::u16string rawText = !cmd.text.empty() ? cmd.text : currentMarkedText_;
    if (rawText.empty()) {
        endedSessions_.markEnded(cmd.sessionId);
        resetActiveSessionState();
        sendAck(cmd.sessionId, "trackCommit", false, trackKey);
        return false;
    }

    if (!currentMarkedText_.empty()) {
        if (!isLiveDraftSafe(currentMarkedText_, clientVerifiedLiveSubstring_)) {
            endedSessions_.markEnded(cmd.sessionId);
            resetActiveSessionState();
            sendAck(cmd.sessionId, "trackCommit", false, trackKey);
            return false;
        }
    }

    endedSessions_.markEnded(cmd.sessionId);
    resetActiveSessionState();

    std::size_t startOffset = 0;
    const bool ok = host_.commitAndTrackRange(trackKey, rawText, &startOffset);
    if (ok) {
        const auto evicted = trackedRanges_.track(trackKey, rawText, startOffset);
        for (const auto& evictedId : evicted) {
            host_.releaseTrackedRange(evictedId);
        }
    }

    sendAck(cmd.sessionId, "trackCommit", ok, trackKey);
    return ok;
}

bool TsfSessionCore::handleReplaceTracked(const PipeCommand& cmd) {
    const std::string& trackKey = !cmd.trackId.empty() ? cmd.trackId : cmd.sessionId;
    if (trackKey.empty() || !host_.hasFocusedClient() || host_.isReadOnlyOrPassword()) {
        sendAck(cmd.sessionId, "replaceTracked", false, trackKey);
        return false;
    }

    const std::string clientApp = host_.clientAppName();
    if (!matchesClientTarget(cmd.targetApp, clientApp, /*caseInsensitive=*/true)) {
        sendAck(cmd.sessionId, "replaceTracked", false, trackKey);
        return false;
    }

    const TrackedRangeEntry* entry = trackedRanges_.find(trackKey);
    if (entry == nullptr || entry->modified) {
        trackedRanges_.untrack(trackKey);
        host_.releaseTrackedRange(trackKey);
        sendAck(cmd.sessionId, "replaceTracked", false, trackKey);
        return false;
    }

    const std::optional<std::u16string> liveText = host_.readTrackedRange(trackKey);
    if (!liveText.has_value() || !trackedRanges_.consumeIfReplaceable(trackKey, *liveText)) {
        trackedRanges_.untrack(trackKey);
        host_.releaseTrackedRange(trackKey);
        sendAck(cmd.sessionId, "replaceTracked", false, trackKey);
        return false;
    }

    const bool ok = host_.replaceTrackedRange(trackKey, cmd.text);
    sendAck(cmd.sessionId, "replaceTracked", ok, trackKey);
    return ok;
}

void TsfSessionCore::onFocusGained() {
    const bool ready = host_.hasFocusedClient() && !host_.isReadOnlyOrPassword();
    sendReady(ready, ready ? host_.clientAppName() : std::string_view{});
}

void TsfSessionCore::onFocusLost() {
    // Pure teardown: NEVER invoke edit sessions synchronously inside focus-loss
    // callbacks to avoid TSF re-entrancy locks and application deadlocks.
    const std::string orphanedSession = activeSessionId_;
    const bool hadUncommitted = hasActiveComposition_ || !currentMarkedText_.empty();
    if (!orphanedSession.empty()) {
        endedSessions_.markEnded(orphanedSession);
    }
    resetActiveSessionState();
    releaseAllTrackedRanges();

    if (hadUncommitted && !orphanedSession.empty()) {
        sendUserInterrupted(orphanedSession);
    }
    sendReady(false, {});
}

void TsfSessionCore::onCompositionTerminatedExternally() {
    // Pure teardown: TSF forbids requesting synchronous edit sessions inside
    // ITfCompositionSink::OnCompositionTerminated.
    const std::string orphanedSession = activeSessionId_;
    const bool hadUncommitted = hasActiveComposition_ || !currentMarkedText_.empty();
    if (!orphanedSession.empty()) {
        endedSessions_.markEnded(orphanedSession);
    }
    resetActiveSessionState();

    if (hadUncommitted && !orphanedSession.empty()) {
        sendUserInterrupted(orphanedSession);
    }
}

bool TsfSessionCore::onKeyDown(std::uint32_t vkCode) {
    if (!hasActiveComposition()) {
        return false;
    }
    if (isPureModifierKey(vkCode)) {
        return false;
    }

    const std::string sessionId = activeSessionId_;
    const std::u16string text = currentMarkedText_;
    const bool verifiedSub = clientVerifiedLiveSubstring_;

    if (vkCode == kVkEscape) {
        if (host_.hasFocusedClient() && !host_.isReadOnlyOrPassword()) {
            if (text.empty() || isLiveDraftSafe(text, verifiedSub)) {
                if (!host_.clearComposition()) {
                    // Keep active session state intact so a subsequent key/cancel/focus-loss
                    // can tear down the still-open composition instead of orphaning it.
                    return false;
                }
            }
        }
        resetActiveSessionState();
        if (!sessionId.empty()) {
            endedSessions_.markEnded(sessionId);
            sendUserInterrupted(sessionId);
        }
        return true; // Consume Esc so it does not dismiss the host window/dialog.
    }

    if (!text.empty() && host_.hasFocusedClient() && !host_.isReadOnlyOrPassword()) {
        if (isLiveDraftSafe(text, verifiedSub)) {
            if (!host_.commitComposition(text)) {
                // Edit session failed (e.g., TF_E_SYNCHRONOUS): retain activeComposition_
                // tracking so later events do not orphan the open TSF composition.
                return false;
            }
        }
    }

    resetActiveSessionState();
    if (!sessionId.empty()) {
        endedSessions_.markEnded(sessionId);
        sendUserInterrupted(sessionId);
    }
    return false; // Pass the user's key through to the target application.
}

void TsfSessionCore::onTrackedRangeEditedExternally(std::string_view trackId) {
    trackedRanges_.markModified(trackId);
}

void TsfSessionCore::onExternalDocumentEdit(
    std::size_t editStart,
    std::size_t oldLen,
    std::size_t newLen) {
    trackedRanges_.onExternalEdit(editStart, oldLen, newLen);
}

void TsfSessionCore::onHostProcessExited() {
    const std::u16string text = std::move(currentMarkedText_);
    const bool verifiedSub = clientVerifiedLiveSubstring_;
    const bool wasComposing = hasActiveComposition_ || !text.empty();
    if (!activeSessionId_.empty()) {
        endedSessions_.markEnded(activeSessionId_);
    }
    resetActiveSessionState();

    if (wasComposing && host_.hasFocusedClient() && !host_.isReadOnlyOrPassword()) {
        if (text.empty() || isLiveDraftSafe(text, verifiedSub)) {
            host_.clearComposition();
        }
    }

    releaseAllTrackedRanges();
}

void TsfSessionCore::reset() {
    resetActiveSessionState();
    endedSessions_.clear();
    trackedRanges_.clear();
}

bool TsfSessionCore::isLiveDraftSafe(std::u16string_view expectedText, bool verifiedLiveSub) const {
    if (expectedText.empty()) {
        return true;
    }
    const ClientMarkedProbe probe = host_.probeLiveComposition();
    std::optional<std::u16string_view> subView;
    if (probe.textAtComposition.has_value()) {
        subView = std::u16string_view(*probe.textAtComposition);
    }
    return isClientMarkedDraftSafeToCommit(
        expectedText,
        probe.hasLiveComposition,
        verifiedLiveSub,
        subView);
}

void TsfSessionCore::resetActiveSessionState() noexcept {
    activeSessionId_.clear();
    currentMarkedText_.clear();
    clientVerifiedLiveSubstring_ = false;
    hasActiveComposition_ = false;
    seqGuard_.reset();
}

void TsfSessionCore::releaseAllTrackedRanges() {
    const auto ids = trackedRanges_.activeTrackIds();
    trackedRanges_.clear();
    for (const auto& id : ids) {
        host_.releaseTrackedRange(id);
    }
}

void TsfSessionCore::sendAck(
    std::string_view sessionId,
    std::string_view ackKind,
    bool ok,
    std::string_view trackId) {
    PipeResponse resp;
    resp.kind = ResponseKind::Ack;
    resp.sessionId = std::string(sessionId);
    resp.ackKind = std::string(ackKind);
    resp.ok = ok;
    resp.trackId = std::string(trackId);
    host_.sendResponse(resp);
}

void TsfSessionCore::sendUserInterrupted(std::string_view sessionId) {
    PipeResponse resp;
    resp.kind = ResponseKind::UserInterrupted;
    resp.sessionId = std::string(sessionId);
    host_.sendResponse(resp);
}

void TsfSessionCore::sendReady(bool hasClient, std::string_view clientApp) {
    PipeResponse resp;
    resp.kind = ResponseKind::Ready;
    resp.hasClient = hasClient;
    resp.clientApp = std::string(clientApp);
    host_.sendResponse(resp);
}

} // namespace voicemore::ime
