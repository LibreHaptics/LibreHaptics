// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.App.Localization;
using LibreHaptics.Creator.App.Rendering;
using LibreHaptics.Creator.App.Rendering.Overlays;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Core.History;
using LibreHaptics.Creator.Core.IPC;
using LibreHaptics.Creator.Core.Routing;
using LibreHaptics.Creator.Mcp.Protocol;
using LibreHaptics.Creator.Mcp.Services;
using LibreHaptics.Creator.Mcp.Tools;
using Xunit;

namespace LibreHaptics.Tests
{
    [Collection("Localization")]
    public sealed class P2FeatureParityTests
    {
        private static string CreateTempShmFile(out uint ringCapacity)
        {
            ringCapacity = LH_IpcConstants.DefaultRingCapacity;
            string path = Path.Combine(Path.GetTempPath(), $"lh_p2_shm_{Guid.NewGuid():N}.bin");
            using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            fs.SetLength(LH_IpcConstants.TotalMemorySize);
            using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            using var acc = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
            var header = new LH_IPCHeader
            {
                protocol_version = LH_IpcConstants.ProtocolVersion,
                magic_signature = LH_IpcConstants.MagicSignature,
                ring_capacity = ringCapacity,
                ring_head = 0,
                ring_tail = 0,
                dropped_packets = 0,
                pcm_write_head = 0
            };
            acc.Write(0, ref header);
            return path;
        }

        private static List<LH_EventPacket> ReadAllPacketsFromShm(string shmPath)
        {
            var list = new List<LH_EventPacket>();
            using var fs = new FileStream(shmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
            using var acc = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read);
            acc.Read(0, out LH_IPCHeader header);
            for (uint i = 0; i < header.ring_head && i < header.ring_capacity; i++)
            {
                acc.Read(LH_IpcConstants.RingOffset + (long)i * LH_EventPacket.PacketSizeBytes, out LH_EventPacket pkt);
                list.Add(pkt);
            }
            return list;
        }

        private static void WriteTelemetryToShm(string shmPath, LH_DeviceTelemetry tel, bool invalidateMagic = false)
        {
            using var fs = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            using var acc = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
            if (invalidateMagic)
            {
                acc.Write(4, 0u);
            }
            acc.Write(LH_IpcConstants.TelemetryOffset, ref tel);
        }

        [Fact]
        public void SafeHapticIpcClient_EmergencyStop_CancelsCreatorPreviewAndAllTrackedLayerHashes()
        {
            string shmPath = CreateTempShmFile(out _);
            try
            {
                using var client = new SafeHapticIpcClient(shmPath);
                Assert.True(client.TryConnect());

                uint hashA = SafeHapticIpcClient.ComputePreviewLayerHash("layer_vibro_a");
                uint hashB = SafeHapticIpcClient.ComputePreviewLayerHash("layer_ems_b");
                Assert.NotEqual(hashA, hashB);
                Assert.NotEqual(SafeHapticIpcClient.CreatorPreviewEffectHash, hashA);

                var pA = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.2f, 1f), 0.7f, effectHash: hashA);
                var pB = LH_EventPacket.CreateKinetic(new Vector3(-1.4f, 0.35f, 0.25f), 0.5f, effectHash: hashB);
                Assert.True(client.SendPacket(in pA));
                Assert.True(client.SendPacket(in pB));

                client.EmergencyStop();

