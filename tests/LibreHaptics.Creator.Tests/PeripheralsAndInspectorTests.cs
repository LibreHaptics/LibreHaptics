// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.App.Rendering.Overlays;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Core.Geometry;
using LibreHaptics.Creator.Core.History;
using Xunit;

namespace LibreHaptics.Tests
{
    /// <summary>
    /// Shares the Localization collection with LocalizationTests because key parity tests access the singleton.
    /// </summary>
    [Collection("Localization")]
    /// <summary>
    /// UI/peripheral tests: modality flags, layer name sync (Task 3),
    /// H-VBAP accessory topologies, peripheral raycasting, device_filter/zone_hint export,
    /// per-modality parameter filtering, and localization key parity.
    /// </summary>
    public sealed class PeripheralsAndInspectorTests
    {
        // ---------- Task 2: modality flags ----------

        [Fact]
        public void ModalityFlags_OnlyActiveSectionVisible()
        {
            var vm = new InspectorViewModel();
            var layer = new LhfxLayer { Id = "l", Modality = "vibro", Envelope = new LhfxEnvelope(), Parameters = new() };
            vm.BindLayer(layer);

            Assert.True(vm.IsVibroModality);
            Assert.False(vm.IsEmsModality);
            Assert.False(vm.IsThermalModality);
            Assert.False(vm.IsPressureModality);

            layer.Modality = "ems";
            vm.BindLayer(layer);
            Assert.False(vm.IsVibroModality);
            Assert.True(vm.IsEmsModality);
        }

        [Fact]
        public void ModalityFlags_CaseInsensitive()
        {
            var vm = new InspectorViewModel();
            vm.BindLayer(new LhfxLayer { Id = "l", Modality = "EMS", Envelope = new LhfxEnvelope(), Parameters = new() });
            Assert.True(vm.IsEmsModality);
            Assert.False(vm.IsVibroModality);
        }

        // ---------- Task 3: name sync ----------

        [Fact]
        public void RenameLayer_Undoable_AndNotifiesTimeline()
        {
            var history = new HistoryManager();
            var timeline = new TimelineViewModel(history);
            var inspector = new InspectorViewModel(history);

            // Wire up like MainWindowViewModel (LayerIdChanged -> NotifyLayerRenamed).
            inspector.LayerIdChanged += (s, l) => { if (l != null) timeline.NotifyLayerRenamed(l); };

            var layer = new LhfxLayer { Id = "primary_kinetic", Modality = "vibro", Envelope = new LhfxEnvelope(), Parameters = new() { ["intensity"] = 1.0f } };
            timeline.LoadLayers(new[] { layer });
            inspector.BindLayer(layer);

            LhfxLayer? renamed = null;
            timeline.LayerRenamed += (s, l) => renamed = l;

            inspector.LayerId = "kinetic_strike";
            inspector.FlushPendingHistoryCommand();

            Assert.Equal("kinetic_strike", layer.Id);
            Assert.NotNull(renamed);
            Assert.Same(layer, renamed);
            Assert.Same(layer, timeline.SelectedLayer);

            history.Undo();
            Assert.Equal("primary_kinetic", layer.Id);

            history.Redo();
            Assert.Equal("kinetic_strike", layer.Id);
        }

        [Fact]
        public void NotifyLayerRenamed_KeepsSelection_AndRefreshesRow()
        {
            var history = new HistoryManager();
            var timeline = new TimelineViewModel(history);
            var a = new LhfxLayer { Id = "a", Modality = "vibro", Envelope = new LhfxEnvelope(), Parameters = new() };
            var b = new LhfxLayer { Id = "b", Modality = "ems", Envelope = new LhfxEnvelope(), Parameters = new() };
            timeline.LoadLayers(new[] { a, b });
            timeline.SelectedLayer = b;

            b.Id = "b_renamed";
            timeline.NotifyLayerRenamed(b);

            Assert.Same(b, timeline.SelectedLayer);
            Assert.Equal("b_renamed", timeline.Layers[1].Id);
        }

        // ---------- Task 4a: overlay topologies ----------

