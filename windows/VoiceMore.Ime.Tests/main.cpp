#include "guids.h"
#include "json_protocol.hpp"
#include "live_draft_guard.hpp"
#include "pipe_client.hpp"
#include "tsf_session_core.hpp"

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <msctf.h>
#include <objbase.h>

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <deque>
#include <functional>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <vector>

using namespace voicemore::ime;

namespace {

int g_passed = 0;
int g_failed = 0;

struct TestFailure {
    const char* expr;
    int line;
};

#define EXPECT_TRUE(cond)                                                          \
    do {                                                                           \
        if (!(cond)) {                                                             \
            std::printf("  [FAIL] line %d: %s\n", __LINE__, #cond);                \
            return false;                                                          \
        }                                                                          \
    } while (false)

#define EXPECT_FALSE(cond) EXPECT_TRUE(!(cond))
#define EXPECT_EQ(a, b) EXPECT_TRUE((a) == (b))

void runTest(const char* name, bool (*fn)()) {
    if (fn()) {
        ++g_passed;
        std::printf("[PASS] %s\n", name);
    } else {
        ++g_failed;
        std::printf("[FAIL] %s\n", name);
    }
}

// ============================================================================
// MockCompositionHost: full in-memory UTF-16 document with composition &
// tracked ranges, plus strict edit-session call counters for re-entrancy checks.
// ============================================================================

struct MockTrackedSpan {
    std::size_t start = 0;
    std::size_t length = 0;
};

class MockCompositionHost final : public ICompositionHost {
public:
    bool focused = true;
    bool readOnlyOrPassword = false;
    std::string appName = "notepad.exe";

    std::u16string document;
    std::size_t caret = 0;

    bool hasComposition = false;
    std::size_t compStart = 0;
    std::size_t compLength = 0;
    bool lastPolishStyle = false;

    // Optional probe overrides to simulate corrupted/virtualized clients
    bool simulateOpaqueClient = false;
    bool forceCorruptedProbe = false;
    std::optional<std::u16string> forcedProbeText;
    bool forcedHasLiveComposition = true;

    // Call counters
    int setMarkedCalls = 0;
    int commitCalls = 0;
    int clearCalls = 0;
    int trackCommitCalls = 0;
    int replaceTrackedCalls = 0;
    int releaseTrackedCalls = 0;
    std::uint32_t lastWatchedHostPid = 0;

    std::unordered_map<std::string, MockTrackedSpan> trackedSpans;
    std::vector<PipeResponse> responses;
    std::function<void(const PipeResponse&)> onSendResponse;

    int totalEditSessionCalls() const noexcept {
        return setMarkedCalls + commitCalls + clearCalls + trackCommitCalls + replaceTrackedCalls;
    }

    bool hasFocusedClient() const override { return focused; }
    std::string clientAppName() const override { return appName; }
    bool isReadOnlyOrPassword() const override { return readOnlyOrPassword; }

    bool setMarkedText(std::u16string_view text, bool polishStyle) override {
        ++setMarkedCalls;
        lastPolishStyle = polishStyle;

        if (!hasComposition) {
            compStart = caret;
            compLength = 0;
            hasComposition = true;
        }
        applyDocumentEdit(compStart, compLength, text, /*isCompositionEdit=*/true);
        compLength = text.size();
        caret = compStart + compLength;
        return true;
    }

    ClientMarkedProbe probeLiveComposition() const override {
        ClientMarkedProbe probe{};
        if (forceCorruptedProbe) {
            probe.hasLiveComposition = forcedHasLiveComposition;
            probe.textAtComposition = forcedProbeText;
            return probe;
        }
        if (!hasComposition || compLength == 0) {
            probe.hasLiveComposition = false;
            return probe;
        }
        probe.hasLiveComposition = true;
        if (!simulateOpaqueClient && compStart + compLength <= document.size()) {
            probe.textAtComposition = document.substr(compStart, compLength);
        }
        return probe;
    }

    bool commitComposition(std::u16string_view text) override {
        ++commitCalls;
        if (hasComposition) {
            applyDocumentEdit(compStart, compLength, text, /*isCompositionEdit=*/true);
            caret = compStart + text.size();
            hasComposition = false;
            compStart = 0;
            compLength = 0;
        } else {
            applyDocumentEdit(caret, 0, text, /*isCompositionEdit=*/false);
            caret += text.size();
        }
        return true;
    }

    bool clearComposition() override {
        ++clearCalls;
        if (hasComposition) {
            applyDocumentEdit(compStart, compLength, u"", /*isCompositionEdit=*/true);
            caret = compStart;
            hasComposition = false;
            compStart = 0;
            compLength = 0;
        }
        return true;
    }

    bool commitAndTrackRange(
        std::string_view trackId,
        std::u16string_view rawText,
        std::size_t* outStartOffset) override {
        ++trackCommitCalls;
        std::size_t spanStart = caret;
        if (hasComposition) {
            spanStart = compStart;
            applyDocumentEdit(compStart, compLength, rawText, /*isCompositionEdit=*/true);
            caret = compStart + rawText.size();
            hasComposition = false;
            compStart = 0;
            compLength = 0;
        } else {
            applyDocumentEdit(caret, 0, rawText, /*isCompositionEdit=*/false);
            caret += rawText.size();
        }
        trackedSpans[std::string(trackId)] = MockTrackedSpan{spanStart, rawText.size()};
        if (outStartOffset != nullptr) {
            *outStartOffset = spanStart;
        }
        return true;
    }

    std::optional<std::u16string> readTrackedRange(std::string_view trackId) const override {
        auto it = trackedSpans.find(std::string(trackId));
        if (it == trackedSpans.end()) {
            return std::nullopt;
        }
        if (it->second.start + it->second.length > document.size()) {
            return std::nullopt;
        }
        return document.substr(it->second.start, it->second.length);
    }

    bool replaceTrackedRange(
        std::string_view trackId,
        std::u16string_view polishedText) override {
        ++replaceTrackedCalls;
        auto it = trackedSpans.find(std::string(trackId));
        if (it == trackedSpans.end()) {
            return false;
        }
        const MockTrackedSpan span = it->second;
        trackedSpans.erase(it);
        if (span.start + span.length > document.size()) {
            return false;
        }
        applyDocumentEdit(span.start, span.length, polishedText);
        return true;
    }

    void releaseTrackedRange(std::string_view trackId) override {
        ++releaseTrackedCalls;
        trackedSpans.erase(std::string(trackId));
    }

    void sendResponse(const PipeResponse& response) override {
        responses.push_back(response);
        if (onSendResponse) {
            onSendResponse(response);
        }
    }

    void watchHostProcess(std::uint32_t hostPid) override {
        lastWatchedHostPid = hostPid;
    }

    /// Simulates an external edit to the document (updates tracked spans like TSF anchors
    /// with Start=TF_GRAVITY_FORWARD, End=TF_GRAVITY_BACKWARD).
    void simulateExternalEdit(std::size_t editStart, std::size_t oldLen, std::u16string_view replacement) {
        applyDocumentEdit(editStart, oldLen, replacement);
    }

private:
    void applyDocumentEdit(
        std::size_t editStart,
        std::size_t oldLen,
        std::u16string_view replacement,
        bool isCompositionEdit = false) {
        document.replace(editStart, oldLen, replacement.data(), replacement.size());
        const std::size_t newLen = replacement.size();
        const std::size_t editEnd = editStart + oldLen;

        // Adjust active composition if this edit was strictly before it (e.g., tracked range
        // replacement for Sentence 1 while Sentence 2 is being composed right after it).
        if (!isCompositionEdit && hasComposition && editEnd <= compStart) {
            compStart = (compStart - oldLen) + newLen;
        }
        if (editEnd <= caret) {
            caret = (caret - oldLen) + newLen;
        } else if (editStart < caret && caret < editEnd) {
            caret = editStart + newLen;
        }

        // Adjust tracked spans mimicking TSF anchor gravity (Start=FORWARD, End=BACKWARD).
        for (auto& kv : trackedSpans) {
            auto& sp = kv.second;
            const std::size_t spEnd = sp.start + sp.length;
            if (editEnd <= sp.start) {
                sp.start = (sp.start - oldLen) + newLen;
            } else if (editStart >= spEnd) {
                // Edit strictly after span: end anchor stays backward -> span untouched.
            } else {
                // Edit overlaps or inserts strictly inside span.
                const std::size_t newSpanStart = (editStart < sp.start) ? editStart : sp.start;
                const std::size_t overlapEnd = (editEnd > spEnd) ? editEnd : spEnd;
                const std::size_t newSpanEnd = (overlapEnd - oldLen) + newLen;
                sp.start = newSpanStart;
                sp.length = (newSpanEnd >= newSpanStart) ? (newSpanEnd - newSpanStart) : 0;
            }
        }
    }
};

// ============================================================================
// Suite A: EndedSessionTracker
// ============================================================================

bool testEndedSessionTrackerFifo32AndDuplicates() {
    // Parity check with macOS XCTest (capacity = 3)
    EndedSessionTracker smallTracker(3);
    smallTracker.markEnded("");
    EXPECT_FALSE(smallTracker.isEnded(""));
    EXPECT_EQ(smallTracker.size(), 0u);

    smallTracker.markEnded("s1");
    smallTracker.markEnded("s2");
    smallTracker.markEnded("s2"); // Duplicate must NOT consume an extra slot
    smallTracker.markEnded("s3");
    EXPECT_EQ(smallTracker.size(), 3u);
    EXPECT_TRUE(smallTracker.isEnded("s1"));
    EXPECT_TRUE(smallTracker.isEnded("s2"));
    EXPECT_TRUE(smallTracker.isEnded("s3"));

    smallTracker.markEnded("s4");
    EXPECT_EQ(smallTracker.size(), 3u);
    EXPECT_FALSE(smallTracker.isEnded("s1"));
    EXPECT_TRUE(smallTracker.isEnded("s2"));
    EXPECT_TRUE(smallTracker.isEnded("s3"));
    EXPECT_TRUE(smallTracker.isEnded("s4"));

    // Default capacity = 32 FIFO eviction
    EndedSessionTracker tracker;
    EXPECT_EQ(tracker.capacity(), 32u);
    for (int i = 0; i < 32; ++i) {
        tracker.markEnded("sess-" + std::to_string(i));
    }
    EXPECT_EQ(tracker.size(), 32u);
    EXPECT_TRUE(tracker.isEnded("sess-0"));
    EXPECT_TRUE(tracker.isEnded("sess-31"));

    // Duplicates must not evict sess-0
    tracker.markEnded("sess-15");
    tracker.markEnded("sess-0");
    EXPECT_TRUE(tracker.isEnded("sess-0"));
    EXPECT_EQ(tracker.size(), 32u);

    // 33rd unique session evicts oldest ("sess-0")
    tracker.markEnded("sess-32");
    EXPECT_EQ(tracker.size(), 32u);
    EXPECT_FALSE(tracker.isEnded("sess-0"));
    EXPECT_TRUE(tracker.isEnded("sess-1"));
    EXPECT_TRUE(tracker.isEnded("sess-32"));

    tracker.clear();
    EXPECT_EQ(tracker.size(), 0u);
    EXPECT_FALSE(tracker.isEnded("sess-32"));
    return true;
}

// ============================================================================
// Suite B: matchesClientMarkedSubstring, MonotonicSeqGuard, Safety Guards
// ============================================================================

bool testMatchesClientMarkedSubstringAllCases() {
    // Exact match
    EXPECT_TRUE(matchesClientMarkedSubstring(u"hello world", u"hello world"));
    EXPECT_TRUE(matchesClientMarkedSubstring(u"今天下午三点开会", u"今天下午三点开会"));

    // NBSP & CRLF/CR/LF normalized to space
    EXPECT_TRUE(matchesClientMarkedSubstring(u"hello world", u"hello\u00A0world"));
    EXPECT_TRUE(matchesClientMarkedSubstring(u"第一行\n第二行", u"第一行 第二行"));
    EXPECT_TRUE(matchesClientMarkedSubstring(u"第一行\r\n第二行", u"第一行 第二行"));
    EXPECT_TRUE(matchesClientMarkedSubstring(u"第一行\r第二行", u"第一行 第二行"));

    // Stripped newlines
    EXPECT_TRUE(matchesClientMarkedSubstring(u"第一行\r\n第二行", u"第一行第二行"));
    EXPECT_TRUE(matchesClientMarkedSubstring(u"line1\nline2", u"line1line2"));

    // Prefix match: len >= min(2, expected_codepoints)
    EXPECT_TRUE(matchesClientMarkedSubstring(u"今天下午三点开会", u"今天下午"));
    EXPECT_TRUE(matchesClientMarkedSubstring(u"今天下午三点开会", u"今天"));
    EXPECT_FALSE(matchesClientMarkedSubstring(u"今天下午三点开会", u"今"));
    EXPECT_TRUE(matchesClientMarkedSubstring(u"今", u"今"));

    // Suffix match: len >= 4 code points
    EXPECT_TRUE(matchesClientMarkedSubstring(u"今天下午三点开会", u"三点开会"));
    EXPECT_FALSE(matchesClientMarkedSubstring(u"今天下午三点开会", u"点开会"));

    // Reject empty and non-matching
    EXPECT_FALSE(matchesClientMarkedSubstring(u"今天下午三点开会", u""));
    EXPECT_FALSE(matchesClientMarkedSubstring(u"", u"今天"));
    EXPECT_FALSE(matchesClientMarkedSubstring(u"", u""));
    EXPECT_FALSE(matchesClientMarkedSubstring(u"今天下午三点开会", u"完全无关"));

    // Surrogate pairs: U+1F600..U+1F604 (each emoji is 2 UTF-16 code units, 1 code point)
    const std::u16string fiveEmoji = u"\U0001F600\U0001F603\U0001F604\U0001F601\U0001F606";
    const std::u16string oneEmoji = u"\U0001F600";
    const std::u16string twoEmoji = u"\U0001F600\U0001F603";
    const std::u16string threeEmojiSuffix = u"\U0001F604\U0001F601\U0001F606";
    const std::u16string fourEmojiSuffix = u"\U0001F603\U0001F604\U0001F601\U0001F606";
    const std::u16string loneHighSurrogate(1, static_cast<char16_t>(0xD83D));

    EXPECT_TRUE(matchesClientMarkedSubstring(fiveEmoji, fiveEmoji));
    EXPECT_TRUE(matchesClientMarkedSubstring(fiveEmoji, twoEmoji));
    EXPECT_FALSE(matchesClientMarkedSubstring(fiveEmoji, oneEmoji));          // 1 code point < 2
    EXPECT_TRUE(matchesClientMarkedSubstring(oneEmoji, oneEmoji));            // exact 1-cp match
    EXPECT_TRUE(matchesClientMarkedSubstring(fiveEmoji, fourEmojiSuffix));    // 4 code points >= 4
    EXPECT_FALSE(matchesClientMarkedSubstring(fiveEmoji, threeEmojiSuffix));  // 3 code points < 4
    EXPECT_FALSE(matchesClientMarkedSubstring(fiveEmoji, loneHighSurrogate)); // split surrogate rejected
    EXPECT_FALSE(matchesClientMarkedSubstring(oneEmoji, loneHighSurrogate));  // split surrogate rejected

    // Windows wchar_t overload parity
    EXPECT_TRUE(matchesClientMarkedSubstring(std::wstring_view(L"hello world"), std::wstring_view(L"hello\u00A0world")));

    // MonotonicSeqGuard
    MonotonicSeqGuard guard;
    EXPECT_EQ(guard.lastApplied(), -1);
    EXPECT_TRUE(guard.accept(0));
    EXPECT_TRUE(guard.accept(1));
    EXPECT_TRUE(guard.accept(5));
    EXPECT_TRUE(guard.accept(5));  // same seq permitted
    EXPECT_FALSE(guard.accept(4)); // out-of-order rejected
    EXPECT_FALSE(guard.accept(0)); // out-of-order rejected
    EXPECT_EQ(guard.lastApplied(), 5);
    guard.reset();
    EXPECT_EQ(guard.lastApplied(), -1);
    EXPECT_TRUE(guard.accept(0));

    // isClientMarkedDraftSafeToCommit parity
    const std::u16string draft30(30, u'汉');
    EXPECT_TRUE(isClientMarkedDraftSafeToCommit(draft30, true, true, draft30));
    EXPECT_FALSE(isClientMarkedDraftSafeToCommit(draft30, true, true, std::nullopt)); // BaoCode crash state
    EXPECT_FALSE(isClientMarkedDraftSafeToCommit(draft30, true, true, u""));
    EXPECT_FALSE(isClientMarkedDraftSafeToCommit(draft30, true, true, u"已修改"));
    EXPECT_TRUE(isClientMarkedDraftSafeToCommit(draft30, true, false, std::nullopt)); // Chromium opaque client
    EXPECT_FALSE(isClientMarkedDraftSafeToCommit(draft30, false, false, std::nullopt));

    return true;
}

// ============================================================================
// Suite C: TsfSessionCore with MockCompositionHost
// ============================================================================

bool testTsfSessionCoreSeqAndStaleSessionAndAtomicCommit() {
    MockCompositionHost host;
    TsfSessionCore core(host);

    // Ping + host watchdog
    PipeCommand ping;
    ping.kind = CommandKind::Ping;
    ping.sessionId = "s1";
    ping.hostPid = 4242;
    EXPECT_TRUE(core.handleCommand(ping));
    EXPECT_EQ(host.lastWatchedHostPid, 4242u);
    EXPECT_EQ(host.responses.size(), 1u);
    EXPECT_EQ(host.responses.back().kind, ResponseKind::Pong);
    EXPECT_TRUE(host.responses.back().hasClient);
    EXPECT_EQ(host.responses.back().clientApp, "notepad.exe");

    // updateMarked monotonic seq: 1 -> 3 -> 2 (rejected!)
    PipeCommand u1;
    u1.kind = CommandKind::UpdateMarked;
    u1.sessionId = "s1";
    u1.seq = 1;
    u1.text = u"今天";
    u1.targetApp = "Notepad.EXE"; // Case-insensitive match
    EXPECT_TRUE(core.handleCommand(u1));
    EXPECT_EQ(host.document, u"今天");
    EXPECT_EQ(host.setMarkedCalls, 1);
    EXPECT_TRUE(host.responses.back().ok);

    PipeCommand u3 = u1;
    u3.seq = 3;
    u3.text = u"今天下午开会";
    EXPECT_TRUE(core.handleCommand(u3));
    EXPECT_EQ(host.document, u"今天下午开会");
    EXPECT_EQ(host.setMarkedCalls, 2);

    PipeCommand u2Stale = u1;
    u2Stale.seq = 2;
    u2Stale.text = u"今天下";
    EXPECT_FALSE(core.handleCommand(u2Stale));
    EXPECT_EQ(host.setMarkedCalls, 2); // NOT called!
    EXPECT_EQ(host.document, u"今天下午开会");
    EXPECT_EQ(host.responses.back().kind, ResponseKind::Ack);
    EXPECT_FALSE(host.responses.back().ok);

    // Atomic commit replaces marked draft with polished text
    PipeCommand commit;
    commit.kind = CommandKind::Commit;
    commit.sessionId = "s1";
    commit.text = u"今天下午三点开会。";
    commit.targetApp = "notepad.exe";
    EXPECT_TRUE(core.handleCommand(commit));
    EXPECT_EQ(host.document, u"今天下午三点开会。");
    EXPECT_FALSE(host.hasComposition);
    EXPECT_FALSE(core.hasActiveComposition());
    EXPECT_TRUE(core.isSessionEnded("s1"));
    EXPECT_TRUE(host.responses.back().ok);

    // Stale ended session cannot resurrect marked text or re-commit
    PipeCommand lateUpdate = u1;
    lateUpdate.seq = 4;
    lateUpdate.text = u"复活草稿";
    EXPECT_FALSE(core.handleCommand(lateUpdate));
    EXPECT_EQ(host.document, u"今天下午三点开会。");
    EXPECT_FALSE(host.responses.back().ok);

    EXPECT_FALSE(core.handleCommand(commit));
    EXPECT_EQ(host.document, u"今天下午三点开会。");
    EXPECT_FALSE(host.responses.back().ok);

    // Target app mismatch rejected
    PipeCommand wrongApp;
    wrongApp.kind = CommandKind::UpdateMarked;
    wrongApp.sessionId = "s2";
    wrongApp.seq = 1;
    wrongApp.text = u"wrong";
    wrongApp.targetApp = "Weixin.exe";
    EXPECT_FALSE(core.handleCommand(wrongApp));
    EXPECT_TRUE(core.isSessionEnded("s2"));
    EXPECT_FALSE(host.responses.back().ok);

    // Read-only / password field rejected
    host.readOnlyOrPassword = true;
    EXPECT_TRUE(core.handleCommand(ping));
    EXPECT_FALSE(host.responses.back().hasClient);
    PipeCommand pwdUpdate;
    pwdUpdate.kind = CommandKind::UpdateMarked;
    pwdUpdate.sessionId = "s3";
    pwdUpdate.seq = 1;
    pwdUpdate.text = u"secret";
    EXPECT_FALSE(core.handleCommand(pwdUpdate));
    EXPECT_FALSE(host.responses.back().ok);

    return true;
}

bool testTsfSessionCoreCorruptedDraftCommitRejected() {
    MockCompositionHost host;
    TsfSessionCore core(host);

    PipeCommand u1;
    u1.kind = CommandKind::UpdateMarked;
    u1.sessionId = "s-corrupt";
    u1.seq = 1;
    u1.text = u"原始草稿内容";
    EXPECT_TRUE(core.handleCommand(u1));

    // Simulate client silently mutating/dropping the composition behind IME's back
    host.forceCorruptedProbe = true;
    host.forcedHasLiveComposition = true;
    host.forcedProbeText = u"完全被改掉了";

    PipeCommand commit;
    commit.kind = CommandKind::Commit;
    commit.sessionId = "s-corrupt";
    commit.text = u"润色后的成稿。";
    EXPECT_FALSE(core.handleCommand(commit));
    EXPECT_EQ(host.commitCalls, 0); // Must NOT duplicate/overwrite!
    EXPECT_TRUE(core.isSessionEnded("s-corrupt"));
    EXPECT_FALSE(host.responses.back().ok);
    return true;
}

bool testTsfSessionCoreKeyEventsAndFocusLossAndWatchdog() {
    // 1. Esc clears composition, eats Esc, emits userInterrupted
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand u;
        u.kind = CommandKind::UpdateMarked;
        u.sessionId = "s-esc";
        u.seq = 1;
        u.text = u"待取消草稿";
        EXPECT_TRUE(core.handleCommand(u));
        EXPECT_EQ(host.document, u"待取消草稿");

        // Pure modifiers (Shift / Right Alt / Right Ctrl) MUST NOT interrupt
        EXPECT_FALSE(core.onKeyDown(VK_SHIFT));
        EXPECT_FALSE(core.onKeyDown(VK_RMENU));
        EXPECT_FALSE(core.onKeyDown(VK_RCONTROL));
        EXPECT_TRUE(core.hasActiveComposition());
        EXPECT_EQ(host.clearCalls, 0);
        EXPECT_EQ(host.commitCalls, 0);

        // Esc eats key, clears composition, sends userInterrupted
        EXPECT_TRUE(core.onKeyDown(VK_ESCAPE));
        EXPECT_EQ(host.clearCalls, 1);
        EXPECT_EQ(host.commitCalls, 0);
        EXPECT_EQ(host.document, u"");
        EXPECT_FALSE(core.hasActiveComposition());
        EXPECT_TRUE(core.isSessionEnded("s-esc"));
        EXPECT_EQ(host.responses.back().kind, ResponseKind::UserInterrupted);
        EXPECT_EQ(host.responses.back().sessionId, "s-esc");
    }

    // 2. Non-modifier user key commits draft safely, passes key through, emits userInterrupted
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand u;
        u.kind = CommandKind::UpdateMarked;
        u.sessionId = "s-key";
        u.seq = 1;
        u.text = u"保留这段原话";
        EXPECT_TRUE(core.handleCommand(u));

        EXPECT_FALSE(core.onKeyDown('A')); // Pass through!
        EXPECT_EQ(host.commitCalls, 1);
        EXPECT_EQ(host.clearCalls, 0);
        EXPECT_EQ(host.document, u"保留这段原话");
        EXPECT_FALSE(host.hasComposition);
        EXPECT_FALSE(core.hasActiveComposition());
        EXPECT_TRUE(core.isSessionEnded("s-key"));
        EXPECT_EQ(host.responses.back().kind, ResponseKind::UserInterrupted);
        EXPECT_EQ(host.responses.back().sessionId, "s-key");
    }

