// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using LibreHaptics.Core.LHFX.Models;

namespace LibreHaptics.Core.LHFX.Serialization
{
    /// <summary>
    /// Fast, safe serializer/deserializer for .lhfx files built on System.Text.Json.
    /// </summary>
    public static class LhfxSerializer
    {
        private static readonly JsonSerializerOptions DefaultOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly HashSet<string> SupportedVersions = new(StringComparer.OrdinalIgnoreCase)
        {
            "1.0-RC1",
            "1.0",
            "1.1"
        };

        /// <summary>
        /// Serializes an LhfxAsset instance to a JSON string compliant with LHFX v1.1.
        /// </summary>
        public static string Serialize(LhfxAsset asset, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(asset);

            var options = indented ? DefaultOptions : new JsonSerializerOptions(DefaultOptions) { WriteIndented = false };
            return JsonSerializer.Serialize(asset, options);
        }

        /// <summary>
        /// Deserializes a JSON string into an LhfxAsset model.
        /// </summary>
        public static LhfxAsset Deserialize(string json)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(json);

            var asset = JsonSerializer.Deserialize<LhfxAsset>(json, DefaultOptions)
                ?? throw new JsonException("Failed to deserialize LhfxAsset from the provided JSON.");

            return asset;
        }

        /// <summary>
        /// Loads and parses an .lhfx file from disk.
        /// </summary>
        public static LhfxAsset DeserializeFromFile(string filePath)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"LHFX effect file does not exist: {filePath}", filePath);

            string json = File.ReadAllText(filePath);
            return Deserialize(json);
        }

        /// <summary>
        /// Writes an LhfxAsset to an .lhfx file.
        /// </summary>
        public static void SerializeToFile(LhfxAsset asset, string filePath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(asset);
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = Serialize(asset, indented);
            File.WriteAllText(filePath, json);
        }

        /// <summary>
        /// Strict validation of LHFX schema data (v1.0-RC1 / v1.0 / v1.1).
        /// Returns a list of errors found, or an empty list when the asset is valid.
        /// </summary>
        public static List<string> Validate(LhfxAsset asset)
        {
            ArgumentNullException.ThrowIfNull(asset);
            var errors = new List<string>();

            if (string.IsNullOrWhiteSpace(asset.LhfxVersion))
                errors.Add("Missing required standard version (lhfx_version).");
            else if (!SupportedVersions.Contains(asset.LhfxVersion.Trim()))
                errors.Add($"Unsupported lhfx_version: '{asset.LhfxVersion}' (allowed: 1.0-RC1, 1.0, 1.1).");

            if (asset.Metadata == null)
            {
                errors.Add("Missing metadata section.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(asset.Metadata.Id))
                    errors.Add("Metadata: Unique 'id' field is required.");

                if (asset.Metadata.Priority < 0 || asset.Metadata.Priority > 10)
                    errors.Add("Metadata: Priority must be in the range 0..10.");

                if (string.IsNullOrWhiteSpace(asset.Metadata.TargetBus))
                    errors.Add("Metadata: 'target_bus' field is required.");
            }

            if (asset.Spatial == null)
            {
                errors.Add("Missing spatial section.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(asset.Spatial.Mode))
                    errors.Add("Spatial: 'mode' field is required.");

                if (asset.Spatial.SpreadRadius < 0.01f || asset.Spatial.SpreadRadius > 2.50f)
                    errors.Add("Spatial: 'spread_radius' is outside the valid physical range [0.01 .. 2.50 m].");

                if (asset.Spatial.Keyframes != null)
                {
                    for (int k = 1; k < asset.Spatial.Keyframes.Count; k++)
                    {
                        if (asset.Spatial.Keyframes[k].TimeMs < asset.Spatial.Keyframes[k - 1].TimeMs)
                        {
                            errors.Add($"Spatial: Keyframes are not monotonically sorted (index {k}).");
                            break;
                        }
                    }
                }

                if (asset.Spatial.Mode == "tcs_path"
                    && (asset.Spatial.Keyframes == null || asset.Spatial.Keyframes.Count < 2))
                {
                    errors.Add("Spatial: 'tcs_path' mode requires at least 2 keyframes.");
                }
            }

            if (asset.Layers == null || asset.Layers.Count == 0)
            {
                errors.Add("LHFX asset must define at least one layer (layers).");
            }
            else
            {
                for (int i = 0; i < asset.Layers.Count; i++)
                {
                    var layer = asset.Layers[i];
                    if (string.IsNullOrWhiteSpace(layer.Id))
                        errors.Add($"Layer [{i}]: Missing layer identifier.");

                    if (string.IsNullOrWhiteSpace(layer.Modality))
                        errors.Add($"Layer [{i}]: Missing modality definition (vibro, ems, thermal, pressure).");

                    if (layer.Envelope == null)
                    {
                        errors.Add($"Layer [{i}]: Missing envelope section.");
                    }
                    else
                    {
                        if (layer.Envelope.AttackMs < 0f || layer.Envelope.DecayMs < 0f || layer.Envelope.ReleaseMs < 0f)
                            errors.Add($"Layer [{i}]: ADSR envelope times cannot be negative.");
                        if (layer.Envelope.SustainLevel < 0f || layer.Envelope.SustainLevel > 1f)
                            errors.Add($"Layer [{i}]: SustainLevel must be in the range 0..1.");
                    }

                    if (layer.Parameters == null)
                        errors.Add($"Layer [{i}]: Missing parameters section.");

                    if (layer.TimeOffsetMs < 0f)
                        errors.Add($"Layer [{i}]: TimeOffsetMs cannot be negative.");
                }
            }

            return errors;
        }
    }
}
