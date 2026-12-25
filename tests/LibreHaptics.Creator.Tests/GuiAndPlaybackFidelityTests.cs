// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Core.IPC;
using LibreHaptics.Creator.Mcp.Protocol;
using LibreHaptics.Creator.Mcp.Services;
using LibreHaptics.Creator.Mcp.Tools;
using LibreHaptics.Loom.HVBAP;
using Xunit;

namespace LibreHaptics.Tests
{
    [Collection("Localization")]
    public sealed class GuiAndPlaybackFidelityTests
    {
        private sealed class RecordingDispatcher : IHapticFeedbackDispatcher
        {
            public List<LH_EventPacket> Packets { get; } = new();
            public bool IsConnected => true;
            public string ChannelName => "TestRecorder";
            public bool TryConnect() => true;
            public void Disconnect() { }
            public void EmergencyStop() { }
            public bool SendPacket(in LH_EventPacket packet)
            {
                Packets.Add(packet);
                return true;
            }
            public void Dispose() { }
        }

        [Fact]
        public void InspectorViewModel_EmsLayer_BindsAndSyncsIntensityFrequencyAndCharge()
        {
            var inspector = new InspectorViewModel();
            var emsLayer = new LhfxLayer
            {
                Id = "owo_bicep_r",
                Modality = "ems",
                Enabled = true,
                Envelope = new LhfxEnvelope { AttackMs = 4f, DecayMs = 120f, SustainLevel = 0.5f, ReleaseMs = 20f },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 0.80f,
                    ["frequency_hz"] = 85.0f,
                    ["pulse_width_us"] = 250,
                    ["muscle_group_hint"] = "arm_r"
                }
            };

            inspector.BindLayer(emsLayer);

            Assert.True(inspector.IsEmsModality);
            Assert.Equal(0.80f, inspector.Intensity, 3);
            Assert.Equal(85.0f, inspector.BaseFreqHz, 1);
            Assert.Equal(250, inspector.PulseWidthUs);
            Assert.Equal(20.0f, inspector.EstimatedEmsChargeUc, 1);
            Assert.Equal("20.0 / 25.0 µC", inspector.EmsChargeLabel);
            Assert.False(inspector.IsEmsChargeNearLimit);

            inspector.BaseFreqHz = 70.0f;
            inspector.Intensity = 0.95f;
            Assert.Equal(70.0f, Convert.ToSingle(emsLayer.Parameters["base_freq_hz"]), 1);
            Assert.Equal(70.0f, Convert.ToSingle(emsLayer.Parameters["frequency_hz"]), 1);
            Assert.Equal(0.95f, Convert.ToSingle(emsLayer.Parameters["intensity"]), 3);
            Assert.True(inspector.IsEmsChargeNearLimit);
        }

