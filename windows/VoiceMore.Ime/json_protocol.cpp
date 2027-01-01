#include "json_protocol.hpp"

#include <charconv>
#include <cstddef>
#include <limits>
#include <unordered_map>

namespace voicemore::ime {

namespace {

void appendUtf8CodePoint(std::string& out, std::uint32_t cp) {
    if (cp <= 0x7Fu) {
        out.push_back(static_cast<char>(cp));
    } else if (cp <= 0x7FFu) {
        out.push_back(static_cast<char>(0xC0u | (cp >> 6)));
        out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
    } else if (cp <= 0xFFFFu) {
        out.push_back(static_cast<char>(0xE0u | (cp >> 12)));
        out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
        out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
    } else if (cp <= 0x10FFFFu) {
        out.push_back(static_cast<char>(0xF0u | (cp >> 18)));
        out.push_back(static_cast<char>(0x80u | ((cp >> 12) & 0x3Fu)));
        out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
        out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
    } else {
        appendUtf8CodePoint(out, 0xFFFDu);
    }
}

void appendUtf16CodePoint(std::u16string& out, std::uint32_t cp) {
    if (cp <= 0xFFFFu) {
        if (cp >= 0xD800u && cp <= 0xDFFFu) {
            out.push_back(u'\uFFFD');
        } else {
            out.push_back(static_cast<char16_t>(cp));
        }
    } else if (cp <= 0x10FFFFu) {
        const std::uint32_t v = cp - 0x10000u;
        out.push_back(static_cast<char16_t>(0xD800u + (v >> 10)));
        out.push_back(static_cast<char16_t>(0xDC00u + (v & 0x3FFu)));
    } else {
        out.push_back(u'\uFFFD');
    }
}

void appendJsonEscapedString(std::string& out, std::string_view value) {
    out.push_back('"');
    for (const unsigned char uc : value) {
        switch (uc) {
        case '"':  out.append("\\\""); break;
        case '\\': out.append("\\\\"); break;
        case '\b': out.append("\\b"); break;
        case '\f': out.append("\\f"); break;
        case '\n': out.append("\\n"); break;
        case '\r': out.append("\\r"); break;
        case '\t': out.append("\\t"); break;
        default:
            if (uc < 0x20u) {
                static constexpr char kHex[] = "0123456789abcdef";
                out.append("\\u00");
                out.push_back(kHex[(uc >> 4) & 0x0Fu]);
                out.push_back(kHex[uc & 0x0Fu]);
            } else {
                out.push_back(static_cast<char>(uc));
            }
            break;
        }
    }
    out.push_back('"');
}

struct JsonValue {
    enum class Type { Null, Bool, Int, String };
    Type type = Type::Null;
    bool boolVal = false;
    std::int64_t intVal = 0;
    std::string strVal;
};

class FlatJsonObjectParser {
public:
    explicit FlatJsonObjectParser(std::string_view input) : s_(input) {}

    bool parse(std::unordered_map<std::string, JsonValue>& outFields) {
        skipWs();
        if (pos_ >= s_.size() || s_[pos_] != '{') {
            return false;
        }
        ++pos_;
        skipWs();
        if (pos_ < s_.size() && s_[pos_] == '}') {
            ++pos_;
            return true;
        }

        while (pos_ < s_.size()) {
            skipWs();
            std::string key;
            if (!parseString(key)) {
                return false;
            }
            skipWs();
            if (pos_ >= s_.size() || s_[pos_] != ':') {
                return false;
            }
            ++pos_;
            skipWs();

            JsonValue val;
            if (!parseValue(val)) {
                return false;
            }
            outFields[std::move(key)] = std::move(val);

            skipWs();
            if (pos_ >= s_.size()) {
                return false;
            }
            if (s_[pos_] == ',') {
                ++pos_;
                continue;
            }
            if (s_[pos_] == '}') {
                ++pos_;
                return true;
            }
            return false;
        }
        return false;
    }

private:
    void skipWs() noexcept {
        while (pos_ < s_.size()) {
            const char c = s_[pos_];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') {
                ++pos_;
            } else {
                break;
            }
        }
    }