    // 3. Focus-loss teardown MUST NEVER invoke any re-entrant edit session
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand u;
        u.kind = CommandKind::UpdateMarked;
        u.sessionId = "s-focus";
        u.seq = 1;
        u.text = u"切窗口时进行中";
        EXPECT_TRUE(core.handleCommand(u));

        const int editsBefore = host.totalEditSessionCalls();
        host.responses.clear();
        core.onFocusLost();

        // ZERO re-entrant edit session calls!
        EXPECT_EQ(host.totalEditSessionCalls(), editsBefore);
        EXPECT_FALSE(core.hasActiveComposition());
        EXPECT_TRUE(core.isSessionEnded("s-focus"));
        EXPECT_EQ(host.responses.size(), 2u);
        EXPECT_EQ(host.responses[0].kind, ResponseKind::UserInterrupted);
        EXPECT_EQ(host.responses[0].sessionId, "s-focus");
        EXPECT_EQ(host.responses[1].kind, ResponseKind::Ready);
        EXPECT_FALSE(host.responses[1].hasClient);
    }

    // 4. External composition termination MUST NEVER invoke re-entrant edit sessions
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand u;
        u.kind = CommandKind::UpdateMarked;
        u.sessionId = "s-ext";
        u.seq = 1;
        u.text = u"外部结束组字";
        EXPECT_TRUE(core.handleCommand(u));

        const int editsBefore = host.totalEditSessionCalls();
        host.responses.clear();
        core.onCompositionTerminatedExternally();

        EXPECT_EQ(host.totalEditSessionCalls(), editsBefore);
        EXPECT_FALSE(core.hasActiveComposition());
        EXPECT_TRUE(core.isSessionEnded("s-ext"));
        EXPECT_EQ(host.responses.size(), 1u);
        EXPECT_EQ(host.responses[0].kind, ResponseKind::UserInterrupted);
    }

    // 5. Host crash watchdog cleans up active composition leaving zero residue
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand u;
        u.kind = CommandKind::UpdateMarked;
        u.sessionId = "s-crash";
        u.seq = 1;
        u.text = u"宿主崩溃残留测试";
        EXPECT_TRUE(core.handleCommand(u));

        core.onHostProcessExited();
        EXPECT_EQ(host.clearCalls, 1);
        EXPECT_EQ(host.document, u"");
        EXPECT_FALSE(host.hasComposition);
        EXPECT_FALSE(core.hasActiveComposition());
        EXPECT_TRUE(core.isSessionEnded("s-crash"));
    }

    return true;
}

