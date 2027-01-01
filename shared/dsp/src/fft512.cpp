#include "fft512.hpp"

#include <cmath>

namespace vm_dsp {

namespace {
constexpr double kTwoPi = 6.283185307179586476925286766559005768;
}  // namespace

FFT512::FFT512() noexcept {
    // 8-bit bit reversal table for M = 256
    for (size_t i = 0; i < kHalf; ++i) {
        uint16_t rev = 0;
        size_t x = i;
        for (int b = 0; b < 8; ++b) {
            rev = static_cast<uint16_t>((rev << 1) | (x & 1u));
            x >>= 1;
        }
        bitrev_[i] = rev;
    }

    // 256-point complex FFT twiddles: W_256^k = cos(2*pi*k/256) - i*sin(2*pi*k/256)
    for (size_t k = 0; k < kHalf / 2; ++k) {
        const double angle = kTwoPi * static_cast<double>(k) / static_cast<double>(kHalf);
        tw256_cos_[k] = std::cos(angle);
        tw256_sin_[k] = -std::sin(angle);
    }

    // 512-point real FFT unpack/pack twiddles: W_512^k = cos(2*pi*k/512) - i*sin(2*pi*k/512)
    for (size_t k = 0; k <= kHalf / 2; ++k) {
        const double angle = kTwoPi * static_cast<double>(k) / static_cast<double>(kN);
        tw512_cos_[k] = std::cos(angle);
        tw512_sin_[k] = -std::sin(angle);
    }
}

void FFT512::complex_fft_256(float* re, float* im, bool is_inverse) const noexcept {
    // Bit-reversal permutation
    for (size_t i = 0; i < kHalf; ++i) {
        const size_t j = bitrev_[i];
        if (i < j) {
            const float tr = re[i];
            const float ti = im[i];
            re[i] = re[j];
            im[i] = im[j];
            re[j] = tr;
            im[j] = ti;
        }
    }

    const double sin_sign = is_inverse ? -1.0 : 1.0;

    // Radix-2 DIT Cooley-Tukey stages (len = 2, 4, 8, ..., 256)
    for (size_t len = 2; len <= kHalf; len <<= 1) {
        const size_t half_len = len >> 1;
        const size_t tw_step = kHalf / len;

        for (size_t start = 0; start < kHalf; start += len) {
            for (size_t k = 0; k < half_len; ++k) {
                const size_t tw_idx = k * tw_step;
                const double wr = tw256_cos_[tw_idx];
                const double wi = tw256_sin_[tw_idx] * sin_sign;

                const size_t i0 = start + k;
                const size_t i1 = i0 + half_len;

                const double u_r = static_cast<double>(re[i0]);
                const double u_i = static_cast<double>(im[i0]);
                const double v_r = static_cast<double>(re[i1]);
                const double v_i = static_cast<double>(im[i1]);

                const double t_r = wr * v_r - wi * v_i;
                const double t_i = wr * v_i + wi * v_r;

                re[i0] = static_cast<float>(u_r + t_r);
                im[i0] = static_cast<float>(u_i + t_i);
                re[i1] = static_cast<float>(u_r - t_r);
                im[i1] = static_cast<float>(u_i - t_i);
            }
        }
    }

    if (is_inverse) {
        constexpr float inv_m = 1.0f / static_cast<float>(kHalf);
        for (size_t i = 0; i < kHalf; ++i) {
            re[i] *= inv_m;
            im[i] *= inv_m;
        }
    }
}

void FFT512::forward(
    const float* in_512,
    float* out_re_257,
    float* out_im_257,
    float* out_mag_257,
    Scratch& scratch
) const noexcept {
    float* zr = scratch.c_re.data();
    float* zi = scratch.c_im.data();

    // Pack real 512 samples into 256 complex samples: z[m] = x[2m] + i*x[2m+1]
    for (size_t m = 0; m < kHalf; ++m) {
        zr[m] = in_512[2u * m];
        zi[m] = in_512[2u * m + 1u];
    }

    complex_fft_256(zr, zi, false);

    // DC (k = 0) and Nyquist (k = 256)
    const double z0_r = static_cast<double>(zr[0]);
    const double z0_i = static_cast<double>(zi[0]);
    out_re_257[0] = static_cast<float>(z0_r + z0_i);
    out_im_257[0] = 0.0f;
    out_mag_257[0] = std::fabs(out_re_257[0]);

    out_re_257[kHalf] = static_cast<float>(z0_r - z0_i);
    out_im_257[kHalf] = 0.0f;
    out_mag_257[kHalf] = std::fabs(out_re_257[kHalf]);

    // Paired bins k and 256 - k for k = 1..127
    for (size_t k = 1; k < kHalf / 2; ++k) {
        const size_t mk = kHalf - k;
        const double zk_r = static_cast<double>(zr[k]);
        const double zk_i = static_cast<double>(zi[k]);
        const double zmk_r = static_cast<double>(zr[mk]);
        const double zmk_i = static_cast<double>(zi[mk]);

        // Even DFT: Ze[k] = 0.5 * (Z[k] + conj(Z[M-k]))
        const double ae_r = 0.5 * (zk_r + zmk_r);
        const double ae_i = 0.5 * (zk_i - zmk_i);

        // Odd DFT: Zo[k] = -0.5i * (Z[k] - conj(Z[M-k]))
        const double ao_r = 0.5 * (zk_i + zmk_i);
        const double ao_i = -0.5 * (zk_r - zmk_r);

        // B = W_512^k * Zo[k]
        const double wr = tw512_cos_[k];
        const double wi = tw512_sin_[k];
        const double b_r = wr * ao_r - wi * ao_i;
        const double b_i = wr * ao_i + wi * ao_r;

        // X[k] = Ze[k] + B
        const float xk_r = static_cast<float>(ae_r + b_r);
        const float xk_i = static_cast<float>(ae_i + b_i);
        out_re_257[k] = xk_r;
        out_im_257[k] = xk_i;
        out_mag_257[k] = std::hypot(xk_r, xk_i);

        // X[M-k] = conj(Ze[k] - B)
        const float xmk_r = static_cast<float>(ae_r - b_r);
        const float xmk_i = static_cast<float>(-(ae_i - b_i));
        out_re_257[mk] = xmk_r;
        out_im_257[mk] = xmk_i;
        out_mag_257[mk] = std::hypot(xmk_r, xmk_i);
    }

    // Midpoint bin k = 128: X[128] = conj(Z[128])
    const size_t mid = kHalf / 2;
    const float xm_r = zr[mid];
    const float xm_i = -zi[mid];
    out_re_257[mid] = xm_r;
    out_im_257[mid] = xm_i;
    out_mag_257[mid] = std::hypot(xm_r, xm_i);
}

void FFT512::inverse(
    const float* in_re_257,
    const float* in_im_257,
    float* out_512,
    Scratch& scratch
) const noexcept {
    float* zr = scratch.c_re.data();
    float* zi = scratch.c_im.data();

    // k = 0 from DC and Nyquist
    const double dc = static_cast<double>(in_re_257[0]);
    const double nyq = static_cast<double>(in_re_257[kHalf]);
    zr[0] = static_cast<float>(0.5 * (dc + nyq));
    zi[0] = static_cast<float>(0.5 * (dc - nyq));

    // Paired bins k and 256 - k for k = 1..127
    for (size_t k = 1; k < kHalf / 2; ++k) {
        const size_t mk = kHalf - k;
        const double xk_r = static_cast<double>(in_re_257[k]);
        const double xk_i = static_cast<double>(in_im_257[k]);
        const double xmk_r = static_cast<double>(in_re_257[mk]);
        const double xmk_i = static_cast<double>(in_im_257[mk]);

        // A = 0.5 * (X[k] + conj(X[M-k]))
        const double a_r = 0.5 * (xk_r + xmk_r);
        const double a_i = 0.5 * (xk_i - xmk_i);

        // B = 0.5 * (X[k] - conj(X[M-k]))
        const double b_r = 0.5 * (xk_r - xmk_r);
        const double b_i = 0.5 * (xk_i + xmk_i);

        // Zo = conj(W_512^k) * B   (conj(W) = wr - i*wi)
        const double wr = tw512_cos_[k];
        const double wi = -tw512_sin_[k];
        const double zo_r = wr * b_r - wi * b_i;
        const double zo_i = wr * b_i + wi * b_r;

        // i * Zo = (-zo_i) + i * (zo_r)
        // Z[k] = A + i * Zo
        zr[k] = static_cast<float>(a_r - zo_i);
        zi[k] = static_cast<float>(a_i + zo_r);

        // Z[M-k] = conj(A - i * Zo)
        zr[mk] = static_cast<float>(a_r + zo_i);
        zi[mk] = static_cast<float>(-(a_i - zo_r));
    }

    // k = 128: Z[128] = conj(X[128])
    const size_t mid = kHalf / 2;
    zr[mid] = in_re_257[mid];
    zi[mid] = -in_im_257[mid];

    complex_fft_256(zr, zi, true);

    // Unpack 256 complex samples back to 512 real samples
    for (size_t m = 0; m < kHalf; ++m) {
        out_512[2u * m] = zr[m];
        out_512[2u * m + 1u] = zi[m];
    }
}

}  // namespace vm_dsp
