// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using Xunit;

namespace LibreHaptics.Tests
{
    public class LhfxSerializationTests
    {
        private const string SampleLhfxJson = """
        {
          "lhfx_version": "1.0-RC1",
          "metadata": {
            "id": "combat_heavy_bullet_impact",
            "name": "Heavy Bullet Chest Impact",
            "author": "LibreHaptics Official Presets",
            "version": "1.0.0",
            "priority": 9,
            "target_bus": "CRITICAL_IMPACT",
            "tags": ["combat", "bullet", "penetration", "damage"]
          },
          "spatial": {
            "mode": "tcs_point",
            "default_position": { "x": -0.3, "y": 0.4, "z": 0.9 },
            "spread_radius": 0.08,
            "attenuation_curve": "gaussian"
          },
          "telemetry_bindings": {
            "dynamic_energy": "Clamp(last_damage / 50.0, 0.2, 1.5)",
            "dynamic_sharpness": "If(damage_type == 3, 0.95, 0.6)",
            "dynamic_freq": "180.0 - (1.0 - (player_hp / max_hp)) * 80.0"
          },
          "layers": [
            {
              "id": "kinetic_strike",
              "modality": "vibro",
              "enabled": true,
              "time_offset_ms": 0,
              "envelope": {
                "attack_ms": 2.0,
                "decay_ms": 45.0,
                "sustain_level": 0.0,
                "release_ms": 0.0,
                "curve_type": "exponential_decay"
              },
              "parameters": {
                "intensity": "$dynamic_energy",
                "sharpness": "$dynamic_sharpness",
                "base_freq_hz": "$dynamic_freq",
                "freq_glide_hz": -60.0,
                "wave_shape": "sine",
                "active_braking": true
              }
            },
            {
              "id": "nerve_shock",
              "modality": "ems",
              "enabled": true,
              "time_offset_ms": 0,
              "envelope": {
                "attack_ms": 0.5,
                "decay_ms": 30.0,
                "sustain_level": 0.0,
                "release_ms": 0.0,
                "curve_type": "linear"
              },
              "parameters": {
                "intensity": "$dynamic_energy * 0.8",
                "pulse_width_us": 250,
                "frequency_hz": 100.0,
                "muscle_group_hint": "pectoral"
              }
            }
          ]
        }
        """;

        [Fact]
        public void Deserialize_ValidLhfxJson_ParsesCorrectly()
        {
            var asset = LhfxSerializer.Deserialize(SampleLhfxJson);

            Assert.Equal("1.0-RC1", asset.LhfxVersion);
            Assert.Equal("combat_heavy_bullet_impact", asset.Metadata.Id);
            Assert.Equal(9, asset.Metadata.Priority);
            Assert.Equal("CRITICAL_IMPACT", asset.Metadata.TargetBus);
            Assert.Equal(4, asset.Metadata.Tags?.Count);

            Assert.Equal("tcs_point", asset.Spatial.Mode);
            Assert.NotNull(asset.Spatial.DefaultPosition);
            Assert.Equal(-0.3f, asset.Spatial.DefaultPosition.X, 2);
            Assert.Equal(0.4f, asset.Spatial.DefaultPosition.Y, 2);
            Assert.Equal(0.9f, asset.Spatial.DefaultPosition.Z, 2);
            Assert.Equal(0.08f, asset.Spatial.SpreadRadius, 2);

            Assert.NotNull(asset.TelemetryBindings);
            Assert.True(asset.TelemetryBindings.ContainsKey("dynamic_energy"));

            Assert.Equal(2, asset.Layers.Count);
            Assert.Equal("kinetic_strike", asset.Layers[0].Id);
            Assert.Equal("vibro", asset.Layers[0].Modality);
            Assert.Equal(2.0f, asset.Layers[0].Envelope.AttackMs);

            Assert.Equal("nerve_shock", asset.Layers[1].Id);
            Assert.Equal("ems", asset.Layers[1].Modality);
        }

        [Fact]
        public void Roundtrip_Serialization_PreservesContent()
        {
            var asset = LhfxSerializer.Deserialize(SampleLhfxJson);
            string serialized = LhfxSerializer.Serialize(asset, indented: true);
            var reParsed = LhfxSerializer.Deserialize(serialized);

            Assert.Equal(asset.Metadata.Id, reParsed.Metadata.Id);
            Assert.Equal(asset.Layers.Count, reParsed.Layers.Count);
            Assert.Equal(asset.Spatial.SpreadRadius, reParsed.Spatial.SpreadRadius);
        }

        [Fact]
        public void Validate_DetectsInvalidSchemes()
        {
            var invalidAsset = new LhfxAsset
            {
                LhfxVersion = "",
                Metadata = new LhfxMetadata { Id = "", Priority = 15, TargetBus = "" },
                Layers = new List<LhfxLayer>()
            };

            var errors = LhfxSerializer.Validate(invalidAsset);
            Assert.NotEmpty(errors);
            Assert.Contains(errors, e => e.Contains("lhfx_version", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(errors, e => e.Contains("Priority", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(errors, e => e.Contains("layers", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void ExampleFile_EmbeddedResource_ParsesAndValidates()
        {
            // Step 3.1 requirement: test parsing the sample .lhfx file
            string json;
            var asm = typeof(LhfxSerializationTests).Assembly;
            using (var stream = asm.GetManifestResourceStream("LibreHaptics.Tests.combat_heavy_bullet_impact.lhfx"))
            {
                Assert.NotNull(stream);
                using var reader = new StreamReader(stream!);
                json = reader.ReadToEnd();
            }

            var asset = LhfxSerializer.Deserialize(json);
            Assert.Equal("combat_heavy_bullet_impact", asset.Metadata.Id);
            Assert.NotEmpty(asset.Layers);
            var errors = LhfxSerializer.Validate(asset);
            Assert.Empty(errors);
        }

        [Fact]
        public void Validate_NullAsset_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(() => LhfxSerializer.Validate(null!));
        }

        [Fact]
        public void Validate_SpreadRadiusAndVersions_FollowLhfxV11Contract()
        {
            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "wide_wave", TargetBus = "ENVIRONMENT" },
                Spatial = new LhfxSpatial { Mode = "tcs_point", SpreadRadius = 2.15f },
                Layers = new List<LhfxLayer> { new LhfxLayer { Id = "wave", Modality = "vibro" } }
            };

            // Accepted versions: 1.0-RC1, 1.0, 1.1 and spread_radius = 2.15f
            Assert.Empty(LhfxSerializer.Validate(asset));

            asset.LhfxVersion = "1.0";
            Assert.Empty(LhfxSerializer.Validate(asset));

            asset.LhfxVersion = "1.0-RC1";
            Assert.Empty(LhfxSerializer.Validate(asset));

            asset.LhfxVersion = "9.9";
            Assert.Contains(LhfxSerializer.Validate(asset), e => e.Contains("lhfx_version"));

            asset.LhfxVersion = "1.1";
            asset.Spatial.SpreadRadius = 2.60f;
            Assert.Contains(LhfxSerializer.Validate(asset), e => e.Contains("spread_radius"));

            asset.Spatial.SpreadRadius = 0.005f;
            Assert.Contains(LhfxSerializer.Validate(asset), e => e.Contains("spread_radius"));
        }
    }
}