// ============================================================================
// Suite D: Next-Sentence Queueing Tracked-Range Replacement
// ============================================================================

bool testNextSentenceQueueingTrackedRangeUnmodifiedReplacesCleanly() {
    MockCompositionHost host;
    host.document = u"前缀：";
    host.caret = host.document.size();
    TsfSessionCore core(host);

    // Sentence 1 live draft
    PipeCommand s1Draft;
    s1Draft.kind = CommandKind::UpdateMarked;
    s1Draft.sessionId = "sent-1";
    s1Draft.seq = 1;
    s1Draft.text = u"今天下午三点开会";
    EXPECT_TRUE(core.handleCommand(s1Draft));

    // User immediately starts Sentence 2 -> host commits Sentence 1 raw + tracks range
    PipeCommand s1Track;
    s1Track.kind = CommandKind::TrackCommit;
    s1Track.sessionId = "sent-1";
    s1Track.trackId = "track-1";
    EXPECT_TRUE(core.handleCommand(s1Track));
    EXPECT_FALSE(host.hasComposition);
    EXPECT_EQ(host.document, u"前缀：今天下午三点开会");
    EXPECT_TRUE(host.responses.back().ok);
    EXPECT_EQ(host.responses.back().trackId, "track-1");

    // Sentence 2 begins composing immediately after Sentence 1!
    PipeCommand s2Draft;
    s2Draft.kind = CommandKind::UpdateMarked;
    s2Draft.sessionId = "sent-2";
    s2Draft.seq = 1;
    s2Draft.text = u"记得带电脑";
    EXPECT_TRUE(core.handleCommand(s2Draft));
    EXPECT_EQ(host.document, u"前缀：今天下午三点开会记得带电脑");

    // Sentence 1 LLM polish finishes -> replaceTracked replaces ONLY Sentence 1!
    PipeCommand s1Replace;
    s1Replace.kind = CommandKind::ReplaceTracked;
    s1Replace.sessionId = "sent-1";
    s1Replace.trackId = "track-1";
    s1Replace.text = u"今天下午 3 点开会，";
    EXPECT_TRUE(core.handleCommand(s1Replace));
    EXPECT_TRUE(host.responses.back().ok);
    EXPECT_EQ(host.document, u"前缀：今天下午 3 点开会，记得带电脑");

    // Sentence 2 finishes and commits atomically without corruption!
    PipeCommand s2Commit;
    s2Commit.kind = CommandKind::Commit;
    s2Commit.sessionId = "sent-2";
    s2Commit.text = u"请记得带电脑。";
    EXPECT_TRUE(core.handleCommand(s2Commit));
    EXPECT_TRUE(host.responses.back().ok);
    EXPECT_EQ(host.document, u"前缀：今天下午 3 点开会，请记得带电脑。");

    return true;
}

