// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.Numerics;
using LibreHaptics.Creator.Audio.Analysis;
using LibreHaptics.Creator.Audio.Decoders;
using LibreHaptics.Creator.Audio.Dsp;
using LibreHaptics.Creator.Audio.Mapping;
using LibreHaptics.Creator.Audio.Waveform;
using LibreHaptics.Creator.Core.Safety;
using Xunit;

namespace LibreHaptics.Tests
{
    public sealed class AudioAndSafetyTests
    {
        private static byte[] CreateSyntheticWav(int sampleRate, float durationSec, float freqHz)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);

            int totalSamples = (int)(sampleRate * durationSec);
            short bitsPerSample = 16;
            short channels = 1;
            int subchunk2Size = totalSamples * channels * (bitsPerSample / 8);

            // RIFF header
            writer.Write("RIFF"u8.ToArray());
            writer.Write(36 + subchunk2Size);
            writer.Write("WAVE"u8.ToArray());

            // fmt chunk
            writer.Write("fmt "u8.ToArray());
            writer.Write(16); // subchunk1Size (16 for PCM)
            writer.Write((short)1); // audioFormat (1 = PCM)
            writer.Write(channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * channels * (bitsPerSample / 8)); // byteRate
            writer.Write((short)(channels * (bitsPerSample / 8))); // blockAlign
            writer.Write(bitsPerSample);

            // data chunk
            writer.Write("data"u8.ToArray());
            writer.Write(subchunk2Size);

            for (int i = 0; i < totalSamples; i++)
            {
                float t = (float)i / sampleRate;
                float sample = MathF.Sin(2.0f * MathF.PI * freqHz * t);
                short s16 = (short)(sample * 32000.0f);
                writer.Write(s16);
            }

