#include "safetensors_loader.hpp"

#include <cstdio>
#include <cstring>
#include <limits>

#if defined(_WIN32)
#include <windows.h>
#endif

namespace vm_dsp {

namespace {

uint16_t read_u16_le(const uint8_t* p) noexcept {
    return static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8);
}

uint64_t read_u64_le(const uint8_t* p) noexcept {
    uint64_t v = 0;
    for (int i = 0; i < 8; ++i) {
        v |= static_cast<uint64_t>(p[i]) << (8 * i);
    }
    return v;
}

void set_err(std::string* err, const std::string& msg) {
    if (err) {
        *err = msg;
    }
}

// Minimal, strict RFC-8259 JSON parser tailored for safetensors headers.
class HeaderJsonParser {
public:
    HeaderJsonParser(const char* data, size_t len) : data_(data), len_(len), pos_(0) {}

    struct Entry {
        std::string dtype;
        std::vector<size_t> shape;
        size_t offset_start = 0;
        size_t offset_end = 0;
        bool has_dtype = false;
        bool has_offsets = false;
    };

    bool parse_root(std::unordered_map<std::string, Entry>& out_entries, std::string* err) {
        skip_ws();
        if (!consume('{')) {
            set_err(err, "Header JSON is not an object");
            return false;
        }
        skip_ws();
        if (peek() == '}') {
            ++pos_;
            return true;
        }
        while (true) {
            skip_ws();
            std::string key;
            if (!parse_string(key)) {
                set_err(err, "Expected object key in safetensors header");
                return false;
            }
            skip_ws();
            if (!consume(':')) {
                set_err(err, "Expected ':' after header key");
                return false;
            }
            skip_ws();
            if (key == "__metadata__") {
                if (!skip_value()) {
                    set_err(err, "Malformed __metadata__ in safetensors header");
                    return false;
                }
            } else {
                Entry entry;
                if (!parse_tensor_entry(entry)) {
                    set_err(err, "Malformed tensor entry for key: " + key);
                    return false;
                }
                if (entry.has_dtype && entry.has_offsets) {
                    out_entries.emplace(std::move(key), std::move(entry));
                }
            }
            skip_ws();
            if (consume(',')) {
                continue;
            }
            if (consume('}')) {
                break;
            }
            set_err(err, "Expected ',' or '}' in safetensors header");
            return false;
        }
        return true;
    }

private:
    char peek() const noexcept {
        return pos_ < len_ ? data_[pos_] : '\0';
    }

    bool consume(char expected) noexcept {
        if (pos_ < len_ && data_[pos_] == expected) {
            ++pos_;
            return true;
        }
        return false;
    }

    void skip_ws() noexcept {
        while (pos_ < len_) {
            const char c = data_[pos_];
            if (c == ' ' || c == '\t' || c == '\n' || c == '\r') {
                ++pos_;
            } else {
                break;
            }
        }
    }