bool testNextSentenceQueueingTrackedRangeModifiedRejectedSafely() {
    // Case 1: User edits inside tracked range (notified via ITfTextEditSink / onExternalDocumentEdit)
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand s1Draft;
        s1Draft.kind = CommandKind::UpdateMarked;
        s1Draft.sessionId = "sent-mod-1";
        s1Draft.seq = 1;
        s1Draft.text = u"今天下午三点开会";
        EXPECT_TRUE(core.handleCommand(s1Draft));

        PipeCommand s1Track;
        s1Track.kind = CommandKind::TrackCommit;
        s1Track.sessionId = "sent-mod-1";
        s1Track.trackId = "trk-mod-1";
        EXPECT_TRUE(core.handleCommand(s1Track));

        // User changes "三" (offset 4, len 1) to "四"
        host.simulateExternalEdit(4, 1, u"四");
        core.onExternalDocumentEdit(4, 1, 1);
        EXPECT_EQ(host.document, u"今天下午四点开会");

        PipeCommand replace;
        replace.kind = CommandKind::ReplaceTracked;
        replace.sessionId = "sent-mod-1";
        replace.trackId = "trk-mod-1";
        replace.text = u"今天下午 3 点开会。";
        EXPECT_FALSE(core.handleCommand(replace));
        EXPECT_FALSE(host.responses.back().ok);
        EXPECT_EQ(host.replaceTrackedCalls, 0);
        EXPECT_EQ(host.document, u"今天下午四点开会"); // User edit strictly preserved!
    }

    // Case 2: Silent partial deletion by user (leaving a prefix — must STILL reject!)
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand s1Draft;
        s1Draft.kind = CommandKind::UpdateMarked;
        s1Draft.sessionId = "sent-del";
        s1Draft.seq = 1;
        s1Draft.text = u"今天下午三点开会";
        EXPECT_TRUE(core.handleCommand(s1Draft));

        PipeCommand s1Track;
        s1Track.kind = CommandKind::TrackCommit;
        s1Track.sessionId = "sent-del";
        s1Track.trackId = "trk-del";
        EXPECT_TRUE(core.handleCommand(s1Track));

        // User deletes "三点开会" without even firing onExternalDocumentEdit
        host.simulateExternalEdit(4, 4, u"");
        EXPECT_EQ(host.document, u"今天下午");

        PipeCommand replace;
        replace.kind = CommandKind::ReplaceTracked;
        replace.sessionId = "sent-del";
        replace.trackId = "trk-del";
        replace.text = u"今天下午 3 点开会。";
        EXPECT_FALSE(core.handleCommand(replace));
        EXPECT_FALSE(host.responses.back().ok);
        EXPECT_EQ(host.replaceTrackedCalls, 0);
        EXPECT_EQ(host.document, u"今天下午");
    }

    // Case 3: Edit strictly BEFORE tracked range shifts offset without invalidating
    {
        MockCompositionHost host;
        host.document = u"AB";
        host.caret = 2;
        TsfSessionCore core(host);

        PipeCommand s1Draft;
        s1Draft.kind = CommandKind::UpdateMarked;
        s1Draft.sessionId = "sent-before";
        s1Draft.seq = 1;
        s1Draft.text = u"raw text";
        EXPECT_TRUE(core.handleCommand(s1Draft));

        PipeCommand s1Track;
        s1Track.kind = CommandKind::TrackCommit;
        s1Track.sessionId = "sent-before";
        s1Track.trackId = "trk-before";
        EXPECT_TRUE(core.handleCommand(s1Track));

        // Insert "XYZ" at offset 0 (strictly before tracked range at offset 2)
        host.simulateExternalEdit(0, 0, u"XYZ");
        core.onExternalDocumentEdit(0, 0, 3);
        const TrackedRangeEntry* e = core.trackedRanges().find("trk-before");
        EXPECT_TRUE(e != nullptr);
        EXPECT_EQ(e->startOffset, 5u);
        EXPECT_FALSE(e->modified);

        PipeCommand replace;
        replace.kind = CommandKind::ReplaceTracked;
        replace.sessionId = "sent-before";
        replace.trackId = "trk-before";
        replace.text = u"Polished text.";
        EXPECT_TRUE(core.handleCommand(replace));
        EXPECT_EQ(host.document, u"XYZABPolished text.");
    }

    // Case 4: Focus loss releases tracked ranges so late replaceTracked fails safely
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand s1Draft;
        s1Draft.kind = CommandKind::UpdateMarked;
        s1Draft.sessionId = "sent-fl";
        s1Draft.seq = 1;
        s1Draft.text = u"draft";
        EXPECT_TRUE(core.handleCommand(s1Draft));

        PipeCommand s1Track;
        s1Track.kind = CommandKind::TrackCommit;
        s1Track.sessionId = "sent-fl";
        s1Track.trackId = "trk-fl";
        EXPECT_TRUE(core.handleCommand(s1Track));

        core.onFocusLost();
        EXPECT_EQ(core.trackedRanges().size(), 0u);

        PipeCommand replace;
        replace.kind = CommandKind::ReplaceTracked;
        replace.sessionId = "sent-fl";
        replace.trackId = "trk-fl";
        replace.text = u"polished";
        EXPECT_FALSE(core.handleCommand(replace));
        EXPECT_EQ(host.replaceTrackedCalls, 0);
    }

    return true;
}

