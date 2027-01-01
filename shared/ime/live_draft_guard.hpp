#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <deque>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace voicemore::ime {

namespace detail {

constexpr bool isHighSurrogate(char16_t ch) noexcept {
    return ch >= 0xD800u && ch <= 0xDBFFu;
}

constexpr bool isLowSurrogate(char16_t ch) noexcept {
    return ch >= 0xDC00u && ch <= 0xDFFFu;
}

inline std::size_t countUtf16CodePoints(std::u16string_view text) noexcept {
    std::size_t count = 0;
    for (std::size_t i = 0; i < text.size(); ++i) {
        if (isHighSurrogate(text[i]) && (i + 1) < text.size() && isLowSurrogate(text[i + 1])) {
            ++i;
        }
        ++count;
    }
    return count;
}

inline std::u16string normalizeNewlinesToSpace(std::u16string_view text) {
    std::u16string out;
    out.reserve(text.size());
    for (std::size_t i = 0; i < text.size(); ++i) {
        const char16_t ch = text[i];
        if (ch == u'\r') {
            if ((i + 1) < text.size() && text[i + 1] == u'\n') {
                ++i;
            }
            out.push_back(u' ');
        } else if (ch == u'\n' || ch == u'\u00A0') {
            out.push_back(u' ');
        } else {
            out.push_back(ch);
        }
    }
    return out;
}

inline std::u16string stripNewlines(std::u16string_view text) {
    std::u16string out;
    out.reserve(text.size());
    for (const char16_t ch : text) {
        if (ch == u'\r' || ch == u'\n') {
            continue;
        }
        if (ch == u'\u00A0') {
            out.push_back(u' ');
        } else {
            out.push_back(ch);
        }
    }
    return out;
}

inline bool hasPrefixSurrogateSafe(std::u16string_view haystack, std::u16string_view needle) noexcept {
    if (needle.empty() || needle.size() > haystack.size()) {
        return false;
    }
    if (haystack.compare(0, needle.size(), needle) != 0) {
        return false;
    }
    if (needle.size() < haystack.size() &&
        isHighSurrogate(needle.back()) &&
        isLowSurrogate(haystack[needle.size()])) {
        return false;
    }
    return true;
}

inline bool hasSuffixSurrogateSafe(std::u16string_view haystack, std::u16string_view needle) noexcept {
    if (needle.empty() || needle.size() > haystack.size()) {
        return false;
    }
    const std::size_t start = haystack.size() - needle.size();
    if (haystack.compare(start, needle.size(), needle) != 0) {
        return false;
    }
    if (start > 0 &&
        isHighSurrogate(haystack[start - 1]) &&
        isLowSurrogate(needle.front())) {
        return false;
    }
    return true;
}

constexpr char asciiLower(char ch) noexcept {
    return (ch >= 'A' && ch <= 'Z') ? static_cast<char>(ch - 'A' + 'a') : ch;
}

} // namespace detail

/// Bounded FIFO tracker for ended dictation sessions (committed, cancelled,
/// interrupted, or deactivated) so late out-of-order IPC commands can never
/// resurrect marked text. Matches macOS IMEEndedSessionTracker (capacity = 32).
class EndedSessionTracker {
public:
    explicit EndedSessionTracker(std::size_t capacity = 32)
        : capacity_(capacity == 0 ? 1 : capacity) {}

    void markEnded(std::string_view sessionId) {
        if (sessionId.empty()) {
            return;
        }
        std::string key(sessionId);
        if (lookup_.find(key) != lookup_.end()) {
            return;
        }
        lookup_.insert(key);
        order_.push_back(std::move(key));
        if (order_.size() > capacity_) {
            lookup_.erase(order_.front());
            order_.pop_front();
        }
    }

    [[nodiscard]] bool isEnded(std::string_view sessionId) const {
        if (sessionId.empty()) {
            return false;
        }
        return lookup_.find(std::string(sessionId)) != lookup_.end();
    }

    [[nodiscard]] std::size_t size() const noexcept {
        return order_.size();
    }

    [[nodiscard]] std::size_t capacity() const noexcept {
        return capacity_;
    }

    void clear() noexcept {
        order_.clear();
        lookup_.clear();
    }

private:
    std::size_t capacity_;
    std::deque<std::string> order_;
    std::unordered_set<std::string> lookup_;
};

