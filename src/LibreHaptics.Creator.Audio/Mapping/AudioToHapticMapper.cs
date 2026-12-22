// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.Audio.Analysis;

namespace LibreHaptics.Creator.Audio.Mapping
{
    /// <summary>
    /// Automatic generator of multimodal LHFX layers from audio transient analysis.
    /// Splits acoustic energy into dedicated sensory bands (Sub-Bass VCM, Body Vibro, Snap EMS).
    /// </summary>
    public static class AudioToHapticMapper
    {
        public static List<LhfxLayer> MapTransientsToLayers(
            IReadOnlyList<DetectedTransient> transients,
            bool generateEmsSnap = true,
            bool generateSubBass = true)
        {
            ArgumentNullException.ThrowIfNull(transients);

            var layers = new List<LhfxLayer>();
            int index = 1;

            foreach (var t in transients)
            {
                float normalizedStrength = Math.Clamp(t.Strength, 0.2f, 1.5f);

                // 1. Primary kinetic transient (Body / Vibro 60-250 Hz)
                if (t.BodyEnergy >= t.SubBassEnergy * 0.5f || !generateSubBass)
                {
                    var kineticLayer = new LhfxLayer
                    {
                        Id = $"audio_transient_vibro_{index++}",
                        Modality = "vibro",
                        Enabled = true,
                        TimeOffsetMs = t.TimeMs,
                        Envelope = new LhfxEnvelope
                        {
                            AttackMs = 1.0f,
                            DecayMs = Math.Clamp(35.0f * normalizedStrength, 20.0f, 90.0f),
                            SustainLevel = 0.0f,
                            ReleaseMs = 0.0f,
                            CurveType = "exponential_decay"
                        },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = Math.Clamp(normalizedStrength, 0.3f, 1.0f),
                            ["sharpness"] = 0.85f,
                            ["base_freq_hz"] = 180.0f,
                            ["wave_shape"] = "sine",
                            ["active_braking"] = true
                        }
                    };
                    layers.Add(kineticLayer);
                }

                // 2. Low-frequency transient (Sub-Bass VCM 10-60 Hz)
                if (generateSubBass && t.SubBassEnergy > 0.05f)
                {
                    var subBassLayer = new LhfxLayer
                    {
                        Id = $"audio_subbass_{index++}",
                        Modality = "vibro",
                        Enabled = true,
                        TimeOffsetMs = t.TimeMs,
                        Envelope = new LhfxEnvelope
                        {
                            AttackMs = 4.0f,
                            DecayMs = Math.Clamp(75.0f * (t.SubBassEnergy * 2.0f), 40.0f, 180.0f),
                            SustainLevel = 0.0f,
                            ReleaseMs = 0.0f,
                            CurveType = "exponential_decay"
                        },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = Math.Clamp(t.SubBassEnergy * 1.5f, 0.4f, 1.0f),
                            ["sharpness"] = 0.40f,
                            ["base_freq_hz"] = 45.0f, // Deep visceral bass
                            ["wave_shape"] = "sine",
                            ["active_braking"] = true
                        }
                    };
                    layers.Add(subBassLayer);
                }

                // 3. Sharp cracks and high-frequency transients (>250 Hz) -> EMS nerve pulse (OWO)
                if (generateEmsSnap && t.SnapEnergy > 0.15f)
                {
                    var emsLayer = new LhfxLayer
                    {
                        Id = $"audio_snap_ems_{index++}",
                        Modality = "ems",
                        Enabled = true,
                        TimeOffsetMs = t.TimeMs,
                        Envelope = new LhfxEnvelope
                        {
                            AttackMs = 2.0f,
                            DecayMs = 40.0f,
                            SustainLevel = 0.0f,
                            ReleaseMs = 10.0f,
                            CurveType = "smoothstep"
                        },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = Math.Clamp(t.SnapEnergy * 1.2f, 0.3f, 1.0f),
                            ["pulse_width_us"] = 240, // Spec 05: 300 us at 100 mA -> 30 uC > 25 uC reference limit; 240 us -> 24 uC (software charge cap inspired by IEC 60601-2-10; software limits do not certify or replace hardware electrical safety)
                            ["base_freq_hz"] = 100.0f,
                            ["muscle_group_hint"] = "pectoral_l"
                        }
                    };
                    layers.Add(emsLayer);
                }
            }

            return layers;
        }
    }
}
