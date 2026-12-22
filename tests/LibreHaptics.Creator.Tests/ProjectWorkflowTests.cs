// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Packaging;
using LibreHaptics.Creator.Core.Project;
using Xunit;

namespace LibreHaptics.Tests
{
    public sealed class ProjectWorkflowTests
    {
        [Fact]
        public void ProjectDocument_SaveAndLoad_RoundtripsFaithfully()
        {
            var doc = LhfxProjectDocument.CreateDefault();
            doc.Asset.Metadata.Name = "Laser Sword Deflect";
            doc.Asset.Layers.Add(new LhfxLayer
            {
                Id = "ems_parry_contraction",
                Modality = "ems",
                Enabled = true,
                TimeOffsetMs = 50.0f,
                Envelope = new LhfxEnvelope
                {
                    AttackMs = 4.0f,
                    DecayMs = 80.0f,
                    SustainLevel = 0.3f,
                    ReleaseMs = 20.0f,
                    CurveType = "smoothstep"
                },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 0.95f,
                    ["pulse_width_us"] = 320,
                    ["muscle_group_hint"] = "pectoral_r"
                }
            });

            string tempFile = Path.Combine(Path.GetTempPath(), $"test_proj_{Guid.NewGuid():N}.lhfxproj");
            try
            {
                doc.SaveToFile(tempFile);
                Assert.True(File.Exists(tempFile));

                var loaded = LhfxProjectDocument.LoadFromFile(tempFile);
                Assert.NotNull(loaded);
                Assert.Equal("Laser Sword Deflect", loaded.Asset.Metadata.Name);
                Assert.True(loaded.Asset.Layers.Count >= 2);
                Assert.Contains(loaded.Asset.Layers, l => l.Id == "ems_parry_contraction");
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [Fact]
        public void ProjectDocument_ExportToLhfx_ValidatesAgainstSchema()
        {
            var doc = LhfxProjectDocument.CreateDefault();
            string lhfxJson = doc.ExportToLhfx(indented: true);

            Assert.False(string.IsNullOrWhiteSpace(lhfxJson));
            Assert.Contains("\"lhfx_version\": \"1.1\"", lhfxJson);

            // Verify the production parser deserializes it without errors
            var asset = LhfxSerializer.Deserialize(lhfxJson);
            Assert.NotNull(asset);
            Assert.Equal("1.1", asset.LhfxVersion);
            Assert.NotEmpty(asset.Layers);
        }

        [Fact]
        public void LhfxPackBundler_CreatesValidZipWithManifestAndSha256()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"lh_pack_src_{Guid.NewGuid():N}");
            string outputPack = Path.Combine(Path.GetTempPath(), $"TestPack_{Guid.NewGuid():N}.lhfxpack");
            Directory.CreateDirectory(tempDir);

            try
            {
                // Create a sample effect file
                var doc = LhfxProjectDocument.CreateDefault();
                File.WriteAllText(Path.Combine(tempDir, "bullet_impact.lhfx"), doc.ExportToLhfx(true));

                var manifest = new LhfxManifest
                {
                    PackId = "com.test.gamehaptics",
                    Name = "Test Haptic Pack",
                    Version = "1.0.0",
                    Author = "LH Test",
                    Description = "Test package",
                    TargetGameId = "test_game",
                    SupportedHardware = ["bhaptics_x40", "owo_skin"]
                };

                string sha256 = LhfxPackBundler.CreatePack(tempDir, outputPack, manifest);

                Assert.True(File.Exists(outputPack));
                Assert.True(File.Exists(outputPack + ".sha256"));
                Assert.Equal(64, sha256.Length);

                bool verified = LhfxPackBundler.VerifyPackChecksum(outputPack);
                Assert.True(verified);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                if (File.Exists(outputPack)) File.Delete(outputPack);
                if (File.Exists(outputPack + ".sha256")) File.Delete(outputPack + ".sha256");
            }
        }

        [Fact]
        public void LegacyImports_ProduceValidLhfxLayers()
        {
            // Test .tact import
            const string tactSample = """
            {
                "project": {
                    "tracks": [
                        {
                            "name": "VestFront",
                            "effects": [
                                {
                                    "startTime": 50,
                                    "offsetTime": 150,
                                    "modes": "DOT_MODE",
                                    "effects": [
                                        { "index": 0, "intensity": 80 },
                                        { "index": 1, "intensity": 90 }
                                    ]
                                }
                            ]
                        }
                    ]
                }
            }
            """;

            var tactAsset = TactToLhfxConverter.Convert(tactSample, "shotgun_recoil");
            Assert.NotNull(tactAsset);
            Assert.NotEmpty(tactAsset.Layers);
            Assert.Equal("vibro", tactAsset.Layers[0].Modality);

            // Test .owo import
            const string owoSample = "100~Explosion Shock~10,100,50,0,0,10,0~Impact~Combat";
            var owoAsset = OwoToLhfxConverter.Convert(owoSample, "explosion_shock");
            Assert.NotNull(owoAsset);
            Assert.NotEmpty(owoAsset.Layers);
            Assert.Equal("ems", owoAsset.Layers[0].Modality);
        }
    }
}
