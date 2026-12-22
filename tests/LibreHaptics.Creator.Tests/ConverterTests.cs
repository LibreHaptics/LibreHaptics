// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Packaging;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using Xunit;

namespace LibreHaptics.Tests
{
    public class ConverterTests
    {
        [Fact]
        public void ConvertTact_ValidJson_CreatesValidLhfxAsset()
        {
            string tactJson = """
            {
              "project": {
                "tracks": [
                  {
                    "effects": [
                      {
                        "modes": "PATH_MODE",
                        "layout": "VestFront",
                        "pointList": [
                          { "x": 0.5, "y": 0.5, "time": 0 },
                          { "x": 0.8, "y": 0.2, "time": 100 }
                        ]
                      }
                    ]
                  }
                ]
              }
            }
            """;

            var asset = TactToLhfxConverter.Convert(tactJson, "tact_slash");

            Assert.Equal("tact_slash", asset.Metadata.Id);
            Assert.NotEmpty(asset.Layers);
            Assert.Equal("vibro", asset.Layers[0].Modality);
            Assert.Equal("tcs_path", asset.Spatial.Mode);
            Assert.NotNull(asset.Spatial.Keyframes);
            Assert.Equal(2, asset.Spatial.Keyframes.Count);
        }

        [Fact]
        public void ConvertTact_CorruptedJson_FallbackDoesNotCrash()
        {
            string corrupted = "{ this is broken json! ///";

            var asset = TactToLhfxConverter.Convert(corrupted, "corrupted_effect");

            Assert.NotNull(asset);
            Assert.NotEmpty(asset.Layers);
            Assert.Equal("vibro", asset.Layers[0].Modality);
        }

        [Fact]
        public void ConvertOwo_ValidString_MapsMusclesToTcsAndEmsLayer()
        {
            string owoLine = "0~PectoralShock~100,2,80,0,100,0|1%100,3%75~impact-4~Damage";

            var asset = OwoToLhfxConverter.Convert(owoLine, "owo_shock");

            Assert.Equal("owo_shock", asset.Metadata.Id);
            Assert.NotEmpty(asset.Layers);
            Assert.Equal("ems", asset.Layers[0].Modality);
            Assert.Equal(85.0f, (float)asset.Layers[0].Parameters["frequency_hz"]);
            Assert.Equal("pectoral", (string)asset.Layers[0].Parameters["muscle_group_hint"]);
        }

        [Fact]
        public void PackBundler_CreatesZipAndSha256Checksum()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "lh_test_pack_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string packZipPath = Path.Combine(Path.GetTempPath(), "test_bundle_" + Guid.NewGuid().ToString("N") + ".lhfxpack");

            try
            {
                // Create a sample .lhfx file in the pack directory
                string sampleLhfx = Path.Combine(tempDir, "test_bullet.lhfx");
                var asset = new LhfxAsset
                {
                    Metadata = new LhfxMetadata { Id = "test_bullet" }
                };
                LhfxSerializer.SerializeToFile(asset, sampleLhfx);

                var manifest = new LhfxManifest
                {
                    PackId = "com.test.pack",
                    Name = "Test Pack",
                    TargetGameId = "test_game"
                };

                string sha = LhfxPackBundler.CreatePack(tempDir, packZipPath, manifest);

                Assert.True(File.Exists(packZipPath));
                Assert.True(File.Exists(packZipPath + ".sha256"));
                Assert.NotEmpty(sha);
                Assert.True(LhfxPackBundler.VerifyPackChecksum(packZipPath));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                if (File.Exists(packZipPath)) File.Delete(packZipPath);
                if (File.Exists(packZipPath + ".sha256")) File.Delete(packZipPath + ".sha256");
            }
        }

