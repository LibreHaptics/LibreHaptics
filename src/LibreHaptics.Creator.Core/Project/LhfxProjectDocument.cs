// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Converters.Optimization;

namespace LibreHaptics.Creator.Core.Project
{
    /// <summary>
    /// 3D viewport camera settings saved in the .lhfxproj working file.
    /// </summary>
    public sealed class ViewportCameraSettings
    {
        [JsonPropertyName("yaw_rad")]
        public float YawRad { get; set; } = 0.0f;

        [JsonPropertyName("pitch_rad")]
        public float PitchRad { get; set; } = 0.0f;

        [JsonPropertyName("distance")]
        public float Distance { get; set; } = 2.5f;

        [JsonPropertyName("target_x")]
        public float TargetX { get; set; } = 0.0f;

        [JsonPropertyName("target_y")]
        public float TargetY { get; set; } = 0.0f;

        [JsonPropertyName("target_z")]
        public float TargetZ { get; set; } = 0.0f;

        [JsonPropertyName("active_overlay_id")]
        public string ActiveOverlayId { get; set; } = "bhaptics_x40";

        [JsonPropertyName("is_orthographic")]
        public bool IsOrthographic { get; set; } = false;

        [JsonPropertyName("secondary_overlay_id")]
        public string SecondaryOverlayId { get; set; } = "none";

        [JsonPropertyName("zone_fallback_mode")]
        public string ZoneFallbackMode { get; set; } = "SmartOffload";

        [JsonPropertyName("hybrid_modality_mode")]
        public string HybridModalityMode { get; set; } = "SmartCrossover";

        [JsonPropertyName("vibro_ducking_under_ems")]
        public float VibroDuckingUnderEms { get; set; } = 0.40f;
    }

    /// <summary>
    /// Reference audio track configuration.
    /// </summary>
    public sealed class AudioReferenceTrack
    {
        [JsonPropertyName("file_path")]
        public string? FilePath { get; set; }

        [JsonPropertyName("volume_db")]
        public float VolumeDb { get; set; } = 0.0f;

        [JsonPropertyName("time_offset_ms")]
        public float TimeOffsetMs { get; set; } = 0.0f;

        [JsonPropertyName("is_muted")]
        public bool IsMuted { get; set; } = false;
    }

    /// <summary>
    /// LibreHaptics Creator working project document model (.lhfxproj).
    /// Stores editor metadata, camera state, audio references, and transport settings.
    /// </summary>
    public sealed class LhfxProjectDocument
    {
        [JsonPropertyName("project_version")]
        public string ProjectVersion { get; set; } = "1.1";

        [JsonPropertyName("asset")]
        public LhfxAsset Asset { get; set; } = new();

        [JsonPropertyName("camera")]
        public ViewportCameraSettings Camera { get; set; } = new();

        [JsonPropertyName("audio_reference")]
        public AudioReferenceTrack AudioReference { get; set; } = new();

        [JsonPropertyName("tempo_bpm")]
        public float TempoBpm { get; set; } = 120.0f;

        [JsonPropertyName("snap_interval_ms")]
        public float SnapIntervalMs { get; set; } = 10.0f;

        [JsonPropertyName("loop_enabled")]
        public bool LoopEnabled { get; set; } = false;

        [JsonPropertyName("loop_start_ms")]
        public float LoopStartMs { get; set; } = 0.0f;

        [JsonPropertyName("loop_end_ms")]
        public float LoopEndMs { get; set; } = 2000.0f;

        [JsonIgnore]
        public string? LoadedFilePath { get; set; }

        public static LhfxProjectDocument CreateDefault()
        {
            var doc = new LhfxProjectDocument();
            doc.Asset.Metadata.Id = "new_effect";
            doc.Asset.Metadata.Name = "New Haptic Effect";
            doc.Asset.Metadata.Priority = 8;
            doc.Asset.Metadata.TargetBus = "CRITICAL_IMPACT";
            doc.Asset.Spatial.DefaultPosition = new LhfxPosition(0f, 0.4f, 1.0f);

            // Default vibration layer
            var layer = new LhfxLayer
            {
                Id = "primary_kinetic",
                Modality = "vibro",
                Enabled = true,
                TimeOffsetMs = 0f,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 2.0f,
                    DecayMs = 45.0f,
                    SustainLevel = 0.0f,
                    ReleaseMs = 0.0f,
                    CurveType = "exponential_decay"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 1.0f,
                    ["sharpness"] = 0.8f,
                    ["base_freq_hz"] = 180.0f,
                    ["wave_shape"] = "sine",
                    ["active_braking"] = true
                }
            };
            doc.Asset.Layers.Add(layer);

            return doc;
        }

        public string SerializeJson(bool indented = true)
        {
            return JsonSerializer.Serialize(this, new JsonSerializerOptions
            {
                WriteIndented = indented,
                PropertyNameCaseInsensitive = true
            });
        }

        public static LhfxProjectDocument DeserializeJson(string json)
        {
            return JsonSerializer.Deserialize<LhfxProjectDocument>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? throw new InvalidOperationException("Failed to deserialize .lhfxproj project.");
        }

        public void SaveToFile(string filePath)
        {
            string json = SerializeJson(indented: true);
            File.WriteAllText(filePath, json);
            LoadedFilePath = filePath;
        }

