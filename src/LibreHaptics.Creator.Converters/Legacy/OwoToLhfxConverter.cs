// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Globalization;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Core.LHFX.Models;

namespace LibreHaptics.Creator.Converters.Legacy
{
    /// <summary>
    /// Converter from OWO Skin (.owo text format) to the multimodal LHFX v1.0-RC1 standard.
    /// Maps muscle zones (parity rule) to TCS coordinates and EMS layers.
    /// Each muscle in a segment gets its own EMS sub-layer (scaled by activation percentage),
    /// and the asset spatial position is the weighted centroid of all active muscles.
    /// EMS parameters apply a software charge cap inspired by IEC 60601-2-10
    /// (Q &lt;= 25 uC reference limit at 100 mA); software limits do not certify or replace hardware electrical safety.
    /// </summary>
    public static class OwoToLhfxConverter
    {
        /// <summary>
        /// Software-capped maximum EMS pulse width at 100 mA
        /// (240 us * 100 mA * 1e-3 = 24.0 uC &lt; 25.0 uC reference limit inspired by IEC 60601-2-10;
        /// software limits do not certify or replace hardware electrical safety).
        /// </summary>
        public const int SafePulseWidthUs = 240;
        public static LhfxAsset Convert(string owoContent, string effectId)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(owoContent);

            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata
                {
                    Id = string.IsNullOrWhiteSpace(effectId) ? "converted_owo_effect" : effectId.ToLowerInvariant().Replace(' ', '_'),
                    Name = effectId ?? "Converted OWO Effect",
                    Author = "LH OWO Converter",
                    Priority = 9,
                    TargetBus = "CRITICAL_IMPACT",
                    Tags = new List<string> { "legacy", "owo", "ems" }
                },
                Spatial = new LhfxSpatial
                {
                    Mode = "tcs_point",
                    DefaultPosition = new LhfxPosition(0f, 0.4f, 1f),
                    SpreadRadius = 0.12f,
                    AttenuationCurve = "gaussian"
                }
            };

            try
            {
                // OWO format: id~Name~segments~preset~category
                string[] parts = owoContent.Split('~');
                if (parts.Length >= 2)
                {
                    string namePart = parts[1].Trim();
                    if (!string.IsNullOrWhiteSpace(namePart))
                    {
                        if (string.IsNullOrWhiteSpace(effectId))
                        {
                            asset.Metadata.Name = namePart;
                            asset.Metadata.Id = namePart.ToLowerInvariant().Replace(' ', '_');
                        }
                    }
                }

                // Parse segmentsPart only when format has at least 3 fields; otherwise throw -> fallback
                if (parts.Length < 3)
                    throw new FormatException("OWO format requires at least 3 '~'-delimited fields (id~Name~segments).");
                string segmentsPart = parts[2];
                ParseOwoSegments(segmentsPart, asset);
            }
            catch (Exception)
            {
                // Defensive fallback
                AddDefaultEmsLayer(asset, "owo_fallback_ems", 1.0f, 100f, SafePulseWidthUs, "pectoral");
            }

            if (asset.Layers.Count == 0)
            {
                AddDefaultEmsLayer(asset, "owo_default_ems", 1.0f, 100f, SafePulseWidthUs, "pectoral");
            }