bool testCommitCurrentAndCancelAndJsonProtocolEscapes() {
    // 1. commitCurrent commits live marked draft and ends session
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand u;
        u.kind = CommandKind::UpdateMarked;
        u.sessionId = "cc-1";
        u.seq = 1;
        u.text = u"未润色草稿";
        EXPECT_TRUE(core.handleCommand(u));

        // Cancel for a different session MUST NOT cancel cc-1
        PipeCommand otherCancel;
        otherCancel.kind = CommandKind::Cancel;
        otherCancel.sessionId = "cc-other";
        EXPECT_FALSE(core.handleCommand(otherCancel));
        EXPECT_TRUE(core.hasActiveComposition());

        PipeCommand cc;
        cc.kind = CommandKind::CommitCurrent;
        cc.sessionId = "cc-1";
        EXPECT_TRUE(core.handleCommand(cc));
        EXPECT_EQ(host.document, u"未润色草稿");
        EXPECT_FALSE(host.hasComposition);
        EXPECT_TRUE(core.isSessionEnded("cc-1"));
        EXPECT_TRUE(host.responses.back().ok);
    }

    // 2. cancel clears live marked draft cleanly
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        PipeCommand u;
        u.kind = CommandKind::UpdateMarked;
        u.sessionId = "can-1";
        u.seq = 1;
        u.text = u"将被清空";
        EXPECT_TRUE(core.handleCommand(u));
        EXPECT_EQ(host.document, u"将被清空");

        PipeCommand cancel;
        cancel.kind = CommandKind::Cancel;
        cancel.sessionId = "can-1";
        EXPECT_TRUE(core.handleCommand(cancel));
        EXPECT_EQ(host.document, u"");
        EXPECT_FALSE(host.hasComposition);
        EXPECT_TRUE(core.isSessionEnded("can-1"));
        EXPECT_TRUE(host.responses.back().ok);
    }

    // 3. JSON protocol escaping, surrogate pairs (\uD83D\uDE00), and malformed input rejection
    {
        PipeCommand orig;
        orig.kind = CommandKind::UpdateMarked;
        orig.sessionId = "esc-1";
        orig.seq = 42;
        orig.text = u"Line1\nLine2\t\"quoted\"\\path \U0001F600";
        orig.targetApp = "Code.exe";
        orig.hostPid = 9999;
        orig.polishStyle = true;

        const std::string wire = serializeCommandLine(orig);
        PipeCommand parsed;
        EXPECT_TRUE(parseCommandLine(wire, parsed));
        EXPECT_EQ(parsed.kind, CommandKind::UpdateMarked);
        EXPECT_EQ(parsed.sessionId, "esc-1");
        EXPECT_EQ(parsed.seq, 42);
        EXPECT_EQ(parsed.text, orig.text);
        EXPECT_EQ(parsed.targetApp, "Code.exe");
        EXPECT_EQ(parsed.hostPid, 9999u);
        EXPECT_TRUE(parsed.polishStyle);

        // Explicit \uXXXX and UTF-16 surrogate pair escape decoding
        PipeCommand unicodeEsc;
        EXPECT_TRUE(parseCommandLine(
            R"({"cmd":"commit","sessionID":"u1","text":"\u4E2D\u6587 \uD83D\uDE00"})",
            unicodeEsc));
        EXPECT_EQ(unicodeEsc.kind, CommandKind::Commit);
        EXPECT_EQ(unicodeEsc.sessionId, "u1");
        EXPECT_EQ(unicodeEsc.text, u"中文 \U0001F600");

        // Malformed / unknown commands rejected safely
        PipeCommand bad;
        EXPECT_FALSE(parseCommandLine("", bad));
        EXPECT_FALSE(parseCommandLine("{broken", bad));
        EXPECT_FALSE(parseCommandLine(R"({"cmd":"doesNotExist"})", bad));
    }

    return true;
}

