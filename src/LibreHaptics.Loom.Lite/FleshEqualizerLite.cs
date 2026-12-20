// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Loom.Lite;

/// <summary>
/// Korekcja biomechaniczna wrażliwości skóry (Flesh EQ) dla poszczególnych stref anatomicznych.
/// Wersja Lite wykorzystuje szybkie mnożniki strefowe bez kosztownych kaskad IIR na urządzeniach mobilnych.
/// </summary>
public static class FleshEqualizerLite
{
    public static float GetZoneMultiplier(ActuatorDefinition actuator)
    {
        return actuator.Zone switch
        {
            LH_ZoneHint.Head => 0.50f,
            LH_ZoneHint.HandLeft or LH_ZoneHint.HandRight => 0.60f,
            LH_ZoneHint.ArmLeft or LH_ZoneHint.ArmRight => 0.75f,
            LH_ZoneHint.Feet => 1.30f,
            LH_ZoneHint.Torso => GetTorsoZoneMultiplier(actuator),
            _ => 1.0f
        };
    }

    private static float GetTorsoZoneMultiplier(ActuatorDefinition actuator)
    {
        if (!actuator.IsFront)
            return 1.10f; // plecy nieco mniej wrażliwe

        if (actuator.PositionTcs.Y < -0.15f)
            return 0.90f; // brzuch bardziej wrażliwy

        return 1.0f; // klatka piersiowa (wartość referencyjna)
    }

    /// <summary>
    /// Skaluje wzmocnienia aktuatorów zgodnie z krzywą wrażliwości strefy.
    /// Gdy <paramref name="clampToUnit"/> = <c>false</c>, zachowuje zapas powyżej 1.0 przed miękkim limiterem <c>tanh</c>.
    /// </summary>
    public static void ApplyFleshEq(
        IReadOnlyList<ActuatorDefinition> topology,
        Span<float> actuatorGains,
        bool clampToUnit = true)
    {
        int count = Math.Min(topology.Count, actuatorGains.Length);
        for (int i = 0; i < count; i++)
        {
            float scaled = actuatorGains[i] * GetZoneMultiplier(topology[i]);
            actuatorGains[i] = clampToUnit
                ? Math.Clamp(scaled, 0f, 1f)
                : MathF.Max(0f, scaled);
        }
    }
}
