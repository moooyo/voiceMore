#pragma once

#include <cstddef>
#include <cstdint>
#include <string>
#include <unordered_map>
#include <vector>

namespace vm_dsp {

struct TensorData {
    std::vector<size_t> shape;
    std::vector<float> values;
};

using TensorMap = std::unordered_map<std::string, TensorData>;

// Exact IEEE-754 binary16 (F16) to binary32 (F32) conversion.
// Handles subnormals, signed zero, normal numbers, Inf, and NaN.
float f16_to_f32(uint16_t bits) noexcept;

// Parses a safetensors binary buffer containing F32 and/or F16 tensors into FP32 vectors.
// Returns true on success; on failure writes a diagnostic message to err (if non-null).
bool parse_safetensors_memory(
    const uint8_t* data,
    size_t byte_len,
    TensorMap& out_tensors,
    std::string* err = nullptr
);

// Loads and parses a safetensors file from a UTF-8 path (supports full Unicode paths on Windows).
bool parse_safetensors_file(
    const char* utf8_path,
    TensorMap& out_tensors,
    std::string* err = nullptr
);

// Transposes a row-major [rows, cols] matrix into row-major [cols, rows].
std::vector<float> transpose_matrix(const std::vector<float>& src, size_t rows, size_t cols);

}  // namespace vm_dsp