        [Fact]
        public void ConvertTact_DotModeVestBack_SetsNegativeZAndCorrectTopToBottomY()
        {
            string backTopJson = """
            {
              "project": {
                "tracks": [
                  {
                    "effects": [
                      {
                        "modes": "DOT_MODE",
                        "layout": "VestBack",
                        "effects": [
                          { "index": 0, "intensity": 100 },
                          { "index": 1, "intensity": 100 }
                        ]
                      }
                    ]
                  }
                ]
              }
            }
            """;

            var asset = TactToLhfxConverter.Convert(backTopJson, "tact_back_top");
            Assert.NotNull(asset.Spatial.DefaultPosition);
            Assert.Equal(-1.0f, asset.Spatial.DefaultPosition!.Z, 3);
            // Row 0 (upper back) -> Y = +0.8f
            Assert.Equal(0.8f, asset.Spatial.DefaultPosition.Y, 3);

            string backBottomJson = """
            {
              "project": {
                "tracks": [
                  {
                    "effects": [
                      {
                        "modes": "DOT_MODE",
                        "position": "VestBack",
                        "effects": [
                          { "index": 16, "intensity": 100 },
                          { "index": 19, "intensity": 100 }
                        ]
                      }
                    ]
                  }
                ]
              }
            }
            """;

            var bottomAsset = TactToLhfxConverter.Convert(backBottomJson, "tact_back_bottom");
            Assert.Equal(-1.0f, bottomAsset.Spatial.DefaultPosition!.Z, 3);
            // Row 4 (lower waist) -> Y = -0.8f
            Assert.Equal(-0.8f, bottomAsset.Spatial.DefaultPosition.Y, 3);
        }

        [Fact]
        public void TrueGearEffAssetConverter_ShakeFrontAndBack_MapsTcsAndPassesOptimizationValidation()
        {
            string frontShakeJson = """
            {
              "name": "ChestShot",
              "tracks": [
                {
                  "action_type": 0,
                  "intensity_mode": 0,
                  "start_time": 0,
                  "end_time": 120,
                  "start_intensity": 80,
                  "end_intensity": 40,
                  "index": [0, 1, 2, 3]
                }
              ]
            }
            """;

            var frontAsset = TrueGearEffAssetConverter.Convert(frontShakeJson);
            Assert.Equal("1.1", frontAsset.LhfxVersion);
            Assert.Equal("chestshot", frontAsset.Metadata.Id);
            Assert.Contains("truegear", frontAsset.Metadata.Tags!);
            Assert.Single(frontAsset.Layers);
            Assert.Equal("vibro", frontAsset.Layers[0].Modality);
            Assert.Null(frontAsset.Layers[0].DeviceFilter); // device-agnostic (also works on bHaptics/OWO)
            Assert.Equal(1.0f, frontAsset.Spatial.DefaultPosition!.Z, 3);
            Assert.Equal(0.8f, frontAsset.Spatial.DefaultPosition.Y, 3);

            var optFront = LibreHaptics.Creator.Converters.Optimization.LhfxAssetOptimizer.OptimizeAndValidate(frontAsset);
            Assert.Empty(LhfxSerializer.Validate(optFront));

            string backShakeJson = """
            {
              "eventName": "BackStab",
              "trackList": [
                {
                  "action_type": "Shake",
                  "intensity_mode": "Fade",
                  "start_time": 20,
                  "end_time": 180,
                  "start_intensity": 90,
                  "end_intensity": 20,
                  "index": [100, 101, 102, 103]
                }
              ]
            }
            """;

            var backAsset = TrueGearEffAssetConverter.Convert(backShakeJson);
            Assert.Single(backAsset.Layers);
            Assert.Null(backAsset.Layers[0].DeviceFilter);
            Assert.Equal(-1.0f, backAsset.Spatial.DefaultPosition!.Z, 3);
            Assert.Equal(0.8f, backAsset.Spatial.DefaultPosition.Y, 3);

            var optBack = LibreHaptics.Creator.Converters.Optimization.LhfxAssetOptimizer.OptimizeAndValidate(backAsset);
            Assert.Empty(LhfxSerializer.Validate(optBack));
        }