    static bool parseHex4(std::string_view s, std::size_t pos, std::uint16_t& out) noexcept {
        if (pos + 4 > s.size()) {
            return false;
        }
        std::uint16_t v = 0;
        for (std::size_t i = 0; i < 4; ++i) {
            const char c = s[pos + i];
            std::uint16_t digit = 0;
            if (c >= '0' && c <= '9') {
                digit = static_cast<std::uint16_t>(c - '0');
            } else if (c >= 'a' && c <= 'f') {
                digit = static_cast<std::uint16_t>(10 + (c - 'a'));
            } else if (c >= 'A' && c <= 'F') {
                digit = static_cast<std::uint16_t>(10 + (c - 'A'));
            } else {
                return false;
            }
            v = static_cast<std::uint16_t>((v << 4) | digit);
        }
        out = v;
        return true;
    }

    bool parseString(std::string& out) {
        if (pos_ >= s_.size() || s_[pos_] != '"') {
            return false;
        }
        ++pos_;
        out.clear();

        while (pos_ < s_.size()) {
            const char c = s_[pos_++];
            if (c == '"') {
                return true;
            }
            if (static_cast<unsigned char>(c) < 0x20u) {
                return false;
            }
            if (c != '\\') {
                out.push_back(c);
                continue;
            }
            if (pos_ >= s_.size()) {
                return false;
            }
            const char esc = s_[pos_++];
            switch (esc) {
            case '"':  out.push_back('"'); break;
            case '\\': out.push_back('\\'); break;
            case '/':  out.push_back('/'); break;
            case 'b':  out.push_back('\b'); break;
            case 'f':  out.push_back('\f'); break;
            case 'n':  out.push_back('\n'); break;
            case 'r':  out.push_back('\r'); break;
            case 't':  out.push_back('\t'); break;
            case 'u': {
                std::uint16_t u1 = 0;
                if (!parseHex4(s_, pos_, u1)) {
                    return false;
                }
                pos_ += 4;
                if (u1 >= 0xD800u && u1 <= 0xDBFFu) {
                    if (pos_ + 6 <= s_.size() && s_[pos_] == '\\' && s_[pos_ + 1] == 'u') {
                        std::uint16_t u2 = 0;
                        if (parseHex4(s_, pos_ + 2, u2) && u2 >= 0xDC00u && u2 <= 0xDFFFu) {
                            pos_ += 6;
                            const std::uint32_t cp =
                                0x10000u + ((static_cast<std::uint32_t>(u1 - 0xD800u) << 10) |
                                            static_cast<std::uint32_t>(u2 - 0xDC00u));
                            appendUtf8CodePoint(out, cp);
                            break;
                        }
                    }
                    appendUtf8CodePoint(out, 0xFFFDu);
                } else if (u1 >= 0xDC00u && u1 <= 0xDFFFu) {
                    appendUtf8CodePoint(out, 0xFFFDu);
                } else {
                    appendUtf8CodePoint(out, u1);
                }
                break;
            }
            default:
                return false;
            }
        }
        return false;
    }

    bool skipNested(char openChar, char closeChar) {
        if (pos_ >= s_.size() || s_[pos_] != openChar) {
            return false;
        }
        int depth = 0;
        while (pos_ < s_.size()) {
            const char c = s_[pos_];
            if (c == '"') {
                std::string dummy;
                if (!parseString(dummy)) {
                    return false;
                }
                continue;
            }
            ++pos_;
            if (c == openChar) {
                ++depth;
            } else if (c == closeChar) {
                --depth;
                if (depth == 0) {
                    return true;
                }
            }
        }
        return false;
    }

