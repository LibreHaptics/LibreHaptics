using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Packaging;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class AssetRegistryAndSemanticTests
{
    [Fact]
    public void AssetRegistry_ResolvesHierarchy_Override_GamePack_GlobalPack_Semantic()
    {
        var registry = new LhfxAssetRegistry();

        var globalAsset = CreateSampleAsset("bullet_hit", "ENVIRONMENT", 0.3f);
        var gameAsset = CreateSampleAsset("bullet_hit", "WEAPON_RECOIL", 0.6f);
        var overrideAsset = CreateSampleAsset("bullet_hit", "CRITICAL_IMPACT", 1.0f);

        registry.RegisterGlobalAsset(globalAsset);
        registry.ResolveByName("bullet_hit", out string tier1);
        Assert.Equal("global_pack", tier1);

        registry.RegisterGameAsset(gameAsset);
        var resolvedGame = registry.ResolveByName("bullet_hit", out string tier2);
        Assert.Equal("game_pack", tier2);
        Assert.Equal("WEAPON_RECOIL", resolvedGame.Metadata.TargetBus);

        registry.RegisterUserOverride(overrideAsset);
        var resolvedOverride = registry.ResolveByName("bullet_hit", out string tier3);
        Assert.Equal("user_override", tier3);
        Assert.Equal("CRITICAL_IMPACT", resolvedOverride.Metadata.TargetBus);

        // Nieznana nazwa trafia do Heurystycznego Analizatora Semantycznego
        var semantic = registry.ResolveByName("Zombie_Bite_L", out string tier4);
        Assert.Equal("semantic_analyzer", tier4);
        Assert.Equal("CRITICAL_IMPACT", semantic.Metadata.TargetBus);
    }

    [Fact]
    public void SemanticAnalyzer_TokenizesLegacyEffectNamesAccurately()
    {
        var zombieBite = SemanticAnalyzer.SynthesizePacket("Zombie_Bite_L");
        Assert.Equal(LH_BusID.CriticalImpact, zombieBite.bus_id);
        Assert.Equal(LH_ZoneHint.Head, zombieBite.zone_hint);
        Assert.True((zombieBite.flags & LH_Flags.Headshot) != 0);
        Assert.True(zombieBite.entry_pos_x < 0.0f); // lewa strona szyi/głowy (_L)

        var recoilRight = SemanticAnalyzer.SynthesizePacket("RecoilGunVest_R");
        Assert.Equal(LH_BusID.WeaponRecoil, recoilRight.bus_id);
        Assert.True(recoilRight.entry_pos_x > 0.0f); // prawa strona kamizelki (_R)
    }

    [Fact]
    public void AssetRegistry_LoadsLhfxPackZipCreatedByBundler()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lh_pack_test_{Guid.NewGuid():N}");
        string srcDir = Path.Combine(tempRoot, "src");
        string effectsDir = Path.Combine(srcDir, "effects");
        Directory.CreateDirectory(effectsDir);

        try
        {
            var effect = CreateSampleAsset("sword_slash_pack", "CRITICAL_IMPACT", 0.95f);
            LhfxSerializer.SerializeToFile(effect, Path.Combine(effectsDir, "sword_slash_pack.lhfx"));

            string packPath = Path.Combine(tempRoot, "test_game.lhfxpack");
            var manifest = new LhfxManifest
            {
                PackId = "org.librehaptics.test",
                Name = "Test Pack",
                Version = "1.0.0",
                TargetGameId = "blade_sorcery"
            };
            LhfxPackBundler.CreatePack(srcDir, packPath, manifest);

            var registry = new LhfxAssetRegistry(tempRoot);
            int loaded = registry.LoadPackFile(packPath);
            Assert.Equal(1, loaded);

            var resolved = registry.ResolveByName("sword_slash_pack", out string tier);
            Assert.Equal("game_pack", tier);
            Assert.Equal("sword_slash_pack", resolved.Metadata.Id);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LhfxAssetRegistry_PreservesWideSpreadRadius_AndMapsModalityFlags()
    {
        var asset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "wide_hybrid_blast", Name = "Wide Blast", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial
            {
                Mode = "tcs_global",
                DefaultPosition = new LhfxPosition(0f, 0.2f, 1.0f),
                SpreadRadius = 2.15f
            },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "vibro_clean",
                    Modality = "vibro",
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.85f }
                },
                new()
                {
                    Id = "vibro_with_ems",
                    Modality = "vibro",
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.70f, ["allow_ems"] = true }
                },
                new()
                {
                    Id = "ems_shock",
                    Modality = "ems",
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.60f, ["frequency_hz"] = 95f }
                }
            }
        };

        var packets = LhfxAssetRegistry.EvaluateAssetToPackets(asset);
        Assert.Equal(3, packets.Count);

        // SpreadRadius = 2.15f NIE może być przycinane do 1.0f (zakres LHFX v1.1: [0.01 .. 2.50])
        Assert.All(packets, p => Assert.Equal(2.15f, p.spread_radius, 3));

        // Warstwa vibro bez allow_ems -> SuppressEms
        Assert.True((packets[0].flags & LH_Flags.SuppressEms) != 0);
        Assert.True((packets[0].flags & LH_Flags.PreferEms) == 0);

        // Warstwa vibro z allow_ems=true -> brak SuppressEms
        Assert.True((packets[1].flags & LH_Flags.SuppressEms) == 0);
        Assert.True((packets[1].flags & LH_Flags.PreferEms) == 0);

        // Warstwa ems -> PreferEms
        Assert.True((packets[2].flags & LH_Flags.PreferEms) != 0);
        Assert.True((packets[2].flags & LH_Flags.SuppressEms) == 0);
        Assert.Equal(95f, packets[2].base_freq_hz, 1);
    }

    [Fact]
    public void LhfxAssetRegistry_EvaluatesTelemetryBindingsWithFastFormulaCompiler_AndDegradesGracefully()
    {
        var asset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "telemetry_impact", Name = "Telemetry Impact", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial
            {
                Mode = "tcs_point",
                DefaultPosition = new LhfxPosition(0f, 0.3f, 1.0f),
                SpreadRadius = 0.40f
            },
            TelemetryBindings = new Dictionary<string, string>
            {
                ["layers.layer_bound.intensity"] = "Clamp(last_damage / 50.0, 0.2, 1.5)",
                ["dynamic_freq"] = "100.0 + (last_damage * 2.0)",
                ["layers.layer_broken.intensity"] = "Clamp((invalid +++ syntax" // celowy błąd składni
            },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "layer_bound",
                    Modality = "vibro",
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 0.40f,
                        ["base_freq_hz"] = "$dynamic_freq"
                    }
                },
                new()
                {
                    Id = "layer_broken",
                    Modality = "vibro",
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 0.55f,
                        ["base_freq_hz"] = 135f
                    }
                }
            }
        };

        var ctx = new TelemetryContext();
        ctx.SetVariable("last_damage", 40.0f); // 40 / 50 = 0.80f; freq = 100 + 80 = 180 Hz

        var packets = LhfxAssetRegistry.EvaluateAssetToPackets(asset, telemetry: ctx);
        Assert.Equal(2, packets.Count);

        // Warstwa z poprawnymi formułami TelemetryBindings
        Assert.Equal(0.80f, packets[0].energy, 2);
        Assert.Equal(180.0f, packets[0].base_freq_hz, 1);

        // Warstwa z błędną formułą -> bezpieczny fallback do wartości bazowej z layer.Parameters (0.55f)
        Assert.Equal(0.55f, packets[1].energy, 2);
        Assert.Equal(135.0f, packets[1].base_freq_hz, 1);
    }

    [Fact]
    public void LhfxAssetRegistry_EvaluatesSimpleMotorFrames_WithFrontBackClustersAndScheduledDelays()
    {
        var layer = new LhfxLayer
        {
            Id = "simple_wave",
            Modality = "vibro",
            TimeOffsetMs = 30.0f,
            Parameters = new Dictionary<string, object>
            {
                ["intensity"] = 1.0f,
                ["sharpness"] = 0.5f,
                ["base_freq_hz"] = 140f
            }
        };

        SimpleMotorFrameCodec.ApplyFramesToLayer(layer, new List<SimpleMotorFrame>
        {
            new()
            {
                StartMs = 0.0f,
                DurationMs = 80.0f,
                MotorIntensities = new Dictionary<string, float>
                {
                    ["5"] = 0.90f, // Przód lewy-środek (X=-0.25, Y=0.40, Z=+1.0)
                    ["6"] = 0.90f  // Przód prawy-środek (X=+0.25, Y=0.40, Z=+1.0)
                }
            },
            new()
            {
                StartMs = 120.0f,
                DurationMs = 110.0f,
                MotorIntensities = new Dictionary<string, float>
                {
                    ["25"] = 0.85f, // Tył lewy-środek (X=-0.25, Y=0.40, Z=-1.0)
                    ["26"] = 0.85f  // Tył prawy-środek (X=+0.25, Y=0.40, Z=-1.0)
                }
            }
        });

        var asset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "front_to_back_2d", Name = "Front To Back 2D", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0f, 1f), SpreadRadius = 0.3f },
            Layers = new List<LhfxLayer> { layer }
        };

        var scheduled = LhfxAssetRegistry.EvaluateAssetToScheduledEvents(asset);
        Assert.Equal(2, scheduled.Count);

        // Klatka 1: przód (Z > 0), StartDelayMs = 30 + 0 = 30 ms, decay_ms = 80 ms
        Assert.Equal(30.0, scheduled[0].StartDelayMs, 2);
        Assert.Equal(80.0f, scheduled[0].Packet.decay_ms, 1);
        Assert.True(scheduled[0].Packet.entry_pos_z > 0.8f);
        Assert.Equal(0.90f, scheduled[0].Packet.energy, 2);

        // Klatka 2: tył (Z < 0), StartDelayMs = 30 + 120 = 150 ms, decay_ms = 110 ms
        Assert.Equal(150.0, scheduled[1].StartDelayMs, 2);
        Assert.Equal(110.0f, scheduled[1].Packet.decay_ms, 1);
        Assert.True(scheduled[1].Packet.entry_pos_z < -0.8f);
        Assert.Equal(0.85f, scheduled[1].Packet.energy, 2);

        // Weryfikacja end-to-end w LoomLiteEngine.TriggerNamedEffect (harmonogram StartDelayMs)
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);
        engine.Assets.RegisterGameAsset(asset);

        engine.TriggerNamedEffect("front_to_back_2d");
        engine.ProcessTick(15.0); // t=15 ms (jeszcze przed 30 ms)
        Assert.True(mock.LastFrame!.Gains.Max() < 0.01f);

        engine.ProcessTick(25.0); // t=40 ms (klatka 1 aktywna na przodzie, tył nadal czeka do 150 ms)
        Assert.True(mock.LastFrame.Gains.Take(20).Max() > 0.30f);
        Assert.True(mock.LastFrame.Gains.Skip(20).Take(20).Max() < 0.05f);

        // Przesuwamy zegar za t=150 ms
        engine.ProcessTick(40.0); // t=80
        engine.ProcessTick(40.0); // t=120 (klatka 1 wygasła)
        engine.ProcessTick(40.0); // t=160 (klatka 2 aktywna na plecach!)
        Assert.True(mock.LastFrame.Gains.Skip(20).Take(20).Max() > 0.30f);
    }

    [Fact]
    public void LhfxAssetRegistry_DesktopPacksDirectory_AvoidsDoubleNesting_AndSupportsUpdateDirectories()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lh_desktop_packs_{Guid.NewGuid():N}");
        try
        {
            string appDir = Path.Combine(tempRoot, "LibreHaptics");
            string packsDir = Path.Combine(appDir, "packs");
            string overridesDir = Path.Combine(appDir, "overrides");
            string globalDir = Path.Combine(packsDir, "_global");
            string gameDir = Path.Combine(packsDir, "demo");
            Directory.CreateDirectory(globalDir);
            Directory.CreateDirectory(gameDir);
            Directory.CreateDirectory(overridesDir);

            LhfxSerializer.SerializeToFile(
                CreateSampleAsset("global_fx", "ENVIRONMENT", 0.4f),
                Path.Combine(globalDir, "g.lhfx"));
            LhfxSerializer.SerializeToFile(
                CreateSampleAsset("game_fx", "WEAPON_RECOIL", 0.7f),
                Path.Combine(gameDir, "game.lhfx"));
            LhfxSerializer.SerializeToFile(
                CreateSampleAsset("override_fx", "CRITICAL_IMPACT", 1.0f),
                Path.Combine(overridesDir, "ov.lhfx"));

            var registry = new LhfxAssetRegistry(packsDir, explicitOverridesDirectory: overridesDir);
            registry.LoadFromDisk("demo");

            Assert.False(Directory.Exists(Path.Combine(packsDir, "packs")));
            registry.ResolveByName("global_fx", out string globalTier);
            registry.ResolveByName("game_fx", out string gameTier);
            registry.ResolveByName("override_fx", out string overrideTier);
            Assert.Equal("global_pack", globalTier);
            Assert.Equal("game_pack", gameTier);
            Assert.Equal("user_override", overrideTier);

            // Quest-style root (not ending in "packs") keeps nested packs/ and overrides/ layout.
            string questRoot = Path.Combine(tempRoot, "quest_root");
            Directory.CreateDirectory(Path.Combine(questRoot, "packs", "_global"));
            Directory.CreateDirectory(Path.Combine(questRoot, "packs", "demo"));
            Directory.CreateDirectory(Path.Combine(questRoot, "overrides"));
            LhfxSerializer.SerializeToFile(
                CreateSampleAsset("quest_global_fx", "ENVIRONMENT", 0.3f),
                Path.Combine(questRoot, "packs", "_global", "qg.lhfx"));
            LhfxSerializer.SerializeToFile(
                CreateSampleAsset("quest_game_fx", "WEAPON_RECOIL", 0.6f),
                Path.Combine(questRoot, "packs", "demo", "qgame.lhfx"));
            LhfxSerializer.SerializeToFile(
                CreateSampleAsset("quest_override_fx", "CRITICAL_IMPACT", 0.9f),
                Path.Combine(questRoot, "overrides", "qov.lhfx"));

            registry.UpdateDirectories(questRoot);
            registry.LoadFromDisk("demo");

            registry.ResolveByName("quest_global_fx", out string qGlobalTier);
            registry.ResolveByName("quest_game_fx", out string qGameTier);
            registry.ResolveByName("quest_override_fx", out string qOverrideTier);
            Assert.Equal("global_pack", qGlobalTier);
            Assert.Equal("game_pack", qGameTier);
            Assert.Equal("user_override", qOverrideTier);

            // Previously loaded Desktop assets are cleared on reload from the new root.
            registry.ResolveByName("override_fx", out string oldTier);
            Assert.Equal("semantic_analyzer", oldTier);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void LoomLiteEngine_DecayMsBoundary_AcceptsExactOneMs_AndFallsBackBelowOneMs()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        var oneMs = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.2f, 1.0f),
            energy: 0.9f,
            sharpness: 1.0f,
            baseFreqHz: 150f,
            decayMs: 1.0f,
            spreadRadius: 0.35f);
        engine.EnqueuePacket(in oneMs);
        engine.ProcessTick(1.0);
        engine.ProcessTick(12.0);
        Assert.Equal(0f, mock.LastFrame!.Gains.Max());

        var zeroMs = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.2f, 1.0f),
            energy: 0.9f,
            sharpness: 1.0f,
            baseFreqHz: 150f,
            decayMs: 0.0f,
            spreadRadius: 0.35f);
        engine.EnqueuePacket(in zeroMs);
        engine.ProcessTick(15.0);
        Assert.True(mock.LastFrame!.Gains.Max() > 0.1f);
    }

    [Fact]
    public void TrueGearEffAssetConverter_EmitsCanonicalZoneHints_AndRegistryParsesLegacySnakeCase()
    {
        const string tgEmsJson = """
        {
          "name": "arm_shock_both",
          "tracks": [
            {
              "action_type": 1,
              "start_time": 0,
              "end_time": 80,
              "start_intensity": 80,
              "end_intensity": 80,
              "intensity_mode": "Const",
              "index": [0, 100]
            }
          ]
        }
        """;

        var converted = TrueGearEffAssetConverter.Convert(tgEmsJson, "arm_shock_both");
        Assert.Equal(2, converted.Layers.Count);
        Assert.Equal("ArmLeft", converted.Layers[0].ZoneHint);
        Assert.Equal("arm_left", converted.Layers[0].Parameters["muscle_group_hint"]);
        Assert.Equal("ArmRight", converted.Layers[1].ZoneHint);
        Assert.Equal("arm_right", converted.Layers[1].Parameters["muscle_group_hint"]);

        var convertedPackets = LhfxAssetRegistry.EvaluateAssetToPackets(converted);
        Assert.Equal(2, convertedPackets.Count);
        Assert.Equal(LH_ZoneHint.ArmLeft, convertedPackets[0].zone_hint);
        Assert.Equal(LH_ZoneHint.ArmRight, convertedPackets[1].zone_hint);

        var legacyAsset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "legacy_arm_zones", Name = "Legacy Arm Zones", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.2f, 1.0f), SpreadRadius = 0.2f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "legacy_left",
                    Modality = "ems",
                    ZoneHint = "arm_left",
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f }
                },
                new()
                {
                    Id = "legacy_right",
                    Modality = "ems",
                    ZoneHint = "arm_right",
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f }
                }
            }
        };

        var legacyPackets = LhfxAssetRegistry.EvaluateAssetToPackets(legacyAsset);
        Assert.Equal(2, legacyPackets.Count);
        Assert.Equal(LH_ZoneHint.ArmLeft, legacyPackets[0].zone_hint);
        Assert.Equal(LH_ZoneHint.ArmRight, legacyPackets[1].zone_hint);
    }

    private static LhfxAsset CreateSampleAsset(string id, string bus, float intensity)
    {
        return new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = id, Name = id, TargetBus = bus },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.3f, 1f), SpreadRadius = 0.2f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "v1",
                    Modality = "vibro",
                    Parameters = new Dictionary<string, object> { ["intensity"] = intensity, ["base_freq_hz"] = 140f }
                }
            }
        };
    }
}
