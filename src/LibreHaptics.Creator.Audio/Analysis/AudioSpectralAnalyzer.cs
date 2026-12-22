// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;

namespace LibreHaptics.Creator.Audio.Analysis
{
    /// <summary>
    /// Represents a detected audio transient with timestamp in ms and energy distribution across somatosensory bands.
    /// </summary>
    public sealed class DetectedTransient
    {
        public float TimeMs { get; }
        public float Strength { get; }
        public float SubBassEnergy { get; } // 10 - 60 Hz
        public float BodyEnergy { get; }    // 60 - 250 Hz
        public float SnapEnergy { get; }    // > 250 Hz

        public DetectedTransient(float timeMs, float strength, float subBass, float body, float snap)
        {
            TimeMs = timeMs;
            Strength = strength;
            SubBassEnergy = subBass;
            BodyEnergy = body;
            SnapEnergy = snap;
        }
    }

    /// <summary>
    /// Audio spectral analyzer implementing the Spectral Flux algorithm
    /// with splitting into somatosensory haptic bands.
    /// </summary>
    public sealed class AudioSpectralAnalyzer
    {
        public const int FftSize = 1024;
        public const int HopSize = 256;

        private readonly float[] _window = FastFft.GenerateHanningWindow(FftSize);

        /// <summary>
        /// Detects impacts and transients in a mono audio sample buffer using the Spectral Flux algorithm.
        /// </summary>
        public List<DetectedTransient> DetectTransients(
            ReadOnlySpan<float> audioSamples,
            int sampleRate,
            float sensitivityThreshold = 0.35f,
            float debounceMs = 40.0f)
        {
            var detected = new List<DetectedTransient>();
            int totalSamples = audioSamples.Length;
            if (totalSamples < FftSize || sampleRate <= 0) return detected;

            int halfFft = FftSize / 2;
            float[] previousSpectrum = new float[halfFft];
            float[] currentSpectrum = new float[halfFft];
            float[] windowed = new float[FftSize];

            float binWidthHz = (float)sampleRate / FftSize;
            int subBassMaxBin = Math.Min((int)(60.0f / binWidthHz), halfFft);
            int bodyMaxBin = Math.Min((int)(250.0f / binWidthHz), halfFft);

            float lastDetectionTimeMs = -debounceMs;
            int stepCount = (totalSamples - FftSize) / HopSize;

            for (int step = 0; step < stepCount; step++)
            {
                int sampleOffset = step * HopSize;
                float currentTimeMs = (sampleOffset / (float)sampleRate) * 1000.0f;

                // 1. Windowing
                for (int i = 0; i < FftSize; i++)
                {
                    windowed[i] = audioSamples[sampleOffset + i] * _window[i];
                }

                // 2. Spectral bin magnitudes
                FastFft.ComputeMagnitudes(windowed, currentSpectrum);

                // 3. Spectral Flux with half-wave rectification (H(x) = max(0, x))
                float spectralFlux = 0.0f;
                float subBassEnergy = 0.0f;
                float bodyEnergy = 0.0f;
                float snapEnergy = 0.0f;

                for (int k = 0; k < halfFft; k++)
                {
                    float diff = currentSpectrum[k] - previousSpectrum[k];
                    if (diff > 0.0f)
                    {
                        spectralFlux += diff;
                    }

                    float mag = currentSpectrum[k];
                    if (k <= subBassMaxBin) subBassEnergy += mag;
                    else if (k <= bodyMaxBin) bodyEnergy += mag;
                    else snapEnergy += mag;

                    previousSpectrum[k] = currentSpectrum[k];
                }

                // 4. Threshold detection with debounce time
                if (spectralFlux > sensitivityThreshold && (currentTimeMs - lastDetectionTimeMs) >= debounceMs)
                {
                    detected.Add(new DetectedTransient(
                        currentTimeMs,
                        spectralFlux,
                        subBassEnergy,
                        bodyEnergy,
                        snapEnergy));

                    lastDetectionTimeMs = currentTimeMs;
                }
            }

            return detected;
        }
    }
}