// ============================================================================
// Suite E: Real Local Windows Named Pipe Round-Trip
// ============================================================================

bool writePipeLineBlocking(HANDLE hPipe, const std::string& line) {
    DWORD written = 0;
    return WriteFile(
               hPipe,
               line.data(),
               static_cast<DWORD>(line.size()),
               &written,
               nullptr) != FALSE &&
           written == line.size();
}

bool readPipeLineWithTimeout(HANDLE hPipe, std::string& outLine, DWORD timeoutMs) {
    outLine.clear();
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(timeoutMs);

    while (std::chrono::steady_clock::now() < deadline) {
        DWORD avail = 0;
        if (!PeekNamedPipe(hPipe, nullptr, 0, nullptr, &avail, nullptr)) {
            return false;
        }
        if (avail == 0) {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
            continue;
        }

        char ch = 0;
        DWORD bytesRead = 0;
        if (!ReadFile(hPipe, &ch, 1, &bytesRead, nullptr) || bytesRead == 0) {
            return false;
        }
        if (ch == '\n') {
            if (!outLine.empty() && outLine.back() == '\r') {
                outLine.pop_back();
            }
            return true;
        }
        outLine.push_back(ch);
    }
    return false;
}

bool testNamedPipeRoundTrip() {
    const std::wstring pipeName =
        L"\\\\.\\pipe\\VoiceMore.TSF.Test." +
        std::to_wstring(GetCurrentProcessId()) + L"." +
        std::to_wstring(GetTickCount64());

    HANDLE hServer = CreateNamedPipeW(
        pipeName.c_str(),
        PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
        PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
        1,
        16384,
        16384,
        0,
        nullptr);
    EXPECT_TRUE(hServer != INVALID_HANDLE_VALUE);

    HANDLE connectEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    EXPECT_TRUE(connectEvent != nullptr);

    OVERLAPPED connectOv{};
    connectOv.hEvent = connectEvent;
    BOOL connectedNow = ConnectNamedPipe(hServer, &connectOv);
    if (!connectedNow) {
        const DWORD err = GetLastError();
        EXPECT_TRUE(err == ERROR_IO_PENDING || err == ERROR_PIPE_CONNECTED);
        if (err == ERROR_PIPE_CONNECTED) {
            SetEvent(connectEvent);
        }
    } else {
        SetEvent(connectEvent);
    }

    // Wire PipeClient -> TsfSessionCore + MockCompositionHost via thread-safe queue
    MockCompositionHost host;
    host.appName = "notepad.exe";
    TsfSessionCore core(host);
    PipeClient client(pipeName, /*reconnectDelayMs=*/20);

    std::mutex mu;
    std::condition_variable cv;
    std::deque<std::string> inboundLines;
    std::atomic<bool> stopDispatcher{false};
    std::atomic<bool> clientConnected{false};

    host.onSendResponse = [&](const PipeResponse& resp) {
        client.sendLine(serializeResponseLine(resp));
    };

    // Simulated STA dispatcher thread (mirrors HWND_MESSAGE dispatch)
    std::thread staThread([&]() {
        while (!stopDispatcher.load(std::memory_order_acquire)) {
            std::string line;
            {
                std::unique_lock<std::mutex> lock(mu);
                cv.wait_for(lock, std::chrono::milliseconds(10), [&]() {
                    return !inboundLines.empty() || stopDispatcher.load(std::memory_order_acquire);
                });
                if (inboundLines.empty()) {
                    continue;
                }
                line = std::move(inboundLines.front());
                inboundLines.pop_front();
            }
            PipeCommand cmd;
            if (parseCommandLine(line, cmd)) {
                core.handleCommand(cmd);
            }
        }
    });

    PipeClientCallbacks cbs;
    cbs.onConnected = [&]() {
        clientConnected.store(true, std::memory_order_release);
    };
    cbs.onLineReceived = [&](std::string line) {
        {
            std::lock_guard<std::mutex> lock(mu);
            inboundLines.push_back(std::move(line));
        }
        cv.notify_one();
    };
    EXPECT_TRUE(client.start(std::move(cbs)));

    // Wait for server ConnectNamedPipe to complete
    const DWORD waitRes = WaitForSingleObject(connectEvent, 3000);
    EXPECT_EQ(waitRes, WAIT_OBJECT_0);
    CloseHandle(connectEvent);

    // 1. Exchange ping -> pong
    PipeCommand pingCmd;
    pingCmd.kind = CommandKind::Ping;
    pingCmd.sessionId = "pipe-s1";
    pingCmd.hostPid = GetCurrentProcessId();
    EXPECT_TRUE(writePipeLineBlocking(hServer, serializeCommandLine(pingCmd)));

    std::string respLine;
    EXPECT_TRUE(readPipeLineWithTimeout(hServer, respLine, 3000));
    PipeResponse pongResp;
    EXPECT_TRUE(parseResponseLine(respLine, pongResp));
    EXPECT_EQ(pongResp.kind, ResponseKind::Pong);
    EXPECT_EQ(pongResp.sessionId, "pipe-s1");
    EXPECT_TRUE(pongResp.hasClient);
    EXPECT_EQ(pongResp.clientApp, "notepad.exe");

    // 2. Exchange updateMarked (CJK + surrogate-pair emoji) -> ack(ok=true)
    PipeCommand updCmd;
    updCmd.kind = CommandKind::UpdateMarked;
    updCmd.sessionId = "pipe-s1";
    updCmd.seq = 1;
    updCmd.text = u"今天下午开会 \U0001F600";
    updCmd.targetApp = "notepad.exe";
    EXPECT_TRUE(writePipeLineBlocking(hServer, serializeCommandLine(updCmd)));

    EXPECT_TRUE(readPipeLineWithTimeout(hServer, respLine, 3000));
    PipeResponse ackResp;
    EXPECT_TRUE(parseResponseLine(respLine, ackResp));
    EXPECT_EQ(ackResp.kind, ResponseKind::Ack);
    EXPECT_EQ(ackResp.sessionId, "pipe-s1");
    EXPECT_EQ(ackResp.ackKind, "updateMarked");
    EXPECT_TRUE(ackResp.ok);

    // 3. Exchange commit -> ack(ok=true)
    PipeCommand commitCmd;
    commitCmd.kind = CommandKind::Commit;
    commitCmd.sessionId = "pipe-s1";
    commitCmd.text = u"今天下午三点开会。\U0001F600";
    commitCmd.targetApp = "notepad.exe";
    EXPECT_TRUE(writePipeLineBlocking(hServer, serializeCommandLine(commitCmd)));

    EXPECT_TRUE(readPipeLineWithTimeout(hServer, respLine, 3000));
    PipeResponse commitAck;
    EXPECT_TRUE(parseResponseLine(respLine, commitAck));
    EXPECT_EQ(commitAck.kind, ResponseKind::Ack);
    EXPECT_EQ(commitAck.ackKind, "commit");
    EXPECT_TRUE(commitAck.ok);

    // Stop cleanly and verify prompt teardown
    const auto t0 = std::chrono::steady_clock::now();
    client.stop();
    const auto stopMs = std::chrono::duration_cast<std::chrono::milliseconds>(
                            std::chrono::steady_clock::now() - t0)
                            .count();
    EXPECT_TRUE(stopMs < 1000);

    stopDispatcher.store(true, std::memory_order_release);
    cv.notify_all();
    staThread.join();

    DisconnectNamedPipe(hServer);
    CloseHandle(hServer);

    EXPECT_TRUE(clientConnected.load());
    EXPECT_EQ(host.document, u"今天下午三点开会。\U0001F600");
    EXPECT_FALSE(host.hasComposition);
    return true;
}

