// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Core.History;
using LibreHaptics.Creator.Core.IPC;
using LibreHaptics.Creator.Core.Project;
using LibreHaptics.Creator.Mcp.Protocol;
using LibreHaptics.Creator.Mcp.Services;
using LibreHaptics.Creator.Mcp.Tools;
using Xunit;

namespace LibreHaptics.Tests
{
    public sealed class Wave6SyncAndMcpTests
    {
        [Fact]
        public void Optimizer_PreservesNullDefaultPosition_AndLayerSpatialEmsWhitelist()
        {
            var raw = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata
                {
                    Id = "wave6_spatial_test",
                    Name = "Wave6 Spatial Test",
                    TargetBus = "WEAPON_RECOIL",
                    Priority = 7
                },
                Spatial = new LhfxSpatial
                {
                    Mode = "tcs_point",
                    DefaultPosition = null,
                    SpreadRadius = 0.25f,
                    AttenuationCurve = "gaussian"
                },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "ems_arm_kick",
                        Modality = "ems",
                        Enabled = true,
                        Envelope = new LhfxEnvelope { AttackMs = 2, DecayMs = 60, SustainLevel = 0, ReleaseMs = 20 },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = 0.8f,
                            ["pulse_width_us"] = 200,
                            ["wave_shape"] = "biphasic_square",
                            ["allow_ems"] = true,
                            ["pos_x"] = 1.2f,
                            ["pos_y"] = 0.35f,
                            ["pos_z"] = 0.15f,
                            ["spread_radius"] = 0.12f,
                            ["foo_unknown_param"] = "should_be_stripped"
                        }
                    }
                }
            };

            var opt = LhfxAssetOptimizer.OptimizeAndValidate(raw);
            Assert.Null(opt.Spatial.DefaultPosition);
            var p = opt.Layers[0].Parameters;
            Assert.True(p.ContainsKey("pos_x"));
            Assert.True(p.ContainsKey("pos_y"));
            Assert.True(p.ContainsKey("pos_z"));
            Assert.True(p.ContainsKey("spread_radius"));
            Assert.True(p.ContainsKey("allow_ems"));
            Assert.True(p.ContainsKey("wave_shape"));
            Assert.False(p.ContainsKey("foo_unknown_param"));
        }

        [Fact]
        public void Optimizer_MuteOverride_RequiresAllowFlagOrRejectsEmptyLayers()
        {
            var emptyAsset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "ambient_hum", Name = "Mute", TargetBus = "ENVIRONMENT" },
                Layers = new List<LhfxLayer>()
            };
            Assert.Throws<InvalidOperationException>(() => LhfxAssetOptimizer.OptimizeAndValidate(emptyAsset));

            var mute = LhfxAssetOptimizer.CreateMuteOverride("ambient_hum", "ENVIRONMENT", "Silence Ambient");
            var strippedWithoutFlag = LhfxAssetOptimizer.OptimizeAndValidate(mute, stripDisabledLayers: true, allowMuteOverride: false);
            Assert.Empty(strippedWithoutFlag.Layers);
            Assert.NotEmpty(LhfxSerializer.Validate(strippedWithoutFlag));

            var optMute = LhfxAssetOptimizer.OptimizeAndValidate(mute, stripDisabledLayers: true, allowMuteOverride: true);

            var singleLayer = Assert.Single(optMute.Layers);
            Assert.Equal("muted_override", singleLayer.Id);
            Assert.False(singleLayer.Enabled);
            Assert.Null(optMute.Spatial.DefaultPosition);
            Assert.NotNull(optMute.Metadata.Tags);
            Assert.Contains("mute_override", optMute.Metadata.Tags!, StringComparer.OrdinalIgnoreCase);
            Assert.Empty(LhfxSerializer.Validate(optMute));
        }

        [Fact]
        public void ProjectDocument_InheritIncomingPosition_And_FromLhfxAsset_RoundTrip()
        {
            string tempDir = CreateTempDir();
            try
            {
                var doc = LhfxProjectDocument.CreateDefault();
                doc.Asset.Metadata.Id = "shotgun2x";
                doc.Asset.Metadata.Name = "Shotgun Double";
                doc.Asset.Metadata.TargetBus = "WEAPON_RECOIL";
                doc.Asset.Metadata.Priority = 9;
                doc.SyncSpatialFromTrajectory(
                    Array.Empty<Vector3>(),
                    fallbackHit: Vector3.UnitZ,
                    spreadRadius: 0.18f,
                    inheritIncomingPosition: true);

                Assert.Null(doc.Asset.Spatial.DefaultPosition);

                string lhfxPath = Path.Combine(tempDir, "shotgun2x.lhfx");
                File.WriteAllText(lhfxPath, doc.ExportToLhfx());

                var loaded = LhfxSerializer.DeserializeFromFile(lhfxPath);
                var reopened = LhfxProjectDocument.FromLhfxAsset(loaded, lhfxPath);
                Assert.Equal("shotgun2x", reopened.Asset.Metadata.Id);
                Assert.Equal("WEAPON_RECOIL", reopened.Asset.Metadata.TargetBus);
                Assert.Equal(9, reopened.Asset.Metadata.Priority);
                Assert.Null(reopened.Asset.Spatial.DefaultPosition);
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void InspectorAndMainWindow_SyncEffectMetadata_AndOpenLhfx()
        {
            string tempDir = CreateTempDir();
            try
            {
                var history = new HistoryManager();
                var inspector = new InspectorViewModel(history);
                var asset = LhfxProjectDocument.CreateDefault().Asset;
                asset.Metadata.Id = "Flashlight";
                asset.Metadata.TargetBus = "UI_FEEDBACK";
                asset.Metadata.Priority = 4;
                asset.Spatial.DefaultPosition = null;

                inspector.BindAssetMetadata(asset);
                Assert.Equal("Flashlight", inspector.EffectId);
                Assert.Equal("0xE7060113", inspector.EffectHashHex);
                Assert.Equal("UI_FEEDBACK", inspector.TargetBus);
                Assert.Equal(4, inspector.Priority);
                Assert.True(inspector.InheritIncomingPosition);

                inspector.EffectId = "Shotgun2x";
                Assert.Equal("0x850757E7", inspector.EffectHashHex);
                Assert.Equal("Shotgun2x", asset.Metadata.Id);

                string lhfxPath = Path.Combine(tempDir, "opened_effect.lhfx");
                LhfxSerializer.SerializeToFile(asset, lhfxPath);

                var recorder = new RecordingDispatcher();
                var mainVm = new MainWindowViewModel(recorder);
                mainVm.OpenLhfx(lhfxPath);

                Assert.Equal("Shotgun2x", mainVm.InspectorVM.EffectId);
                Assert.Equal("0x850757E7", mainVm.InspectorVM.EffectHashHex);
                Assert.True(mainVm.InspectorVM.InheritIncomingPosition);
                Assert.NotEmpty(mainVm.TimelineVM.Layers);
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task McpServer_ProtocolHandshake_Discovery_And_JsonRpcErrors()
        {
            var tools = new LibreHapticsMcpTools();
            var server = new McpStdioServer(tools.BuildRegistry());

            // 1. initialize (string ID + 2024-11-05)
            string? init2024 = await server.ProcessLineAsync(
                """{"jsonrpc":"2.0","id":"req-1","method":"initialize","params":{"protocolVersion":"2024-11-05"}}""");
            Assert.NotNull(init2024);
            using (var doc = JsonDocument.Parse(init2024!))
            {
                Assert.Equal("req-1", doc.RootElement.GetProperty("id").GetString());
                Assert.Equal("2024-11-05", doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
            }

            // 2. initialize (numeric ID + 2025-03-26)
            string? init2025 = await server.ProcessLineAsync(
                """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
            using (var doc = JsonDocument.Parse(init2025!))
            {
                Assert.Equal(2, doc.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("2025-03-26", doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
            }

            // 3. notifications/initialized returns null (silent)
            string? notif = await server.ProcessLineAsync(
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            Assert.Null(notif);

            // 4. ping
            string? pingResp = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":3,"method":"ping"}""");
            Assert.NotNull(pingResp);

            // 5. tools/list -> exactly 14 tools
            string? toolsResp = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":4,"method":"tools/list"}""");
            using (var doc = JsonDocument.Parse(toolsResp!))
            {
                var toolArr = doc.RootElement.GetProperty("result").GetProperty("tools");
                Assert.Equal(14, toolArr.GetArrayLength());
            }

            // 6. resources/list & resources/read
            string? resList = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":5,"method":"resources/list"}""");
            using (var doc = JsonDocument.Parse(resList!))
            {
                Assert.True(doc.RootElement.GetProperty("result").GetProperty("resources").GetArrayLength() >= 4);
            }

            string? resRead = await server.ProcessLineAsync(
                """{"jsonrpc":"2.0","id":6,"method":"resources/read","params":{"uri":"lhfx://hardware/topologies"}}""");
            using (var doc = JsonDocument.Parse(resRead!))
            {
                string txt = doc.RootElement.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
                Assert.Contains("bhaptics_x40", txt);
            }

            // 7. prompts/list (4) & prompts/get
            string? promptsList = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":7,"method":"prompts/list"}""");
            using (var doc = JsonDocument.Parse(promptsList!))
            {
                Assert.Equal(4, doc.RootElement.GetProperty("result").GetProperty("prompts").GetArrayLength());
            }

            string? promptGet = await server.ProcessLineAsync(
                """{"jsonrpc":"2.0","id":8,"method":"prompts/get","params":{"name":"design_weapon_impact","arguments":{"weaponType":"railgun"}}}""");
            using (var doc = JsonDocument.Parse(promptGet!))
            {
                string msg = doc.RootElement.GetProperty("result").GetProperty("messages")[0]
                    .GetProperty("content").GetProperty("text").GetString()!;
                Assert.Contains("railgun", msg);
            }

            // 8. Error codes: -32700 parse error, -32601 unknown method, -32602 invalid params / unknown tool
            string? parseErr = await server.ProcessLineAsync("{bad json");
            using (var doc = JsonDocument.Parse(parseErr!))
            {
                Assert.Equal(-32700, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            }

            string? methodErr = await server.ProcessLineAsync("""{"jsonrpc":"2.0","id":9,"method":"unknown/op"}""");
            using (var doc = JsonDocument.Parse(methodErr!))
            {
                Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            }

            string? toolErr = await server.ProcessLineAsync(
                """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"nonexistent_tool","arguments":{}}}""");
            using (var doc = JsonDocument.Parse(toolErr!))
            {
                Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            }
        }

        [Fact]
        public async Task McpTools_EndToEnd_Hash_Create_Simulate_Preview_Convert_Audio_And_Pack()
        {
            string tempDir = CreateTempDir();
            try
            {
                var recorder = new RecordingDispatcher();
                var runner = new LivePreviewRunner((_, _, _, _) => recorder);
                var tools = new LibreHapticsMcpTools(new HapticSimulationEngine(), runner);
                var server = new McpStdioServer(tools.BuildRegistry());

                // 1. lhfx_compute_hash
                using (var hashDoc = await CallToolAsync(server, "lhfx_compute_hash", new { effectIds = new[] { "Flashlight", "Shotgun2x" } }))
                {
                    var hashes = hashDoc.RootElement.GetProperty("hashes");
                    Assert.Equal("0xE7060113", hashes[0].GetProperty("hashHex").GetString());
                    Assert.Equal("0x850757E7", hashes[1].GetProperty("hashHex").GetString());
                }

                // 2. lhfx_list_hardware_topologies (13 topologies)
                using (var topoDoc = await CallToolAsync(server, "lhfx_list_hardware_topologies", new { includeActuators = false }))
                {
                    Assert.Equal(13, topoDoc.RootElement.GetProperty("topologies").GetArrayLength());
                }

                // 3. lhfx_create_effect + save to pack src dir
                string packSrc = Path.Combine(tempDir, "pack_src");
                Directory.CreateDirectory(packSrc);
                string createdPath = Path.Combine(packSrc, "plasma_shot.lhfx");

                using (var createDoc = await CallToolAsync(server, "lhfx_create_effect", new
                {
                    id = "plasma_shot",
                    name = "Plasma Rifle Shot",
                    targetBus = "WEAPON_RECOIL",
                    priority = 8,
                    inheritIncomingPosition = true,
                    spreadRadius = 0.25f,
                    outputPath = createdPath,
                    layers = new object[]
                    {
                        new
                        {
                            id = "main_snap",
                            modality = "vibro",
                            envelope = new { attack_ms = 2f, decay_ms = 60f, sustain_level = 0f, release_ms = 10f },
                            parameters = new { intensity = 0.9f, sharpness = 0.95f, base_freq_hz = 200f, active_braking = true }
                        }
                    }
                }))
                {
                    Assert.True(createDoc.RootElement.GetProperty("valid").GetBoolean());
                    Assert.True(createDoc.RootElement.GetProperty("inheritIncomingPosition").GetBoolean());
                    Assert.True(File.Exists(createdPath));
                }

                // 4. lhfx_read_effect & lhfx_validate_effect
                using (var readDoc = await CallToolAsync(server, "lhfx_read_effect", new { filePath = createdPath }))
                {
                    Assert.Equal("plasma_shot", readDoc.RootElement.GetProperty("effectId").GetString());
                }

                using (var valDoc = await CallToolAsync(server, "lhfx_validate_effect", new { filePath = createdPath }))
                {
                    Assert.True(valDoc.RootElement.GetProperty("valid").GetBoolean());
                }

                // 4b. lhfx_validate_effect catches >25 uC EMS warning & AST syntax error
                string badEmsJson = LhfxSerializer.Serialize(new LhfxAsset
                {
                    LhfxVersion = "1.1",
                    Metadata = new LhfxMetadata { Id = "ems_hot", Name = "Hot EMS", TargetBus = "CRITICAL_IMPACT" },
                    TelemetryBindings = new Dictionary<string, string> { ["dynamic_energy"] = "Clamp(1, 2" },
                    Layers = new List<LhfxLayer>
                    {
                        new()
                        {
                            Id = "hot_ems_layer",
                            Modality = "ems",
                            Parameters = new Dictionary<string, object> { ["intensity"] = 1.0f, ["pulse_width_us"] = 400 }
                        }
                    }
                });

                using (var badValDoc = await CallToolAsync(server, "lhfx_validate_effect", new { lhfxJson = badEmsJson }))
                {
                    Assert.False(badValDoc.RootElement.GetProperty("valid").GetBoolean());
                    Assert.True(badValDoc.RootElement.GetProperty("emsSafety").GetProperty("exceeds25uC").GetBoolean());
                }

                // 5. lhfx_create_mute_override
                string mutePath = Path.Combine(packSrc, "ambient_mute.lhfx");
                using (var muteDoc = await CallToolAsync(server, "lhfx_create_mute_override", new
                {
                    effectId = "ambient_hum",
                    targetBus = "ENVIRONMENT",
                    outputPath = mutePath
                }))
                {
                    Assert.True(muteDoc.RootElement.GetProperty("valid").GetBoolean());
                    Assert.True(muteDoc.RootElement.GetProperty("isMuteOverride").GetBoolean());
                    Assert.True(File.Exists(mutePath));
                }

                // 6. lhfx_optimize_effect
                using (var optDoc = await CallToolAsync(server, "lhfx_optimize_effect", new { filePath = createdPath }))
                {
                    Assert.Equal(1, optDoc.RootElement.GetProperty("layersAfter").GetInt32());
                }

                // 7. lhfx_simulate_hvbap on hybrid truegear_vest: vibro should NOT activate EMS biceps
                using (var simDoc = await CallToolAsync(server, "lhfx_simulate_hvbap", new
                {
                    filePath = createdPath,
                    overlayId = "truegear_vest",
                    incomingPosition = new[] { 0.0f, 0.35f, 1.0f },
                    spreadRadiusOverride = 2.0f
                }))
                {
                    string heatmap = simDoc.RootElement.GetProperty("asciiHeatmap").GetString()!;
                    Assert.Contains("FRONT (4x5)", heatmap);
                    var top = simDoc.RootElement.GetProperty("topActuators");
                    Assert.True(top.GetArrayLength() > 0);
                    foreach (var act in top.EnumerateArray())
                    {
                        Assert.False(act.GetProperty("isEms").GetBoolean());
                    }
                }

                // 8. lhfx_preview_live (EMS-only -> BypassLimiter | ReplaceByHash | PreferEms | SuppressVibro + reserved Creator preview hash)
                string emsOnlyJson = LhfxSerializer.Serialize(new LhfxAsset
                {
                    LhfxVersion = "1.1",
                    Metadata = new LhfxMetadata { Id = "ems_zapper", Name = "EMS Zap", TargetBus = "CRITICAL_IMPACT" },
                    Layers = new List<LhfxLayer>
                    {
                        new()
                        {
                            Id = "zap_layer",
                            Modality = "ems",
                            Envelope = new LhfxEnvelope { AttackMs = 1, DecayMs = 35, SustainLevel = 0, ReleaseMs = 0 },
                            Parameters = new Dictionary<string, object> { ["intensity"] = 0.7f, ["pulse_width_us"] = 200 }
                        }
                    }
                });

                recorder.Packets.Clear();
                using (var prevDoc = await CallToolAsync(server, "lhfx_preview_live", new
                {
                    lhfxJson = emsOnlyJson,
                    maxDurationMs = 40
                }))
                {
                    Assert.True(prevDoc.RootElement.GetProperty("packetsSent").GetInt32() >= 1);
                    Assert.True(recorder.Packets.Count >= 2);
                    var activePkt = recorder.Packets[0];
                    Assert.Equal(SafeHapticIpcClient.CreatorPreviewEffectHash, activePkt.effect_hash);
                    Assert.True(activePkt.flags.HasFlag(LH_Flags.BypassLimiter));
                    Assert.True(activePkt.flags.HasFlag(LH_Flags.ReplaceByHash));
                    Assert.True(activePkt.flags.HasFlag(LH_Flags.PreferEms));
                    Assert.True(activePkt.flags.HasFlag(LH_Flags.SuppressVibro));
                    Assert.True(recorder.Packets[^1].flags.HasFlag(LH_Flags.StopByHash));
                    Assert.Equal(SafeHapticIpcClient.CreatorPreviewEffectHash, recorder.Packets[^1].effect_hash);
                    Assert.Equal(0f, recorder.Packets[^1].energy);
                }

                // 9. lhfx_preview_stop (EmergencyStop + StopByHash + SetActiveGame)
                recorder.Packets.Clear();
                recorder.EmergencyStopCalled = false;
                using (var stopDoc = await CallToolAsync(server, "lhfx_preview_stop", new
                {
                    stopEffectId = "Shotgun2x",
                    activeGameId = "beatsaber"
                }))
                {
                    Assert.True(recorder.EmergencyStopCalled);
                    Assert.True(stopDoc.RootElement.GetProperty("stopByHashSent").GetBoolean());
                    Assert.True(stopDoc.RootElement.GetProperty("setActiveGameSent").GetBoolean());
                    Assert.Contains(recorder.Packets, p => p.payload_type == LH_PayloadType.Parametric && p.flags.HasFlag(LH_Flags.StopByHash) && p.effect_hash == 0x850757E7u);
                    Assert.Contains(recorder.Packets, p => p.payload_type == LH_PayloadType.Control && p.pcm_offset == (uint)LH_ControlOp.StopByHash && p.effect_hash == 0x850757E7u);
                    Assert.Contains(recorder.Packets, p => p.payload_type == LH_PayloadType.Control && p.pcm_offset == (uint)LH_ControlOp.SetActiveGame);
                }

                // 10. lhfx_convert_legacy (TrueGear .eff_asset)
                string trueGearSample = """
                    {
                      "Name": "PistolRecoil",
                      "Tracks": [
                        { "ActionType": "Shake", "StartTime": 0, "EndTime": 100, "Index": [0, 1, 4, 5], "StartIntensity": 80, "EndIntensity": 20 }
                      ]
                    }
                    """;
                using (var convDoc = await CallToolAsync(server, "lhfx_convert_legacy", new
                {
                    format = "truegear",
                    content = trueGearSample,
                    effectId = "pistol_recoil"
                }))
                {
                    Assert.True(convDoc.RootElement.GetProperty("valid").GetBoolean());
                    Assert.Equal("pistol_recoil", convDoc.RootElement.GetProperty("effectId").GetString());
                }

                // 11. lhfx_generate_from_audio (synthetic WAV impulse)
                string wavPath = Path.Combine(tempDir, "impulse.wav");
                WriteSyntheticPulseWav(wavPath, sampleRate: 16000, durationSeconds: 0.35f);
                using (var audioDoc = await CallToolAsync(server, "lhfx_generate_from_audio", new
                {
                    wavFilePath = wavPath,
                    effectId = "audio_kick",
                    sensitivityThreshold = 0.15f
                }))
                {
                    Assert.True(audioDoc.RootElement.GetProperty("valid").GetBoolean());
                    Assert.True(audioDoc.RootElement.GetProperty("sampleRate").GetInt32() == 16000);
                }

                // 12. lhfx_bundle_pack (.lhfxpack + .sha256)
                string packOut = Path.Combine(tempDir, "test_pack.lhfxpack");
                using (var packDoc = await CallToolAsync(server, "lhfx_bundle_pack", new
                {
                    sourceDirectory = packSrc,
                    outputPackPath = packOut,
                    packId = "test_mcp_pack",
                    name = "MCP Test Pack"
                }))
                {
                    Assert.True(packDoc.RootElement.GetProperty("validPackStructure").GetBoolean());
                    Assert.Equal(2, packDoc.RootElement.GetProperty("effectCount").GetInt32());
                    Assert.True(File.Exists(packOut));
                    Assert.True(File.Exists(packOut + ".sha256"));
                }
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        private static async Task<JsonDocument> CallToolAsync(McpStdioServer server, string toolName, object arguments)
        {
            string req = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 100,
                method = "tools/call",
                @params = new { name = toolName, arguments }
            });

            string? raw = await server.ProcessLineAsync(req);
            Assert.NotNull(raw);
            using var rpcDoc = JsonDocument.Parse(raw!);
            var result = rpcDoc.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean(), result.GetRawText());
            string payloadJson = result.GetProperty("content")[0].GetProperty("text").GetString()!;
            return JsonDocument.Parse(payloadJson);
        }

        private static string CreateTempDir()
        {
            string path = Path.Combine(Path.GetTempPath(), "lh_wave6_mcp_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void WriteSyntheticPulseWav(string path, int sampleRate, float durationSeconds)
        {
            int sampleCount = (int)(sampleRate * durationSeconds);
            short[] pcm = new short[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                // Clean transient burst at t=80ms (both 50 Hz thump and 320 Hz snap)
                float t = i / (float)sampleRate;
                if (t is >= 0.08f and <= 0.16f)
                {
                    float env = MathF.Exp(-25f * (t - 0.08f));
                    float sig = env * (0.6f * MathF.Sin(2f * MathF.PI * 50f * t) + 0.6f * MathF.Sin(2f * MathF.PI * 320f * t));
                    pcm[i] = (short)Math.Clamp(sig * short.MaxValue, short.MinValue, short.MaxValue);
                }
            }

            using var fs = File.Create(path);
            using var bw = new BinaryWriter(fs, Encoding.ASCII);
            int dataBytes = sampleCount * sizeof(short);
            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + dataBytes);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((short)1); // PCM
            bw.Write((short)1); // Mono
            bw.Write(sampleRate);
            bw.Write(sampleRate * 2);
            bw.Write((short)2);
            bw.Write((short)16);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(dataBytes);
            foreach (short s in pcm)
            {
                bw.Write(s);
            }
        }

        [Fact]
        public void HapticSimulationEngine_AppliesFreqGlideHzAcrossFrames()
        {
            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata { Id = "glide_test", Name = "Glide Test", TargetBus = "CRITICAL_IMPACT" },
                Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0f, 1f), SpreadRadius = 0.25f },
                Layers = new List<LhfxLayer>
                {
                    new()
                    {
                        Id = "vibro_glide",
                        Modality = "vibro",
                        Envelope = new LhfxEnvelope { AttackMs = 1, DecayMs = 199, SustainLevel = 0, ReleaseMs = 0, CurveType = "linear" },
                        Parameters = new Dictionary<string, object>
                        {
                            ["intensity"] = 0.8f,
                            ["base_freq_hz"] = 200.0f,
                            ["freq_glide_hz"] = -100.0f
                        }
                    }
                }
            };

            var engine = new HapticSimulationEngine();
            var report = engine.Simulate(asset, new HapticSimulationRequest { StepMs = 20, OverlayId = "bhaptics_x40" });

            Assert.True(report.TimelineSamples.Count >= 5);
            var early = report.TimelineSamples[1];
            var late = report.TimelineSamples[^2];
            Assert.True(early.ActiveFreqHz > late.ActiveFreqHz + 40.0f,
                $"Expected freq_glide_hz (-100 Hz) to drop frequency over time, got early={early.ActiveFreqHz:F1} Hz, late={late.ActiveFreqHz:F1} Hz.");
        }

        private sealed class RecordingDispatcher : IHapticFeedbackDispatcher
        {
            public List<LH_EventPacket> Packets { get; } = new();
            public bool EmergencyStopCalled { get; set; }
            public bool IsConnected => true;
            public string ChannelName => "Wave6MockRecorder";
            public bool TryConnect() => true;

            public bool SendPacket(in LH_EventPacket packet)
            {
                Packets.Add(packet);
                return true;
            }

            public void EmergencyStop()
            {
                EmergencyStopCalled = true;
            }

            public void Dispose() { }
        }
    }
}