        public static LhfxProjectDocument LoadFromFile(string filePath)
        {
            string json = File.ReadAllText(filePath);
            var doc = DeserializeJson(json);
            doc.LoadedFilePath = filePath;
            return doc;
        }

        /// <summary>
        /// Synchronizes the asset's <c>spatial</c> section from the viewport 3D trajectory.
        /// When the path has at least 2 points, export writes <c>"mode": "tcs_path"</c>
        /// with the full <c>keyframes</c> array; otherwise a static <c>tcs_point</c>.
        /// </summary>
        /// <param name="trajectoryPoints">TCS trajectory points from the viewport (in time order).</param>
        /// <param name="fallbackHit">Current hit point (used when no path is defined).</param>
        /// <param name="spreadRadius">Wave spread radius [m].</param>
        /// <param name="pathDurationMs">Total path duration (mapped onto keyframe time_ms values).</param>
        /// <param name="inheritIncomingPosition">When true and no trajectory is set, leaves default_position = null (inherit incoming hit direction).</param>
        public void SyncSpatialFromTrajectory(
            IReadOnlyList<Vector3> trajectoryPoints,
            Vector3 fallbackHit,
            float spreadRadius,
            float pathDurationMs = 180.0f,
            bool inheritIncomingPosition = false)
        {
            var spatial = Asset.Spatial ??= new LhfxSpatial();
            spatial.SpreadRadius = Math.Clamp(spreadRadius, 0.01f, 2.50f);

            if (trajectoryPoints != null && trajectoryPoints.Count >= 2)
            {
                spatial.Mode = "tcs_path";
                var keyframes = new List<LhfxKeyframe>(trajectoryPoints.Count);
                float step = trajectoryPoints.Count > 1
                    ? pathDurationMs / (trajectoryPoints.Count - 1)
                    : 0.0f;

                for (int i = 0; i < trajectoryPoints.Count; i++)
                {
                    var p = trajectoryPoints[i];
                    keyframes.Add(new LhfxKeyframe
                    {
                        TimeMs = i * step,
                        Position = new LhfxPosition(p.X, p.Y, p.Z)
                    });
                }

                spatial.Keyframes = keyframes;
                var first = trajectoryPoints[0];
                spatial.DefaultPosition = new LhfxPosition(first.X, first.Y, first.Z);
            }
            else
            {
                spatial.Mode = "tcs_point";
                spatial.Keyframes = null;
                spatial.DefaultPosition = inheritIncomingPosition
                    ? null
                    : new LhfxPosition(fallbackHit.X, fallbackHit.Y, fallbackHit.Z);
            }
        }

        /// <summary>
        /// Writes ballistic parameters (entry → exit vector) to the first kinetic
        /// layer when the viewport has a valid penetration solution.
        /// </summary>
        public void SyncBallisticsFromViewport(Vector3 entry, Vector3 exitDir, float penetrationDepth)
        {
            var layer = Asset.Layers.FirstOrDefault(l => l.Modality == "vibro" && l.Enabled && !l.IsMuted)
                ?? Asset.Layers.FirstOrDefault();
            if (layer == null) return;

            layer.Parameters ??= new Dictionary<string, object>();
            layer.Parameters["penetration_depth"] = penetrationDepth;
            layer.Parameters["exit_dir_x"] = exitDir.X;
            layer.Parameters["exit_dir_y"] = exitDir.Y;
            layer.Parameters["exit_dir_z"] = exitDir.Z;
        }

        /// <summary>
        /// Wraps a loaded <see cref="LhfxAsset"/> (e.g. an opened <c>.lhfx</c> file) in a working project document.
        /// </summary>
        public static LhfxProjectDocument FromLhfxAsset(LhfxAsset asset, string? sourcePath = null)
        {
            ArgumentNullException.ThrowIfNull(asset);
            var doc = new LhfxProjectDocument
            {
                Asset = asset,
                LoadedFilePath = null
            };
            _ = sourcePath;
            return doc;
        }

        /// <summary>
        /// Exports the working project to an optimized, clean production .lhfx file.
        /// Runs the production optimizer (RDP, clamps, validation), drops muted layers
        /// (<c>is_muted</c>), and strips editor-only fields (<c>is_muted</c>, <c>is_solo</c>)
        /// that are not part of the runtime LHFX format.
        /// </summary>
        public string ExportToLhfx(bool indented = true, bool allowMuteOverride = false)
        {
            // Production optimization: keyframe RDP, clamps, schema validation.
            // Drops disabled (enabled == false) and muted (is_muted == true) layers,
            // optionally keeping a single disabled layer for Mute override.
            var optimized = LhfxAssetOptimizer.OptimizeAndValidate(
                Asset,
                stripDisabledLayers: true,
                stripMutedLayers: true,
                allowMuteOverride: allowMuteOverride);

            // Serialize and strip editor-only fields (is_muted / is_solo) at the JSON level
            // so the model used by the .lhfxproj working format is not mutated.
            string json = LhfxSerializer.Serialize(optimized, indented: indented);
            var node = JsonNode.Parse(json)?.AsObject()
                ?? throw new InvalidOperationException("Failed to parse exported .lhfx JSON.");

            if (node["layers"] is JsonArray layers)
            {
                foreach (var layerNode in layers)
                {
                    if (layerNode is JsonObject layerObj)
                    {
                        layerObj.Remove("is_muted");
                        layerObj.Remove("is_solo");
                        layerObj.Remove("track_id");
                    }
                }
            }

            return node.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
        }
    }
}