/// Enforces monotonic command sequence numbers within a dictation session,
/// rejecting any out-of-order update whose `seq < lastAppliedSeq`.
class MonotonicSeqGuard {
public:
    [[nodiscard]] bool accept(std::int64_t seq) noexcept {
        if (seq < lastAppliedSeq_) {
            return false;
        }
        lastAppliedSeq_ = seq;
        return true;
    }

    [[nodiscard]] std::int64_t lastApplied() const noexcept {
        return lastAppliedSeq_;
    }

    void reset() noexcept {
        lastAppliedSeq_ = -1;
    }

private:
    std::int64_t lastAppliedSeq_ = -1;
};

/// Matches an expected target app identifier (bundle ID or executable name)
/// against the currently focused client. Empty expected or empty actual is
/// permitted (matching IMEBridge.matchesClientBundle).
[[nodiscard]] inline bool matchesClientTarget(
    std::string_view expectedTarget,
    std::string_view actualClient,
    bool caseInsensitive = true) noexcept {
    if (expectedTarget.empty() || actualClient.empty()) {
        return true;
    }
    if (expectedTarget.size() != actualClient.size()) {
        return false;
    }
    if (!caseInsensitive) {
        return expectedTarget == actualClient;
    }
    for (std::size_t i = 0; i < expectedTarget.size(); ++i) {
        if (detail::asciiLower(expectedTarget[i]) != detail::asciiLower(actualClient[i])) {
            return false;
        }
    }
    return true;
}

/// Returns true when a live marked substring returned by the client is
/// consistent with `expected_utf16` marked text (matching macOS
/// `IMEBridge.matchesClientMarkedSubstring`):
/// - exact UTF-16 equality,
/// - NBSP (`U+00A0`) and CRLF/CR/LF-to-space normalized equality,
/// - stripped-newline (with NBSP-to-space) equality,
/// - surrogate-safe prefix match with length >= min(2, codePoints(expected)),
/// - surrogate-safe suffix match with length >= 4 code points.
/// Rejects empty strings, mismatched strings, and split surrogate pairs.
[[nodiscard]] inline bool matchesClientMarkedSubstring(
    std::u16string_view expected_utf16,
    std::u16string_view actual_utf16) {
    if (expected_utf16.empty() || actual_utf16.empty()) {
        return false;
    }
    if (actual_utf16 == expected_utf16) {
        return true;
    }

    const std::u16string normSpaceExpected = detail::normalizeNewlinesToSpace(expected_utf16);
    const std::u16string normSpaceActual = detail::normalizeNewlinesToSpace(actual_utf16);
    if (normSpaceActual == normSpaceExpected) {
        return true;
    }

    const std::u16string strippedExpected = detail::stripNewlines(expected_utf16);
    const std::u16string strippedActual = detail::stripNewlines(actual_utf16);
    if (strippedActual == strippedExpected) {
        return true;
    }

    const std::size_t normExpectedCp = detail::countUtf16CodePoints(normSpaceExpected);
    const std::size_t normActualCp = detail::countUtf16CodePoints(normSpaceActual);
    const std::size_t minPrefixCount = std::min<std::size_t>(2, normExpectedCp);
    if (!normSpaceActual.empty() &&
        normActualCp >= minPrefixCount &&
        detail::hasPrefixSurrogateSafe(normSpaceExpected, normSpaceActual)) {
        return true;
    }

    const std::size_t strippedExpectedCp = detail::countUtf16CodePoints(strippedExpected);
    const std::size_t strippedActualCp = detail::countUtf16CodePoints(strippedActual);
    const std::size_t minStrippedPrefixCount = std::min<std::size_t>(2, strippedExpectedCp);
    if (!strippedActual.empty() &&
        strippedActualCp >= minStrippedPrefixCount &&
        detail::hasPrefixSurrogateSafe(strippedExpected, strippedActual)) {
        return true;
    }

    if (normActualCp >= 4 &&
        detail::hasSuffixSurrogateSafe(normSpaceExpected, normSpaceActual)) {
        return true;
    }

    if (strippedActualCp >= 4 &&
        detail::hasSuffixSurrogateSafe(strippedExpected, strippedActual)) {
        return true;
    }

    return false;
}