    bool parseValue(JsonValue& out) {
        if (pos_ >= s_.size()) {
            return false;
        }
        const char c = s_[pos_];
        if (c == '"') {
            out.type = JsonValue::Type::String;
            return parseString(out.strVal);
        }
        if (c == 't' && s_.substr(pos_, 4) == "true") {
            pos_ += 4;
            out.type = JsonValue::Type::Bool;
            out.boolVal = true;
            return true;
        }
        if (c == 'f' && s_.substr(pos_, 5) == "false") {
            pos_ += 5;
            out.type = JsonValue::Type::Bool;
            out.boolVal = false;
            return true;
        }
        if (c == 'n' && s_.substr(pos_, 4) == "null") {
            pos_ += 4;
            out.type = JsonValue::Type::Null;
            return true;
        }
        if (c == '{') {
            out.type = JsonValue::Type::Null;
            return skipNested('{', '}');
        }
        if (c == '[') {
            out.type = JsonValue::Type::Null;
            return skipNested('[', ']');
        }
        if (c == '-' || (c >= '0' && c <= '9')) {
            const std::size_t start = pos_;
            if (s_[pos_] == '-') {
                ++pos_;
            }
            if (pos_ >= s_.size() || s_[pos_] < '0' || s_[pos_] > '9') {
                return false;
            }
            while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') {
                ++pos_;
            }
            const std::size_t intEnd = pos_;
            // Consume optional fraction/exponent to keep forward compatibility.
            bool hasFloatPart = false;
            if (pos_ < s_.size() && s_[pos_] == '.') {
                hasFloatPart = true;
                ++pos_;
                while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') {
                    ++pos_;
                }
            }
            if (pos_ < s_.size() && (s_[pos_] == 'e' || s_[pos_] == 'E')) {
                hasFloatPart = true;
                ++pos_;
                if (pos_ < s_.size() && (s_[pos_] == '+' || s_[pos_] == '-')) {
                    ++pos_;
                }
                while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') {
                    ++pos_;
                }
            }
            if (hasFloatPart) {
                out.type = JsonValue::Type::Null;
                return true;
            }
            std::int64_t parsed = 0;
            const auto res = std::from_chars(s_.data() + start, s_.data() + intEnd, parsed);
            if (res.ec != std::errc{} || res.ptr != s_.data() + intEnd) {
                return false;
            }
            out.type = JsonValue::Type::Int;
            out.intVal = parsed;
            return true;
        }
        return false;
    }

    std::string_view s_;
    std::size_t pos_ = 0;
};

const std::string* findString(
    const std::unordered_map<std::string, JsonValue>& map,
    const char* key1,
    const char* key2 = nullptr,
    const char* key3 = nullptr) {
    auto lookup = [&](const char* k) -> const std::string* {
        if (k == nullptr) {
            return nullptr;
        }
        auto it = map.find(k);
        if (it != map.end() && it->second.type == JsonValue::Type::String) {
            return &it->second.strVal;
        }
        return nullptr;
    };
    if (const auto* v = lookup(key1)) return v;
    if (const auto* v = lookup(key2)) return v;
    return lookup(key3);
}

bool findInt(
    const std::unordered_map<std::string, JsonValue>& map,
    const char* key1,
    std::int64_t& outVal,
    const char* key2 = nullptr) {
    auto lookup = [&](const char* k) -> bool {
        if (k == nullptr) {
            return false;
        }
        auto it = map.find(k);
        if (it != map.end() && it->second.type == JsonValue::Type::Int) {
            outVal = it->second.intVal;
            return true;
        }
        return false;
    };
    return lookup(key1) || lookup(key2);
}

bool findBool(
    const std::unordered_map<std::string, JsonValue>& map,
    const char* key,
    bool& outVal) {
    auto it = map.find(key);
    if (it != map.end() && it->second.type == JsonValue::Type::Bool) {
        outVal = it->second.boolVal;
        return true;
    }
    return false;
}

