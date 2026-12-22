// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibreHaptics.Creator.Converters.Packaging
{
    /// <summary>
    /// Model for manifest.json inside the .lhfxpack distribution container.
    /// Matches the normative structure from spec 07 (pack generation) and LHFX.md §8.
    /// </summary>
    public sealed class LhfxManifest : IJsonOnDeserialized
    {
        private bool _hasExplicitMinLhVersion;
        private string _minLhVersion = "1.0.0";

        [JsonPropertyName("pack_id")]
        public string PackId { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; set; } = "1.0.0";

        [JsonPropertyName("author")]
        public string Author { get; set; } = "LH Modder";

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("target_game_id")]
        public string TargetGameId { get; set; } = string.Empty;

        [JsonPropertyName("min_lh_version")]
        public string MinLhVersion
        {
            get => _minLhVersion;
            set
            {
                _minLhVersion = value;
                _hasExplicitMinLhVersion = true;
            }
        }

        [JsonPropertyName("github_repository")]
        public string GithubRepository { get; set; } = string.Empty;

        /// <summary>
        /// Optional pack dependencies (versioned pack_id entries).
        /// </summary>
        [JsonPropertyName("dependencies")]
        public List<string> Dependencies { get; set; } = new();

        [JsonPropertyName("created_at")]
        public string CreatedAt { get; set; } = DateTime.UtcNow.ToString("o");

        [JsonPropertyName("effect_count")]
        public int EffectCount { get; set; }

        [JsonPropertyName("supported_hardware")]
        public List<string> SupportedHardware { get; set; } = new() { "bhaptics_x40", "bhaptics_x16", "owo_skin" };

        [JsonPropertyName("checksum_sha256")]
        public string ChecksumSha256 { get; set; } = string.Empty;

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        void IJsonOnDeserialized.OnDeserialized()
        {
            if (ExtensionData == null) return;
            if (!_hasExplicitMinLhVersion &&
                ExtensionData.TryGetValue("min_ohc_version", out var legacyEl) &&
                legacyEl.ValueKind == JsonValueKind.String)
            {
                string? legacyValue = legacyEl.GetString();
                if (!string.IsNullOrWhiteSpace(legacyValue))
                {
                    _minLhVersion = legacyValue;
                }
            }
            ExtensionData.Remove("min_ohc_version");
            if (ExtensionData.Count == 0)
            {
                ExtensionData = null;
            }
        }
    }
}
