// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;

namespace LibreHaptics.Loom.HVBAP
{
    /// <summary>
    /// Silnik wektorowego panoramowania przestrzennego H-VBAP (Haptic Vector Base Amplitude Panning).
    /// Wylicza zyski wzmocnienia dla dyskretnych siatek aktuatorów oraz gradienty heatmapy energetycznej.
    /// </summary>
    public static class HVBAPCalculator
    {
        /// <summary>
        /// Wylicza zyski dla aktuatorów w zadanym promieniu rozproszenia.
        /// Formuła H-VBAP: Gi = max(0.0, 1.0 - (Di / R_spread)^alpha)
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

            // Wyzerowanie reszty bufora, aby nie pozostawały stare zyski z poprzedniego wywołania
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

            // Opcjonalna normalizacja zachowania energii (Constant Power Panning)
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
        /// Oblicza zyski H-VBAP z dodatkowym zastosowaniem zasady constant-power
        /// dla dużych odległości (bez przycinania szczytu). Używane w Viewporcie.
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
                    // Zachowujemy właściwości constant-power, nie przycinając powyżej 1.0
                    outputGains[i] = outputGains[i] * n;
                }
            }
        }

        /// <summary>
        /// Rzutuje znormalizowany zysk (0.0 .. 1.0) na kolor RGBA heatmapy w Viewporcie 3D.
        /// 0% (Spoczynek): Półprzezroczysty szary (#334455, alpha 0.3)
        /// 1 - 35%: Błękit / Cyjan (#00E5FF)
        /// 36 - 70%: Bursztynowy / Żółty (#FFD600)
        /// 71 - 100%: Czysta czerwień / Błysk (#FF1744)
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
                // Przejście z ciemnego cyjanu do #00E5FF (R: 0.0, G: 0.90, B: 1.0, A: 0.8)
                float t = gain / 0.35f;
                return new Vector4(0.0f, Math.Clamp(0.5f + t * 0.40f, 0f, 1f), 1.0f, 0.5f + t * 0.35f);
            }

            if (gain < 0.70f)
            {
                // Przejście z cyjanu do żółci/bursztynu (#FFD600)
                float t = (gain - 0.35f) / 0.35f;
                return new Vector4(t, Math.Clamp(0.90f - t * 0.06f, 0f, 1f), 1.0f - t, 0.85f + t * 0.10f);
            }

            // Przejście z żółci (#FFD600) do jaskrawej czerwieni (#FF1744)
            float tRed = Math.Clamp((gain - 0.70f) / 0.30f, 0.0f, 1.0f);
            return new Vector4(1.0f, Math.Clamp(0.84f - tRed * 0.75f, 0f, 1f), Math.Clamp(tRed * 0.27f, 0f, 1f), 0.95f + tRed * 0.05f);
        }
    }
}
