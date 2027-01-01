#pragma once

#include <cstddef>

namespace vm_dsp {

// Row-major matrix multiplication: C[M, N] = A[M, K] * B[K, N].
// C must not alias A or B.
void gemm_nn(
    const float* a,
    const float* b,
    float* c,
    size_t m,
    size_t n,
    size_t k
) noexcept;

// Row-major matrix-vector multiply: out[rows] = mat[rows, cols] * vec[cols].
// out must not alias mat or vec.
void gemv(
    const float* mat,
    const float* vec,
    float* out,
    size_t rows,
    size_t cols
) noexcept;

// Row-major matrix-vector multiply with bias: out[rows] = mat[rows, cols] * vec[cols] + bias[rows].
void gemv_add_bias(
    const float* mat,
    const float* vec,
    const float* bias,
    float* out,
    size_t rows,
    size_t cols
) noexcept;

// Vector dot product: sum_{i=0}^{n-1} a[i] * b[i].
float dot_product(const float* a, const float* b, size_t n) noexcept;

// Element-wise vector add: out[i] = a[i] + b[i]. out may alias a or b.
void vec_add(const float* a, const float* b, float* out, size_t n) noexcept;

// Element-wise vector multiply: out[i] = a[i] * b[i]. out may alias a or b.
void vec_mul(const float* a, const float* b, float* out, size_t n) noexcept;

// Root mean square: sqrt((1/n) * sum_{i=0}^{n-1} x[i]^2), or 0 if n == 0.
float vec_rms(const float* x, size_t n) noexcept;

// Maximum absolute magnitude: max_{i=0}^{n-1} |x[i]|, or 0 if n == 0.
float vec_max_abs(const float* x, size_t n) noexcept;

}  // namespace vm_dsp