            return asset;
        }

        private static void ParseOwoSegments(string segmentsText, LhfxAsset asset)
        {
            // Segments can be separated by vertical bars | (multiple time segments).
            // Single segment: "waveParams|muscles", e.g. "100,2,80,0,100,0|1%100,3%75".
            // Multiple segments: "wave1|muscles1|wave2|muscles2|..." (wave+muscles pairs).
            string[] subParts = segmentsText.Split('|');

            float intensity = 1.0f;
            float decayMs = 200.0f;
            float freqHz = 90.0f;
            int pulseWidthUs = SafePulseWidthUs;

            var activeMuscles = new List<(int Index, float Percent)>();

            // Parse (waveParams, muscles) pairs; tolerate segments without muscles.
            for (int seg = 0; seg < subParts.Length; seg += 2)
            {
                string waveParams = subParts[seg];
                string musclesParams = seg + 1 < subParts.Length ? subParts[seg + 1] : string.Empty;

                string[] waveTokens = waveParams.Split(',');
                if (seg == 0)
                {
                    if (waveTokens.Length >= 1 && float.TryParse(waveTokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float n1))
                    {
                        intensity = Math.Clamp(n1 / 100.0f, 0.0f, 1.0f);
                    }

                    if (waveTokens.Length >= 2 && int.TryParse(waveTokens[1], out int n2))
                    {
                        // Map OWO frequency preset index
                        freqHz = n2 switch
                        {
                            0 => 50.0f,
                            1 => 70.0f,
                            2 => 85.0f,
                            3 => 100.0f,
                            _ => 90.0f
                        };
                    }

                    if (waveTokens.Length >= 3 && float.TryParse(waveTokens[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float n3))
                    {
                        decayMs = Math.Clamp(n3 * 10.0f, 20.0f, 2000.0f);
                    }
                }

                // Parse muscles: e.g. 1%100,3%75 - ALL pairs, not just the first one.
                if (!string.IsNullOrWhiteSpace(musclesParams))
                {
                    string[] muscleTokens = musclesParams.Split(',');
                    foreach (var mTok in muscleTokens)
                    {
                        string[] mParts = mTok.Split('%');
                        if (mParts.Length == 2 && int.TryParse(mParts[0], out int mIndex) && float.TryParse(mParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
                        {
                            if (mIndex >= 0 && mIndex <= 9 && pct > 0f)
                                activeMuscles.Add((mIndex, Math.Clamp(pct / 100.0f, 0.0f, 1.0f)));
                        }
                    }
                }
            }

            if (activeMuscles.Count > 0)
            {
                // Activation-weighted centroid as the asset spatial position.
                float cx = 0f, cy = 0f, cz = 0f, wsum = 0f;
                foreach (var (idx, pct) in activeMuscles)
                {
                    var (pos, _) = TcsCoordinateSystem.GetOwoMuscleCoordinates(idx);
                    cx += pos.X * pct;
                    cy += pos.Y * pct;
                    cz += pos.Z * pct;
                    wsum += pct;
                }
                asset.Spatial.DefaultPosition = new LhfxPosition(cx / wsum, cy / wsum, cz / wsum);

                // EMS sub-layer per muscle (scaled by activation percentage).
                foreach (var (idx, pct) in activeMuscles)
                {
                    string muscleHint = MuscleHintForIndex(idx);
                    string subId = $"ems_migrated_muscle_{idx}";
                    AddDefaultEmsLayer(asset, subId, Math.Clamp(intensity * pct, 0.0f, 1.0f), freqHz, pulseWidthUs, muscleHint, decayMs);
                }
            }
            else
            {
                AddDefaultEmsLayer(asset, "ems_migrated_layer", intensity, freqHz, pulseWidthUs, "pectoral", decayMs);
            }
        }

        private static string MuscleHintForIndex(int muscleIndex)
        {
            return muscleIndex switch
            {
                0 or 1 => "pectoral",
                2 or 3 => "abdominal",
                4 or 5 => "arms",
                6 or 7 => "dorsal",
                8 or 9 => "lumbar",
                _ => "pectoral"
            };
        }

        private static void AddDefaultEmsLayer(LhfxAsset asset, string id, float intensity, float freqHz, int pulseWidthUs, string muscleHint, float decayMs = 200f)
        {
            var layer = new LhfxLayer
            {
                Id = id,
                Modality = "ems",
                Enabled = true,
                TimeOffsetMs = 0.0f,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 1.0f,
                    DecayMs = decayMs,
                    SustainLevel = 0.0f,
                    ReleaseMs = 0.0f,
                    CurveType = "linear"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = intensity,
                    ["pulse_width_us"] = pulseWidthUs,
                    ["frequency_hz"] = freqHz,
                    ["muscle_group_hint"] = muscleHint
                }
            };
            asset.Layers.Add(layer);
        }
    }
}
