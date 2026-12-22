// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.App.Settings;
using LibreHaptics.Creator.App.ViewModels;
using LibreHaptics.Creator.Converters.Packaging;
using LibreHaptics.Creator.Core.IPC;
using LibreHaptics.Creator.Core.Routing;
using LibreHaptics.Creator.Tool;
using LibreHaptics.Loom.Ballistics;
using Xunit;

namespace LibreHaptics.Tests;

public sealed class P3WorkflowAndCliTests : IDisposable
{
    private readonly string _tempDir;

    public P3WorkflowAndCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "lh_p3_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore cleanup errors on temp files.
        }
    }

    private sealed class RecordingDispatcher : IHapticFeedbackDispatcher
    {
        public List<LH_EventPacket> SentPackets { get; } = new();
        public bool IsConnected { get; set; } = true;
        public string ChannelName => "MockIPC";
        public bool TryConnect() => IsConnected;
        public bool SendPacket(in LH_EventPacket packet)
        {
            if (!IsConnected) return false;
            SentPackets.Add(packet);
            return true;
        }
        public void EmergencyStop() { }
        public void Dispose() { }
    }

    private string WriteTestWav(string fileName = "pulse.wav", int sampleRate = 16000, float durationSec = 0.25f)
    {
        int numSamples = (int)(sampleRate * durationSec);
        short[] samples = new short[numSamples];
        int burstStart = sampleRate / 20; // 50 ms
        int burstEnd = burstStart + sampleRate / 25; // 40 ms burst
        for (int i = burstStart; i < Math.Min(burstEnd, numSamples); i++)
        {
            float t = (i - burstStart) / (float)sampleRate;
            float env = 1.0f - (i - burstStart) / (float)(burstEnd - burstStart);
            samples[i] = (short)(Math.Clamp(MathF.Sin(2f * MathF.PI * 140f * t) * env, -1f, 1f) * short.MaxValue);
        }

        string path = Path.Combine(_tempDir, fileName);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        int dataBytes = samples.Length * 2;
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        foreach (short s in samples) bw.Write(s);
        return path;
    }

    private string WriteValidLhfx(string fileName = "valid_effect.lhfx", bool includeEditorFields = false)
    {
        string editorProps = includeEditorFields
            ? ",\n      \"is_muted\": false,\n      \"is_solo\": true,\n      \"track_id\": \"editor_track_1\""
            : string.Empty;

        string json = $$"""
        {
          "lhfx_version": "1.1",
          "metadata": {
            "id": "damage_bullet",
            "name": "Bullet Hit",
            "target_bus": "CRITICAL_IMPACT",
            "priority": 8
          },
          "spatial": {
            "mode": "tcs_point",
            "default_position": { "x": 0.0, "y": 0.35, "z": 1.0 },
            "spread_radius": 0.45
          },
          "telemetry_bindings": {
            "dynamic_energy": "Clamp($energy * 0.9, 0.1, 1.5)"
          },
          "layers": [
            {
              "id": "vibro_core",
              "modality": "vibro",
              "enabled": true{{editorProps}},
              "envelope": {
                "attack_ms": 2.0,
                "decay_ms": 80.0,
                "sustain_level": 0.0,
                "release_ms": 10.0,
                "curve_type": "exponential_decay"
              },
              "parameters": {
                "intensity": "Clamp($energy * 0.8, 0.0, 1.5)",
                "sharpness": 0.85,
                "base_freq_hz": 160.0
              }
            }
          ]
        }
        """;

        string path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void ProjectRoundTrip_RestoresCameraRoutingLoopAudioTrajectoryAndBindings()
    {
        string wavPath = WriteTestWav("ref.wav");
        string projPath = Path.Combine(_tempDir, "full_roundtrip.lhfxproj");

        var mock1 = new RecordingDispatcher();
        using var vm1 = new MainWindowViewModel(mock1);

        vm1.ViewportVM.CameraYaw = 1.15f;
        vm1.ViewportVM.CameraPitch = -0.35f;
        vm1.ViewportVM.CameraDistance = 3.4f;
        vm1.ViewportVM.CameraTarget = new Vector3(0.1f, 0.25f, -0.05f);
        vm1.ViewportVM.IsOrthographic = true;
        vm1.ViewportVM.SelectedOverlayId = "truegear_vest";
        vm1.ViewportVM.SelectedSecondaryOverlayId = "bhaptics_tactosy_arms";
        vm1.ViewportVM.ZoneFallbackMode = ZoneFallbackMode.AlwaysMirror;
        vm1.ViewportVM.HybridModalityMode = HybridModalityMode.ExclusiveSplit;
        vm1.ViewportVM.VibroDuckingUnderEms = 0.65f;
        vm1.ViewportVM.SpreadRadius = 0.55f;
        vm1.ViewportVM.TrajectoryPoints.Clear();
        vm1.ViewportVM.TrajectoryPoints.Add(new Vector3(-0.2f, 0.4f, 0.9f));
        vm1.ViewportVM.TrajectoryPoints.Add(new Vector3(0.2f, 0.2f, 0.9f));

        vm1.TimelineVM.TempoBpm = 145f;
        vm1.TimelineVM.GridSnap = "25 ms";
        vm1.TimelineVM.IsLooping = true;
        vm1.TimelineVM.LoopStartMs = 100f;
        vm1.TimelineVM.LoopEndMs = 950f;
        vm1.TimelineVM.LoadAudioFile(wavPath);

        vm1.TelemetryVM.NewBindingKey = "layers.primary_kinetic.intensity";
        vm1.TelemetryVM.NewBindingExpression = "Clamp($energy * 0.75, 0.0, 1.5)";
        vm1.TelemetryVM.AddOrUpdateBinding();

        vm1.SaveProject(projPath);
        Assert.True(File.Exists(projPath));

        var mock2 = new RecordingDispatcher();
        using var vm2 = new MainWindowViewModel(mock2);
        vm2.OpenProject(projPath);

        Assert.Equal(1.15f, vm2.ViewportVM.CameraYaw, 3);
        Assert.Equal(-0.35f, vm2.ViewportVM.CameraPitch, 3);
        Assert.Equal(3.4f, vm2.ViewportVM.CameraDistance, 3);
        Assert.Equal(0.25f, vm2.ViewportVM.CameraTarget.Y, 3);
        Assert.True(vm2.ViewportVM.IsOrthographic);
        Assert.Equal("truegear_vest", vm2.ViewportVM.SelectedOverlayId);
        Assert.Equal("bhaptics_tactosy_arms", vm2.ViewportVM.SelectedSecondaryOverlayId);
        Assert.Equal(ZoneFallbackMode.AlwaysMirror, vm2.ViewportVM.ZoneFallbackMode);
        Assert.Equal(HybridModalityMode.ExclusiveSplit, vm2.ViewportVM.HybridModalityMode);
        Assert.Equal(0.65f, vm2.ViewportVM.VibroDuckingUnderEms, 3);
        Assert.Equal(0.55f, vm2.ViewportVM.SpreadRadius, 3);
        Assert.Equal(2, vm2.ViewportVM.TrajectoryPoints.Count);

        Assert.Equal(145f, vm2.TimelineVM.TempoBpm, 2);
        Assert.Equal("25 ms", vm2.TimelineVM.GridSnap);
        Assert.True(vm2.TimelineVM.IsLooping);
        Assert.Equal(100f, vm2.TimelineVM.LoopStartMs, 2);
        Assert.Equal(950f, vm2.TimelineVM.LoopEndMs, 2);
        Assert.True(vm2.TimelineVM.HasAudioTrack);
        Assert.Equal(wavPath, vm2.TimelineVM.AudioFilePath);

        Assert.Single(vm2.TelemetryVM.TelemetryBindings);
        Assert.Equal("layers.primary_kinetic.intensity", vm2.TelemetryVM.TelemetryBindings[0].Key);
    }

    [Fact]
    public void TelemetryBindingsEditor_ValidatesUpdatesRemovesAndExportsToLhfx()
    {
        var mock = new RecordingDispatcher();
        using var vm = new MainWindowViewModel(mock);

        // Reject invalid formula
        vm.TelemetryVM.NewBindingKey = "bad_key";
        vm.TelemetryVM.NewBindingExpression = "Clamp(((";
        vm.TelemetryVM.AddOrUpdateBinding();
        Assert.False(vm.TelemetryVM.IsNewBindingValid);
        Assert.Empty(vm.TelemetryVM.TelemetryBindings);

        // Add valid binding evaluated against $energy
        vm.TelemetryVM.PacketEnergy = 1.0f;
        vm.TelemetryVM.NewBindingKey = "layers.primary_kinetic.intensity";
        vm.TelemetryVM.NewBindingExpression = "Clamp($energy * 0.8, 0.0, 1.5)";
        vm.TelemetryVM.AddOrUpdateBinding();
        Assert.True(vm.TelemetryVM.IsNewBindingValid);
        Assert.Single(vm.TelemetryVM.TelemetryBindings);
        Assert.Equal(0.8f, vm.TelemetryVM.TelemetryBindings[0].EvaluatedValue, 2);

        // Update existing key in-place
        vm.TelemetryVM.NewBindingExpression = "Clamp($energy * 0.5, 0.0, 1.5)";
        vm.TelemetryVM.AddOrUpdateBinding();
        Assert.Single(vm.TelemetryVM.TelemetryBindings);
        Assert.Equal(0.5f, vm.TelemetryVM.TelemetryBindings[0].EvaluatedValue, 2);

        // Export to .lhfx JSON and verify telemetry_bindings persisted
        string outLhfx = Path.Combine(_tempDir, "exported_bindings.lhfx");
        vm.ExportLhfx(outLhfx);
        var loaded = LhfxSerializer.DeserializeFromFile(outLhfx);
        Assert.NotNull(loaded.TelemetryBindings);
        Assert.Equal("Clamp($energy * 0.5, 0.0, 1.5)", loaded.TelemetryBindings!["layers.primary_kinetic.intensity"]);

        // Remove via item command
        vm.TelemetryVM.TelemetryBindings[0].RemoveCommand.Execute(null);
        Assert.Empty(vm.TelemetryVM.TelemetryBindings);
    }

    [Fact]
    public void TriggerBallisticTestShot_EmitsSingleValidC2PacketAndRespectsKillSwitch()
    {
        var mock = new RecordingDispatcher();
        using var vm = new MainWindowViewModel(mock);
        mock.SentPackets.Clear();

        vm.ViewportVM.SetHitPosition(new Vector3(0.05f, 0.35f, 0.25f));
        vm.InspectorVM.PenetrationDepth = 0.82f;
        vm.InspectorVM.ExitDirX = 0f;
        vm.InspectorVM.ExitDirY = 0f;
        vm.InspectorVM.ExitDirZ = -1f;
        mock.SentPackets.Clear();

        vm.TriggerBallisticTestShot();

        Assert.Single(mock.SentPackets);
        var pkt = mock.SentPackets[0];
        Assert.True((pkt.flags & LH_Flags.Penetration) != 0);
        Assert.Equal(0u, pkt.effect_hash);
        Assert.True(BallisticTrajectorySolver.IsValidBallisticTrajectoryPacket(in pkt));

        // Kill-switch blocks firing
        vm.EmergencyKillSwitch();
        mock.SentPackets.Clear();
        vm.TriggerBallisticTestShot();
        Assert.Empty(mock.SentPackets);
    }

    [Fact]
    public void PreviewControlCommandsAndSettingsStore_WorkAndPreserveLanguage()
    {
        var mock = new RecordingDispatcher();
        using var vm = new MainWindowViewModel(mock);
        mock.SentPackets.Clear();

        vm.SendSetActiveGame("standalone-TestGame");
        Assert.Single(mock.SentPackets);
        var ctrlPkt = mock.SentPackets[0];
        byte[] actual = new byte[LH_EventPacket.PacketSizeBytes];
        MemoryMarshal.Write(actual, in ctrlPkt);
        byte[] expected = LH_EventPacket.CreateSetActiveGameControlBytes("standalone-TestGame");
        Assert.Equal(expected, actual);

        mock.SentPackets.Clear();
        vm.InspectorVM.EffectId = "Flashlight";
        vm.StopCurrentEffectHash();
        Assert.Single(mock.SentPackets);
        var stopPkt = mock.SentPackets[0];
        Assert.True((stopPkt.flags & LH_Flags.StopByHash) != 0);
        Assert.Equal(0xE7060113u, stopPkt.effect_hash);

        string settingsPath = Path.Combine(_tempDir, "settings.json");
        File.WriteAllText(settingsPath, "{ \"language\": \"en\", \"custom_flag\": 42 }");
        AppSettingsStore.SavePreviewSettings(
            new PreviewSettings("UdpOnly", "192.168.1.50:19800", "quest_test", new[] { "192.168.1.50:19800", "127.0.0.1:19800" }),
            settingsPath);

        var loaded = AppSettingsStore.LoadPreviewSettings(settingsPath);
        Assert.Equal("UdpOnly", loaded.TransportMode);
        Assert.Equal("192.168.1.50:19800", loaded.UdpEndpoint);
        Assert.Equal("quest_test", loaded.ActiveGameId);
        Assert.NotNull(loaded.RecentUdpEndpoints);
        Assert.Contains("127.0.0.1:19800", loaded.RecentUdpEndpoints!);

        using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
        Assert.Equal("en", doc.RootElement.GetProperty("language").GetString());
        Assert.Equal(42, doc.RootElement.GetProperty("custom_flag").GetInt32());
    }

    [Fact]
    public async Task LhToolCli_SupportsHashValidateOptimizeSimulatePackAudioAndConvert()
    {
        // 1. hash (text + json)
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["hash", "Flashlight", "Shotgun2x"], sw, ew);
            Assert.Equal(0, code);
            string text = sw.ToString();
            Assert.Contains("0xE7060113", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("0x850757E7", text, StringComparison.OrdinalIgnoreCase);
        }

        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["hash", "Flashlight", "--json"], sw, ew);
            Assert.Equal(0, code);
            Assert.Contains("0xE7060113", sw.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        // 2. validate (valid + invalid)
        string validFile = WriteValidLhfx("cli_valid.lhfx", includeEditorFields: true);
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["validate", "--input", validFile], sw, ew);
            Assert.Equal(0, code);
            Assert.Contains("[OK]", sw.ToString());
        }

        string invalidFile = Path.Combine(_tempDir, "cli_invalid.lhfx");
        File.WriteAllText(invalidFile, """
        {
          "lhfx_version": "1.1",
          "metadata": { "id": "broken", "priority": 5, "target_bus": "ENVIRONMENT" },
          "spatial": { "mode": "tcs_point", "spread_radius": 0.3 },
          "telemetry_bindings": { "dynamic_energy": "Clamp(((" },
          "layers": [
            {
              "id": "l1", "modality": "vibro",
              "envelope": { "attack_ms": 1, "decay_ms": 50, "sustain_level": 0, "release_ms": 0 },
              "parameters": { "intensity": 0.5 }
            }
          ]
        }
        """);
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["validate", "--input", invalidFile], sw, ew);
            Assert.Equal(1, code);
            Assert.Contains("ERROR", ew.ToString());
        }

        // 3. optimize (strips editor-only fields)
        string optFile = Path.Combine(_tempDir, "cli_opt.lhfx");
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["optimize", "--input", validFile, "--output", optFile], sw, ew);
            Assert.Equal(0, code);
            string optJson = File.ReadAllText(optFile);
            Assert.DoesNotContain("\"is_muted\"", optJson);
            Assert.DoesNotContain("\"is_solo\"", optJson);
            Assert.DoesNotContain("\"track_id\"", optJson);
        }

        // 4. simulate (multi-device + packet telemetry + json)
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync([
                "simulate",
                "--input", optFile,
                "--overlays", "truegear_vest,bhaptics_tactosy_arms",
                "--zone-fallback", "SmartOffload",
                "--hybrid", "SmartCrossover",
                "--packet-energy", "1.2",
                "--json"
            ], sw, ew);
            Assert.Equal(0, code);
            using var doc = JsonDocument.Parse(sw.ToString());
            Assert.Equal("damage_bullet", doc.RootElement.GetProperty("EffectId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("RoutingSummary").GetString()));
            Assert.Equal(2, doc.RootElement.GetProperty("PerDeviceSummaries").GetArrayLength());
        }

        // 5. pack --verify
        string packSrcDir = Path.Combine(_tempDir, "pack_src");
        Directory.CreateDirectory(Path.Combine(packSrcDir, "effects"));
        File.Copy(optFile, Path.Combine(packSrcDir, "effects", "damage_bullet.lhfx"));
        string outPack = Path.Combine(_tempDir, "cli_test.lhfxpack");
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["pack", "--input", packSrcDir, "--output", outPack, "--game-id", "testgame", "--name", "Test Pack", "--verify"], sw, ew);
            Assert.Equal(0, code);
            Assert.True(File.Exists(outPack));
            Assert.True(File.Exists(outPack + ".sha256"));
            Assert.True(LhfxPackBundler.VerifyPackChecksum(outPack));
        }

        // 6. audio
        string wavFile = WriteTestWav("cli_audio.wav");
        string audioOut = Path.Combine(_tempDir, "cli_audio.lhfx");
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["audio", "--input", wavFile, "--output", audioOut, "--id", "audio_boom", "--threshold", "0.10"], sw, ew);
            Assert.Equal(0, code);
            Assert.True(File.Exists(audioOut));
            var audioAsset = LhfxSerializer.DeserializeFromFile(audioOut);
            Assert.Equal("audio_boom", audioAsset.Metadata.Id);
            Assert.NotEmpty(audioAsset.Layers);
        }

        // 7. convert (.tact -> .lhfxpack with min_lh_version 1.1)
        string tactFile = Path.Combine(_tempDir, "hit.tact");
        File.WriteAllText(tactFile, """
        {
          "project": {
            "name": "SampleHit",
            "tracks": [
              {
                "enable": true,
                "effects": [
                  {
                    "startTime": 0,
                    "offsetTime": 0,
                    "modes": {
                      "VestFront": {
                        "mode": "DOT_MODE",
                        "dotMode": {
                          "feedback": [
                            { "startTime": 0, "endTime": 100, "pointList": [ { "index": 5, "intensity": 0.8 } ] }
                          ]
                        }
                      }
                    }
                  }
                ]
              }
            ]
          }
        }
        """);
        string convPack = Path.Combine(_tempDir, "converted.lhfxpack");
        using (var sw = new StringWriter())
        using (var ew = new StringWriter())
        {
            int code = await CliApp.RunAsync(["convert", "--input", tactFile, "--output", convPack, "--game-id", "tactgame", "--name", "Converted Pack"], sw, ew);
            Assert.Equal(0, code);
            using var zip = ZipFile.OpenRead(convPack);
            var entry = zip.GetEntry("manifest.json");
            Assert.NotNull(entry);
            using var reader = new StreamReader(entry!.Open());
            using var manifestDoc = JsonDocument.Parse(reader.ReadToEnd());
            Assert.Equal("1.1", manifestDoc.RootElement.GetProperty("min_lh_version").GetString());
        }
    }
}