            return ms.ToArray();
        }

        [Fact]
        public void WavAudioDecoder_DecodesPcm16WavCorrectly()
        {
            byte[] wavBytes = CreateSyntheticWav(44100, 0.5f, 440.0f);
            var decoded = WavAudioDecoder.Decode(wavBytes);

            Assert.NotNull(decoded);
            Assert.Equal(44100, decoded.SampleRate);
            Assert.Equal(1, decoded.Channels);
            Assert.InRange(decoded.DurationMs, 490.0f, 510.0f);
            Assert.True(decoded.Samples.Length > 20000);

            // Samples must be in [-1.0 .. 1.0]
            foreach (var s in decoded.Samples)
            {
                Assert.InRange(s, -1.0f, 1.0f);
            }
        }

        [Fact]
        public void WaveformMipmaps_Generates4LodLevelsCorrectly()
        {
            float[] samples = new float[10000];
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = MathF.Sin(i * 0.1f);
            }

            var mipmaps = new WaveformMipmaps(samples);

            Assert.Equal(10000, mipmaps.Lod0.Length);
            Assert.True(mipmaps.Lod1.Length < mipmaps.Lod0.Length);
            Assert.True(mipmaps.Lod2.Length < mipmaps.Lod1.Length);
            Assert.True(mipmaps.Lod3.Length < mipmaps.Lod2.Length);

            var (peaks, step) = mipmaps.GetOptimalLod(300.0f);
            Assert.Equal(512, step);
            Assert.Same(mipmaps.Lod2, peaks);
        }

        [Fact]
        public void FastFft_DetectsPureToneFrequencyPeak()
        {
            const int fftSize = 1024;
            const int sampleRate = 48000;
            const float targetFreq = 1875.0f; // 1875 Hz = bin 40 at 48000 / 1024 = 46.875 Hz/bin

            float[] samples = new float[fftSize];
            float[] window = FastFft.GenerateHanningWindow(fftSize);

            for (int i = 0; i < fftSize; i++)
            {
                float t = (float)i / sampleRate;
                samples[i] = MathF.Sin(2.0f * MathF.PI * targetFreq * t) * window[i];
            }

            float[] magnitudes = new float[fftSize / 2];
            FastFft.ComputeMagnitudes(samples, magnitudes);

            // Find the bin index with maximum magnitude
            int maxBin = 0;
            float maxVal = 0.0f;
            for (int k = 0; k < magnitudes.Length; k++)
            {
                if (magnitudes[k] > maxVal)
                {
                    maxVal = magnitudes[k];
                    maxBin = k;
                }
            }

            float detectedFreq = maxBin * ((float)sampleRate / fftSize);
            Assert.InRange(detectedFreq, targetFreq - 50.0f, targetFreq + 50.0f);
        }

        [Fact]
        public void AudioSpectralAnalyzer_DetectsSharpTransients()
        {
            const int sampleRate = 44100;
            float[] audio = new float[sampleRate]; // 1 second of silence with impulses

            // Insert 2 sharp gunshot / audio impulses at 200 ms and 600 ms
            int onsetSample1 = (int)(sampleRate * 0.20f);
            int onsetSample2 = (int)(sampleRate * 0.60f);

            for (int i = 0; i < 500; i++)
            {
                audio[onsetSample1 + i] = (i % 2 == 0 ? 0.9f : -0.9f);
                audio[onsetSample2 + i] = (i % 2 == 0 ? 0.95f : -0.95f);
            }

            var analyzer = new AudioSpectralAnalyzer();
            var detected = analyzer.DetectTransients(audio, sampleRate, sensitivityThreshold: 0.2f, debounceMs: 50.0f);

            Assert.True(detected.Count >= 2, "Expected at least 2 detected transients.");
            Assert.InRange(detected[0].TimeMs, 170.0f, 215.0f);
            Assert.InRange(detected[1].TimeMs, 570.0f, 615.0f);
        }

        [Fact]
        public void AudioToHapticMapper_GeneratesMultiModalLayersFromTransients()
        {
            var transients = new[]
            {
                new DetectedTransient(150.0f, strength: 1.2f, subBass: 0.1f, body: 0.8f, snap: 0.05f),
                new DetectedTransient(400.0f, strength: 1.5f, subBass: 0.6f, body: 0.3f, snap: 0.40f)
            };

            var layers = AudioToHapticMapper.MapTransientsToLayers(transients, generateEmsSnap: true, generateSubBass: true);

            Assert.NotEmpty(layers);
            Assert.Contains(layers, l => l.Modality == "vibro");
            Assert.Contains(layers, l => l.Modality == "ems");
        }

        [Fact]
        public void SubAudioExtractor_FiltersLowFrequenciesAndClampsTanh()
        {
            const int sampleRate = 48000;
            float[] samples = new float[sampleRate]; // 1 second of signal

            // Mix of 50 Hz (sub-bass) and 5000 Hz (high frequency)
            for (int i = 0; i < sampleRate; i++)
            {
                float t = (float)i / sampleRate;
                samples[i] = MathF.Sin(2.0f * MathF.PI * 50.0f * t) + MathF.Sin(2.0f * MathF.PI * 5000.0f * t) * 2.0f;
            }

            float[] subAudio = SubAudioExtractor.ExtractSubAudioPcm(samples, sampleRate, targetSampleRate: 2000, cutoffFreqHz: 250.0f);

            Assert.NotNull(subAudio);
            Assert.True(subAudio.Length > 0);
            Assert.InRange(subAudio.Length, 1900, 2100);

            // Verify tanh soft-clipping prevents exceeding 1.0
            foreach (var s in subAudio)
            {
                Assert.InRange(s, -1.0f, 1.0f);
            }
        }

        [Fact]
        public void StudioSafetyInterceptor_TrimsExcessiveEmsCharge()
        {
            var safety = new StudioSafetyInterceptor();

            // Request unsafe pulse: 85 mA, 400 us -> Q = 34 uC (> 25 uC)
            var (safeIntensity, safePw, wasTrimmed) = safety.ValidateEmsPulse(intensity: 0.85f, pulseWidthUs: 400, maxCurrentMa: 100.0f);

            Assert.True(wasTrimmed);
            Assert.Equal(400, safePw);

            // Computed charge after trimming must not exceed 25.0 uC
            float resultingCurrentMa = safeIntensity * 100.0f;
            float resultingCharge = resultingCurrentMa * safePw * 0.001f;
            Assert.InRange(resultingCharge, 0.0f, 25.05f);
        }

        [Fact]
        public void StudioSafetyInterceptor_WatchdogTriggersAfter3000Ms()
        {
            var safety = new StudioSafetyInterceptor();

            // Simulate 2900 ms of continuous excitation
            var (e1, timeout1) = safety.UpdateWatchdog(1.0f, 2900.0f);
            Assert.False(timeout1);
            Assert.Equal(1.0f, e1);

            // Exceed 3000 ms
            var (e2, timeout2) = safety.UpdateWatchdog(1.0f, 200.0f);
            Assert.True(timeout2);
            Assert.Equal(0.0f, e2);
        }
    }
}
