// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Splines;
using Xunit;

namespace LibreHaptics.Tests
{
    public class HVBAPAndDSPTests
    {
        [Fact]
        public void HVBAP_CalculatesProportionalGain_WithinSpreadRadius()
        {
            var actuators = new List<ActuatorDefinition>
            {
                new(0, "x40", "A0", new Vector3(0.0f, 0.0f, 1.0f)), // At the impact point
                new(1, "x40", "A1", new Vector3(0.05f, 0.0f, 1.0f)), // 0.05m from impact
                new(2, "x40", "A2", new Vector3(0.20f, 0.0f, 1.0f))  // Outside spread radius (0.20m > 0.10m)
            };

            var eventPos = new Vector3(0.0f, 0.0f, 1.0f);
            float spreadRadius = 0.10f;
            var gains = new float[actuators.Count];

            HVBAPCalculator.CalculateGains(eventPos, spreadRadius, actuators, gains, alpha: 1.0f);

            // Actuator at the impact center has maximum gain = 1.0
            Assert.Equal(1.0f, gains[0], 2);
            // Actuator at half radius (0.05m / 0.10m) has gain ~0.5
            Assert.Equal(0.5f, gains[1], 2);
            // Actuator outside spread radius has gain = 0.0
            Assert.Equal(0.0f, gains[2], 2);
        }

        [Fact]
        public void HVBAP_HeatmapColor_ReturnsCorrectGradientTiers()
        {
            var cZero = HVBAPCalculator.GetHeatmapColor(0.0f);
            var cCyan = HVBAPCalculator.GetHeatmapColor(0.20f);
            var cYellow = HVBAPCalculator.GetHeatmapColor(0.50f);
            var cRed = HVBAPCalculator.GetHeatmapColor(0.90f);

            // 0%: Idle, alpha 0.3
            Assert.Equal(0.30f, cZero.W, 2);
            // 20%: Blue / Cyan (high B, low R)
            Assert.True(cCyan.Z > 0.8f && cCyan.X < 0.2f);
            // 50%: Yellow / Amber (high R and G)
            Assert.True(cYellow.X > 0.3f && cYellow.Y > 0.5f);
            // 90%: Red / Peak (max R = 1.0)
            Assert.Equal(1.0f, cRed.X, 2);
        }