        [Fact]
        public void TrueGearEffAssetConverter_ElectricalArms_MapsLeftRightAndBothToDeviceAgnosticEms()
        {
            string leftArmJson = """
            {
              "name": "LeftArmShock",
              "tracks": [
                {
                  "action_type": 1,
                  "intensity_mode": 0,
                  "start_time": 0,
                  "end_time": 100,
                  "start_intensity": 45,
                  "end_intensity": 25,
                  "index": [0]
                }
              ]
            }
            """;

            var leftAsset = TrueGearEffAssetConverter.Convert(leftArmJson);
            Assert.Single(leftAsset.Layers);
            Assert.Equal("ems", leftAsset.Layers[0].Modality);
            Assert.Equal("ArmLeft", leftAsset.Layers[0].ZoneHint);
            Assert.Equal("arm_left", (string)leftAsset.Layers[0].Parameters["muscle_group_hint"]);
            Assert.Null(leftAsset.Layers[0].DeviceFilter);
            Assert.Equal(-1.40f, leftAsset.Spatial.DefaultPosition!.X, 2);
            Assert.Equal(0.35f, leftAsset.Spatial.DefaultPosition.Y, 2);
            Assert.Equal(0.25f, leftAsset.Spatial.DefaultPosition.Z, 2);
            Assert.Empty(LhfxSerializer.Validate(
                LibreHaptics.Creator.Converters.Optimization.LhfxAssetOptimizer.OptimizeAndValidate(leftAsset)));

            string rightArmJson = """
            {
              "name": "RightArmShock",
              "tracks": [
                {
                  "action_type": "Electrical",
                  "intensity_mode": "Const",
                  "once": "True",
                  "start_time": 0,
                  "end_time": 0,
                  "start_intensity": 40,
                  "end_intensity": 20,
                  "index": [100]
                }
              ]
            }
            """;

            var rightAsset = TrueGearEffAssetConverter.Convert(rightArmJson);
            Assert.Single(rightAsset.Layers);
            Assert.Equal("ems", rightAsset.Layers[0].Modality);
            Assert.Equal("ArmRight", rightAsset.Layers[0].ZoneHint);
            Assert.Equal("arm_right", (string)rightAsset.Layers[0].Parameters["muscle_group_hint"]);
            Assert.Null(rightAsset.Layers[0].DeviceFilter);
            Assert.Equal(1.40f, rightAsset.Spatial.DefaultPosition!.X, 2);
            Assert.Empty(LhfxSerializer.Validate(
                LibreHaptics.Creator.Converters.Optimization.LhfxAssetOptimizer.OptimizeAndValidate(rightAsset)));

            string bothArmsJson = """
            {
              "name": "DualRecoilEms",
              "tracks": [
                {
                  "action_type": 1,
                  "intensity_mode": 2,
                  "start_time": 10,
                  "end_time": 160,
                  "start_intensity": 50,
                  "end_intensity": 50,
                  "index": [0, 100]
                }
              ]
            }
            """;

            var bothAsset = TrueGearEffAssetConverter.Convert(bothArmsJson);
            Assert.Equal(2, bothAsset.Layers.Count);
            Assert.Contains(bothAsset.Layers, l => l.Modality == "ems" && l.ZoneHint == "ArmLeft" && (string)l.Parameters["muscle_group_hint"] == "arm_left" && l.DeviceFilter == null);
            Assert.Contains(bothAsset.Layers, l => l.Modality == "ems" && l.ZoneHint == "ArmRight" && (string)l.Parameters["muscle_group_hint"] == "arm_right" && l.DeviceFilter == null);

            var optBoth = LibreHaptics.Creator.Converters.Optimization.LhfxAssetOptimizer.OptimizeAndValidate(bothAsset);
            Assert.Empty(LhfxSerializer.Validate(optBoth));
        }

