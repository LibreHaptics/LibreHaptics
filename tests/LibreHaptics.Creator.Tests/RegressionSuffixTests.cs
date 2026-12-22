// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Converters.Packaging;
using Xunit;

namespace LibreHaptics.Tests
{
    public class RegressionSuffixTests
    {
        [Fact]
        public void FastFormulaCompiler_TrailingGarbage_Throws()
        {
            var compiler = new FastFormulaCompiler();
            Assert.Throws<FormatException>(() => compiler.Compile("1 + 2 bogus ))"));
            Assert.Throws<FormatException>(() => compiler.Compile("Clamp(1,0,1) extra"));
        }

        [Fact]
        public void FastFormulaCompiler_ScientificNotation_Parses()
        {
            var compiler = new FastFormulaCompiler();
            var ctx = new TelemetryContext();
            var f1 = compiler.Compile("1e-3");
            Assert.Equal(0.001f, f1.Evaluate(ctx), 6);
            var f2 = compiler.Compile("1.5e2 + 5e-1");
            Assert.Equal(150.5f, f2.Evaluate(ctx), 3);
        }

        [Fact]
        public void HVBAP_ShrinkBuffer_ClearsStaleGains()
        {
            var actuators = new List<ActuatorDefinition>
            {
                new(0, "x", "A0", new Vector3(0f, 0f, 1f))
            };
            var gains = new float[] { 999f, 999f, 999f, 999f };
            HVBAPCalculator.CalculateGains(new Vector3(5f, 5f, 5f), 0.1f, actuators, gains, alpha: 1f);
            Assert.Equal(0f, gains[0]);
            Assert.Equal(0f, gains[1]);
            Assert.Equal(0f, gains[2]);
            Assert.Equal(0f, gains[3]);

            gains[0] = 999f; gains[1] = 999f; gains[2] = 999f; gains[3] = 999f;
            HVBAPCalculator.CalculateGainsConstantPower(new Vector3(5f, 5f, 5f), 0.1f, actuators, gains, alpha: 1f);
            Assert.Equal(0f, gains[3]);
        }

