#pragma once

#include <array>
#include <cstddef>
#include <cstdint>

namespace vm_dsp {

// Zero-allocation, exact 512-point real FFT / inverse real FFT built on a
// 256-point radix-2 Cooley-Tukey complex FFT with precomputed FP64 twiddle tables.
//
// Normalization matches the standard DFT / numpy.fft.rfft & irfft:
//   Forward: X[k] = sum_{n=0}^{511} x[n] * exp(-i * 2*pi*k*n / 512), k = 0..256
//            mag[k] = hypot(Re(X[k]), Im(X[k]))
//   Inverse: x[n] = (1/512) * sum_{k=0}^{511} X[k] * exp(+i * 2*pi*k*n / 512)
// This matches DTLN128Engine.swift's vDSP_fft_zrip normalization (where vDSP forward
// returned 2x standard DFT, Swift multiplied magnitudes by 0.5, and scaled inverse by 1/1024).
class FFT512 {
public:
    static constexpr size_t kN = 512;
    static constexpr size_t kHalf = 256;
    static constexpr size_t kBins = 257;

    struct Scratch {
        std::array<float, kHalf> c_re{};
        std::array<float, kHalf> c_im{};
    };

    FFT512() noexcept;

    void forward(
        const float* in_512,
        float* out_re_257,
        float* out_im_257,
        float* out_mag_257,
        Scratch& scratch
    ) const noexcept;

    void inverse(
        const float* in_re_257,
        const float* in_im_257,
        float* out_512,
        Scratch& scratch
    ) const noexcept;

private:
    void complex_fft_256(float* re, float* im, bool inverse) const noexcept;

    std::array<uint16_t, kHalf> bitrev_{};
    // Twiddle factors for 256-point complex FFT stages: exp(-i * 2*pi*k / 256)
    std::array<double, kHalf / 2> tw256_cos_{};
    std::array<double, kHalf / 2> tw256_sin_{};
    // Twiddle factors for real-to-complex unpack/pack: exp(-i * 2*pi*k / 512), k = 0..128
    std::array<double, kHalf / 2 + 1> tw512_cos_{};
    std::array<double, kHalf / 2 + 1> tw512_sin_{};
};

}  // namespace vm_dsp