    bool parse_string(std::string& out) {
        out.clear();
        if (!consume('"')) {
            return false;
        }
        while (pos_ < len_) {
            const char c = data_[pos_++];
            if (c == '"') {
                return true;
            }
            if (c == '\\') {
                if (pos_ >= len_) {
                    return false;
                }
                const char esc = data_[pos_++];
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
                        if (pos_ + 4 > len_) {
                            return false;
                        }
                        uint32_t cp = 0;
                        for (int i = 0; i < 4; ++i) {
                            const char h = data_[pos_++];
                            cp <<= 4;
                            if (h >= '0' && h <= '9') cp |= static_cast<uint32_t>(h - '0');
                            else if (h >= 'a' && h <= 'f') cp |= static_cast<uint32_t>(h - 'a' + 10);
                            else if (h >= 'A' && h <= 'F') cp |= static_cast<uint32_t>(h - 'A' + 10);
                            else return false;
                        }
                        if (cp < 0x80u) {
                            out.push_back(static_cast<char>(cp));
                        } else if (cp < 0x800u) {
                            out.push_back(static_cast<char>(0xC0u | (cp >> 6)));
                            out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
                        } else {
                            out.push_back(static_cast<char>(0xE0u | (cp >> 12)));
                            out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
                            out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
                        }
                        break;
                    }
                    default:
                        return false;
                }
            } else {
                out.push_back(c);
            }
        }
        return false;
    }

    bool parse_uint64(uint64_t& out) {
        skip_ws();
        if (pos_ >= len_ || data_[pos_] < '0' || data_[pos_] > '9') {
            return false;
        }
        uint64_t val = 0;
        while (pos_ < len_ && data_[pos_] >= '0' && data_[pos_] <= '9') {
            const uint64_t digit = static_cast<uint64_t>(data_[pos_++] - '0');
            if (val > ((std::numeric_limits<uint64_t>::max)() - digit) / 10u) {
                return false;
            }
            val = val * 10u + digit;
        }
        out = val;
        return true;
    }

    bool parse_uint_array(std::vector<size_t>& out) {
        out.clear();
        if (!consume('[')) {
            return false;
        }
        skip_ws();
        if (consume(']')) {
            return true;
        }
        while (true) {
            uint64_t v = 0;
            if (!parse_uint64(v)) {
                return false;
            }
            if (v > static_cast<uint64_t>((std::numeric_limits<size_t>::max)())) {
                return false;
            }
            out.push_back(static_cast<size_t>(v));
            skip_ws();
            if (consume(',')) {
                continue;
            }
            if (consume(']')) {
                return true;
            }
            return false;
        }
    }

    bool parse_tensor_entry(Entry& entry) {
        if (!consume('{')) {
            return false;
        }
        skip_ws();
        if (consume('}')) {
            return true;
        }
        while (true) {
            skip_ws();
            std::string field;
            if (!parse_string(field)) {
                return false;
            }
            skip_ws();
            if (!consume(':')) {
                return false;
            }
            skip_ws();
            if (field == "dtype") {
                if (!parse_string(entry.dtype)) {
                    return false;
                }
                entry.has_dtype = true;
            } else if (field == "shape") {
                if (!parse_uint_array(entry.shape)) {
                    return false;
                }
            } else if (field == "data_offsets") {
                std::vector<size_t> offsets;
                if (!parse_uint_array(offsets) || offsets.size() != 2) {
                    return false;
                }
                entry.offset_start = offsets[0];
                entry.offset_end = offsets[1];
                entry.has_offsets = true;
            } else {
                if (!skip_value()) {
                    return false;
                }
            }
            skip_ws();
            if (consume(',')) {
                continue;
            }
            if (consume('}')) {
                return true;
            }
            return false;
        }
    }

    bool skip_value(int depth = 0) {
        if (depth > 64) {
            return false;
        }
        skip_ws();
        if (pos_ >= len_) {
            return false;
        }
        const char c = data_[pos_];
        if (c == '"') {
            std::string dummy;
            return parse_string(dummy);
        }
        if (c == '{') {
            ++pos_;
            skip_ws();
            if (consume('}')) return true;
            while (true) {
                skip_ws();
                std::string k;
                if (!parse_string(k)) return false;
                skip_ws();
                if (!consume(':')) return false;
                if (!skip_value(depth + 1)) return false;
                skip_ws();
                if (consume(',')) continue;
                if (consume('}')) return true;
                return false;
            }
        }
        if (c == '[') {
            ++pos_;
            skip_ws();
            if (consume(']')) return true;
            while (true) {
                if (!skip_value(depth + 1)) return false;
                skip_ws();
                if (consume(',')) continue;
                if (consume(']')) return true;
                return false;
            }
        }
        if (c == 't' && pos_ + 4 <= len_ && std::memcmp(data_ + pos_, "true", 4) == 0) {
            pos_ += 4;
            return true;
        }
        if (c == 'f' && pos_ + 5 <= len_ && std::memcmp(data_ + pos_, "false", 5) == 0) {
            pos_ += 5;
            return true;
        }
        if (c == 'n' && pos_ + 4 <= len_ && std::memcmp(data_ + pos_, "null", 4) == 0) {
            pos_ += 4;
            return true;
        }
        // JSON number
        if (c == '-' || (c >= '0' && c <= '9')) {
            if (data_[pos_] == '-') ++pos_;
            if (pos_ >= len_ || data_[pos_] < '0' || data_[pos_] > '9') return false;
            while (pos_ < len_ && data_[pos_] >= '0' && data_[pos_] <= '9') ++pos_;
            if (pos_ < len_ && data_[pos_] == '.') {
                ++pos_;
                if (pos_ >= len_ || data_[pos_] < '0' || data_[pos_] > '9') return false;
                while (pos_ < len_ && data_[pos_] >= '0' && data_[pos_] <= '9') ++pos_;
            }
            if (pos_ < len_ && (data_[pos_] == 'e' || data_[pos_] == 'E')) {
                ++pos_;
                if (pos_ < len_ && (data_[pos_] == '+' || data_[pos_] == '-')) ++pos_;
                if (pos_ >= len_ || data_[pos_] < '0' || data_[pos_] > '9') return false;
                while (pos_ < len_ && data_[pos_] >= '0' && data_[pos_] <= '9') ++pos_;
            }
            return true;
        }
        return false;
    }

    const char* data_;
    size_t len_;
    size_t pos_;
};

}  // namespace

float f16_to_f32(uint16_t h) noexcept {
    const uint32_t sign = static_cast<uint32_t>(h & 0x8000u) << 16;
    const uint32_t exp  = (static_cast<uint32_t>(h) >> 10) & 0x1Fu;
    uint32_t frac       = static_cast<uint32_t>(h & 0x03FFu);
    uint32_t bits = 0;

    if (exp == 0u) {
        if (frac == 0u) {
            bits = sign;
        } else {
            // Subnormal binary16 -> normal binary32
            uint32_t e = 127u - 14u;
            while ((frac & 0x0400u) == 0u) {
                frac <<= 1;
                --e;
            }
            frac &= 0x03FFu;
            bits = sign | (e << 23) | (frac << 13);
        }
    } else if (exp == 31u) {
        if (frac == 0u) {
            bits = sign | 0x7F800000u;  // +/-Inf
        } else {
            bits = sign | 0x7FC00000u | (frac << 13);  // Quiet NaN preserving payload
        }
    } else {
        bits = sign | ((exp + (127u - 15u)) << 23) | (frac << 13);
    }

    float out = 0.0f;
    std::memcpy(&out, &bits, sizeof(float));
    return out;
}