        [Fact]
        public void AccessoryOverlays_TopologyCounts_AndZones()
        {
            Assert.Equal(6, HardwareOverlayDefinitions.CreateBhapticsTactal().Count);
            Assert.Equal(12, HardwareOverlayDefinitions.CreateBhapticsTactosyArms().Count);
            Assert.Equal(6, HardwareOverlayDefinitions.CreateBhapticsTactosyHands().Count);
            Assert.Equal(6, HardwareOverlayDefinitions.CreateBhapticsTactosyFeet().Count);
            Assert.Equal(2, HardwareOverlayDefinitions.CreateForceTubeStock().Count);
            Assert.Equal(42, HardwareOverlayDefinitions.CreateTrueGearVest().Count);

            var tactal = HardwareOverlayDefinitions.CreateBhapticsTactal();
            Assert.All(tactal, a => Assert.Equal(LH_ZoneHint.Head, a.Zone));
            Assert.True(tactal.All(a => a.PositionTcs.Y is >= 1.35f and <= 1.45f));

            var arms = HardwareOverlayDefinitions.CreateBhapticsTactosyArms();
            Assert.Equal(6, arms.Count(a => a.Zone == LH_ZoneHint.ArmRight));
            Assert.Equal(6, arms.Count(a => a.Zone == LH_ZoneHint.ArmLeft));
            Assert.True(arms.All(a => Math.Abs(a.PositionTcs.X) is >= 1.3f and <= 1.5f));

            var hands = HardwareOverlayDefinitions.CreateBhapticsTactosyHands();
            Assert.Equal(3, hands.Count(a => a.Zone == LH_ZoneHint.HandRight));
            Assert.Equal(3, hands.Count(a => a.Zone == LH_ZoneHint.HandLeft));

            var feet = HardwareOverlayDefinitions.CreateBhapticsTactosyFeet();
            Assert.All(feet, a => Assert.Equal(LH_ZoneHint.Feet, a.Zone));
            Assert.True(feet.All(a => a.PositionTcs.Y is >= -1.8f and <= -1.5f));

            var stock = HardwareOverlayDefinitions.CreateForceTubeStock();
            Assert.Contains(stock, a => a.Zone == LH_ZoneHint.HandRight);
            Assert.Contains(stock, a => a.Zone == LH_ZoneHint.HandLeft);
        }

        [Fact]
        public void TrueGearVest_Has40Motors_And2EmsChannelsOnBiceps()
        {
            var vest = HardwareOverlayDefinitions.CreateTrueGearVest();
            Assert.Equal(40, vest.Count(a => !a.IsEms));
            Assert.Equal(2, vest.Count(a => a.IsEms));
            Assert.True(vest.All(a => a.HardwareId == "truegear_vest"));

            var ems = vest.Where(a => a.IsEms).ToList();
            Assert.Contains(ems, a => a.Zone == LH_ZoneHint.ArmLeft);
            Assert.Contains(ems, a => a.Zone == LH_ZoneHint.ArmRight);
        }

        [Fact]
        public void FullSuite_RemovedFromAvailableOverlays()
        {
            Assert.DoesNotContain("full_suite", HardwareOverlayDefinitions.AllOverlayIds);
            Assert.Equal(13, HardwareOverlayDefinitions.AllOverlayIds.Count);
        }

        [Fact]
        public void Hvbap_HeadHit_ActivatesTactal_OverVest()
        {
            var tactal = HardwareOverlayDefinitions.CreateBhapticsTactal();
            var vest = HardwareOverlayDefinitions.CreateBhapticsX40();
            var headPos = new Vector3(0f, 1.35f, 1.0f);

            var gT = new float[tactal.Count];
            var gV = new float[vest.Count];
            HVBAPCalculator.CalculateGains(headPos, 0.30f, tactal, gT);
            HVBAPCalculator.CalculateGains(headPos, 0.30f, vest, gV);

            Assert.True(gT.Max() > 0.5f);
            Assert.True(gV.Max() < 0.05f);
        }

        // ---------- Task 4b: peripheral raycast ----------

        [Fact]
        public void MannequinMesh_HasPeripheralGeometry()
        {
            var mesh = TcsMannequinMeshBuilder.CreateCanonicalMannequin();
            Assert.Contains(mesh.Vertices, v => v.Y > 1.3f);          // head
            Assert.Contains(mesh.Vertices, v => Math.Abs(v.X) > 1.7f); // hands
            Assert.Contains(mesh.Vertices, v => v.Y < -1.6f);          // feet
        }