/// Strict equality / newline-NBSP normalization check for committed tracked
/// ranges (used during next-sentence queueing). Unlike marked-substring checks,
/// prefix/suffix truncation is NOT accepted so user edits or partial deletions
/// inside a committed raw sentence are never overwritten.
[[nodiscard]] inline bool matchesTrackedRangeText(
    std::u16string_view expected_utf16,
    std::u16string_view actual_utf16) {
    if (expected_utf16.empty() || actual_utf16.empty()) {
        return false;
    }
    if (actual_utf16 == expected_utf16) {
        return true;
    }
    if (detail::normalizeNewlinesToSpace(actual_utf16) ==
        detail::normalizeNewlinesToSpace(expected_utf16)) {
        return true;
    }
    const std::u16string strippedExpected = detail::stripNewlines(expected_utf16);
    const std::u16string strippedActual = detail::stripNewlines(actual_utf16);
    if (!strippedExpected.empty() && strippedActual == strippedExpected) {
        return true;
    }
    return false;
}

/// Cross-checks live client probes before committing or clearing a marked draft
/// (matching `IMEBridge.isClientMarkedDraftSafeToCommit`).
[[nodiscard]] inline bool isClientMarkedDraftSafeToCommit(
    std::u16string_view expectedMarkedText,
    bool hasLiveMarkedRange,
    bool clientVerifiedLiveSubstring,
    std::optional<std::u16string_view> substringAtMarkedRange,
    std::optional<std::u16string_view> substringBeforeCaret = std::nullopt,
    std::optional<std::u16string_view> tailSubstringBeforeCaret = std::nullopt) {
    if (expectedMarkedText.empty()) {
        return true;
    }
    if (!hasLiveMarkedRange) {
        return false;
    }

    if (substringAtMarkedRange.has_value() &&
        matchesClientMarkedSubstring(expectedMarkedText, *substringAtMarkedRange)) {
        return true;
    }
    if (substringBeforeCaret.has_value() &&
        matchesClientMarkedSubstring(expectedMarkedText, *substringBeforeCaret)) {
        return true;
    }
    if (tailSubstringBeforeCaret.has_value() &&
        matchesClientMarkedSubstring(expectedMarkedText, *tailSubstringBeforeCaret)) {
        return true;
    }

    if (substringAtMarkedRange.has_value() ||
        substringBeforeCaret.has_value() ||
        tailSubstringBeforeCaret.has_value()) {
        return false;
    }

    return !clientVerifiedLiveSubstring;
}

#if defined(_WIN32)
[[nodiscard]] inline bool matchesClientMarkedSubstring(
    std::wstring_view expected,
    std::wstring_view actual) {
    static_assert(sizeof(wchar_t) == sizeof(char16_t), "Windows wchar_t must be UTF-16");
    return matchesClientMarkedSubstring(
        std::u16string_view(reinterpret_cast<const char16_t*>(expected.data()), expected.size()),
        std::u16string_view(reinterpret_cast<const char16_t*>(actual.data()), actual.size()));
}

[[nodiscard]] inline bool matchesTrackedRangeText(
    std::wstring_view expected,
    std::wstring_view actual) {
    static_assert(sizeof(wchar_t) == sizeof(char16_t), "Windows wchar_t must be UTF-16");
    return matchesTrackedRangeText(
        std::u16string_view(reinterpret_cast<const char16_t*>(expected.data()), expected.size()),
        std::u16string_view(reinterpret_cast<const char16_t*>(actual.data()), actual.size()));
}
#endif

/// Represents a committed raw-text range tracked while background LLM polishing
/// completes during next-sentence queueing (for apps that reject simultaneous
/// dual TSF compositions).
struct TrackedRangeEntry {
    std::string trackId;
    std::u16string expectedText;
    std::size_t startOffset = 0;
    std::size_t length = 0;
    bool modified = false;
};

/// Bounded tracker for committed raw text ranges awaiting background polish
/// replacement. Permits replacement ONLY when no external edit overlapped the
/// range AND the live text currently inside the range still matches the
/// committed raw text.
class TrackedRangeState {
public:
    explicit TrackedRangeState(std::size_t capacity = 16)
        : capacity_(capacity == 0 ? 1 : capacity) {}

