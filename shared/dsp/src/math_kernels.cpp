#include "math_kernels.hpp"

#include <cmath>
#include <cstring>

#if defined(_M_X64) || defined(__x86_64__) || defined(__SSE2__)
#include <emmintrin.h>
#define VM_DSP_HAVE_SSE2 1
#else
#define VM_DSP_HAVE_SSE2 0
#endif

namespace vm_dsp {

float dot_product(const float* a, const float* b, size_t n) noexcept {
#if VM_DSP_HAVE_SSE2
    __m128 acc0 = _mm_setzero_ps();
    __m128 acc1 = _mm_setzero_ps();
    size_t i = 0;
    for (; i + 8u <= n; i += 8u) {
        const __m128 va0 = _mm_loadu_ps(a + i);
        const __m128 vb0 = _mm_loadu_ps(b + i);
        const __m128 va1 = _mm_loadu_ps(a + i + 4u);
        const __m128 vb1 = _mm_loadu_ps(b + i + 4u);
        acc0 = _mm_add_ps(acc0, _mm_mul_ps(va0, vb0));
        acc1 = _mm_add_ps(acc1, _mm_mul_ps(va1, vb1));
    }
    acc0 = _mm_add_ps(acc0, acc1);
    for (; i + 4u <= n; i += 4u) {
        acc0 = _mm_add_ps(acc0, _mm_mul_ps(_mm_loadu_ps(a + i), _mm_loadu_ps(b + i)));
    }
    float lanes[4];
    _mm_storeu_ps(lanes, acc0);
    float sum = (lanes[0] + lanes[1]) + (lanes[2] + lanes[3]);
    for (; i < n; ++i) {
        sum += a[i] * b[i];
    }
    return sum;
#else
    float sum0 = 0.0f;
    float sum1 = 0.0f;
    float sum2 = 0.0f;
    float sum3 = 0.0f;
    size_t i = 0;
    for (; i + 4u <= n; i += 4u) {
        sum0 += a[i] * b[i];
        sum1 += a[i + 1u] * b[i + 1u];
        sum2 += a[i + 2u] * b[i + 2u];
        sum3 += a[i + 3u] * b[i + 3u];
    }
    float sum = (sum0 + sum1) + (sum2 + sum3);
    for (; i < n; ++i) {
        sum += a[i] * b[i];
    }
    return sum;
#endif
}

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
    std::memset(c, 0, m * n * sizeof(float));
    if (k == 0u) {
        return;
    }

    for (size_t row = 0; row < m; ++row) {
        const float* a_row = a + row * k;
        float* c_row = c + row * n;
        for (size_t p = 0; p < k; ++p) {
            const float a_val = a_row[p];
            if (a_val == 0.0f) {
                continue;
            }
            const float* b_row = b + p * n;
#if VM_DSP_HAVE_SSE2
            const __m128 va = _mm_set1_ps(a_val);
            size_t col = 0;
            for (; col + 8u <= n; col += 8u) {
                __m128 vc0 = _mm_loadu_ps(c_row + col);
                __m128 vc1 = _mm_loadu_ps(c_row + col + 4u);
                vc0 = _mm_add_ps(vc0, _mm_mul_ps(va, _mm_loadu_ps(b_row + col)));
                vc1 = _mm_add_ps(vc1, _mm_mul_ps(va, _mm_loadu_ps(b_row + col + 4u)));
                _mm_storeu_ps(c_row + col, vc0);
                _mm_storeu_ps(c_row + col + 4u, vc1);
            }
            for (; col + 4u <= n; col += 4u) {
                __m128 vc = _mm_loadu_ps(c_row + col);
                vc = _mm_add_ps(vc, _mm_mul_ps(va, _mm_loadu_ps(b_row + col)));
                _mm_storeu_ps(c_row + col, vc);
            }
            for (; col < n; ++col) {
                c_row[col] += a_val * b_row[col];
            }
#else
            for (size_t col = 0; col < n; ++col) {
                c_row[col] += a_val * b_row[col];
            }
#endif
        }
    }
}

void gemv(
    const float* mat,
    const float* vec,
    float* out,
    size_t rows,
    size_t cols
) noexcept {
    for (size_t r = 0; r < rows; ++r) {
        out[r] = dot_product(mat + r * cols, vec, cols);
    }
}

void gemv_add_bias(
    const float* mat,
    const float* vec,
    const float* bias,
    float* out,
    size_t rows,
    size_t cols
) noexcept {
    for (size_t r = 0; r < rows; ++r) {
        out[r] = dot_product(mat + r * cols, vec, cols) + bias[r];
    }
}

void vec_add(const float* a, const float* b, float* out, size_t n) noexcept {
    size_t i = 0;
#if VM_DSP_HAVE_SSE2
    for (; i + 4u <= n; i += 4u) {
        _mm_storeu_ps(out + i, _mm_add_ps(_mm_loadu_ps(a + i), _mm_loadu_ps(b + i)));
    }
#endif
    for (; i < n; ++i) {
        out[i] = a[i] + b[i];
    }
}

void vec_mul(const float* a, const float* b, float* out, size_t n) noexcept {
    size_t i = 0;
#if VM_DSP_HAVE_SSE2
    for (; i + 4u <= n; i += 4u) {
        _mm_storeu_ps(out + i, _mm_mul_ps(_mm_loadu_ps(a + i), _mm_loadu_ps(b + i)));
    }
#endif
    for (; i < n; ++i) {
        out[i] = a[i] * b[i];
    }
}

float vec_rms(const float* x, size_t n) noexcept {
    if (!x || n == 0u) {
        return 0.0f;
    }
    const float sum_sq = dot_product(x, x, n);
    return std::sqrt(sum_sq / static_cast<float>(n));
}

float vec_max_abs(const float* x, size_t n) noexcept {
    if (!x || n == 0u) {
        return 0.0f;
    }
    float peak = 0.0f;
    for (size_t i = 0; i < n; ++i) {
        const float a = std::fabs(x[i]);
        if (a > peak) {
            peak = a;
        }
    }
    return peak;
}

}  // namespace vm_dsp