// ============================================================================
// Suite F: No-UAC COM DLL Export & Display Attribute Verification
// ============================================================================

bool testComDllExportsAndDisplayAttributesNoUac() {
    // Locate VoiceMore.Ime.dll built alongside the solution (no registry write / no UAC).
    wchar_t exePath[MAX_PATH]{};
    const DWORD len = GetModuleFileNameW(nullptr, exePath, MAX_PATH);
    EXPECT_TRUE(len > 0 && len < MAX_PATH);

    std::wstring dir(exePath, len);
    const std::size_t slash = dir.find_last_of(L"\\/");
    EXPECT_TRUE(slash != std::wstring::npos);
    dir.resize(slash);

    // Test exe is in VoiceMore.Ime.Tests\bin\x64\<Config>\VoiceMore.Ime.Tests.exe
    // DLL is in VoiceMore.Ime\bin\x64\<Config>\VoiceMore.Ime.dll
    std::wstring dllPath = dir;
    const std::wstring needle = L"VoiceMore.Ime.Tests";
    const std::size_t pos = dllPath.rfind(needle);
    if (pos == std::wstring::npos) {
        return true; // Skip if launched from custom location
    }
    dllPath.replace(pos, needle.size(), L"VoiceMore.Ime");
    dllPath += L"\\VoiceMore.Ime.dll";

    if (GetFileAttributesW(dllPath.c_str()) == INVALID_FILE_ATTRIBUTES) {
        std::printf("  [INFO] Skipping COM DLL smoke check (DLL not built yet at expected path)\n");
        return true;
    }

    HMODULE hDll = LoadLibraryW(dllPath.c_str());
    EXPECT_TRUE(hDll != nullptr);

    using FnGetClassObject = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, LPVOID*);
    using FnCanUnloadNow = HRESULT(STDAPICALLTYPE*)();
    using FnRegServer = HRESULT(STDAPICALLTYPE*)();

    auto pGetClassObject = reinterpret_cast<FnGetClassObject>(GetProcAddress(hDll, "DllGetClassObject"));
    auto pCanUnloadNow = reinterpret_cast<FnCanUnloadNow>(GetProcAddress(hDll, "DllCanUnloadNow"));
    auto pRegister = reinterpret_cast<FnRegServer>(GetProcAddress(hDll, "DllRegisterServer"));
    auto pUnregister = reinterpret_cast<FnRegServer>(GetProcAddress(hDll, "DllUnregisterServer"));

    EXPECT_TRUE(pGetClassObject != nullptr);
    EXPECT_TRUE(pCanUnloadNow != nullptr);
    EXPECT_TRUE(pRegister != nullptr);
    EXPECT_TRUE(pUnregister != nullptr);
    EXPECT_EQ(pCanUnloadNow(), S_OK);

    IClassFactory* factory = nullptr;
    EXPECT_EQ(pGetClassObject(CLSID_VoiceMoreTextService, IID_IClassFactory, reinterpret_cast<void**>(&factory)), S_OK);
    EXPECT_TRUE(factory != nullptr);
    EXPECT_EQ(pCanUnloadNow(), S_FALSE);

    ITfTextInputProcessorEx* tip = nullptr;
    EXPECT_EQ(factory->CreateInstance(nullptr, IID_ITfTextInputProcessorEx, reinterpret_cast<void**>(&tip)), S_OK);
    EXPECT_TRUE(tip != nullptr);

    // Verify all required TSF COM interfaces via QueryInterface
    ITfThreadMgrEventSink* tmSink = nullptr;
    ITfCompositionSink* compSink = nullptr;
    ITfKeyEventSink* keySink = nullptr;
    ITfDisplayAttributeProvider* daProvider = nullptr;
    ITfTextEditSink* editSink = nullptr;

    EXPECT_EQ(tip->QueryInterface(IID_ITfThreadMgrEventSink, reinterpret_cast<void**>(&tmSink)), S_OK);
    EXPECT_EQ(tip->QueryInterface(IID_ITfCompositionSink, reinterpret_cast<void**>(&compSink)), S_OK);
    EXPECT_EQ(tip->QueryInterface(IID_ITfKeyEventSink, reinterpret_cast<void**>(&keySink)), S_OK);
    EXPECT_EQ(tip->QueryInterface(IID_ITfDisplayAttributeProvider, reinterpret_cast<void**>(&daProvider)), S_OK);
    EXPECT_EQ(tip->QueryInterface(IID_ITfTextEditSink, reinterpret_cast<void**>(&editSink)), S_OK);

    // Verify TF_LS_DOT dotted underline display attribute
    ITfDisplayAttributeInfo* draftInfo = nullptr;
    EXPECT_EQ(daProvider->GetDisplayAttributeInfo(GUID_VoiceMoreDisplayAttrDraft, &draftInfo), S_OK);
    EXPECT_TRUE(draftInfo != nullptr);
    TF_DISPLAYATTRIBUTE da{};
    EXPECT_EQ(draftInfo->GetAttributeInfo(&da), S_OK);
    EXPECT_EQ(da.lsStyle, TF_LS_DOT);
    EXPECT_EQ(da.bAttr, TF_ATTR_INPUT);
    draftInfo->Release();

    // Verify enumerator yields both Draft and Polish attributes
    IEnumTfDisplayAttributeInfo* enumDa = nullptr;
    EXPECT_EQ(daProvider->EnumDisplayAttributeInfo(&enumDa), S_OK);
    ITfDisplayAttributeInfo* items[4]{};
    ULONG fetched = 0;
    EXPECT_EQ(enumDa->Next(4, items, &fetched), S_FALSE);
    EXPECT_EQ(fetched, 2u);
    for (ULONG i = 0; i < fetched; ++i) {
        items[i]->Release();
    }
    enumDa->Release();

    editSink->Release();
    daProvider->Release();
    keySink->Release();
    compSink->Release();
    tmSink->Release();
    tip->Release();
    factory->Release();

    // Zero COM refcount leaks!
    EXPECT_EQ(pCanUnloadNow(), S_OK);
    FreeLibrary(hDll);
    return true;
}

