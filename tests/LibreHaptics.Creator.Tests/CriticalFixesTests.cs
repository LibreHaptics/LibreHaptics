// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Converters.Packaging;
using LibreHaptics.Creator.Core.History;
using LibreHaptics.Creator.Core.Project;
using Xunit;

namespace LibreHaptics.Tests
{
    /// <summary>
    /// Coverage tests for 4 critical fixes: export/path/demo/SHA, inspector undo,
    /// multi-muscle OWO converter + safety, and 3D viewport improvements.
    /// </summary>
    public sealed class CriticalFixesTests : IDisposable
    {
        private readonly List<string> _tempPaths = new();

        public void Dispose()
        {
            foreach (var p in _tempPaths)
            {
                try
                {
                    if (Directory.Exists(p)) Directory.Delete(p, true);
                    else if (File.Exists(p)) File.Delete(p);
                }
                catch { }
            }
        }

        private string TrackTemp(string path)
        {
            _tempPaths.Add(path);
            return path;
        }

        // ---------- Task 1a/1b/1c: spatial export + strip + RDP ----------

        [Fact]
        public void ExportToLhfx_WithTrajectory_WritesTcsPathAndKeyframes()
        {
            var doc = LhfxProjectDocument.CreateDefault();
            var points = new List<Vector3>
            {
                new(-0.65f, 0.60f, 0.55f),
                new(-0.20f, 0.30f, 0.68f),
                new(0.25f, -0.05f, 0.62f),
                new(0.60f, -0.40f, 0.50f)
            };
            doc.SyncSpatialFromTrajectory(points, new Vector3(0, 0.4f, 1f), 0.15f, pathDurationMs: 180.0f);

            string json = doc.ExportToLhfx(indented: false);
            using var parsed = JsonDocument.Parse(json);
            var spatial = parsed.RootElement.GetProperty("spatial");

            Assert.Equal("tcs_path", spatial.GetProperty("mode").GetString());
            var keyframes = spatial.GetProperty("keyframes");
            Assert.Equal(4, keyframes.GetArrayLength());
            Assert.Equal(0.0f, keyframes[0].GetProperty("time_ms").GetSingle());
            Assert.Equal(180.0f, keyframes[3].GetProperty("time_ms").GetSingle(), 3);
            Assert.Equal(-0.65f, keyframes[0].GetProperty("position").GetProperty("x").GetSingle(), 3);
        }

        [Fact]
        public void ExportToLhfx_WithoutTrajectory_WritesTcsPoint()
        {
            var doc = LhfxProjectDocument.CreateDefault();
            doc.SyncSpatialFromTrajectory(new List<Vector3>(), new Vector3(0.1f, 0.2f, 0.9f), 0.08f);

            string json = doc.ExportToLhfx(indented: false);
            using var parsed = JsonDocument.Parse(json);
            var spatial = parsed.RootElement.GetProperty("spatial");

            Assert.Equal("tcs_point", spatial.GetProperty("mode").GetString());
            Assert.False(spatial.TryGetProperty("keyframes", out _));
        }

        [Fact]
        public void ExportToLhfx_StripsMutedLayersAndEditorFields()
        {
            var doc = LhfxProjectDocument.CreateDefault();
            doc.Asset.Layers.Add(new LhfxLayer
            {
                Id = "muted_layer",
                Modality = "ems",
                Enabled = true,
                IsMuted = true,
                Envelope = new LhfxEnvelope(),
                Parameters = new Dictionary<string, object> { ["intensity"] = 1.0f }
            });

            string json = doc.ExportToLhfx(indented: false);
            Assert.DoesNotContain("is_muted", json);
            Assert.DoesNotContain("is_solo", json);
            Assert.DoesNotContain("muted_layer", json);
        }

