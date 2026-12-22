// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;

namespace LibreHaptics.Creator.Audio.Analysis
{
    /// <summary>
    /// Fast Fourier Transform (Radix-2 Cooley-Tukey FFT) optimized for somatosensory analysis.
    /// </summary>
    public static class FastFft
    {
        public static float[] GenerateHanningWindow(int size)
        {
            float[] window = new float[size];
            for (int i = 0; i < size; i++)
            {
                window[i] = 0.5f * (1.0f - MathF.Cos(2.0f * MathF.PI * i / (size - 1)));
            }
            return window;
        }

        public static void FftRadix2(Complex[] buffer)
        {
            int n = buffer.Length;
            if ((n & (n - 1)) != 0)
                throw new ArgumentException("FFT buffer size must be a power of 2.");

            // Bit-reversal permutation
            int j = 0;
            for (int i = 0; i < n - 1; i++)
            {
                if (i < j)
                {
                    (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
                }
                int k = n >> 1;
                while (k <= j)
                {
                    j -= k;
                    k >>= 1;
                }
                j += k;
            }

            // Cooley-Tukey butterfly
            for (int len = 2; len <= n; len <<= 1)
            {
                float angle = -2.0f * MathF.PI / len;
                var wlen = new Complex(MathF.Cos(angle), MathF.Sin(angle));

                for (int i = 0; i < n; i += len)
                {
                    var w = Complex.One;
                    for (int k = 0; k < len / 2; k++)
                    {
                        var u = buffer[i + k];
                        var v = buffer[i + k + len / 2] * w;
                        buffer[i + k] = u + v;
                        buffer[i + k + len / 2] = u - v;
                        w *= wlen;
                    }
                }
            }
        }

        /// <summary>
        /// Computes normalized spectral bin magnitudes (amplitudes) for the given windowed real input samples.
        /// </summary>
        public static void ComputeMagnitudes(ReadOnlySpan<float> windowedSamples, float[] outputMagnitudes)
        {
            int n = windowedSamples.Length;
            var buffer = new Complex[n];
            for (int i = 0; i < n; i++)
            {
                buffer[i] = new Complex(windowedSamples[i], 0);
            }

            FftRadix2(buffer);

            int halfN = n / 2;
            float norm = 2.0f / n;
            for (int k = 0; k < halfN; k++)
            {
                outputMagnitudes[k] = (float)buffer[k].Magnitude * norm;
            }
        }
    }
}