        [Fact]
        public void EnvelopeADSR_EvaluatesPhasesCorrectly()
        {
            // Attack = 10ms, Decay = 40ms, Sustain = 0.5, Release = 50ms
            float att = 10f;
            float dec = 40f;
            float sus = 0.5f;
            float rel = 50f;

            // Attack phase (t = 10ms): peak 1.0
            float gPeak = EnvelopeCalculator.CalculateAdsrGain(10f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.Equal(1.0f, gPeak, 2);

            // Decay phase (t = 50ms = 10 + 40): sustain level 0.5
            float gSus = EnvelopeCalculator.CalculateAdsrGain(50f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.Equal(0.5f, gSus, 2);

            // Release phase (t = 100ms = 10 + 40 + 50): fades out to 0.0
            float gEnd = EnvelopeCalculator.CalculateAdsrGain(100f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.Equal(0.0f, gEnd, 2);

            // Past end (t = 120ms): 0.0
            float gPast = EnvelopeCalculator.CalculateAdsrGain(120f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.Equal(0.0f, gPast, 2);
        }

        [Fact]
        public void CatmullRomSpline_InterpolatesSmoothlyBetweenWaypoints()
        {
            var p0 = new Vector3(-1f, 0f, 1f);
            var p1 = new Vector3(0f, 0.5f, 1f);
            var p2 = new Vector3(1f, 0f, 1f);
            var p3 = new Vector3(2f, 0f, 1f);

            var mid = CatmullRomSpline.Interpolate(p0, p1, p2, p3, 0.5f);

            // Verify midpoint lies smoothly between p1 and p2
            Assert.True(mid.X > 0.0f && mid.X < 1.0f);
            Assert.True(mid.Y > 0.0f);
        }

        [Fact]
        public void HVBAPCalculator_FastPathAlpha1AndAlpha2_MatchExactFalloffFormula()
        {
            var actuators = new List<ActuatorDefinition>
            {
                new(0, "test", "center", new Vector3(0.0f, 0.0f, 1.0f)),
                new(1, "test", "half",   new Vector3(0.5f, 0.0f, 1.0f)),
                new(2, "test", "edge",   new Vector3(1.0f, 0.0f, 1.0f)),
                new(3, "test", "out",    new Vector3(1.5f, 0.0f, 1.0f))
            };
            var origin = new Vector3(0.0f, 0.0f, 1.0f);
            var gains1 = new float[4];
            var gains2 = new float[4];
            var gainsCustom = new float[4];

            HVBAPCalculator.CalculateGains(origin, spreadRadius: 1.0f, actuators, gains1, alpha: 1.0f);
            HVBAPCalculator.CalculateGains(origin, spreadRadius: 1.0f, actuators, gains2, alpha: 2.0f);
            HVBAPCalculator.CalculateGains(origin, spreadRadius: 1.0f, actuators, gainsCustom, alpha: 1.5f);

            // alpha = 1.0: 1 - (d/R)
            Assert.Equal(1.0f, gains1[0], 4);
            Assert.Equal(0.5f, gains1[1], 4);
            Assert.Equal(0.0f, gains1[2], 4);
            Assert.Equal(0.0f, gains1[3], 4);

            // alpha = 2.0: 1 - (d/R)^2 = 1 - 0.25 = 0.75 at half radius
            Assert.Equal(1.0f, gains2[0], 4);
            Assert.Equal(0.75f, gains2[1], 4);
            Assert.Equal(0.0f, gains2[2], 4);
            Assert.Equal(0.0f, gains2[3], 4);

            // alpha = 1.5: 1 - 0.5^1.5
            Assert.Equal(1.0f - MathF.Pow(0.5f, 1.5f), gainsCustom[1], 4);

            // ConstantPower with alpha = 2.0 preserves L2 norm == 1.0
            var cpGains = new float[4];
            HVBAPCalculator.CalculateGainsConstantPower(origin, spreadRadius: 1.0f, actuators, cpGains, alpha: 2.0f);
            float sumSq = cpGains.Sum(g => g * g);
            Assert.Equal(1.0f, sumSq, 4);
        }

        [Fact]
        public void EnvelopeCalculator_ExponentialDecay_HasExactEndpointsAndFastDecay()
        {
            Assert.Equal(0.0f, EnvelopeCalculator.CalculateSegmentCurve(0.0f, 100.0f, EnvelopeCurveType.ExponentialDecay), 5);
            Assert.Equal(1.0f, EnvelopeCalculator.CalculateSegmentCurve(100.0f, 100.0f, EnvelopeCurveType.ExponentialDecay), 5);

            float midDecay = EnvelopeCalculator.CalculateAdsrGain(
                timeMs: 50.0f,
                attackMs: 0.0f,
                decayMs: 100.0f,
                sustainLevel: 0.0f,
                releaseMs: 0.0f,
                curve: EnvelopeCurveType.ExponentialDecay);
            Assert.InRange(midDecay, 0.17f, 0.20f);
        }

        [Fact]
        public void BallisticTrajectorySolver_And_WaveTextureModulator_SmokeTests()
        {
            var pen = LH_EventPacket.CreatePenetration(
                new Vector3(0f, 0f, 1.0f),
                new Vector3(0f, 0f, -1.0f),
                penetrationDepth: 0.9f,
                exitEnergy: 0.7f);
            Assert.True(LibreHaptics.Loom.Ballistics.BallisticTrajectorySolver.IsValidBallisticTrajectoryPacket(in pen));

            var result = LibreHaptics.Loom.Ballistics.BallisticTrajectorySolver.SynthesizeTrajectory(in pen);
            Assert.True(result.Entry.Packet.energy > 0f);
            Assert.True(result.Secondary.StartDelayMs > 0.0);
            Assert.True(result.Secondary.Packet.entry_pos_z < 0f);

            float sineMod = LibreHaptics.Loom.Waveforms.WaveTextureModulator.EvaluateMultiplier(
                LH_WaveShape.Sine, 180f, 0f, 60f, 150f, 5f, 40f, 42u);
            Assert.Equal(1.0f, sineMod, 5);

            float squareMod = LibreHaptics.Loom.Waveforms.WaveTextureModulator.EvaluateMultiplier(
                LH_WaveShape.Square, 180f, 0f, 60f, 150f, 5f, 40f, 42u);
            Assert.InRange(squareMod, 0.0f, 1.0f);
        }
    }
}