        [Fact]
        public void Optimizer_PreservesDynamicFormulaKeys_DecayDurationGlideAndSpatial()
        {
            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "dyn_formula_test", Name = "Dynamic Formula Test", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = null, SpreadRadius = 0.25f },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "vibro_dyn",
                        Modality = "vibro",
                        Envelope = new LhfxEnvelope { AttackMs = 1, DecayMs = 80, SustainLevel = 0, ReleaseMs = 0 },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = "$energy",
                            ["decay_ms"] = "$decay_ms",
                            ["duration_scale"] = "Clamp($spread, 0.5, 2.0)",
                            ["freq_glide_hz"] = -45.0f,
                            ["pos_x"] = "$pos_x",
                            ["pos_y"] = "$pos_y",
                            ["pos_z"] = "$pos_z",
                        }
                    },
                    new()
                    {
                        Id = "ems_dyn",
                        Modality = "ems",
                        Envelope = new LhfxEnvelope { AttackMs = 1, DecayMs = 60, SustainLevel = 0, ReleaseMs = 0 },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = "$energy * 0.6",
                            ["sharpness"] = "$sharpness",
                            ["decay_ms"] = "$decay_ms",
                            ["duration_scale"] = "1.25",
                            ["freq_glide_hz"] = -20.0f,
                            ["pulse_width_us"] = 200
                        }
                    }
                }
            };

            var opt = LibreHaptics.Creator.Converters.Optimization.LhfxAssetOptimizer.OptimizeAndValidate(asset);
            Assert.Empty(LhfxSerializer.Validate(opt));

            var vibroParams = opt.Layers[0].Parameters;
            Assert.True(vibroParams.ContainsKey("decay_ms"));
            Assert.True(vibroParams.ContainsKey("duration_scale"));
            Assert.True(vibroParams.ContainsKey("freq_glide_hz"));
            Assert.True(vibroParams.ContainsKey("pos_x"));
            Assert.True(vibroParams.ContainsKey("pos_y"));
            Assert.True(vibroParams.ContainsKey("pos_z"));

            var emsParams = opt.Layers[1].Parameters;
            Assert.True(emsParams.ContainsKey("decay_ms"));
            Assert.True(emsParams.ContainsKey("duration_scale"));
            Assert.True(emsParams.ContainsKey("freq_glide_hz"));
            Assert.True(emsParams.ContainsKey("sharpness"));
        }

        [Fact]
        public void LhfxManifest_SerializesMinLhVersion_AndReadsLegacyMinOhcVersion()
        {
            var manifest = new LhfxManifest
            {
                PackId = "com.test.v11",
                Name = "V11 Pack",
                MinLhVersion = "1.1.0"
            };

            string json = System.Text.Json.JsonSerializer.Serialize(manifest);
            Assert.Contains("\"min_lh_version\":\"1.1.0\"", json);
            Assert.DoesNotContain("min_ohc_version", json);

            // Backward compatibility when reading an older pack with min_ohc_version
            string legacyJson = """{"pack_id":"com.old","name":"Old","min_ohc_version":"0.9.5"}""";
            var loadedLegacy = System.Text.Json.JsonSerializer.Deserialize<LhfxManifest>(legacyJson)!;
            Assert.Equal("0.9.5", loadedLegacy.MinLhVersion);

            // Re-serialization omits the legacy field
            string reSerialized = System.Text.Json.JsonSerializer.Serialize(loadedLegacy);
            Assert.Contains("\"min_lh_version\":\"0.9.5\"", reSerialized);
            Assert.DoesNotContain("min_ohc_version", reSerialized);

            // When both fields are present, min_lh_version takes precedence
            string mixedJson = """{"pack_id":"com.mix","min_ohc_version":"0.9.0","min_lh_version":"1.1.0"}""";
            var loadedMixed = System.Text.Json.JsonSerializer.Deserialize<LhfxManifest>(mixedJson)!;
            Assert.Equal("1.1.0", loadedMixed.MinLhVersion);
        }
    }
}
