// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;

namespace LibreHaptics.Loom.HVBAP
{
    /// <summary>
    /// H-VBAP (Haptic Vector Base Amplitude Panning) spatial panning engine.
    /// Computes actuator array gains and energy heatmap color gradients.
    /// </summary>
    public static class HVBAPCalculator
    {
        /// <summary>
        /// Computes actuator gains within the given spread radius.
        /// H-VBAP formula: Gi = max(0.0, 1.0 - (Di / R_spread)^alpha)
        /// </summary>
        public static void CalculateGains(
            Vector3 eventPos,
            float spreadRadius,
            IReadOnlyList<ActuatorDefinition> actuators,
            float[] outputGains,
            float alpha = 1.0f,
            bool normalizeEnergy = false)
        {
            ArgumentNullException.ThrowIfNull(actuators);
            ArgumentNullException.ThrowIfNull(outputGains);

            int count = Math.Min(actuators.Count, outputGains.Length);
            if (count == 0) return;

            // Clear the rest of the buffer so stale gains from the previous call do not remain
            Array.Clear(outputGains, count, outputGains.Length - count);

            if (spreadRadius <= 0.001f || float.IsNaN(spreadRadius) || float.IsInfinity(spreadRadius))
                spreadRadius = 0.05f;

            float spreadSq = spreadRadius * spreadRadius;
            float rSpreadInv = 1.0f / spreadRadius;
            float rSpreadInvSq = rSpreadInv * rSpreadInv;
            bool isLinearAlpha = alpha == 1.0f;
            bool isQuadraticAlpha = alpha == 2.0f;
            float sumSquaredGains = 0.0f;
            for (int i = 0; i < count; i++)
            {
                var act = actuators[i];
                float distSq = Vector3.DistanceSquared(eventPos, act.PositionTcs);

                if (distSq >= spreadSq)
                {
                    outputGains[i] = 0.0f;
                    continue;
                }

                float falloff;
                if (isQuadraticAlpha)
                {
                    falloff = distSq * rSpreadInvSq;
                }
                else
                {
                    float normalizedDist = MathF.Sqrt(distSq) * rSpreadInv;
                    falloff = isLinearAlpha ? normalizedDist : MathF.Pow(normalizedDist, alpha);
                }

                float gain = MathF.Max(0.0f, 1.0f - falloff);
                outputGains[i] = gain;
                sumSquaredGains += gain * gain;
            }

            // Optional constant-power energy normalization
            if (normalizeEnergy && sumSquaredGains > 1e-6f)
            {
                float normFactor = 1.0f / MathF.Sqrt(sumSquaredGains);
                for (int i = 0; i < count; i++)
                {
                    outputGains[i] = Math.Clamp(outputGains[i] * normFactor, 0.0f, 1.0f);
                }
            }
        }

        /// <summary>
        /// Computes H-VBAP gains using constant-power normalization
        /// without clamping peaks above 1.0. Used by the Viewport.
        /// </summary>
        public static void CalculateGainsConstantPower(
            Vector3 eventPos,
            float spreadRadius,
            IReadOnlyList<ActuatorDefinition> actuators,
            float[] outputGains,
            float alpha = 1.0f)
        {
            ArgumentNullException.ThrowIfNull(actuators);
            ArgumentNullException.ThrowIfNull(outputGains);

            int count = Math.Min(actuators.Count, outputGains.Length);
            if (count == 0) return;
            Array.Clear(outputGains, count, outputGains.Length - count);

            if (spreadRadius <= 0.001f || float.IsNaN(spreadRadius) || float.IsInfinity(spreadRadius))
                spreadRadius = 0.05f;

            float spreadSq = spreadRadius * spreadRadius;
            float rSpreadInv = 1.0f / spreadRadius;
            float rSpreadInvSq = rSpreadInv * rSpreadInv;
            bool isLinearAlpha = alpha == 1.0f;
            bool isQuadraticAlpha = alpha == 2.0f;
            float sumSquared = 0f;

            for (int i = 0; i < count; i++)
            {
                float distSq = Vector3.DistanceSquared(eventPos, actuators[i].PositionTcs);
                if (distSq >= spreadSq) { outputGains[i] = 0f; continue; }

                float falloff;
                if (isQuadraticAlpha)
                {
                    falloff = distSq * rSpreadInvSq;
                }
                else
                {
                    float normalizedDist = MathF.Sqrt(distSq) * rSpreadInv;
                    falloff = isLinearAlpha ? normalizedDist : MathF.Pow(normalizedDist, alpha);
                }

                float g = MathF.Max(0f, 1f - falloff);
                outputGains[i] = g;
                sumSquared += g * g;
            }

            if (sumSquared > 1e-6f)
            {
                float n = 1f / MathF.Sqrt(sumSquared);
                for (int i = 0; i < count; i++)
                {
                    // Preserve constant-power scaling without clamping above 1.0
                    outputGains[i] = outputGains[i] * n;
                }
            }
        }

        /// <summary>
        /// Maps a normalized gain (0.0 .. 1.0) to a 3D Viewport heatmap RGBA color.
        /// 0% (Idle): Semi-transparent gray (#334455, alpha 0.3)
        /// 1 - 35%: Light blue / cyan (#00E5FF)
        /// 36 - 70%: Amber / yellow (#FFD600)
        /// 71 - 100%: Bright red / flash (#FF1744)
        /// </summary>
        public static Vector4 GetHeatmapColor(float gain)
        {
            if (gain <= 0.001f)
            {
                // #334455, alpha 0.3
                return new Vector4(0.20f, 0.27f, 0.33f, 0.30f);
            }

            if (gain < 0.35f)
            {
                // Gradient from dark cyan to #00E5FF (R: 0.0, G: 0.90, B: 1.0, A: 0.8)
                float t = gain / 0.35f;
                return new Vector4(0.0f, Math.Clamp(0.5f + t * 0.40f, 0f, 1f), 1.0f, 0.5f + t * 0.35f);
            }

            if (gain < 0.70f)
            {
                // Gradient from cyan to yellow/amber (#FFD600)
                float t = (gain - 0.35f) / 0.35f;
                return new Vector4(t, Math.Clamp(0.90f - t * 0.06f, 0f, 1f), 1.0f - t, 0.85f + t * 0.10f);
            }

            // Gradient from yellow (#FFD600) to bright red (#FF1744)
            float tRed = Math.Clamp((gain - 0.70f) / 0.30f, 0.0f, 1.0f);
            return new Vector4(1.0f, Math.Clamp(0.84f - tRed * 0.75f, 0f, 1f), Math.Clamp(tRed * 0.27f, 0f, 1f), 0.95f + tRed * 0.05f);
        }
    }
}