    std::vector<std::string> track(std::string trackId, std::u16string expectedText, std::size_t startOffset = 0) {
        std::vector<std::string> evicted;
        if (trackId.empty() || expectedText.empty()) {
            return evicted;
        }
        auto it = entries_.find(trackId);
        if (it != entries_.end()) {
            it->second.expectedText = std::move(expectedText);
            it->second.startOffset = startOffset;
            it->second.length = it->second.expectedText.size();
            it->second.modified = false;
            return evicted;
        }

        TrackedRangeEntry entry;
        entry.trackId = trackId;
        entry.startOffset = startOffset;
        entry.length = expectedText.size();
        entry.expectedText = std::move(expectedText);
        entry.modified = false;

        entries_.emplace(trackId, std::move(entry));
        order_.push_back(std::move(trackId));

        while (order_.size() > capacity_) {
            std::string oldest = std::move(order_.front());
            order_.pop_front();
            entries_.erase(oldest);
            evicted.push_back(std::move(oldest));
        }
        return evicted;
    }

    void markModified(std::string_view trackId) {
        auto it = entries_.find(std::string(trackId));
        if (it != entries_.end()) {
            it->second.modified = true;
        }
    }

    void markAllModified() noexcept {
        for (auto& kv : entries_) {
            kv.second.modified = true;
        }
    }

    /// Updates tracked entries in response to a document edit replacing
    /// `[editStart, editStart + oldLen)` with `newLen` UTF-16 code units.
    /// - Edits strictly before a tracked range shift its `startOffset`.
    /// - Edits strictly after a tracked range (such as dictating the next
    ///   sentence immediately after it) leave the tracked range untouched.
    /// - Edits inserting inside or overlapping a tracked range mark it modified.
    void onExternalEdit(std::size_t editStart, std::size_t oldLen, std::size_t newLen) noexcept {
        const std::size_t editEnd = editStart + oldLen;
        for (auto& kv : entries_) {
            auto& entry = kv.second;
            if (entry.modified) {
                continue;
            }
            const std::size_t rangeStart = entry.startOffset;
            const std::size_t rangeEnd = entry.startOffset + entry.length;

            if (editEnd <= rangeStart) {
                // Strictly before (or pure insertion right at rangeStart): shift offset.
                entry.startOffset = (entry.startOffset - oldLen) + newLen;
            } else if (editStart >= rangeEnd) {
                // Strictly after (or pure insertion right at rangeEnd, e.g., next sentence).
                continue;
            } else {
                // Overlaps or inserts strictly inside (rangeStart, rangeEnd).
                entry.modified = true;
            }
        }
    }

    [[nodiscard]] bool canReplace(
        std::string_view trackId,
        std::u16string_view liveRangeText) const {
        const auto* entry = find(trackId);
        if (entry == nullptr || entry->modified) {
            return false;
        }
        return matchesTrackedRangeText(entry->expectedText, liveRangeText);
    }

    /// Validates `canReplace` and retires the entry from tracking so it can be
    /// replaced at most once. Returns true ONLY when the range is confirmed
    /// unmodified and safe to replace.
    [[nodiscard]] bool consumeIfReplaceable(
        std::string_view trackId,
        std::u16string_view liveRangeText) {
        const bool ok = canReplace(trackId, liveRangeText);
        untrack(trackId);
        return ok;
    }

    void untrack(std::string_view trackId) {
        const std::string key(trackId);
        if (entries_.erase(key) > 0) {
            auto it = std::find(order_.begin(), order_.end(), key);
            if (it != order_.end()) {
                order_.erase(it);
            }
        }
    }

    [[nodiscard]] const TrackedRangeEntry* find(std::string_view trackId) const {
        auto it = entries_.find(std::string(trackId));
        return (it != entries_.end()) ? &it->second : nullptr;
    }

    [[nodiscard]] std::vector<std::string> activeTrackIds() const {
        std::vector<std::string> ids;
        ids.reserve(order_.size());
        for (const auto& id : order_) {
            ids.push_back(id);
        }
        return ids;
    }

    [[nodiscard]] std::size_t size() const noexcept {
        return entries_.size();
    }

    void clear() noexcept {
        entries_.clear();
        order_.clear();
    }

private:
    std::size_t capacity_;
    std::deque<std::string> order_;
    std::unordered_map<std::string, TrackedRangeEntry> entries_;
};

} // namespace voicemore::ime