        [Fact]
        public void TelemetrySimulatorViewModel_DamageTypeMaxHpAndBindDynamicEnergy()
        {
            var vm = new TelemetrySimulatorViewModel
            {
                MaxHp = 200f,
                PlayerHp = 180f,
                DamageType = 2
            };

            Assert.Equal("180 / 200", vm.PlayerHpDisplay);
            Assert.Equal(2f, vm.CurrentContext.GetVariable("damage_type"), 3);

            vm.MaxHp = 120f;
            Assert.Equal(120f, vm.PlayerHp, 3);
            Assert.Equal("120 / 120", vm.PlayerHpDisplay);

            Assert.False(vm.HasDynamicEnergyBinding);
            vm.CustomFormulaInput = "Clamp($energy * 0.75, 0.1, 1.5)";
            vm.BindCustomFormulaAsDynamicEnergy();
            Assert.True(vm.HasDynamicEnergyBinding);
            Assert.Contains(vm.TelemetryBindings, b => string.Equals(b.Key, "dynamic_energy", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void TimelineViewModel_MoveAndResizeUndoRedo_AndEditableTempoLoop()
        {
            using var mainVm = new MainWindowViewModel(new RecordingDispatcher());
            var tl = mainVm.TimelineVM;
            var layer = tl.Layers[0];
            float origOffset = layer.TimeOffsetMs;
            float origDecay = layer.Envelope.DecayMs;
            float origRelease = layer.Envelope.ReleaseMs;

            tl.CommitLayerMoveUndoable(layer, origOffset, 250f);
            Assert.Equal(250f, layer.TimeOffsetMs, 2);
            mainVm.Undo();
            Assert.Equal(origOffset, layer.TimeOffsetMs, 2);
            mainVm.Redo();
            Assert.Equal(250f, layer.TimeOffsetMs, 2);

            // Non-frame ADSR resize Undo/Redo
            tl.CommitLayerResizeUndoable(layer, origDecay, origRelease, 320f, 40f);
            Assert.Equal(320f, layer.Envelope.DecayMs, 2);
            Assert.Equal(40f, layer.Envelope.ReleaseMs, 2);
            mainVm.Undo();
            Assert.Equal(origDecay, layer.Envelope.DecayMs, 2);
            Assert.Equal(origRelease, layer.Envelope.ReleaseMs, 2);

            // Explicit motor_frames resize Undo/Redo (ApplyFramesToLayer normalizes Attack=5ms, Decay=total-5ms)
            var oldFrames = new List<SimpleMotorFrame>
            {
                new() { StartMs = 0f, DurationMs = 100f, MotorIntensities = new Dictionary<string, float> { ["0"] = 0.8f } }
            };
            var newFrames = new List<SimpleMotorFrame>
            {
                new() { StartMs = 0f, DurationMs = 240f, MotorIntensities = new Dictionary<string, float> { ["0"] = 0.8f } }
            };
            SimpleMotorFrameCodec.ApplyFramesToLayer(layer, TimelineViewModel.CloneSimpleMotorFrames(oldFrames));
            float preFrameDecay = layer.Envelope.DecayMs;
            float preFrameRelease = layer.Envelope.ReleaseMs;

            tl.CommitLayerResizeUndoable(layer, preFrameDecay, preFrameRelease, 240f, 0f, oldFrames, newFrames);
            Assert.Equal(240f, layer.Envelope.AttackMs + layer.Envelope.DecayMs, 2);
            Assert.True(SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var afterResize));
            Assert.Equal(240f, afterResize[0].DurationMs, 2);

            mainVm.Undo();
            Assert.Equal(preFrameDecay, layer.Envelope.DecayMs, 2);
            Assert.True(SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var afterUndo));
            Assert.Equal(100f, afterUndo[0].DurationMs, 2);

            tl.EditableTempoBpm = 500m;
            Assert.Equal(300f, tl.TempoBpm, 1);
            tl.EditableTempoBpm = 5m;
            Assert.Equal(20f, tl.TempoBpm, 1);

            tl.TotalDurationMs = 1500f;
            tl.EditableLoopStartMs = 400m;
            tl.EditableLoopEndMs = 900m;
            Assert.Equal(400f, tl.LoopStartMs, 1);
            Assert.Equal(900f, tl.LoopEndMs, 1);
            tl.EditableLoopStartMs = 1200m;
            Assert.True(tl.LoopStartMs <= tl.LoopEndMs - 10f);
        }

        [Fact]
        public void ViewportViewModel_HasHybridModality_TrueForStandaloneTrueGear()
        {
            var vp = new ViewportViewModel();
            vp.SelectedOverlayId = "bhaptics_x40";
            vp.SelectedSecondaryOverlayId = "none";
            Assert.False(vp.HasHybridModality);

            vp.SelectedOverlayId = "truegear_vest";
            Assert.True(vp.HasHybridModality);

            vp.SelectedOverlayId = "bhaptics_x40";
            Assert.False(vp.HasHybridModality);
            vp.SelectedSecondaryOverlayId = "owo_skin";
            Assert.True(vp.HasHybridModality);
        }

        [Fact]
        public void MainWindowViewModel_HasUnsavedChanges_TracksEditsAndResetsOnSaveAndNew()
        {
            string tempProj = Path.Combine(Path.GetTempPath(), $"lh_dirty_{Guid.NewGuid():N}.lhfxproj");
            try
            {
                using var vm = new MainWindowViewModel(new RecordingDispatcher());
                Assert.False(vm.HasUnsavedChanges);
                Assert.DoesNotContain("*", vm.WindowTitle);

                vm.InspectorVM.EffectId = "dirty_test_fx";
                Assert.True(vm.HasUnsavedChanges);
                Assert.EndsWith(" *", vm.WindowTitle);

                vm.SaveProject(tempProj);
                Assert.False(vm.HasUnsavedChanges);
                Assert.True(vm.HasSavedProjectPath);
                Assert.DoesNotContain("*", vm.WindowTitle);

                vm.TimelineVM.AddNewVibroLayer();
                Assert.True(vm.HasUnsavedChanges);

                vm.NewProject();
                Assert.False(vm.HasUnsavedChanges);
                Assert.False(vm.HasSavedProjectPath);
            }
            finally
            {
                if (File.Exists(tempProj)) File.Delete(tempProj);
            }
        }

        [Fact]
        public void MainWindowViewModel_SendPreviewFrame_StaticEffectNotAttenuatedByUnboundTelemetry()
        {
            var recorder = new RecordingDispatcher();
            using var vm = new MainWindowViewModel(recorder);
            vm.LiveAuditionOnEdit = true;

            // Switch telemetry simulator to Full HP preset (CalculatedEnergy drops to 0.20).
            vm.TelemetryVM.ApplyPresetFullHealth();
            Assert.Equal(0.20f, vm.TelemetryVM.CalculatedEnergy, 2);

            var layer = vm.TimelineVM.Layers[0];
            layer.TimeOffsetMs = 0f;
            layer.ZoneHint = "Head";
            layer.Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 200f, SustainLevel = 1.0f, ReleaseMs = 0f, CurveType = "linear" };
            layer.Parameters = new Dictionary<string, object>
            {
                ["intensity"] = 1.0f,
                ["sharpness"] = 0.85f,
                ["base_freq_hz"] = 210.0f,
                ["freq_glide_hz"] = -60.0f,
                ["wave_shape"] = "square",
                ["spread_radius"] = 0.35f,
                ["active_braking"] = true
            };
            uint layerHash = SafeHapticIpcClient.ComputePreviewLayerHash(layer.Id);

            recorder.Packets.Clear();
            vm.TimelineVM.CurrentTimeMs = 10f;
            vm.ViewportVM.SetHitPosition(new Vector3(0f, 0.2f, 1.0f));

            var pkt = recorder.Packets.Last(p => p.effect_hash == layerHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(1.0f, pkt.energy, 2);
            Assert.Equal(0.85f, pkt.attack_sharpness, 2);
            Assert.Equal(210.0f, pkt.base_freq_hz, 1);
            Assert.Equal(-60.0f, pkt.freq_glide_hz, 1);
            Assert.Equal(LH_WaveShape.Square, pkt.wave_shape);
            Assert.Equal(0.35f, pkt.spread_radius, 2);
            Assert.Equal(LH_ZoneHint.Head, pkt.zone_hint);
            Assert.True(pkt.flags.HasFlag(LH_Flags.Headshot));
            Assert.True(pkt.flags.HasFlag(LH_Flags.ActiveBraking));
            Assert.True(pkt.flags.HasFlag(LH_Flags.SuppressEms));
            Assert.True(pkt.flags.HasFlag(LH_Flags.ReplaceByHash));
            Assert.True(pkt.flags.HasFlag(LH_Flags.BypassLimiter));

            // Now bind dynamic_energy -> energy must scale dynamically with LastDamage.
            vm.TelemetryVM.CustomFormulaInput = "Clamp(last_damage / 100.0, 0.1, 1.5)";
            vm.TelemetryVM.LastDamage = 50f;
            vm.TelemetryVM.BindCustomFormulaAsDynamicEnergy();

            recorder.Packets.Clear();
            vm.ViewportVM.SetHitPosition(new Vector3(0f, 0.25f, 1.0f));
            var dynPkt = recorder.Packets.Last(p => p.effect_hash == layerHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(0.50f, dynPkt.energy, 2);
        }

        [Fact]
        public void MainWindowViewModel_SendPreviewFrame_EmsSafetyAndMotorFramesSpread()
        {
            var recorder = new RecordingDispatcher();
            using var vm = new MainWindowViewModel(recorder);
            vm.LiveAuditionOnEdit = true;

            // 1. EMS layer at 20 uC stays unclipped; 400 us clamps to 0.625 (25 uC cap).
            var ems = new LhfxLayer
            {
                Id = "arm_ems_test",
                Modality = "ems",
                ZoneHint = "ArmRight",
                Enabled = true,
                TimeOffsetMs = 0f,
                IsSolo = true,
                Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 200f, SustainLevel = 1.0f, ReleaseMs = 0f, CurveType = "linear" },
                Parameters = new Dictionary<string, object>
                {
                    ["intensity"] = 0.8f,
                    ["frequency_hz"] = 85.0f,
                    ["pulse_width_us"] = 250
                }
            };
            vm.TimelineVM.Layers.Add(ems);
            uint emsHash = SafeHapticIpcClient.ComputePreviewLayerHash(ems.Id);

            recorder.Packets.Clear();
            vm.TimelineVM.CurrentTimeMs = 15f;
            vm.ViewportVM.SetHitPosition(new Vector3(0f, 0.2f, 1.0f));

            var emsOk = recorder.Packets.Last(p => p.effect_hash == emsHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(0.8f, emsOk.energy, 2);
            Assert.Equal(85.0f, emsOk.base_freq_hz, 1);
            Assert.Equal(LH_ZoneHint.ArmRight, emsOk.zone_hint);
            Assert.True(emsOk.flags.HasFlag(LH_Flags.PreferEms | LH_Flags.SuppressVibro));

            ems.Parameters["pulse_width_us"] = 400;
            recorder.Packets.Clear();
            vm.ViewportVM.SetHitPosition(new Vector3(0f, 0.21f, 1.0f));
            var emsClamped = recorder.Packets.Last(p => p.effect_hash == emsHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(0.625f, emsClamped.energy, 3);

            // 2. Explicit motor_frames layer preserves centroid & cluster spread instead of ViewportVM.SpreadRadius.
            ems.IsSolo = false;
            var mfLayer = new LhfxLayer
            {
                Id = "mf_cluster",
                Modality = "vibro",
                Enabled = true,
                TimeOffsetMs = 0f,
                IsSolo = true,
                DeviceFilter = new List<string> { "bhaptics_x40" },
                Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 200f, SustainLevel = 1f, ReleaseMs = 0f },
                Parameters = new Dictionary<string, object> { ["base_freq_hz"] = 180f }
            };
            SimpleMotorFrameCodec.ApplyFramesToLayer(mfLayer, new List<SimpleMotorFrame>
            {
                new()
                {
                    StartMs = 0f,
                    DurationMs = 200f,
                    MotorIntensities = new Dictionary<string, float> { ["0"] = 0.9f, ["3"] = 0.9f }
                }
            });
            vm.TimelineVM.Layers.Add(mfLayer);
            vm.ViewportVM.SpreadRadius = 2.10f; // deliberately far from cluster spread
            uint mfHash = SafeHapticIpcClient.ComputePreviewLayerHash(mfLayer.Id);

            var x40 = HardwareTopologyPresets.CreateById("bhaptics_x40");
            var a0 = x40.First(a => a.Index == 0);
            var a3 = x40.First(a => a.Index == 3);
            Vector3 expectedCentroid = (a0.PositionTcs + a3.PositionTcs) * 0.5f;
            float expectedSpread = Math.Clamp(Vector3.Distance(expectedCentroid, a0.PositionTcs), 0.08f, 0.50f);

            recorder.Packets.Clear();
            vm.ViewportVM.SetHitPosition(new Vector3(0.5f, 0.5f, -0.5f));
            var mfPkt = recorder.Packets.Last(p => p.effect_hash == mfHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(expectedCentroid.X, mfPkt.entry_pos_x, 2);
            Assert.Equal(expectedCentroid.Y, mfPkt.entry_pos_y, 2);
            Assert.Equal(expectedSpread, mfPkt.spread_radius, 2);
            Assert.NotEqual(2.10f, mfPkt.spread_radius, 2);
        }

        [Fact]
        public void MainWindowViewModel_TrajectoryDurationParity_BetweenPreviewAndExport()
        {
            string tempLhfx = Path.Combine(Path.GetTempPath(), $"lh_traj_{Guid.NewGuid():N}.lhfx");
            try
            {
                var recorder = new RecordingDispatcher();
                using var vm = new MainWindowViewModel(recorder);
                var layer = vm.TimelineVM.Layers[0];
                layer.TimeOffsetMs = 0f;
                layer.Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 600f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" };

                vm.ViewportVM.TrajectoryPoints.Clear();
                vm.ViewportVM.TrajectoryPoints.Add(new Vector3(-0.6f, 0.5f, 0.8f));
                vm.ViewportVM.TrajectoryPoints.Add(new Vector3(0.6f, -0.2f, 0.8f));

                // At t=300 ms of a 600 ms layer, preview should be halfway along the spline.
                vm.TimelineVM.CurrentTimeMs = 300f;
                vm.TimelineVM.PlayheadScrubbed += (_, _) => { };
                vm.TimelineVM.ScrubTo(300f);
                Assert.InRange(vm.ViewportVM.HitX, -0.15f, 0.15f);

                vm.ExportLhfx(tempLhfx);
                var exported = LhfxSerializer.DeserializeFromFile(tempLhfx);
                Assert.NotNull(exported.Spatial?.Keyframes);
                Assert.True(exported.Spatial!.Keyframes!.Count >= 2);
                Assert.Equal(600f, exported.Spatial.Keyframes[^1].TimeMs, 1);
            }
            finally
            {
                if (File.Exists(tempLhfx)) File.Delete(tempLhfx);
            }
        }

        [Fact]
        public async Task LivePreviewRunner_HybridEffect_MatchesConfiguredZonesFlagsFreqAndUdpLoopback()
        {
            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "hybrid_fidelity_test", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { DefaultPosition = new LhfxPosition(0f, 0.3f, 0.8f), SpreadRadius = 0.22f },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "chest_vibro",
                        Modality = "vibro",
                        ZoneHint = "Torso",
                        Enabled = true,
                        TimeOffsetMs = 0f,
                        Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 80f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = 0.9f,
                            ["sharpness"] = 0.85f,
                            ["base_freq_hz"] = 185f,
                            ["freq_glide_hz"] = -40f,
                            ["wave_shape"] = "square",
                            ["active_braking"] = true
                        }
                    },
                    new()
                    {
                        Id = "arm_ems",
                        Modality = "ems",
                        ZoneHint = "ArmRight",
                        Enabled = true,
                        TimeOffsetMs = 0f,
                        Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 80f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = 0.8f,
                            ["frequency_hz"] = 70f,
                            ["pulse_width_us"] = 220
                        }
                    }
                }
            };

            using var udpReceiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            udpReceiver.Client.ReceiveTimeout = 1000;
            int port = ((IPEndPoint)udpReceiver.Client.LocalEndPoint!).Port;

            var runner = new LivePreviewRunner();
            var res = await runner.PlayAsync(asset, transport: "udp", udpHost: "127.0.0.1", udpPort: port, maxDurationMs: 200);
            Assert.True(res.IsConnected);
            Assert.True(res.StoppedCleanly);
            Assert.False(res.EmsSafetyTrimmed);

            var received = new List<LH_EventPacket>();
            var remote = new IPEndPoint(IPAddress.Any, 0);
            while (udpReceiver.Available > 0)
            {
                byte[] bytes = udpReceiver.Receive(ref remote);
                Assert.Equal(64, bytes.Length);
                received.Add(MemoryMarshal.Read<LH_EventPacket>(bytes));
            }

            uint vibroHash = SafeHapticIpcClient.ComputePreviewLayerHash("chest_vibro");
            uint emsHash = SafeHapticIpcClient.ComputePreviewLayerHash("arm_ems");

            var vibroPkt = received.First(p => p.effect_hash == vibroHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(LH_ZoneHint.Torso, vibroPkt.zone_hint);
            Assert.Equal(LH_WaveShape.Square, vibroPkt.wave_shape);
            Assert.Equal(185f, vibroPkt.base_freq_hz, 1);
            Assert.Equal(-40f, vibroPkt.freq_glide_hz, 1);
            Assert.Equal(0.9f, vibroPkt.energy, 2);
            Assert.True(vibroPkt.flags.HasFlag(LH_Flags.SuppressEms | LH_Flags.ActiveBraking));

            var emsPkt = received.First(p => p.effect_hash == emsHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(LH_ZoneHint.ArmRight, emsPkt.zone_hint);
            Assert.Equal(70f, emsPkt.base_freq_hz, 1);
            Assert.Equal(0.8f, emsPkt.energy, 2);
            Assert.True(emsPkt.flags.HasFlag(LH_Flags.PreferEms | LH_Flags.SuppressVibro));

            Assert.Contains(received, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == vibroHash);
            Assert.Contains(received, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == emsHash);
        }

        [Fact]
        public async Task McpStdioServer_Negotiates20250618_AndHandlesResourceTemplatesList()
        {
            var server = new McpStdioServer(new LibreHapticsMcpTools().BuildRegistry());

            string initReq = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""";
            string? initResp = await server.ProcessLineAsync(initReq);
            Assert.NotNull(initResp);
            using var initDoc = JsonDocument.Parse(initResp!);
            Assert.Equal("2025-06-18", initDoc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

            string tplReq = """{"jsonrpc":"2.0","id":2,"method":"resources/templates/list","params":{}}""";
            string? tplResp = await server.ProcessLineAsync(tplReq);
            Assert.NotNull(tplResp);
            using var tplDoc = JsonDocument.Parse(tplResp!);
            Assert.Equal(0, tplDoc.RootElement.GetProperty("result").GetProperty("resourceTemplates").GetArrayLength());
        }

        [Fact]
        public void MainWindowViewModel_StoppedEditing_NeverDispatchesHardwarePacketsByDefault()
        {
            var recorder = new RecordingDispatcher();
            using var vm = new MainWindowViewModel(recorder);
            Assert.False(vm.LiveAuditionOnEdit);

            recorder.Packets.Clear();

            // Inspector edits while stopped
            vm.InspectorVM.Intensity = 0.65f;
            vm.InspectorVM.DecayMs = 150f;
            vm.InspectorVM.BaseFreqHz = 215f;
            vm.InspectorVM.LayerId = "edited_layer";
            vm.InspectorVM.ZoneHint = "Head";
            vm.InspectorVM.FlushPendingHistoryCommand();

            // Timeline layer mutations & Undo/Redo while stopped
            vm.TimelineVM.AddNewVibroLayer();
            var added = vm.TimelineVM.SelectedLayer!;
            vm.TimelineVM.CommitLayerMoveUndoable(added, added.TimeOffsetMs, 120f);
            vm.TimelineVM.CommitLayerResizeUndoable(added, added.Envelope.DecayMs, added.Envelope.ReleaseMs, 260f, 30f);
            vm.TimelineVM.DeleteLayer(added);
            vm.Undo();
            vm.Redo();

            // Viewport, overlay, gizmo, ortho, hit-point & spread edits while stopped
            vm.ViewportVM.SelectedOverlayId = "truegear_vest";
            vm.ViewportVM.ShowBallisticTrajectory = false;
            vm.ViewportVM.IsOrthographic = true;
            vm.ViewportVM.SetHitPosition(new Vector3(0.25f, 0.35f, 1.0f));
            vm.ViewportVM.SpreadRadius = 0.45f;
            vm.ViewportVM.CreateDemoCutTrajectory();

            // Telemetry edits & bindings while stopped
            vm.TelemetryVM.LastDamage = 90f;
            vm.TelemetryVM.CustomFormulaInput = "Clamp($energy * 0.8, 0.1, 1.5)";
            vm.TelemetryVM.BindCustomFormulaAsDynamicEnergy();

            // Transport jumps & stop while stopped
            vm.TimelineVM.JumpToEnd();
            vm.TimelineVM.JumpToStart();
            vm.TimelineVM.Stop();

            Assert.Empty(recorder.Packets);
            Assert.InRange(vm.ViewportVM.CurrentEnergy, 0f, 2f);
        }

        [Fact]
        public void MainWindowViewModel_PlaybackStartAndStop_DispatchesOnlyWhilePlayingWithoutGhostPulse()
        {
            var recorder = new RecordingDispatcher();
            using var vm = new MainWindowViewModel(recorder);
            var layer = vm.TimelineVM.Layers[0];
            layer.TimeOffsetMs = 0f;
            layer.Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 250f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" };
            layer.Parameters["intensity"] = 0.8f;
            vm.InspectorVM.BindLayer(layer);
            uint layerHash = SafeHapticIpcClient.ComputePreviewLayerHash(layer.Id);

            recorder.Packets.Clear();
            vm.TimelineVM.JumpToStart();
            Assert.Empty(recorder.Packets);

            // Starting playback immediately emits active layer packet at t=0.
            vm.TimelineVM.TogglePlay();
            Assert.True(vm.TimelineVM.IsPlaying);
            var startPkt = recorder.Packets.Last(p => p.effect_hash == layerHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(0.8f, startPkt.energy, 2);

            // Editing intensity while playing updates live output immediately.
            recorder.Packets.Clear();
            vm.InspectorVM.Intensity = 0.45f;
            var liveUpdatedPkt = recorder.Packets.Last(p => p.effect_hash == layerHash && !p.flags.HasFlag(LH_Flags.StopByHash));
            Assert.Equal(0.45f, liveUpdatedPkt.energy, 2);

            // Stopping playback emits StopByHash ONLY — zero trailing fallback packets.
            recorder.Packets.Clear();
            vm.TimelineVM.Stop();
            Assert.False(vm.TimelineVM.IsPlaying);
            Assert.NotEmpty(recorder.Packets);
            Assert.All(recorder.Packets, p => Assert.True(p.flags.HasFlag(LH_Flags.StopByHash)));
            Assert.Contains(recorder.Packets, p => p.effect_hash == layerHash);
        }

        [Fact]
        public void MainWindowViewModel_LiveAuditionOnEdit_AuditionsHitPointAndScrub_SilentOnNonAuditionEdits()
        {
            var recorder = new RecordingDispatcher();
            using var vm = new MainWindowViewModel(recorder);
            var layer = vm.TimelineVM.Layers[0];
            layer.TimeOffsetMs = 0f;
            layer.Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 200f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" };
            uint layerHash = SafeHapticIpcClient.ComputePreviewLayerHash(layer.Id);

            vm.LiveAuditionOnEdit = true;
            recorder.Packets.Clear();

            // Non-audition edits remain silent even when Live Edit is enabled.
            vm.ViewportVM.SelectedOverlayId = "bhaptics_x16";
            vm.ViewportVM.ShowSplineTrajectory = false;
            vm.ViewportVM.IsOrthographic = true;
            vm.InspectorVM.Intensity = 0.7f;
            Assert.Empty(recorder.Packets);

            // Direct hit-point drag and scrubbing DO audition when Live Edit is enabled.
            vm.ViewportVM.SetHitPosition(new Vector3(0f, 0.3f, 1.0f));
            Assert.Contains(recorder.Packets, p => !p.flags.HasFlag(LH_Flags.StopByHash));

            recorder.Packets.Clear();
            vm.TimelineVM.ScrubTo(20f);
            Assert.Contains(recorder.Packets, p => p.effect_hash == layerHash && !p.flags.HasFlag(LH_Flags.StopByHash));

            // Disabling Live Edit while stopped emits StopByHash cleanly for active audition voices.
            recorder.Packets.Clear();
            vm.LiveAuditionOnEdit = false;
            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == layerHash);
        }

        [Fact]
        public void MainWindow_PlaybackStreaming_BoundsDecayMsNearLayerEndAndStopsCleanlyAfterLastLayer()
        {
            var recorder = new RecordingDispatcher();
            using var vm = new MainWindowViewModel(recorder);
            vm.TimelineVM.TotalDurationMs = 2000f;
            vm.TimelineVM.LoadLayers(new[]
            {
                new LhfxLayer
                {
                    Id = "layer_early",
                    Modality = "vibro",
                    Enabled = true,
                    TimeOffsetMs = 0f,
                    Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 340f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" },
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f, ["base_freq_hz"] = 180f }
                },
                new LhfxLayer
                {
                    Id = "layer_late",
                    Modality = "vibro",
                    Enabled = true,
                    TimeOffsetMs = 40f,
                    Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 380f, SustainLevel = 1f, ReleaseMs = 300f, CurveType = "linear" },
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.9f, ["base_freq_hz"] = 115f }
                }
            });

            uint hashEarly = SafeHapticIpcClient.ComputePreviewLayerHash("layer_early");
            uint hashLate = SafeHapticIpcClient.ComputePreviewLayerHash("layer_late");

            recorder.Packets.Clear();
            vm.TimelineVM.JumpToStart();
            vm.TimelineVM.TogglePlay();
            Assert.True(vm.TimelineVM.IsPlaying);

            vm.TimelineVM.ScrubTo(100f);
            var activeAt100 = recorder.Packets.Where(p => !p.flags.HasFlag(LH_Flags.StopByHash)).ToList();
            Assert.NotEmpty(activeAt100);
            Assert.All(activeAt100, p => Assert.InRange(p.decay_ms, 20f, 75f));

            recorder.Packets.Clear();
            vm.TimelineVM.ScrubTo(350f);
            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashEarly);
            Assert.Contains(recorder.Packets, p => !p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashLate && p.decay_ms <= 75f);

            recorder.Packets.Clear();
            vm.TimelineVM.ScrubTo(700f);
            var lateTailPkt = recorder.Packets.Last(p => !p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashLate);
            Assert.True(lateTailPkt.decay_ms <= 35f, $"Expected bounded tail decay <= 35 ms at t=700 ms, got {lateTailPkt.decay_ms} ms");

            recorder.Packets.Clear();
            vm.TimelineVM.ScrubTo(750f);
            Assert.Contains(recorder.Packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashLate);
            Assert.DoesNotContain(recorder.Packets, p => !p.flags.HasFlag(LH_Flags.StopByHash));

            vm.TimelineVM.Stop();
        }

        [Fact]
        public async Task LivePreviewRunner_MultiLayerStaggeredEffect_KeepsPerLayerHashesAndStopsFinishedLayerMidEffect()
        {
            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "staggered_preview_test", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { DefaultPosition = new LhfxPosition(0f, 0.2f, 1.0f), SpreadRadius = 0.25f },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "layer_a",
                        Modality = "vibro",
                        ZoneHint = "Torso",
                        Enabled = true,
                        TimeOffsetMs = 0f,
                        Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 60f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" },
                        Parameters = new Dictionary<string, object> { ["intensity"] = 0.7f, ["base_freq_hz"] = 180f }
                    },
                    new()
                    {
                        Id = "layer_b",
                        Modality = "vibro",
                        ZoneHint = "Torso",
                        Enabled = true,
                        TimeOffsetMs = 40f,
                        Envelope = new LhfxEnvelope { AttackMs = 0f, DecayMs = 100f, SustainLevel = 1f, ReleaseMs = 0f, CurveType = "linear" },
                        Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f, ["base_freq_hz"] = 90f }
                    }
                }
            };

            var recorder = new RecordingDispatcher();
            var runner = new LivePreviewRunner((_, _, _, _) => recorder);
            var res = await runner.PlayAsync(asset, transport: "udp", maxDurationMs: 500);
            Assert.True(res.StoppedCleanly);

            uint hashA = SafeHapticIpcClient.ComputePreviewLayerHash("layer_a");
            uint hashB = SafeHapticIpcClient.ComputePreviewLayerHash("layer_b");

            var activePackets = recorder.Packets.Where(p => !p.flags.HasFlag(LH_Flags.StopByHash)).ToList();
            Assert.NotEmpty(activePackets);
            Assert.DoesNotContain(activePackets, p => p.effect_hash == SafeHapticIpcClient.CreatorPreviewEffectHash);
            Assert.Contains(activePackets, p => p.effect_hash == hashA);
            Assert.Contains(activePackets, p => p.effect_hash == hashB);
            Assert.All(activePackets, p => Assert.InRange(p.decay_ms, 16f, 40f));

            int firstStopAIdx = recorder.Packets.FindIndex(p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashA);
            int lastActiveBIdx = recorder.Packets.FindLastIndex(p => !p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashB);
            Assert.True(firstStopAIdx >= 0, "Expected StopByHash for layer_a");
            Assert.True(lastActiveBIdx >= 0, "Expected active packets for layer_b");
            Assert.True(firstStopAIdx < lastActiveBIdx,
                $"Expected layer_a StopByHash (idx {firstStopAIdx}) before last layer_b active packet (idx {lastActiveBIdx})");
        }
    }
}
