// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;

namespace LibreHaptics.Creator.Audio.Waveform
{
    /// <summary>
    /// Represents a minimum and maximum sample pair within a time interval.
    /// </summary>
    public readonly struct PeakSample
    {
        public float Min { get; }
        public float Max { get; }

        public PeakSample(float min, float max)
        {
            Min = min;
            Max = max;
        }
    }

    /// <summary>
    /// Multi-level waveform peak buffer (Peak Waveform Mipmaps).
    /// Enables instant waveform rendering (under 0.2 ms)
    /// at any timeline zoom level (LOD 0 = 1:1, LOD 1 = 1:64, LOD 2 = 1:512, LOD 3 = 1:4096).
    /// </summary>
    public sealed class WaveformMipmaps
    {
        public PeakSample[] Lod0 { get; } // 1:1
        public PeakSample[] Lod1 { get; } // 1:64
        public PeakSample[] Lod2 { get; } // 1:512
        public PeakSample[] Lod3 { get; } // 1:4096

        public WaveformMipmaps(float[] samples)
        {
            ArgumentNullException.ThrowIfNull(samples);

            // LOD 0: 1:1
            Lod0 = new PeakSample[samples.Length];
            for (int i = 0; i < samples.Length; i++)
            {
                float s = samples[i];
                Lod0[i] = new PeakSample(s, s);
            }

            // LOD 1: 1:64
            Lod1 = BuildDownsampledLevel(samples, 64);

            // LOD 2: 1:512
            Lod2 = BuildDownsampledLevel(samples, 512);

            // LOD 3: 1:4096
            Lod3 = BuildDownsampledLevel(samples, 4096);
        }

        private static PeakSample[] BuildDownsampledLevel(float[] samples, int blockSize)
        {
            int blockCount = (samples.Length + blockSize - 1) / blockSize;
            var peaks = new PeakSample[blockCount];

            for (int b = 0; b < blockCount; b++)
            {
                int start = b * blockSize;
                int end = Math.Min(start + blockSize, samples.Length);

                float min = float.MaxValue;
                float max = float.MinValue;

                for (int i = start; i < end; i++)
                {
                    float s = samples[i];
                    if (s < min) min = s;
                    if (s > max) max = s;
                }

                if (min > max) { min = 0; max = 0; }
                peaks[b] = new PeakSample(min, max);
            }

            return peaks;
        }

        /// <summary>
        /// Selects the optimal level of detail (LOD) for the given samples-per-pixel scale.
        /// </summary>
        public (PeakSample[] peaks, int stepSize) GetOptimalLod(float samplesPerPixel)
        {
            if (samplesPerPixel >= 2048.0f)
                return (Lod3, 4096);
            if (samplesPerPixel >= 256.0f)
                return (Lod2, 512);
            if (samplesPerPixel >= 32.0f)
                return (Lod1, 64);

            return (Lod0, 1);
        }
    }
}