                var packets = ReadAllPacketsFromShm(shmPath);
                Assert.Contains(packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == SafeHapticIpcClient.CreatorPreviewEffectHash);
                Assert.Contains(packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashA);
                Assert.Contains(packets, p => p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == hashB);
            }
            finally
            {
                if (File.Exists(shmPath)) File.Delete(shmPath);
            }
        }

        [Fact]
        public void ShmTelemetryFormatter_And_MainWindowViewModel_PollAndClearOnInvalidMagic()
        {
            var tel = new LH_DeviceTelemetry
            {
                compositor_version = LH_IpcConstants.ProtocolVersion,
                active_hardware_mask = ShmTelemetryFormatter.MaskBhaptics | ShmTelemetryFormatter.MaskOwo | ShmTelemetryFormatter.MaskTrueGear,
                active_actuator_count = 92,
                mixer_saturation_pct = 37,
                battery_charge_pct = 84,
                estimated_output_latency_ms = 18.0f,
                measured_ipc_latency_us = 12.0f
            };

            Assert.True(ShmTelemetryFormatter.IsPopulated(in tel));
            Assert.Equal("bHaptics+OWO+TrueGear", ShmTelemetryFormatter.FormatHardwareMask(tel.active_hardware_mask));
            string summary = ShmTelemetryFormatter.FormatCompactSummary(in tel);
            Assert.Contains("HW: bHaptics+OWO+TrueGear (92)", summary);
            Assert.Contains("Sat 37%", summary);
            Assert.Contains("Bat 84%", summary);
            Assert.Contains("Out 18 ms", summary);
            Assert.Contains("IPC 12 us", summary);

            string shmPath = CreateTempShmFile(out _);
            try
            {
                WriteTelemetryToShm(shmPath, tel);
                using var shmClient = new SafeHapticIpcClient(shmPath);
                using var vm = new MainWindowViewModel(shmClient);
                vm.PollLiveTelemetry();

                Assert.True(vm.HasLiveTelemetry);
                Assert.Equal("bHaptics+OWO+TrueGear", vm.LiveTelemetryHardwareLabel);
                Assert.Equal(37, vm.LiveTelemetrySaturationPct);
                Assert.Equal(84, vm.LiveTelemetryBatteryPct);
                Assert.Equal(summary, vm.LiveTelemetrySummary);

                // Invalidating magic clears telemetry on next poll.
                WriteTelemetryToShm(shmPath, tel, invalidateMagic: true);
                vm.PollLiveTelemetry();
                Assert.False(vm.HasLiveTelemetry);
                Assert.Equal(string.Empty, vm.LiveTelemetrySummary);
            }
            finally
            {
                if (File.Exists(shmPath)) File.Delete(shmPath);
            }
        }

        [Fact]
        public void MainWindowViewModel_SendPreviewFrame_EmitsWaveShapeAndGlidePerLayer()
        {
            var shmPath = CreateTempShmFile(out _);
            try
            {
                using var client = new SafeHapticIpcClient(shmPath);
                using var vm = new MainWindowViewModel(client);
                vm.LiveAuditionOnEdit = true;
                var layer = vm.TimelineVM.Layers[0];
                layer.Parameters["wave_shape"] = "square";
                layer.Parameters["freq_glide_hz"] = -45.0f;

                vm.TimelineVM.CurrentTimeMs = 12f;
                vm.ViewportVM.SetHitPosition(new Vector3(0.1f, 0.3f, 1.0f));

                var packets = ReadAllPacketsFromShm(shmPath);
                uint layerHash = SafeHapticIpcClient.ComputePreviewLayerHash(layer.Id);
                var active = packets.LastOrDefault(p => p.effect_hash == layerHash && !p.flags.HasFlag(LH_Flags.StopByHash));
                Assert.Equal(LH_WaveShape.Square, active.wave_shape);
                Assert.Equal(-45.0f, active.freq_glide_hz, 2);
            }
            finally
            {
                if (File.Exists(shmPath)) File.Delete(shmPath);
            }
        }

        [Fact]
        public void Inspector_WaveShape_Ballistics_And_DynamicFormulas_PreserveAndUndo()
        {
            var history = new HistoryManager();
            var inspector = new InspectorViewModel(history);
            var layer = new LhfxLayer
            {
                Id = "ballistic_test",
                Modality = "vibro",
                Envelope = new LhfxEnvelope { AttackMs = 2f, DecayMs = 80f, SustainLevel = 0f, ReleaseMs = 0f },
                Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f }
            };
            inspector.BindLayer(layer);

            // Wave shape undo/redo
            inspector.WaveShape = "impulse";
            inspector.FlushPendingHistoryCommand();
            Assert.Equal("impulse", layer.Parameters["wave_shape"]);
            history.Undo();
            Assert.False(layer.Parameters.ContainsKey("wave_shape"));
            history.Redo();
            Assert.Equal("impulse", layer.Parameters["wave_shape"]);

            // Ballistic depth & clear undoable
            inspector.PenetrationDepth = 0.65f;
            inspector.FlushPendingHistoryCommand();
            Assert.Equal(0.65f, Convert.ToSingle(layer.Parameters["penetration_depth"]), 3);
            inspector.ClearBallistics();
            Assert.False(layer.Parameters.ContainsKey("penetration_depth"));
            history.Undo();
            Assert.True(layer.Parameters.ContainsKey("penetration_depth"));

            // Dynamic formulas preserved across unrelated numeric edits and optimizer
            inspector.IntensityFormula = "Clamp($energy * 0.9, 0.1, 1.5)";
            inspector.DecayMsFormula = "Clamp($decay_ms * 1.2, 15, 300)";
            inspector.DurationScaleFormula = "Lerp(0.8, 1.4, $energy)";
            inspector.FlushPendingHistoryCommand();
            Assert.True(inspector.IsLayerFormulaValid);

            inspector.DecayMs = 120f;
            inspector.FlushPendingHistoryCommand();
            Assert.Equal("Clamp($energy * 0.9, 0.1, 1.5)", layer.Parameters["intensity"]);
            Assert.Equal("Clamp($decay_ms * 1.2, 15, 300)", layer.Parameters["decay_ms"]);
            Assert.Equal("Lerp(0.8, 1.4, $energy)", layer.Parameters["duration_scale"]);

            // Invalid formula rejected safely without corrupting stored value
            inspector.IntensityFormula = "Clamp(unclosed";
            Assert.False(inspector.IsLayerFormulaValid);
            Assert.Equal("Clamp($energy * 0.9, 0.1, 1.5)", layer.Parameters["intensity"]);

            // Optimizer preserves P2 dynamic parameters
            var asset = new LhfxAsset
            {
                Metadata = new LhfxMetadata { Id = "dyn_test", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial(),
                Layers = new List<LhfxLayer> { layer }
            };
            var optimized = LhfxAssetOptimizer.OptimizeAndValidate(asset);
            Assert.Equal("Clamp($decay_ms * 1.2, 15, 300)", optimized.Layers[0].Parameters["decay_ms"]);
            Assert.Equal("Lerp(0.8, 1.4, $energy)", optimized.Layers[0].Parameters["duration_scale"]);
            inspector.Dispose();
        }

        [Fact]
        public void TelemetrySimulator_PacketVariables_EvaluateLive()
        {
            var vm = new TelemetrySimulatorViewModel();
            vm.ApplyPresetDynamicPacketHit();

            Assert.True(vm.IsFormulaValid);
            Assert.Equal(1.2f, vm.CurrentContext.GetVariable("energy"), 3);
            Assert.Equal(0.90f, vm.CurrentContext.GetVariable("sharpness"), 3);
            Assert.Equal(0.35f, vm.CurrentContext.GetVariable("spread"), 3);
            Assert.Equal(110f, vm.CurrentContext.GetVariable("decay_ms"), 2);
            Assert.Equal(160f, vm.CurrentContext.GetVariable("base_freq_hz"), 2);
            // Clamp(1.2 * 0.85 + 0.9 * 0.25, 0.1, 1.5) = 1.245
            Assert.Equal(1.245f, vm.CalculatedEnergy, 3);
        }

        [Fact]
        public void MultiDevicePreviewRouter_MatchesPlayerSmartOffloadAndSmartCrossoverRules()
        {
            var x40 = HardwareOverlayDefinitions.CreateBhapticsX40();
            var armL = HardwareOverlayDefinitions.CreateBhapticsTactosyLeft();
            var owo = HardwareOverlayDefinitions.CreateOwoSkin();

            var covX40 = MultiDevicePreviewRouter.ComputeTopologyCoverage(x40);
            var covArmL = MultiDevicePreviewRouter.ComputeTopologyCoverage(armL);
            var covOwo = MultiDevicePreviewRouter.ComputeTopologyCoverage(owo);

            // 1. SmartOffload vs AlwaysMirror on ArmLeft hit with X40 + Tactosy Left
            var armPkt = LH_EventPacket.CreateKinetic(new Vector3(-1.40f, 0.35f, 0.25f), 0.9f, 0.8f, zone: LH_ZoneHint.ArmLeft, spreadRadius: 0.25f);
            var offloadPolicy = new MultiDeviceRoutingPolicy(ZoneFallbackMode.SmartOffload, HybridModalityMode.SmartCrossover);
            var offloadCtx = MultiDevicePreviewRouter.BuildContext(new[] { covX40, covArmL }, in offloadPolicy);
            float[] x40Offload = new float[x40.Count];
            float[] armOffload = new float[armL.Count];
            MultiDevicePreviewRouter.CalculateRoutedGains(in armPkt, false, x40, in covX40, in offloadCtx, in offloadPolicy, x40Offload);
            MultiDevicePreviewRouter.CalculateRoutedGains(in armPkt, false, armL, in covArmL, in offloadCtx, in offloadPolicy, armOffload);
            Assert.Equal(0f, x40Offload.Max());
            Assert.True(armOffload.Max() > 0.5f);

            var mirrorPolicy = new MultiDeviceRoutingPolicy(ZoneFallbackMode.AlwaysMirror, HybridModalityMode.SmartCrossover);
            var mirrorCtx = MultiDevicePreviewRouter.BuildContext(new[] { covX40, covArmL }, in mirrorPolicy);
            float[] x40Mirror = new float[x40.Count];
            MultiDevicePreviewRouter.CalculateRoutedGains(in armPkt, false, x40, in covX40, in mirrorCtx, in mirrorPolicy, x40Mirror);
            Assert.True(x40Mirror.Max() > 0.1f);

            // StrictZones suppresses torso fallback even without an accessory
            var strictPolicy = new MultiDeviceRoutingPolicy(ZoneFallbackMode.StrictZones, HybridModalityMode.SmartCrossover);
            var strictCtx = MultiDevicePreviewRouter.BuildContext(new[] { covX40 }, in strictPolicy);
            float[] x40Strict = new float[x40.Count];
            MultiDevicePreviewRouter.CalculateRoutedGains(in armPkt, false, x40, in covX40, in strictCtx, in strictPolicy, x40Strict);
            Assert.Equal(0f, x40Strict.Max());

            // 2. SmartCrossover / ExclusiveSplit / LayeredBoost / AntiTetanusFallback on X40 + OWO torso hit
            var sharpHit = LH_EventPacket.CreateKinetic(new Vector3(0.25f, 0.40f, 1.0f), 0.9f, 0.9f, zone: LH_ZoneHint.Torso, spreadRadius: 0.25f);
            var softHit = LH_EventPacket.CreateKinetic(new Vector3(0.25f, 0.40f, 1.0f), 0.15f, 0.2f, zone: LH_ZoneHint.Torso, spreadRadius: 0.25f);

            var crossCtx = MultiDevicePreviewRouter.BuildContext(new[] { covX40, covOwo }, in offloadPolicy);
            var dSharpX40 = MultiDevicePreviewRouter.ResolveVoiceRouting(in sharpHit, false, in covX40, in crossCtx, in offloadPolicy);
            var dSharpOwo = MultiDevicePreviewRouter.ResolveVoiceRouting(in sharpHit, false, in covOwo, in crossCtx, in offloadPolicy);
            Assert.Equal(0.40f, dSharpX40.VibroScale, 3);
            Assert.True(dSharpOwo.AllowEmsOnDevice);

            var dSoftX40 = MultiDevicePreviewRouter.ResolveVoiceRouting(in softHit, false, in covX40, in crossCtx, in offloadPolicy);
            var dSoftOwo = MultiDevicePreviewRouter.ResolveVoiceRouting(in softHit, false, in covOwo, in crossCtx, in offloadPolicy);
            Assert.Equal(1.0f, dSoftX40.VibroScale, 3);
            Assert.False(dSoftOwo.AllowEmsOnDevice);

            var splitPolicy = new MultiDeviceRoutingPolicy(ZoneFallbackMode.SmartOffload, HybridModalityMode.ExclusiveSplit);
            var splitCtx = MultiDevicePreviewRouter.BuildContext(new[] { covX40, covOwo }, in splitPolicy);
            Assert.Equal(0.0f, MultiDevicePreviewRouter.ResolveVoiceRouting(in sharpHit, false, in covX40, in splitCtx, in splitPolicy).VibroScale, 3);

            var boostPolicy = new MultiDeviceRoutingPolicy(ZoneFallbackMode.SmartOffload, HybridModalityMode.LayeredBoost);
            var boostCtx = MultiDevicePreviewRouter.BuildContext(new[] { covX40, covOwo }, in boostPolicy);
            Assert.Equal(1.0f, MultiDevicePreviewRouter.ResolveVoiceRouting(in sharpHit, false, in covX40, in boostCtx, in boostPolicy).VibroScale, 3);

            var restingCtx = MultiDevicePreviewRouter.BuildContext(new[] { covX40, covOwo }, in offloadPolicy, isAntiTetanusResting: true);
            var dRestX40 = MultiDevicePreviewRouter.ResolveVoiceRouting(in sharpHit, false, in covX40, in restingCtx, in offloadPolicy);
            var dRestOwo = MultiDevicePreviewRouter.ResolveVoiceRouting(in sharpHit, false, in covOwo, in restingCtx, in offloadPolicy);
            Assert.Equal(1.0f, dRestX40.VibroScale, 3);
            Assert.False(dRestOwo.AllowEmsOnDevice);

            // Viewport secondary overlay projects and calculates routed gains cleanly
            var viewport = new HapticTcsViewportControl();
            viewport.SetOverlay("bhaptics_x40");
            viewport.SetSecondaryOverlay("bhaptics_tactosy_left");
            viewport.CurrentHitPosition = new Vector3(-1.40f, 0.35f, 0.25f);
            viewport.CurrentSpreadRadius = 0.25f;
            viewport.RecalculateActuatorGains();
            Assert.Equal(3, viewport.SecondaryActuatorVisualPositions.Count);
            Assert.True(viewport.SecondaryActuatorGains.Max() > 0.5f);
            Assert.Equal(0f, viewport.PrimaryActuatorGains.Max());
        }

        [Fact]
        public async Task McpSimulationEngine_DynamicFormulas_WaveTexture_Ballistics_And_MultiDevice()
        {
            var engine = new HapticSimulationEngine();

            // 1. Dynamic packet formulas + per-layer bindings
            var dynAsset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "dyn_pkt", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { SpreadRadius = 0.45f },
                TelemetryBindings = new Dictionary<string, string>
                {
                    ["layers.main_hit.sharpness"] = "Clamp($sharpness, 0.2, 1.0)"
                },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "main_hit",
                        Modality = "vibro",
                        Envelope = new LhfxEnvelope { AttackMs = 2f, DecayMs = 100f, SustainLevel = 0f, ReleaseMs = 0f, CurveType = "linear" },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = "Clamp($energy * 0.5, 0.1, 1.0)",
                            ["decay_ms"] = "Clamp($decay_ms * 1.5, 20, 400)",
                            ["duration_scale"] = "1.0",
                            ["pos_x"] = "0.0",
                            ["pos_y"] = "0.4",
                            ["pos_z"] = "1.0"
                        }
                    }
                }
            };

            var pkt = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.4f, 1f), energy: 1.0f, sharpness: 0.92f, baseFreqHz: 150f, decayMs: 120f, spreadRadius: 0.2f);
            var dynReport = engine.Simulate(dynAsset, new HapticSimulationRequest(OverlayId: "bhaptics_x40", StepMs: 10, IncomingPacket: pkt));
            Assert.True(dynReport.GlobalPeakEnergy > 0.1f);
            Assert.Equal(0.92f, dynReport.EvaluatedTelemetryBindings["layers.main_hit.sharpness"], 2);

            // 2. WaveTextureModulator differentiates square vs sine on >= 80 ms clip
            LhfxAsset MakeWaveAsset(string shape) => new()
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "wave_" + shape, TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { DefaultPosition = new LhfxPosition(0.25f, 0.4f, 1f), SpreadRadius = 0.45f },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "w",
                        Modality = "vibro",
                        Envelope = new LhfxEnvelope { AttackMs = 5f, DecayMs = 200f, SustainLevel = 0.8f, ReleaseMs = 20f, CurveType = "linear" },
                        Parameters = new Dictionary<string, object> { ["intensity"] = 1.0f, ["base_freq_hz"] = 120f, ["wave_shape"] = shape }
                    }
                }
            };
            var sineReport = engine.Simulate(MakeWaveAsset("sine"), new HapticSimulationRequest(StepMs: 10));
            var squareReport = engine.Simulate(MakeWaveAsset("square"), new HapticSimulationRequest(StepMs: 10));
            Assert.Contains(
                Enumerable.Range(0, Math.Min(sineReport.TimelineSamples.Count, squareReport.TimelineSamples.Count)),
                i => MathF.Abs(sineReport.TimelineSamples[i].PeakVibroGain - squareReport.TimelineSamples[i].PeakVibroGain) > 0.05f);

            // 3. C.2 ballistic exit wave synthesizes secondary voice on back actuators
            var ballisticAsset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "rifle_pierce", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { DefaultPosition = new LhfxPosition(0f, 0.4f, 1f), SpreadRadius = 0.20f },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "entry",
                        Modality = "vibro",
                        Envelope = new LhfxEnvelope { AttackMs = 2f, DecayMs = 60f, SustainLevel = 0f, ReleaseMs = 0f },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = 1.0f,
                            ["penetration_depth"] = 0.85f,
                            ["exit_dir_x"] = 0f,
                            ["exit_dir_y"] = 0f,
                            ["exit_dir_z"] = -1f
                        }
                    }
                }
            };
            var balReport = engine.Simulate(ballisticAsset, new HapticSimulationRequest(OverlayId: "bhaptics_x40", StepMs: 10));
            Assert.Equal(1, balReport.BallisticSecondaryVoiceCount);
            Assert.Contains(balReport.TopActuators, a => !a.IsFront);

            // 4. Multi-device MCP tool call returns routingSummary & perDeviceSummaries
            var server = new McpStdioServer(new LibreHapticsMcpTools().BuildRegistry());
            string armAssetJson = LhfxSerializer.Serialize(new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "arm_hit", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { DefaultPosition = new LhfxPosition(-1.40f, 0.35f, 0.25f), SpreadRadius = 0.25f },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "arm_layer",
                        Modality = "vibro",
                        ZoneHint = "ArmLeft",
                        Envelope = new LhfxEnvelope { AttackMs = 2f, DecayMs = 80f, SustainLevel = 0f, ReleaseMs = 0f },
                        Parameters = new Dictionary<string, object> { ["intensity"] = 0.9f }
                    }
                }
            });

            string req = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new
                {
                    name = "lhfx_simulate_hvbap",
                    arguments = new
                    {
                        lhfxJson = armAssetJson,
                        overlayIds = new[] { "bhaptics_x40", "bhaptics_tactosy_left" },
                        routingPolicy = new { zoneFallback = "SmartOffload", hybridModality = "SmartCrossover" },
                        packetTelemetry = new { energy = 1.0f, sharpness = 0.8f, decayMs = 80f }
                    }
                }
            });

            string? resp = await server.ProcessLineAsync(req);
            Assert.NotNull(resp);
            using var outer = JsonDocument.Parse(resp!);
            string payloadText = outer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            using var payload = JsonDocument.Parse(payloadText);
            Assert.Contains("Offloaded", payload.RootElement.GetProperty("routingSummary").GetString());
            Assert.Equal(2, payload.RootElement.GetProperty("perDeviceSummaries").GetArrayLength());
        }

        [Fact]
        public void TactosySingleArmOverlays_And_AllAxamlTooltips_HaveLocalizationAndHelpParity()
        {
            Assert.Equal(3, HardwareOverlayDefinitions.CreateById("bhaptics_tactosy_left").Count);
            Assert.Equal(3, HardwareOverlayDefinitions.CreateById("tactosy_right").Count);
            Assert.Equal(6, HardwareOverlayDefinitions.CreateById("bhaptics_tactosy2_left").Count);
            Assert.Equal(6, HardwareOverlayDefinitions.CreateById("tactosy2_right").Count);
            Assert.All(HardwareOverlayDefinitions.CreateById("bhaptics_tactosy_left"), a => Assert.Equal(LH_ZoneHint.ArmLeft, a.Zone));
            Assert.All(HardwareOverlayDefinitions.CreateById("bhaptics_tactosy2_right"), a => Assert.Equal(LH_ZoneHint.ArmRight, a.Zone));

            string viewsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "LibreHaptics.Creator.App", "Views"));
            var tipRegex = new Regex("ToolTip\\.Tip=\"(tip\\.[^\"]+)\"", RegexOptions.Compiled);
            var helpKeys = new HelpViewModel().FilteredEntries.Select(e => e.TipKey).ToHashSet(StringComparer.Ordinal);
            var svc = LocalizationService.Instance;

            var missingLoc = new List<string>();
            var missingHelp = new List<string>();
            foreach (var file in Directory.GetFiles(viewsDir, "*.axaml"))
            {
                string content = File.ReadAllText(file);
                foreach (Match match in tipRegex.Matches(content))
                {
                    string key = match.Groups[1].Value;
                    string text = svc.Get(key);
                    if (string.Equals(text, key, StringComparison.Ordinal) || text.IndexOf('\n') <= 0)
                        missingLoc.Add($"{Path.GetFileName(file)}:{key}");
                    if (!helpKeys.Contains(key))
                        missingHelp.Add($"{Path.GetFileName(file)}:{key}");
                }
            }

            Assert.Empty(missingLoc);
            Assert.Empty(missingHelp);
        }
    }
}
