#ifdef __APPLE__

#include "math_kernels.hpp"

#include <Accelerate/Accelerate.h>

namespace vm_dsp {

void gemm_nn(
    const float* a,
    const float* b,
    float* c,
    size_t m,
    size_t n,
    size_t k
) noexcept {
    if (m == 0u || n == 0u) {
        return;
    }
    vDSP_mmul(a, 1, b, 1, c, 1, static_cast<vDSP_Length>(m), static_cast<vDSP_Length>(n), static_cast<vDSP_Length>(k));
}

void gemv(
    const float* mat,
    const float* vec,
    float* out,
    size_t rows,
    size_t cols
) noexcept {
    if (rows == 0u) {
        return;
    }
    vDSP_mmul(mat, 1, vec, 1, out, 1, static_cast<vDSP_Length>(rows), 1, static_cast<vDSP_Length>(cols));
}

void gemv_add_bias(
    const float* mat,
    const float* vec,
    const float* bias,
    float* out,
    size_t rows,
    size_t cols
) noexcept {
    if (rows == 0u) {
        return;
    }
    vDSP_mmul(mat, 1, vec, 1, out, 1, static_cast<vDSP_Length>(rows), 1, static_cast<vDSP_Length>(cols));
    vDSP_vadd(out, 1, bias, 1, out, 1, static_cast<vDSP_Length>(rows));
}

float dot_product(const float* a, const float* b, size_t n) noexcept {
    if (n == 0u) {
        return 0.0f;
    }
    float result = 0.0f;
    vDSP_dotpr(a, 1, b, 1, &result, static_cast<vDSP_Length>(n));
    return result;
}

void vec_add(const float* a, const float* b, float* out, size_t n) noexcept {
    if (n == 0u) {
        return;
    }
    vDSP_vadd(a, 1, b, 1, out, 1, static_cast<vDSP_Length>(n));
}

void vec_mul(const float* a, const float* b, float* out, size_t n) noexcept {
    if (n == 0u) {
        return;
    }
    vDSP_vmul(a, 1, b, 1, out, 1, static_cast<vDSP_Length>(n));
}

float vec_rms(const float* x, size_t n) noexcept {
    if (!x || n == 0u) {
        return 0.0f;
    }
    float rms = 0.0f;
    vDSP_rmsqv(x, 1, &rms, static_cast<vDSP_Length>(n));
    return rms;
}

float vec_max_abs(const float* x, size_t n) noexcept {
    if (!x || n == 0u) {
        return 0.0f;
    }
    float peak = 0.0f;
    vDSP_maxmgv(x, 1, &peak, static_cast<vDSP_Length>(n));
    return peak;
}

}  // namespace vm_dsp

#endif  // __APPLE__
