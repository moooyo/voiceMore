#pragma once

#include <cstdint>
#include <string>
#include <string_view>

namespace voicemore::ime {

enum class CommandKind {
    Unknown,
    Ping,
    UpdateMarked,
    Commit,
    CommitCurrent,
    Cancel,
    TrackCommit,
    ReplaceTracked
};

struct PipeCommand {
    CommandKind kind = CommandKind::Unknown;
    std::string sessionId;
    std::int64_t seq = 0;
    std::u16string text;
    std::string targetApp;
    std::uint32_t hostPid = 0;
    std::string trackId;
    bool polishStyle = false;
};

enum class ResponseKind {
    Ready,
    Pong,
    Ack,
    UserInterrupted
};

struct PipeResponse {
    ResponseKind kind = ResponseKind::Ack;
    std::string sessionId;
    std::string ackKind;
    bool ok = false;
    bool hasClient = false;
    std::string clientApp;
    std::string trackId;
};

/// UTF-8 <-> UTF-16 conversion with strict surrogate-pair handling.
[[nodiscard]] std::u16string utf8ToUtf16(std::string_view utf8);
[[nodiscard]] std::string utf16ToUtf8(std::u16string_view utf16);

/// Parses a single JSON-line command sent by VoiceMore.App.
[[nodiscard]] bool parseCommandLine(std::string_view jsonLine, PipeCommand& outCmd);

/// Serializes a command to a newline-terminated JSON line (used by tests & host helpers).
[[nodiscard]] std::string serializeCommandLine(const PipeCommand& cmd);

/// Serializes an IME response event to a newline-terminated JSON line.
[[nodiscard]] std::string serializeResponseLine(const PipeResponse& resp);

/// Parses a single JSON-line response sent by VoiceMore.Ime.
[[nodiscard]] bool parseResponseLine(std::string_view jsonLine, PipeResponse& outResp);

} // namespace voicemore::ime