const char* commandKindToString(CommandKind kind) noexcept {
    switch (kind) {
    case CommandKind::Ping:           return "ping";
    case CommandKind::UpdateMarked:   return "updateMarked";
    case CommandKind::Commit:         return "commit";
    case CommandKind::CommitCurrent:  return "commitCurrent";
    case CommandKind::Cancel:         return "cancel";
    case CommandKind::TrackCommit:    return "trackCommit";
    case CommandKind::ReplaceTracked: return "replaceTracked";
    case CommandKind::Unknown:
    default:                          return "unknown";
    }
}

CommandKind stringToCommandKind(std::string_view s) noexcept {
    if (s == "ping")           return CommandKind::Ping;
    if (s == "updateMarked")   return CommandKind::UpdateMarked;
    if (s == "commit")         return CommandKind::Commit;
    if (s == "commitCurrent")  return CommandKind::CommitCurrent;
    if (s == "cancel")         return CommandKind::Cancel;
    if (s == "trackCommit")    return CommandKind::TrackCommit;
    if (s == "replaceTracked") return CommandKind::ReplaceTracked;
    return CommandKind::Unknown;
}

} // namespace

std::u16string utf8ToUtf16(std::string_view utf8) {
    std::u16string out;
    out.reserve(utf8.size());
    std::size_t i = 0;
    while (i < utf8.size()) {
        const unsigned char b0 = static_cast<unsigned char>(utf8[i]);
        if (b0 < 0x80u) {
            out.push_back(static_cast<char16_t>(b0));
            ++i;
        } else if ((b0 & 0xE0u) == 0xC0u && i + 1 < utf8.size()) {
            const unsigned char b1 = static_cast<unsigned char>(utf8[i + 1]);
            if ((b1 & 0xC0u) == 0x80u) {
                const std::uint32_t cp =
                    ((static_cast<std::uint32_t>(b0 & 0x1Fu)) << 6) |
                    static_cast<std::uint32_t>(b1 & 0x3Fu);
                if (cp >= 0x80u) {
                    appendUtf16CodePoint(out, cp);
                } else {
                    out.push_back(u'\uFFFD');
                }
                i += 2;
            } else {
                out.push_back(u'\uFFFD');
                ++i;
            }
        } else if ((b0 & 0xF0u) == 0xE0u && i + 2 < utf8.size()) {
            const unsigned char b1 = static_cast<unsigned char>(utf8[i + 1]);
            const unsigned char b2 = static_cast<unsigned char>(utf8[i + 2]);
            if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u) {
                const std::uint32_t cp =
                    ((static_cast<std::uint32_t>(b0 & 0x0Fu)) << 12) |
                    ((static_cast<std::uint32_t>(b1 & 0x3Fu)) << 6) |
                    static_cast<std::uint32_t>(b2 & 0x3Fu);
                if (cp >= 0x800u && !(cp >= 0xD800u && cp <= 0xDFFFu)) {
                    appendUtf16CodePoint(out, cp);
                } else {
                    out.push_back(u'\uFFFD');
                }
                i += 3;
            } else {
                out.push_back(u'\uFFFD');
                ++i;
            }
        } else if ((b0 & 0xF8u) == 0xF0u && i + 3 < utf8.size()) {
            const unsigned char b1 = static_cast<unsigned char>(utf8[i + 1]);
            const unsigned char b2 = static_cast<unsigned char>(utf8[i + 2]);
            const unsigned char b3 = static_cast<unsigned char>(utf8[i + 3]);
            if ((b1 & 0xC0u) == 0x80u && (b2 & 0xC0u) == 0x80u && (b3 & 0xC0u) == 0x80u) {
                const std::uint32_t cp =
                    ((static_cast<std::uint32_t>(b0 & 0x07u)) << 18) |
                    ((static_cast<std::uint32_t>(b1 & 0x3Fu)) << 12) |
                    ((static_cast<std::uint32_t>(b2 & 0x3Fu)) << 6) |
                    static_cast<std::uint32_t>(b3 & 0x3Fu);
                if (cp >= 0x10000u && cp <= 0x10FFFFu) {
                    appendUtf16CodePoint(out, cp);
                } else {
                    out.push_back(u'\uFFFD');
                }
                i += 4;
            } else {
                out.push_back(u'\uFFFD');
                ++i;
            }
        } else {
            out.push_back(u'\uFFFD');
            ++i;
        }
    }
    return out;
}

