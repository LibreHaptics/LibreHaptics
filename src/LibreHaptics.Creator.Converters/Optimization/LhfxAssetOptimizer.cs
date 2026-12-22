// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Linq;
using LibreHaptics.Core.LHFX.Models;

namespace LibreHaptics.Creator.Converters.Optimization
{
    /// <summary>
    /// Optimizer and compiler for production .lhfx assets.
    /// Strips editor metadata, decimates redundant 3D curve keyframes (RDP),
    /// and performs strict v1.0-RC1 schema validation.
    /// </summary>
    public static class LhfxAssetOptimizer
    {
        /// <summary>
        /// Allowed parameter keys per modality (.lhfx export).
        /// Parameters that do not match the layer modality are filtered out during production
        /// compilation (the UI in .lhfxproj preserves all parameters; see decision ZAD2/3).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ModalityParameterWhitelist =
            new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["vibro"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { "intensity", "sharpness", "base_freq_hz", "freq_glide_hz", "wave_shape", "active_braking", "penetration_depth", "exit_dir_x", "exit_dir_y", "exit_dir_z", "motor_indices", "motor_intensities", "motor_frames", "transition_mode", "transition_ms", "pos_x", "pos_y", "pos_z", "spread_radius", "decay_ms", "duration_scale", "allow_ems" },
                ["ems"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { "intensity", "sharpness", "pulse_width_us", "frequency_hz", "base_freq_hz", "freq_glide_hz", "muscle_group_hint", "motor_indices", "motor_intensities", "motor_frames", "transition_mode", "transition_ms", "pos_x", "pos_y", "pos_z", "spread_radius", "decay_ms", "duration_scale", "allow_ems", "wave_shape" },
                ["thermal"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { "intensity", "temperature_bias", "heating_rate_c_s", "ramp_rate_c_per_s", "pos_x", "pos_y", "pos_z", "spread_radius", "decay_ms", "duration_scale" },
                ["pressure"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    { "intensity", "pressure_level", "hold_ms", "hold_duration_ms", "pos_x", "pos_y", "pos_z", "spread_radius", "decay_ms", "duration_scale" },
            };

        /// <summary>
        /// Normalizes zone_hint: "Auto"/empty/null -> null (omitted in JSON via WhenWritingNull).
        /// </summary>
        public static string? NormalizeZoneHint(string? zoneHint)
        {
            if (string.IsNullOrWhiteSpace(zoneHint)) return null;
            string v = zoneHint.Trim();
            if (v.Equals("Auto", StringComparison.OrdinalIgnoreCase) ||
                v.Equals("Auto (TCS)", StringComparison.OrdinalIgnoreCase)) return null;
            return v;
        }

        /// <summary>
        /// Normalizes device_filter: null/empty/"All" -> null (omitted in JSON).
        /// </summary>
        public static List<string>? NormalizeDeviceFilter(List<string>? deviceFilter)
        {
            if (deviceFilter == null || deviceFilter.Count == 0) return null;
            var cleaned = deviceFilter
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (cleaned.Count == 0) return null;
            if (cleaned.Any(d => d.Equals("All", StringComparison.OrdinalIgnoreCase))) return null;
            return cleaned;
        }
        public static LhfxAsset OptimizeAndValidate(
            LhfxAsset sourceAsset,
            bool stripDisabledLayers = true,
            bool stripMutedLayers = true,
            float splineToleranceEpsilon = SplineDecimator3D.DefaultToleranceEpsilonMeters,
            bool allowMuteOverride = false)
        {
            ArgumentNullException.ThrowIfNull(sourceAsset);

            // 1. Validate v1.1 schema
            ValidateSchema(sourceAsset);

            // 2. Clone object for safe modification
            var optimized = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata
                {
                    Id = sourceAsset.Metadata.Id.Trim().ToLowerInvariant().Replace(' ', '_'),
                    Name = sourceAsset.Metadata.Name?.Trim() ?? "Haptic Effect",
                    Author = sourceAsset.Metadata.Author?.Trim() ?? "LH Studio",
                    Version = string.IsNullOrWhiteSpace(sourceAsset.Metadata.Version) ? "1.0.0" : sourceAsset.Metadata.Version.Trim(),
                    Priority = Math.Clamp(sourceAsset.Metadata.Priority, 0, 10),
                    TargetBus = sourceAsset.Metadata.TargetBus?.Trim() ?? "CRITICAL_IMPACT",
                    Tags = sourceAsset.Metadata.Tags != null && sourceAsset.Metadata.Tags.Count > 0
                        ? new List<string>(sourceAsset.Metadata.Tags.Distinct())
                        : null
                },
                Spatial = new LhfxSpatial
                {
                    Mode = sourceAsset.Spatial.Mode ?? "tcs_point",
                    DefaultPosition = sourceAsset.Spatial.DefaultPosition != null
                        ? new LhfxPosition(sourceAsset.Spatial.DefaultPosition.X, sourceAsset.Spatial.DefaultPosition.Y, sourceAsset.Spatial.DefaultPosition.Z)
                        : null,
                    SpreadRadius = Math.Clamp(sourceAsset.Spatial.SpreadRadius, 0.01f, 2.50f),
                    AttenuationCurve = sourceAsset.Spatial.AttenuationCurve ?? "gaussian"
                },
                TelemetryBindings = sourceAsset.TelemetryBindings != null && sourceAsset.TelemetryBindings.Count > 0
                    ? new Dictionary<string, string>(sourceAsset.TelemetryBindings)
                    : null
            };

            // 3. Decimate redundant keyframes (3D Ramer-Douglas-Peucker)
            if (sourceAsset.Spatial.Keyframes != null && sourceAsset.Spatial.Keyframes.Count > 0)
            {
                var decimatedKeyframes = SplineDecimator3D.DecimateKeyframes(sourceAsset.Spatial.Keyframes, splineToleranceEpsilon);
                optimized.Spatial.Keyframes = decimatedKeyframes;
            }

            // 4. Filter and compact layers
            var layersToProcess = stripDisabledLayers
                ? sourceAsset.Layers.Where(l => l.Enabled)
                : sourceAsset.Layers;
            if (stripMutedLayers)
            {
                layersToProcess = layersToProcess.Where(l => !l.IsMuted);
            }

            foreach (var srcLayer in layersToProcess)
            {
                optimized.Layers.Add(BuildCleanedLayer(srcLayer, forceDisabled: false));
            }

            // Intentional Mute Override: retain a single layer with enabled=false so LhfxSerializer passes validation,
            // and LoomLiteEngine mutes the effect without falling back to the procedural package.
            if (allowMuteOverride && optimized.Layers.Count == 0 && sourceAsset.Layers.Count > 0)
            {
                optimized.Layers.Add(BuildCleanedLayer(sourceAsset.Layers[0], forceDisabled: true));
            }

            return optimized;
        }

        private static LhfxLayer BuildCleanedLayer(LhfxLayer srcLayer, bool forceDisabled)
        {
            string modality = srcLayer.Modality.Trim().ToLowerInvariant();
            var cleanParameters = FilterParametersForModality(modality, srcLayer.Parameters);

            return new LhfxLayer
            {
                Id = srcLayer.Id.Trim(),
                Modality = modality,
                Enabled = forceDisabled ? false : srcLayer.Enabled,
                TimeOffsetMs = Math.Max(0.0f, srcLayer.TimeOffsetMs),
                ZoneHint = NormalizeZoneHint(srcLayer.ZoneHint),
                DeviceFilter = NormalizeDeviceFilter(srcLayer.DeviceFilter),
                Envelope = new LhfxEnvelope
                {
                    AttackMs = Math.Max(0.0f, srcLayer.Envelope.AttackMs),
                    DecayMs = Math.Max(0.0f, srcLayer.Envelope.DecayMs),
                    SustainLevel = Math.Clamp(srcLayer.Envelope.SustainLevel, 0.0f, 1.0f),
                    ReleaseMs = Math.Max(0.0f, srcLayer.Envelope.ReleaseMs),
                    CurveType = srcLayer.Envelope.CurveType ?? "exponential_decay"
                },
                Parameters = cleanParameters
            };
        }

        /// <summary>
        /// Creates a canonical <c>.lhfx</c> asset that mutes the procedural effect with the given <paramref name="effectId"/>
        /// in the <c>LoomLiteEngine</c> hierarchy (all layers disabled <c>enabled: false</c>, 0 active voices).
        /// </summary>
        public static LhfxAsset CreateMuteOverride(string effectId, string targetBus = "ENVIRONMENT", string? name = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(effectId);
            string normalizedId = effectId.Trim().ToLowerInvariant().Replace(' ', '_');

            return new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata
                {
                    Id = normalizedId,
                    Name = string.IsNullOrWhiteSpace(name) ? $"Mute {effectId.Trim()}" : name.Trim(),
                    Author = "LH Studio",
                    Version = "1.0.0",
                    Priority = 1,
                    TargetBus = string.IsNullOrWhiteSpace(targetBus) ? "ENVIRONMENT" : targetBus.Trim(),
                    Tags = new List<string> { "mute_override" }
                },
                Spatial = new LhfxSpatial
                {
                    Mode = "tcs_point",
                    DefaultPosition = null,
                    SpreadRadius = 0.08f,
                    AttenuationCurve = "gaussian"
                },
                TelemetryBindings = null,
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "muted_override",
                        Modality = "vibro",
                        Enabled = false,
                        TimeOffsetMs = 0f,
                        Envelope = new LhfxEnvelope
                        {
                            AttackMs = 1.0f,
                            DecayMs = 10.0f,
                            SustainLevel = 0.0f,
                            ReleaseMs = 0.0f,
                            CurveType = "linear"
                        },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = 0.0f
                        }
                    }
                }
            };
        }

        /// <summary>
        /// Filters out parameters that do not match the modality (decision ZAD2: strip only
        /// on export, not in the UI). Unknown modality -> keep all parameters.
        /// </summary>
        public static Dictionary<string, object> FilterParametersForModality(string modality, Dictionary<string, object>? parameters)
        {
            var src = parameters != null ? new Dictionary<string, object>(parameters) : new Dictionary<string, object>();
            if (!ModalityParameterWhitelist.TryGetValue(modality ?? string.Empty, out var allowed))
                return src;
            var filtered = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in src)
            {
                if (allowed.Contains(kv.Key))
                    filtered[kv.Key] = kv.Value;
            }
            // intensity is always allowed (live energy multiplier).
            if (src.TryGetValue("intensity", out var inten) && !filtered.ContainsKey("intensity"))
                filtered["intensity"] = inten;
            return filtered;
        }

        private static void ValidateSchema(LhfxAsset asset)
        {
            if (asset.Metadata == null)
                throw new InvalidOperationException("Missing 'metadata' section in LHFX asset.");

            if (string.IsNullOrWhiteSpace(asset.Metadata.Id))
                throw new InvalidOperationException("Field 'metadata.id' cannot be empty.");

            if (string.IsNullOrWhiteSpace(asset.Metadata.TargetBus))
                throw new InvalidOperationException("Field 'metadata.target_bus' cannot be empty.");

            if (asset.Spatial == null)
                throw new InvalidOperationException("Missing 'spatial' section in LHFX asset.");

            if (asset.Layers == null || asset.Layers.Count == 0)
                throw new InvalidOperationException("LHFX asset must contain at least one layer ('layers').");

            foreach (var layer in asset.Layers)
            {
                if (string.IsNullOrWhiteSpace(layer.Id))
                    throw new InvalidOperationException("Each layer must have a unique 'id' field.");

                if (string.IsNullOrWhiteSpace(layer.Modality))
                    throw new InvalidOperationException($"Layer '{layer.Id}' has no modality defined.");

                if (layer.Envelope == null)
                    throw new InvalidOperationException($"Layer '{layer.Id}' has no 'envelope' defined.");

                if (layer.Parameters == null)
                    throw new InvalidOperationException($"Layer '{layer.Id}' is missing its 'parameters' section.");

                if (layer.Envelope.AttackMs < 0 || layer.Envelope.DecayMs < 0 || layer.Envelope.ReleaseMs < 0)
                    throw new InvalidOperationException($"Layer '{layer.Id}' has negative envelope durations.");
            }
        }
    }
}