bool testTrackedRangeEvictionResetKeyDownFailureAndPipeClientConcurrency() {
    // 1. TrackedRangeState eviction beyond capacity 16 must call releaseTrackedRange on evicted IDs.
    {
        MockCompositionHost host;
        TsfSessionCore core(host);

        for (int i = 0; i < 18; ++i) {
            PipeCommand upd{};
            upd.kind = CommandKind::UpdateMarked;
            upd.sessionId = "evict-sess-" + std::to_string(i);
            upd.seq = 1;
            upd.text = u"s";
            upd.targetApp = "notepad.exe";
            EXPECT_TRUE(core.handleCommand(upd));

            PipeCommand trk{};
            trk.kind = CommandKind::TrackCommit;
            trk.sessionId = upd.sessionId;
            trk.trackId = "evict-trk-" + std::to_string(i);
            trk.text = u"s";
            trk.targetApp = "notepad.exe";
            EXPECT_TRUE(core.handleCommand(trk));
        }

        // Capacity is 16 -> 2 oldest tracked ranges must have been released cleanly.
        EXPECT_EQ(host.releaseTrackedCalls, 2);
        EXPECT_EQ(host.trackedSpans.size(), 16u);
        EXPECT_TRUE(host.trackedSpans.find("evict-trk-0") == host.trackedSpans.end());
        EXPECT_TRUE(host.trackedSpans.find("evict-trk-1") == host.trackedSpans.end());
        EXPECT_TRUE(host.trackedSpans.find("evict-trk-17") != host.trackedSpans.end());

        // 2. core.reset() clears active session, ended sessions, and tracked ranges cleanly (Deactivate).
        core.reset();
        EXPECT_FALSE(core.hasActiveComposition());
        EXPECT_FALSE(core.isSessionEnded("evict-sess-17"));
        EXPECT_EQ(core.trackedRanges().size(), 0u);
    }

    // 3. onKeyDown must not orphan activeComposition tracking if commitComposition fails.
    {
        class FailingCommitHost final : public ICompositionHost {
        public:
            bool failCommit = true;
            bool hasFocusedClient() const override { return true; }
            std::string clientAppName() const override { return "notepad.exe"; }
            bool isReadOnlyOrPassword() const override { return false; }
            bool setMarkedText(std::u16string_view, bool) override { return true; }
            ClientMarkedProbe probeLiveComposition() const override {
                return ClientMarkedProbe{true, std::u16string(u"draft")};
            }
            bool commitComposition(std::u16string_view) override { return !failCommit; }
            bool clearComposition() override { return !failCommit; }
            bool commitAndTrackRange(std::string_view, std::u16string_view, std::size_t*) override { return false; }
            std::optional<std::u16string> readTrackedRange(std::string_view) const override { return std::nullopt; }
            bool replaceTrackedRange(std::string_view, std::u16string_view) override { return false; }
            void releaseTrackedRange(std::string_view) override {}
            void sendResponse(const PipeResponse&) override {}
            void watchHostProcess(std::uint32_t) override {}
        };

        FailingCommitHost failHost;
        TsfSessionCore core(failHost);
        PipeCommand upd{};
        upd.kind = CommandKind::UpdateMarked;
        upd.sessionId = "s-lock";
        upd.seq = 1;
        upd.text = u"draft";
        upd.targetApp = "notepad.exe";
        EXPECT_TRUE(core.handleCommand(upd));
        EXPECT_TRUE(core.hasActiveComposition());

        EXPECT_FALSE(core.onKeyDown('A'));
        EXPECT_TRUE(core.hasActiveComposition()); // Still tracked because commitComposition failed!

        failHost.failCommit = false;
        EXPECT_FALSE(core.onKeyDown('A'));
        EXPECT_FALSE(core.hasActiveComposition()); // Now committed and cleared!
    }

    // 4. PipeClient concurrent start/sendLine/stop stress must not terminate or touch closed handles.
    {
        const std::wstring unusedPipe = L"\\\\.\\pipe\\VoiceMore.TSF.Stress." + std::to_wstring(GetCurrentProcessId());
        PipeClient client(unusedPipe, /*reconnectDelayMs=*/10);
        for (int iter = 0; iter < 12; ++iter) {
            std::thread tStart([&]() {
                PipeClientCallbacks cbs;
                (void)client.start(std::move(cbs));
            });
            std::thread tSend([&]() {
                for (int k = 0; k < 20; ++k) {
                    (void)client.sendLine("{\"kind\":\"ready\"}");
                }
            });
            std::thread tStop([&]() {
                client.stop();
            });
            tStart.join();
            tSend.join();
            tStop.join();
            client.stop();
        }
    }

    return true;
}

} // namespace

int main() {
    std::printf("=== VoiceMore.Ime.Tests ===\n");

    runTest("EndedSessionTracker FIFO-32, eviction, duplicates", testEndedSessionTrackerFifo32AndDuplicates);
    runTest("matchesClientMarkedSubstring (NBSP, CRLF, prefix, suffix, surrogates) + MonotonicSeqGuard", testMatchesClientMarkedSubstringAllCases);
    runTest("TsfSessionCore seq, stale session, target app, read-only, atomic commit", testTsfSessionCoreSeqAndStaleSessionAndAtomicCommit);
    runTest("TsfSessionCore rejects commit on corrupted/mutated client draft", testTsfSessionCoreCorruptedDraftCommitRejected);
    runTest("TsfSessionCore Esc cancel, user key interrupt, focus-loss no-reentrancy, crash watchdog", testTsfSessionCoreKeyEventsAndFocusLossAndWatchdog);
    runTest("Next-sentence queueing tracked-range replacement (unmodified succeeds)", testNextSentenceQueueingTrackedRangeUnmodifiedReplacesCleanly);
    runTest("Next-sentence queueing tracked-range replacement (modified/deleted/focus-lost rejected)", testNextSentenceQueueingTrackedRangeModifiedRejectedSafely);
    runTest("commitCurrent, cancel cross-session guard, and JSON protocol escapes/surrogates", testCommitCurrentAndCancelAndJsonProtocolEscapes);
    runTest("Named Pipe framing round-trip over real Windows named pipe", testNamedPipeRoundTrip);
    runTest("COM DLL exports, TSF QueryInterface, TF_LS_DOT display attribute, zero refcount leak", testComDllExportsAndDisplayAttributesNoUac);
    runTest("Tracked-range eviction release, reset, onKeyDown lock retry, PipeClient concurrency", testTrackedRangeEvictionResetKeyDownFailureAndPipeClientConcurrency);

    std::printf("\nSummary: %d passed, %d failed\n", g_passed, g_failed);
    return (g_failed == 0) ? 0 : 1;
}