std::string utf16ToUtf8(std::u16string_view utf16) {
    std::string out;
    out.reserve(utf16.size());
    for (std::size_t i = 0; i < utf16.size(); ++i) {
        const std::uint32_t u1 = static_cast<std::uint32_t>(utf16[i]);
        if (u1 >= 0xD800u && u1 <= 0xDBFFu) {
            if ((i + 1) < utf16.size()) {
                const std::uint32_t u2 = static_cast<std::uint32_t>(utf16[i + 1]);
                if (u2 >= 0xDC00u && u2 <= 0xDFFFu) {
                    const std::uint32_t cp = 0x10000u + (((u1 - 0xD800u) << 10) | (u2 - 0xDC00u));
                    appendUtf8CodePoint(out, cp);
                    ++i;
                    continue;
                }
            }
            appendUtf8CodePoint(out, 0xFFFDu);
        } else if (u1 >= 0xDC00u && u1 <= 0xDFFFu) {
            appendUtf8CodePoint(out, 0xFFFDu);
        } else {
            appendUtf8CodePoint(out, u1);
        }
    }
    return out;
}

bool parseCommandLine(std::string_view jsonLine, PipeCommand& outCmd) {
    outCmd = PipeCommand{};
    std::unordered_map<std::string, JsonValue> fields;
    FlatJsonObjectParser parser(jsonLine);
    if (!parser.parse(fields)) {
        return false;
    }

    const std::string* cmdStr = findString(fields, "cmd", "type");
    if (cmdStr == nullptr) {
        return false;
    }
    outCmd.kind = stringToCommandKind(*cmdStr);
    if (outCmd.kind == CommandKind::Unknown) {
        return false;
    }

    if (const std::string* sid = findString(fields, "sessionId", "sessionID")) {
        outCmd.sessionId = *sid;
    }
    if (const std::string* txt = findString(fields, "text")) {
        outCmd.text = utf8ToUtf16(*txt);
    }
    if (const std::string* tgt = findString(fields, "targetApp", "targetBundleID", "targetExe")) {
        outCmd.targetApp = *tgt;
    }
    if (const std::string* tid = findString(fields, "trackId", "trackID")) {
        outCmd.trackId = *tid;
    }

    std::int64_t seqVal = 0;
    if (findInt(fields, "seq", seqVal)) {
        outCmd.seq = seqVal;
    }

    std::int64_t pidVal = 0;
    if (findInt(fields, "hostPid", pidVal, "hostPID") &&
        pidVal > 0 &&
        pidVal <= static_cast<std::int64_t>(std::numeric_limits<std::uint32_t>::max())) {
        outCmd.hostPid = static_cast<std::uint32_t>(pidVal);
    }

    bool polish = false;
    if (findBool(fields, "polishStyle", polish)) {
        outCmd.polishStyle = polish;
    }

    return true;
}