        [Fact]
        public void ExportToLhfx_RdpDecimatesDenseKeyframes()
        {
            var doc = LhfxProjectDocument.CreateDefault();
            var points = new List<Vector3>();
            for (int i = 0; i < 80; i++)
            {
                float t = i / 79.0f;
                points.Add(new Vector3(-0.6f + 1.2f * t, 0.5f - 0.8f * t, 0.6f));
            }
            doc.SyncSpatialFromTrajectory(points, points[0], 0.15f, pathDurationMs: 180.0f);

            string json = doc.ExportToLhfx(indented: false);
            using var parsed = JsonDocument.Parse(json);
            int count = parsed.RootElement.GetProperty("spatial").GetProperty("keyframes").GetArrayLength();
            Assert.True(count <= 10, $"RDP should reduce 80 points to <=10, got {count}");
            Assert.True(count >= 2);
        }

        [Fact]
        public void Validate_TcsPathWithoutKeyframes_Fails()
        {
            var asset = new LhfxAsset
            {
                Metadata = new LhfxMetadata { Id = "x", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { Mode = "tcs_path", SpreadRadius = 0.08f, Keyframes = null },
                Layers = new List<LhfxLayer> { new LhfxLayer { Id = "l", Modality = "vibro" } }
            };
            Assert.Contains(LhfxSerializer.Validate(asset), e => e.Contains("tcs_path"));
        }

        // ---------- Task 1d: SHA-256 ----------

        [Fact]
        public void PackBundler_ManifestChecksumMatchesPayloadAndSidecarMatchesArchive()
        {
            string tempDir = TrackTemp(Path.Combine(Path.GetTempPath(), "lh_fix_pack_" + Guid.NewGuid().ToString("N")));
            string packPath = TrackTemp(Path.Combine(Path.GetTempPath(), "lh_fix_" + Guid.NewGuid().ToString("N") + ".lhfxpack"));
            Directory.CreateDirectory(tempDir);

            var doc = LhfxProjectDocument.CreateDefault();
            File.WriteAllText(Path.Combine(tempDir, "bullet.lhfx"), doc.ExportToLhfx(true));

            var manifest = new LhfxManifest { PackId = "com.test.fix", Name = "Fix", TargetGameId = "t" };
            string archiveSha = LhfxPackBundler.CreatePack(tempDir, packPath, manifest);

            string expectedPayload = LhfxPackBundler.ComputeEffectsPayloadSha256(tempDir);
            using var zip = ZipFile.OpenRead(packPath);
            var manifestEntry = zip.GetEntry("manifest.json");
            Assert.NotNull(manifestEntry);
            using var reader = new StreamReader(manifestEntry.Open());
            using var manifestJson = JsonDocument.Parse(reader.ReadToEnd());
            string embedded = manifestJson.RootElement.GetProperty("checksum_sha256").GetString()!;

            Assert.Equal(expectedPayload, embedded);
            Assert.NotEqual(archiveSha, embedded); // distinct contracts: archive != payload
            Assert.Equal(archiveSha, File.ReadAllText(packPath + ".sha256").Trim());
            TrackTemp(packPath + ".sha256");
            Assert.True(LhfxPackBundler.VerifyPackChecksum(packPath));
        }

        [Fact]
        public void PackBundler_DeterministicBuild_YieldsIdenticalHashes()
        {
            string tempDir = TrackTemp(Path.Combine(Path.GetTempPath(), "lh_fix_det_" + Guid.NewGuid().ToString("N")));
            string packA = TrackTemp(Path.Combine(Path.GetTempPath(), "lh_fixA_" + Guid.NewGuid().ToString("N") + ".lhfxpack"));
            string packB = TrackTemp(Path.Combine(Path.GetTempPath(), "lh_fixB_" + Guid.NewGuid().ToString("N") + ".lhfxpack"));
            Directory.CreateDirectory(tempDir);

            var doc = LhfxProjectDocument.CreateDefault();
            File.WriteAllText(Path.Combine(tempDir, "a.lhfx"), doc.ExportToLhfx(true));
            File.WriteAllText(Path.Combine(tempDir, "b.lhfx"), doc.ExportToLhfx(true));

            var m1 = new LhfxManifest { PackId = "x", Name = "n", TargetGameId = "t", CreatedAt = "2026-01-01T00:00:00Z" };
            var m2 = new LhfxManifest { PackId = "x", Name = "n", TargetGameId = "t", CreatedAt = "2026-01-01T00:00:00Z" };
            string shaA = LhfxPackBundler.CreatePack(tempDir, packA, m1);
            string shaB = LhfxPackBundler.CreatePack(tempDir, packB, m2);
            TrackTemp(packA + ".sha256");
            TrackTemp(packB + ".sha256");

            Assert.Equal(shaA, shaB);
        }

        // ---------- Task 2: Inspector Undo/Redo ----------

        [Fact]
        public void Inspector_SliderChange_IsUndoableAndCoalesced()
        {
            var history = new HistoryManager();
            var vm = new InspectorViewModel(history);
            var layer = new LhfxLayer
            {
                Id = "l1",
                Modality = "vibro",
                Envelope = new LhfxEnvelope { AttackMs = 2f, DecayMs = 45f, SustainLevel = 0f, ReleaseMs = 0f, CurveType = "exponential_decay" },
                Parameters = new Dictionary<string, object> { ["intensity"] = 1.0f }
            };
            vm.BindLayer(layer);

            vm.Intensity = 0.5f;
            vm.Intensity = 0.6f;
            vm.Intensity = 0.7f;
            vm.FlushPendingHistoryCommand();

            Assert.True(history.CanUndo);
            history.Undo();
            Assert.Equal(1.0f, Convert.ToSingle(layer.Parameters["intensity"]), 4);

            history.Redo();
            Assert.Equal(0.7f, Convert.ToSingle(layer.Parameters["intensity"]), 4);
            vm.Dispose();
        }

        [Fact]
        public void Inspector_EnvelopeChange_IsUndoable()
        {
            var history = new HistoryManager();
            var vm = new InspectorViewModel(history);
            var layer = new LhfxLayer
            {
                Id = "l1",
                Modality = "vibro",
                Envelope = new LhfxEnvelope { AttackMs = 2f, DecayMs = 45f, SustainLevel = 0f, ReleaseMs = 0f, CurveType = "exponential_decay" },
                Parameters = new Dictionary<string, object>()
            };
            vm.BindLayer(layer);

            vm.AttackMs = 10.0f;
            vm.FlushPendingHistoryCommand();

            Assert.True(history.CanUndo);
            history.Undo();
            Assert.Equal(2.0f, layer.Envelope.AttackMs, 4);
            vm.Dispose();
        }

        // ---------- Task 3: OWO multi-muscle + safety ----------

        [Fact]
        public void ConvertOwo_MultiMuscle_CreatesSublayersForEachMuscle()
        {
            string owoLine = "0~HitDamage~100,2,80,0,100,0|0%100,4%100,6%75~impact-4~Damage";

            var asset = OwoToLhfxConverter.Convert(owoLine, "owo_multi");

            Assert.Equal(3, asset.Layers.Count);
            Assert.All(asset.Layers, l => Assert.Equal("ems", l.Modality));
            Assert.Contains(asset.Layers, l => (string)l.Parameters["muscle_group_hint"] == "pectoral");
            Assert.Contains(asset.Layers, l => (string)l.Parameters["muscle_group_hint"] == "arms");
            Assert.Contains(asset.Layers, l => (string)l.Parameters["muscle_group_hint"] == "dorsal");
            Assert.NotNull(asset.Spatial.DefaultPosition);
        }

        [Fact]
        public void ConvertOwo_PulseWidth_ChargeWithin25MicroCoulombs()
        {
            var asset = OwoToLhfxConverter.Convert("0~N~100,2,80,0,100,0|1%100,3%75~p~c", "owo_safe");

            Assert.NotEmpty(asset.Layers);
            foreach (var layer in asset.Layers)
            {
                int pw = Convert.ToInt32(layer.Parameters["pulse_width_us"]);
                float intensity = Convert.ToSingle(layer.Parameters["intensity"]);
                float charge = intensity * 100.0f * pw * 0.001f;
                Assert.InRange(charge, 0.0f, 25.05f);
            }
        }

        // ---------- Task 4: viewport ----------

        [Fact]
        public void ViewportControl_PanCamera_MovesTarget()
        {
            var control = new LibreHaptics.Creator.App.Rendering.HapticTcsViewportControl();
            var before = control.CameraTarget;
            control.PanCamera(100f, 50f);
            Assert.NotEqual(before, control.CameraTarget);
        }

        [Fact]
        public void ViewportControl_ToggleProjection_SwitchesOrtho()
        {
            var control = new LibreHaptics.Creator.App.Rendering.HapticTcsViewportControl();
            Assert.False(control.IsOrthographic);
            control.SetCameraPreset("toggle_projection");
            Assert.True(control.IsOrthographic);
            control.SetCameraPreset("toggle_projection");
            Assert.False(control.IsOrthographic);
        }

        [Fact]
        public void ViewportControl_TangentBasis_IsPerpendicularToNormal()
        {
            var normal = Vector3.Normalize(new Vector3(0.3f, 0.5f, 0.8f));
            LibreHaptics.Creator.App.Rendering.HapticTcsViewportControl.BuildTangentBasis(normal, out var t, out var b);
            Assert.Equal(0f, Vector3.Dot(t, normal), 4);
            Assert.Equal(0f, Vector3.Dot(b, normal), 4);
            Assert.Equal(0f, Vector3.Dot(t, b), 4);
        }

        [Fact]
        public void ViewportControl_Ballistics_ExitBehindTorso()
        {
            var control = new LibreHaptics.Creator.App.Rendering.HapticTcsViewportControl();
            control.SetCameraPreset("front");
            bool hit = control.TryRaycastSurface(new Avalonia.Point(400, 300));
            Assert.True(hit);
            control.UpdateBallisticSolution();
            Assert.True(control.HasBallisticSolution);
            Assert.True(control.PenetrationDepth > 0.05f);
            Assert.True(control.BallisticExit.Z < 0.3f);
            var dir = Vector3.Normalize(control.BallisticExit - control.CurrentHitPosition);
            Assert.Equal(dir, control.BallisticDirection, new VectorToleranceComparer(1e-3f));
        }

        [Fact]
        public void ViewportControl_Heatmap_ActiveActuatorOutweighsIdle()
        {
            var actuators = new List<LibreHaptics.Loom.HVBAP.ActuatorDefinition>
            {
                new(0, "x", "near", new Vector3(0f, 0.4f, 1f)),
                new(1, "x", "far", new Vector3(0f, -0.8f, -1f))
            };
            var gains = new float[2];
            LibreHaptics.Loom.HVBAP.HVBAPCalculator.CalculateGains(
                new Vector3(0f, 0.4f, 1f), 0.3f, actuators, gains);
            Assert.True(gains[0] > 0.9f);
            Assert.Equal(0f, gains[1]);
            var active = LibreHaptics.Loom.HVBAP.HVBAPCalculator.GetHeatmapColor(gains[0]);
            var idle = LibreHaptics.Loom.HVBAP.HVBAPCalculator.GetHeatmapColor(gains[1]);
            Assert.True(active.X > idle.X || active.W > idle.W);
        }

        private sealed class VectorToleranceComparer(float eps) : System.Collections.Generic.IEqualityComparer<Vector3>
        {
            public bool Equals(Vector3 a, Vector3 b) => Vector3.Distance(a, b) < eps;
            public int GetHashCode(Vector3 v) => 0;
        }
    }
}
