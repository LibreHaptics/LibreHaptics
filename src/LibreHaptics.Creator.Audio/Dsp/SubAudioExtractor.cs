// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;

namespace LibreHaptics.Creator.Audio.Dsp
{
    /// <summary>
    /// Sub-audio extractor for wideband Voice Coil transducers (VCM Tor B / Woojer / Skinetic).
    /// Uses a cascaded 4th-order Butterworth low-pass filter (fc = 250 Hz),
    /// downsampling to 2000/4000 Hz, and tanh soft-clipping dynamic compression.
    /// </summary>
    public static class SubAudioExtractor
    {
        public static float[] ExtractSubAudioPcm(
            ReadOnlySpan<float> inputSamples,
            int inputSampleRate,
            int targetSampleRate = 2000,
            float cutoffFreqHz = 250.0f)
        {
            if (inputSamples.IsEmpty || inputSampleRate <= 0)
                return Array.Empty<float>();

            // 1. 4th-order Butterworth low-pass filter (two cascaded 2nd-order Biquad sections)
            float[] filtered = new float[inputSamples.Length];
            ApplyButterworth4thOrderLowpass(inputSamples, filtered, inputSampleRate, cutoffFreqHz);

            // 2. Averaging downsampling (box / decimation filter)
            int decimationRatio = Math.Max(1, inputSampleRate / targetSampleRate);
            int targetLength = filtered.Length / decimationRatio;
            float[] downsampled = new float[targetLength];

            for (int i = 0; i < targetLength; i++)
            {
                int start = i * decimationRatio;
                int end = Math.Min(start + decimationRatio, filtered.Length);

                float sum = 0.0f;
                for (int s = start; s < end; s++)
                {
                    sum += filtered[s];
                }
                float avg = sum / (end - start);

                // 3. Tanh soft-clipping to prevent mechanical coil bottoming/knocking
                downsampled[i] = MathF.Tanh(avg * 1.25f);
            }

            return downsampled;
        }

        private static void ApplyButterworth4thOrderLowpass(
            ReadOnlySpan<float> input,
            Span<float> output,
            int sampleRate,
            float cutoffHz)
        {
            // Coefficients for two cascaded 4th-order Butterworth biquad sections:
            // Q1 = 0.54119610, Q2 = 1.30656296
            float[] qValues = [0.54119610f, 1.30656296f];

            input.CopyTo(output);

            float[] temp = new float[input.Length];

            for (int s = 0; s < 2; s++)
            {
                CalculateBiquadLowpass(cutoffHz, sampleRate, qValues[s],
                    out float b0, out float b1, out float b2,
                    out float a1, out float a2);

                float x1 = 0, x2 = 0;
                float y1 = 0, y2 = 0;

                for (int i = 0; i < output.Length; i++)
                {
                    float x0 = output[i];
                    float y0 = b0 * x0 + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;

                    temp[i] = y0;
                    x2 = x1; x1 = x0;
                    y2 = y1; y1 = y0;
                }

                temp.CopyTo(output);
            }
        }

        private static void CalculateBiquadLowpass(
            float freqHz,
            int sampleRate,
            float q,
            out float b0, out float b1, out float b2,
            out float a1, out float a2)
        {
            float w0 = 2.0f * MathF.PI * freqHz / sampleRate;
            float cosW0 = MathF.Cos(w0);
            float alpha = MathF.Sin(w0) / (2.0f * q);

            float a0 = 1.0f + alpha;
            b0 = ((1.0f - cosW0) / 2.0f) / a0;
            b1 = (1.0f - cosW0) / a0;
            b2 = ((1.0f - cosW0) / 2.0f) / a0;
            a1 = (-2.0f * cosW0) / a0;
            a2 = (1.0f - alpha) / a0;
        }
    }
}