std::string serializeCommandLine(const PipeCommand& cmd) {
    std::string out;
    out.reserve(128);
    out.append("{\"cmd\":");
    appendJsonEscapedString(out, commandKindToString(cmd.kind));

    if (!cmd.sessionId.empty()) {
        out.append(",\"sessionId\":");
        appendJsonEscapedString(out, cmd.sessionId);
    }
    if (cmd.kind == CommandKind::UpdateMarked) {
        out.append(",\"seq\":");
        out.append(std::to_string(cmd.seq));
    }
    if (cmd.kind == CommandKind::UpdateMarked ||
        cmd.kind == CommandKind::Commit ||
        cmd.kind == CommandKind::TrackCommit ||
        cmd.kind == CommandKind::ReplaceTracked) {
        out.append(",\"text\":");
        appendJsonEscapedString(out, utf16ToUtf8(cmd.text));
    }
    if (!cmd.targetApp.empty()) {
        out.append(",\"targetApp\":");
        appendJsonEscapedString(out, cmd.targetApp);
    }
    if (cmd.hostPid > 0) {
        out.append(",\"hostPid\":");
        out.append(std::to_string(cmd.hostPid));
    }
    if (!cmd.trackId.empty()) {
        out.append(",\"trackId\":");
        appendJsonEscapedString(out, cmd.trackId);
    }
    if (cmd.polishStyle) {
        out.append(",\"polishStyle\":true");
    }
    out.append("}\n");
    return out;
}

std::string serializeResponseLine(const PipeResponse& resp) {
    std::string out;
    out.reserve(128);
    out.append("{\"event\":");
    switch (resp.kind) {
    case ResponseKind::Ready:
        appendJsonEscapedString(out, "ready");
        out.append(",\"hasClient\":");
        out.append(resp.hasClient ? "true" : "false");
        out.append(",\"clientApp\":");
        appendJsonEscapedString(out, resp.clientApp);
        break;
    case ResponseKind::Pong:
        appendJsonEscapedString(out, "pong");
        out.append(",\"sessionId\":");
        appendJsonEscapedString(out, resp.sessionId);
        out.append(",\"hasClient\":");
        out.append(resp.hasClient ? "true" : "false");
        out.append(",\"clientApp\":");
        appendJsonEscapedString(out, resp.clientApp);
        break;
    case ResponseKind::Ack:
        appendJsonEscapedString(out, "ack");
        out.append(",\"sessionId\":");
        appendJsonEscapedString(out, resp.sessionId);
        out.append(",\"kind\":");
        appendJsonEscapedString(out, resp.ackKind);
        out.append(",\"ok\":");
        out.append(resp.ok ? "true" : "false");
        if (!resp.trackId.empty()) {
            out.append(",\"trackId\":");
            appendJsonEscapedString(out, resp.trackId);
        }
        break;
    case ResponseKind::UserInterrupted:
        appendJsonEscapedString(out, "userInterrupted");
        out.append(",\"sessionId\":");
        appendJsonEscapedString(out, resp.sessionId);
        break;
    }
    out.append("}\n");
    return out;
}

bool parseResponseLine(std::string_view jsonLine, PipeResponse& outResp) {
    outResp = PipeResponse{};
    std::unordered_map<std::string, JsonValue> fields;
    FlatJsonObjectParser parser(jsonLine);
    if (!parser.parse(fields)) {
        return false;
    }

    const std::string* ev = findString(fields, "event", "type");
    if (ev == nullptr) {
        return false;
    }
    if (*ev == "ready") {
        outResp.kind = ResponseKind::Ready;
    } else if (*ev == "pong") {
        outResp.kind = ResponseKind::Pong;
    } else if (*ev == "ack") {
        outResp.kind = ResponseKind::Ack;
    } else if (*ev == "userInterrupted") {
        outResp.kind = ResponseKind::UserInterrupted;
    } else {
        return false;
    }

    if (const std::string* sid = findString(fields, "sessionId", "sessionID")) {
        outResp.sessionId = *sid;
    }
    if (const std::string* k = findString(fields, "kind")) {
        outResp.ackKind = *k;
    }
    if (const std::string* app = findString(fields, "clientApp", "clientBundleID")) {
        outResp.clientApp = *app;
    }
    if (const std::string* tid = findString(fields, "trackId", "trackID")) {
        outResp.trackId = *tid;
    }
    bool b = false;
    if (findBool(fields, "ok", b)) {
        outResp.ok = b;
    }
    if (findBool(fields, "hasClient", b)) {
        outResp.hasClient = b;
    }
    return true;
}

} // namespace voicemore::ime