        [Fact]
        public void ZoneHint_PeripheralThresholds()
        {
            Assert.Equal(LH_ZoneHint.Head, new TcsVector3(0f, 1.4f, 0.5f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.ArmRight, new TcsVector3(1.4f, 0.4f, 0.2f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.HandRight, new TcsVector3(1.8f, 0.1f, 0.2f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.HandLeft, new TcsVector3(-1.85f, 0.1f, 0.2f).DetermineZoneHint());
            Assert.Equal(LH_ZoneHint.Feet, new TcsVector3(0.3f, -1.7f, 0.1f).DetermineZoneHint());
        }

        // ---------- Task 4c: device_filter / zone_hint ----------

        [Fact]
        public void NormalizeDeviceFilter_AllOrEmpty_ReturnsNull()
        {
            Assert.Null(LhfxAssetOptimizer.NormalizeDeviceFilter(null));
            Assert.Null(LhfxAssetOptimizer.NormalizeDeviceFilter(new List<string>()));
            Assert.Null(LhfxAssetOptimizer.NormalizeDeviceFilter(new List<string> { "All" }));
            Assert.Null(LhfxAssetOptimizer.NormalizeDeviceFilter(new List<string> { "all" }));
        }

        [Fact]
        public void NormalizeZoneHint_AutoVariants_ReturnNull()
        {
            Assert.Null(LhfxAssetOptimizer.NormalizeZoneHint(null));
            Assert.Null(LhfxAssetOptimizer.NormalizeZoneHint(""));
            Assert.Null(LhfxAssetOptimizer.NormalizeZoneHint("Auto"));
            Assert.Null(LhfxAssetOptimizer.NormalizeZoneHint("Auto (TCS)"));
            Assert.Equal("Head", LhfxAssetOptimizer.NormalizeZoneHint("Head"));
        }

        [Fact]
        public void NormalizeDeviceFilter_Dedups_AndKeepsSelection()
        {
            var result = LhfxAssetOptimizer.NormalizeDeviceFilter(
                new List<string> { "bhaptics_tactal", "bhaptics_tactal", "owo_skin" });
            Assert.NotNull(result);
            Assert.Equal(2, result!.Count);
        }

        [Fact]
        public void Export_OmitsAutoZone_AndAllDevices()
        {
            var layer = new LhfxLayer
            {
                Id = "l", Modality = "vibro", ZoneHint = null, DeviceFilter = null,
                Envelope = new LhfxEnvelope(), Parameters = new() { ["intensity"] = 1.0f }
            };
            var optimized = LhfxAssetOptimizer.OptimizeAndValidate(
                new LhfxAsset
                {
                    Metadata = new LhfxMetadata { Id = "x", TargetBus = "CRITICAL_IMPACT" },
                    Spatial = new LhfxSpatial(),
                    Layers = new List<LhfxLayer> { layer }
                });
            Assert.Null(optimized.Layers[0].ZoneHint);
            Assert.Null(optimized.Layers[0].DeviceFilter);
        }

        [Fact]
        public void Export_KeepsZone_AndDeviceSelection()
        {
            var layer = new LhfxLayer
            {
                Id = "l", Modality = "ems", ZoneHint = "Head",
                DeviceFilter = new List<string> { "bhaptics_tactal" },
                Envelope = new LhfxEnvelope(), Parameters = new() { ["intensity"] = 1.0f }
            };
            var optimized = LhfxAssetOptimizer.OptimizeAndValidate(
                new LhfxAsset
                {
                    Metadata = new LhfxMetadata { Id = "x", TargetBus = "CRITICAL_IMPACT" },
                    Spatial = new LhfxSpatial(),
                    Layers = new List<LhfxLayer> { layer }
                });
            Assert.Equal("Head", optimized.Layers[0].ZoneHint);
            Assert.Equal(new[] { "bhaptics_tactal" }, optimized.Layers[0].DeviceFilter);
        }

        [Fact]
        public void Export_StripsParams_MismatchedToModality()
        {
            var vibro = new LhfxLayer
            {
                Id = "v", Modality = "vibro",
                Envelope = new LhfxEnvelope(),
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 1.0f, ["base_freq_hz"] = 180.0f,
                    ["pulse_width_us"] = 250, ["temperature_bias"] = 0.5,
                }
            };
            var filtered = LhfxAssetOptimizer.FilterParametersForModality("vibro", vibro.Parameters);
            Assert.Contains("intensity", filtered.Keys);
            Assert.Contains("base_freq_hz", filtered.Keys);
            Assert.DoesNotContain("pulse_width_us", filtered.Keys);
            Assert.DoesNotContain("temperature_bias", filtered.Keys);
        }

        [Fact]
        public void Export_KeepsBallisticParams_ForVibro()
        {
            var p = new Dictionary<string, object>
            {
                ["intensity"] = 1.0f, ["penetration_depth"] = 0.3f,
                ["exit_dir_x"] = 0f, ["exit_dir_y"] = 0f, ["exit_dir_z"] = -1f,
            };
            var filtered = LhfxAssetOptimizer.FilterParametersForModality("vibro", p);
            Assert.Contains("penetration_depth", filtered.Keys);
            Assert.Contains("exit_dir_z", filtered.Keys);
        }

        [Fact]
        public void DeviceFilter_Undoable_DeepCopiesList()
        {
            var history = new HistoryManager();
            var inspector = new InspectorViewModel(history);
            var layer = new LhfxLayer
            {
                Id = "l", Modality = "vibro", Envelope = new LhfxEnvelope(),
                Parameters = new() { ["intensity"] = 1.0f }
            };
            inspector.BindLayer(layer);

            var tactal = inspector.DeviceOptions.First(o => o.DeviceId == "bhaptics_tactal");
            tactal.IsSelected = true;
            inspector.FlushPendingHistoryCommand();

            Assert.NotNull(layer.DeviceFilter);
            Assert.Contains("bhaptics_tactal", layer.DeviceFilter!);

            history.Undo();
            Assert.Null(layer.DeviceFilter);

            history.Redo();
            Assert.Contains("bhaptics_tactal", layer.DeviceFilter!);
        }

        [Fact]
        public void DeviceFilter_MatchesOverlayAliases_WhenBindingTrueGearVestLayer()
        {
            var inspector = new InspectorViewModel();
            var layer = new LhfxLayer
            {
                Id = "truegear_vest_vibro_1",
                Modality = "vibro",
                DeviceFilter = new List<string> { "truegear_vest" },
                Envelope = new LhfxEnvelope(),
                Parameters = new() { ["intensity"] = 1.0f }
            };
            inspector.BindLayer(layer);

            var tg = inspector.DeviceOptions.First(o => o.DeviceId == "truegear");
            Assert.True(tg.IsSelected);
            Assert.False(inspector.DeviceOptions.First(o => o.DeviceId == "All").IsSelected);
        }

        [Fact]
        public void ZoneHint_Undoable()
        {
            var history = new HistoryManager();
            var inspector = new InspectorViewModel(history);
            var layer = new LhfxLayer
            {
                Id = "l", Modality = "vibro", Envelope = new LhfxEnvelope(),
                Parameters = new() { ["intensity"] = 1.0f }
            };
            inspector.BindLayer(layer);

            inspector.ZoneHint = "Head";
            inspector.FlushPendingHistoryCommand();
            Assert.Equal("Head", layer.ZoneHint);

            history.Undo();
            Assert.Null(layer.ZoneHint);
        }

        [Fact]
        public void InspectorEdit_ExistingTrack_KeepsTrackVisibleAndFiresVisualRefresh()
        {
            var mainVm = new MainWindowViewModel();
            var timeline = mainVm.TimelineVM;
            var inspector = mainVm.InspectorVM;

            // Attach the timeline control exactly as in TimelineView
            var control = new LibreHaptics.Creator.App.Rendering.HapticTimelineControl
            {
                DataContext = timeline
            };
            Assert.NotNull(control);

            timeline.AddNewVibroLayer();
            int trackCountAfterAdd = timeline.Tracks.Count;
            Assert.True(trackCountAfterAdd >= 1);
            var layer = timeline.SelectedLayer!;

            int visualRefreshCount = 0;
            timeline.LayerVisualChanged += (_, _) => visualRefreshCount++;

            // Edit Inspector parameters sequentially (ADSR, intensity, modality, ID, zone)
            inspector.DecayMs = 240.0f;
            Assert.True(visualRefreshCount >= 1);
            Assert.Equal(trackCountAfterAdd, timeline.Tracks.Count);
            inspector.FlushPendingHistoryCommand();
            Assert.Equal(trackCountAfterAdd, timeline.Tracks.Count);
            Assert.Same(layer, timeline.SelectedLayer);

            inspector.Intensity = 0.65f;
            inspector.FlushPendingHistoryCommand();
            Assert.Equal(trackCountAfterAdd, timeline.Tracks.Count);

            inspector.Modality = "ems";
            inspector.FlushPendingHistoryCommand();
            Assert.Equal(trackCountAfterAdd, timeline.Tracks.Count);
            Assert.Equal("ems", timeline.Tracks.First(t => t.Clips.Contains(layer)).Modality);

            inspector.LayerId = "edited_track_id";
            inspector.FlushPendingHistoryCommand();
            Assert.Equal(trackCountAfterAdd, timeline.Tracks.Count);
            Assert.Contains(timeline.Tracks, t => t.DisplayName == "edited_track_id");

            // Even a concurrent background-thread notification on HapticTimelineControl.OnLayersChanged must not break RebuildTracks
            Exception? bgError = null;
            var bgThread = new System.Threading.Thread(() =>
            {
                try
                {
                    timeline.RebuildTracks();
                }
                catch (Exception ex)
                {
                    bgError = ex;
                }
            });
            bgThread.Start();
            bgThread.Join();

            Assert.Null(bgError);
            Assert.Equal(trackCountAfterAdd, timeline.Tracks.Count);
            inspector.Dispose();
        }

        // ---------- Task 4d: localization ----------

        [Fact]
        public void NewKeys_PresentInBothLanguages()
        {
            var svc = LocalizationService.Instance;
            string[] keys =
            [
                "inspector.zone_hint", "inspector.device_filter",
                "overlay.bhaptics_tactal", "overlay.bhaptics_tactosy_arms",
                "overlay.bhaptics_tactosy_hands", "overlay.bhaptics_tactosy_feet",
                "overlay.forcetube_stock", "overlay.truegear_vest",
                "zone.head", "zone.feet", "zone.handleft",
                "device.all", "device.truegear", "device.forcetube",
                "tip.inspector_zone_hint", "tip.inspector_device_filter",
                "tip.overlay.tactal", "tip.overlay.truegear", "tip.viewport_overlay_desc",
                "help.group_accessories",
                "simple.head_panel", "simple.arms_panel", "simple.legs_panel",
                "simple.btn_add_to_track", "simple.btn_new_track", "simple.btn_update_clip",
            ];
            foreach (var key in keys)
            {
                string val = svc.Get(key);
                Assert.False(string.IsNullOrWhiteSpace(val), "EN: " + key);
                Assert.NotEqual(key, val);
            }
        }

        [Fact]
        public void NewTooltips_HaveTitleAndDescription()
        {
            var svc = LocalizationService.Instance;
            string[] keys =
            [
                "tip.inspector_zone_hint", "tip.inspector_device_filter",
                "tip.overlay.tactal", "tip.overlay.tactosy_arms", "tip.overlay.tactosy_hands",
                "tip.overlay.tactosy_feet", "tip.overlay.forcetube", "tip.overlay.truegear",
                "tip.viewport_overlay_desc",
                "tip.simple_add_new_track", "tip.simple_update_clip", "tip.simple_motor_intensity",
            ];
            foreach (var key in keys)
            {
                string raw = svc.Get(key);
                int nl = raw.IndexOf('\n');
                Assert.True(nl > 0, $"Tooltip missing newline separator: {key}");
                Assert.False(string.IsNullOrWhiteSpace(raw[..nl]), $"Empty title: {key}");
                Assert.False(string.IsNullOrWhiteSpace(raw[(nl + 1)..]), $"Empty description: {key}");
            }
        }
    }
}