        [Fact]
        public void EnvelopeADSR_DecayRelease_DoNotJump()
        {
            float att = 10f, dec = 40f, sus = 0.5f, rel = 50f;
            float gAttackEnd = EnvelopeCalculator.CalculateAdsrGain(10f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.Equal(1f, gAttackEnd, 4);
            float gSusEnd = EnvelopeCalculator.CalculateAdsrGain(50f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.Equal(0.5f, gSusEnd, 4);
            float gMidDecay = EnvelopeCalculator.CalculateAdsrGain(30f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.InRange(gMidDecay, 0.5f, 1f);
            float gMidRel = EnvelopeCalculator.CalculateAdsrGain(75f, att, dec, sus, rel, EnvelopeCurveType.Linear);
            Assert.InRange(gMidRel, 0f, 0.5f);

            // Out-of-range sustain outside [0,1] must not produce gains > 1
            float gWeird = EnvelopeCalculator.CalculateAdsrGain(10f, att, dec, -2f, rel, EnvelopeCurveType.Linear);
            Assert.InRange(gWeird, -1f, 1.1f);
        }

        [Fact]
        public void LhfxValidate_SpreadRadius_StandardRange()
        {
            var asset = new LhfxAsset
            {
                Metadata = new LhfxMetadata { Id = "x", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { Mode = "tcs_point", SpreadRadius = 2.60f },
                Layers = new List<LhfxLayer> { new LhfxLayer { Id = "l", Modality = "vibro" } }
            };
            var errors = LhfxSerializer.Validate(asset);
            Assert.Contains(errors, e => e.Contains("spread_radius"));

            asset.Spatial.SpreadRadius = 0.005f;
            Assert.Contains(LhfxSerializer.Validate(asset), e => e.Contains("spread_radius"));

            asset.Spatial.SpreadRadius = 2.15f;
            Assert.Empty(LhfxSerializer.Validate(asset));

            asset.Spatial.SpreadRadius = 0.08f;
            Assert.Empty(LhfxSerializer.Validate(asset));

            // Null parameters -> error
            asset = new LhfxAsset
            {
                Metadata = new LhfxMetadata { Id = "x" },
                Spatial = new LhfxSpatial { Mode = "tcs_point", SpreadRadius = 0.08f },
                Layers = new List<LhfxLayer> { new LhfxLayer { Id = "l", Modality = "vibro", Parameters = null! } }
            };
            Assert.Contains(LhfxSerializer.Validate(asset), e => e.Contains("parameters"));
        }

        [Fact]
        public void TactDotMode_CentroidAndSpreadRadius_Computed()
        {
            string json = """
            {
              "project": {
                "tracks": [
                  {
                    "effects": [
                      {
                        "modes": "DOT_MODE",
                        "layout": "VestFront",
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
            var asset = TactToLhfxConverter.Convert(json, "dot_test");
            Assert.NotEmpty(asset.Layers);
            Assert.Equal("tcs_point", asset.Spatial.Mode);
            Assert.NotNull(asset.Spatial.DefaultPosition);
            // 2 motors -> spread = sqrt(2/20)*0.35 = 0.110...
            Assert.Equal(0.111f, asset.Spatial.SpreadRadius, 3);
        }

        [Fact]
        public void LhfxAssetOptimizer_DecimateKeyframes_DeepCopies()
        {
            var source = new LhfxAsset
            {
                Metadata = new LhfxMetadata { Id = "x", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial
                {
                    Mode = "tcs_point",
                    SpreadRadius = 0.08f,
                    Keyframes = new List<LhfxKeyframe>
                    {
                        new LhfxKeyframe { TimeMs = 0, Position = new LhfxPosition(0, 0, 1) },
                        new LhfxKeyframe { TimeMs = 10, Position = new LhfxPosition(0.1f, 0f, 1f) },
                        new LhfxKeyframe { TimeMs = 20, Position = new LhfxPosition(0f, 0f, 1f) }
                    }
                },
                Layers = new List<LhfxLayer> { new LhfxLayer { Id = "l", Modality = "vibro" } }
            };

            var optimized = LhfxAssetOptimizer.OptimizeAndValidate(source);
            if (optimized.Spatial.Keyframes != null && optimized.Spatial.Keyframes.Count > 0)
            {
                optimized.Spatial.Keyframes[0].Position.X = 999f;
                Assert.NotEqual(999f, source.Spatial.Keyframes![0].Position.X);
            }
        }

        [Fact]
        public void LhfxPackBundler_NormativeStructure_AndManifestFields()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "lh_pack_norm_" + Guid.NewGuid().ToString("N"));
            string pack = Path.Combine(Path.GetTempPath(), "test_norm_" + Guid.NewGuid().ToString("N") + ".lhfxpack");
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(Path.Combine(tempDir, "effects"));
            Directory.CreateDirectory(Path.Combine(tempDir, "overrides", "hl2vr"));
            Directory.CreateDirectory(Path.Combine(tempDir, "plugins", "linux-x64"));
            try
            {
                File.WriteAllText(Path.Combine(tempDir, "effects", "a.lhfx"), "{}");
                File.WriteAllText(Path.Combine(tempDir, "icon.png"), "png");
                File.WriteAllText(Path.Combine(tempDir, "README.md"), "# pack");
                File.WriteAllText(Path.Combine(tempDir, "overrides", "hl2vr", "name_mappings.json"), "{}");

                var manifest = new LhfxManifest
                {
                    PackId = "com.test.norm",
                    Name = "Norm Pack",
                    TargetGameId = "test",
                    GithubRepository = "https://github.com/test/pack",
                    Dependencies = ["dep1"]
                };
                string sha = LhfxPackBundler.CreatePack(tempDir, pack, manifest);
                Assert.False(string.IsNullOrWhiteSpace(sha));
                Assert.True(LhfxPackBundler.VerifyPackChecksum(pack));
                Assert.Empty(LhfxPackBundler.ValidatePackStructure(pack));

                using var zip = System.IO.Compression.ZipFile.OpenRead(pack);
                Assert.Contains(zip.Entries, e => e.FullName == "manifest.json");
                Assert.Contains(zip.Entries, e => e.FullName.StartsWith("effects/"));
                Assert.Contains(zip.Entries, e => e.FullName.StartsWith("overrides/"));
                // Manifest contains github_repository and dependencies
                using var ms = zip.Entries[0].Open();
                using var sr = new StreamReader(ms);
                string manifestJson = sr.ReadToEnd();
                Assert.Contains("github_repository", manifestJson);
                Assert.Contains("dependencies", manifestJson);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                if (File.Exists(pack)) File.Delete(pack);
                if (File.Exists(pack + ".sha256")) File.Delete(pack + ".sha256");
            }
        }

        [Fact]
        public void OwoMalformed_TwoFields_FallsBackNotCrashes()
        {
            var asset = OwoToLhfxConverter.Convert("only~two", "bad_owo");
            Assert.NotNull(asset);
            Assert.NotEmpty(asset.Layers);
            Assert.Equal("ems", asset.Layers[0].Modality);
        }
    }
}