bool parse_safetensors_memory(
    const uint8_t* data,
    size_t byte_len,
    TensorMap& out_tensors,
    std::string* err
) {
    out_tensors.clear();
    if (!data || byte_len < 8u) {
        set_err(err, "Safetensors buffer truncated before 8-byte header length");
        return false;
    }

    const uint64_t header_len_u64 = read_u64_le(data);
    if (header_len_u64 == 0u || header_len_u64 > byte_len - 8u) {
        set_err(err, "Invalid safetensors header length");
        return false;
    }
    const size_t header_len = static_cast<size_t>(header_len_u64);
    const size_t payload_start = 8u + header_len;
    const size_t payload_len = byte_len - payload_start;

    HeaderJsonParser parser(reinterpret_cast<const char*>(data + 8u), header_len);
    std::unordered_map<std::string, HeaderJsonParser::Entry> entries;
    if (!parser.parse_root(entries, err)) {
        return false;
    }

    out_tensors.reserve(entries.size());
    for (auto& kv : entries) {
        const std::string& key = kv.first;
        const auto& entry = kv.second;
        if (entry.offset_start > entry.offset_end || entry.offset_end > payload_len) {
            set_err(err, "Out-of-bounds tensor offsets for " + key);
            return false;
        }
        const size_t byte_count = entry.offset_end - entry.offset_start;
        const uint8_t* src = data + payload_start + entry.offset_start;

        TensorData td;
        td.shape = entry.shape;

        if (entry.dtype == "F32") {
            if ((byte_count % 4u) != 0u) {
                set_err(err, "Misaligned F32 tensor " + key);
                return false;
            }
            const size_t count = byte_count / 4u;
            td.values.resize(count);
            if (byte_count > 0u) {
                std::memcpy(td.values.data(), src, byte_count);
            }
        } else if (entry.dtype == "F16") {
            if ((byte_count % 2u) != 0u) {
                set_err(err, "Misaligned F16 tensor " + key);
                return false;
            }
            const size_t count = byte_count / 2u;
            td.values.resize(count);
            for (size_t i = 0; i < count; ++i) {
                td.values[i] = f16_to_f32(read_u16_le(src + i * 2u));
            }
        } else {
            set_err(err, "Unsupported dtype " + entry.dtype + " for tensor " + key);
            return false;
        }

        out_tensors.emplace(key, std::move(td));
    }

    return true;
}

bool parse_safetensors_file(
    const char* utf8_path,
    TensorMap& out_tensors,
    std::string* err
) {
    out_tensors.clear();
    if (!utf8_path || utf8_path[0] == '\0') {
        set_err(err, "Empty safetensors file path");
        return false;
    }

    std::FILE* fp = nullptr;
#if defined(_WIN32)
    const int wide_len = MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, nullptr, 0);
    if (wide_len <= 0) {
        set_err(err, "Failed to convert UTF-8 path to UTF-16");
        return false;
    }
    std::wstring wide_path(static_cast<size_t>(wide_len), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8_path, -1, wide_path.data(), wide_len);
    fp = _wfopen(wide_path.c_str(), L"rb");
#else
    fp = std::fopen(utf8_path, "rb");
#endif
    if (!fp) {
        set_err(err, std::string("Failed to open safetensors file: ") + utf8_path);
        return false;
    }

    if (std::fseek(fp, 0, SEEK_END) != 0) {
        std::fclose(fp);
        set_err(err, "Failed to seek safetensors file");
        return false;
    }
#if defined(_WIN32)
    const long long file_size = _ftelli64(fp);
#else
    const long file_size = std::ftell(fp);
#endif
    if (file_size <= 0) {
        std::fclose(fp);
        set_err(err, "Empty or unreadable safetensors file");
        return false;
    }
    if (static_cast<uint64_t>(file_size) > static_cast<uint64_t>((std::numeric_limits<size_t>::max)())) {
        std::fclose(fp);
        set_err(err, "Safetensors file exceeds addressable size_t limit");
        return false;
    }
    std::rewind(fp);

    std::vector<uint8_t> buffer(static_cast<size_t>(file_size));
    const size_t nread = std::fread(buffer.data(), 1, buffer.size(), fp);
    std::fclose(fp);
    if (nread != buffer.size()) {
        set_err(err, "Short read on safetensors file");
        return false;
    }

    return parse_safetensors_memory(buffer.data(), buffer.size(), out_tensors, err);
}

std::vector<float> transpose_matrix(const std::vector<float>& src, size_t rows, size_t cols) {
    std::vector<float> dst(rows * cols);
    for (size_t r = 0; r < rows; ++r) {
        const float* src_row = src.data() + r * cols;
        for (size_t c = 0; c < cols; ++c) {
            dst[c * rows + r] = src_row[c];
        }
    }
    return dst;
}

}  // namespace vm_dsp
