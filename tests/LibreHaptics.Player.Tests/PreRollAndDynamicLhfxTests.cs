// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class PreRollAndDynamicLhfxTests
{
    [Fact]
    public void PreRoll_AlignsFasterLraAndEmsBridgesToErm_AndPreservesShortImpulses()
    {
        using var engine = new LoomLiteEngine();
        // Use MirrorAll so Pre-Roll timing is verified independently of Vibro+EMS crossover ducking.
        engine.RoutingPolicy = new MultiDeviceRoutingPolicy(HybridModality: HybridModalityMode.MirrorAll);

        using var erm = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "erm", latencyProfile: ActuatorLatencyProfile.Erm);
        using var lra = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "lra", latencyProfile: ActuatorLatencyProfile.Lra);
        using var ems = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "ems", latencyProfile: ActuatorLatencyProfile.Ems);
        erm.Initialize();
        lra.Initialize();
        ems.Initialize();
        engine.RegisterBridge(erm);
        engine.RegisterBridge(lra);
        engine.RegisterBridge(ems);

        Assert.Equal(0.0, engine.GetBridgePreRollDelayMs(erm), 2);
        Assert.Equal(15.0, engine.GetBridgePreRollDelayMs(lra), 2);
        Assert.Equal(25.95, engine.GetBridgePreRollDelayMs(ems), 2);

        // Short 18 ms impulse must stay alive long enough for LRA (+15 ms) and EMS (+25.95 ms) to fire.
        var pulse = LH_EventPacket.CreateKinetic(
            new Vector3(0.25f, 0.40f, 1.0f),
            energy: 0.90f,
            sharpness: 1.0f,
            baseFreqHz: 140f,
            decayMs: 18f,
            spreadRadius: 0.55f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.PreferEms);
        engine.EnqueuePacket(in pulse);

        // t = 5 ms: ERM active, LRA and EMS still waiting for Pre-Roll delay.
        engine.ProcessTick(5.0);
        Assert.True(erm.LastFrame!.Gains.Max() > 0.30f);
        Assert.Equal(0f, lra.LastFrame!.Gains.Max(), 4);
        Assert.Equal(0f, ems.LastFrame!.Gains.Max(), 4);

        // t = 16 ms: LRA just entered active phase, EMS still waiting.
        engine.ProcessTick(11.0);
        Assert.True(lra.LastFrame!.Gains.Max() > 0.30f);
        Assert.Equal(0f, ems.LastFrame!.Gains.Max(), 4);

        // t = 27 ms: EMS fires its short impulse while ERM has already completed.
        engine.ProcessTick(11.0);
        Assert.True(ems.LastFrame!.Gains.Max() > 0.30f);
        Assert.True(ems.LastFrame.Ems is { Enabled: true });
        Assert.Equal(0f, erm.LastFrame!.Gains.Max(), 4);
    }

    [Fact]
    public void PreRoll_UsesTargetDisplayTimeLead_AndStaysZeroOnSingleHomogeneousOrHybridBridge()
    {
        // Single ERM, dual ERM, and single hybrid TrueGear always report 0 ms Pre-Roll delay.
        using (var singleEngine = new LoomLiteEngine())
        using (var singleErm = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "erm1", latencyProfile: ActuatorLatencyProfile.Erm))
        {
            singleErm.Initialize();
            singleEngine.RegisterBridge(singleErm);
            Assert.Equal(0.0, singleEngine.GetBridgePreRollDelayMs(singleErm), 3);

            using var secondErm = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX16(), SupportedModalities.Vibration, bridgeId: "erm2", latencyProfile: ActuatorLatencyProfile.Erm);
            secondErm.Initialize();
            singleEngine.RegisterBridge(secondErm);
            Assert.Equal(0.0, singleEngine.GetBridgePreRollDelayMs(singleErm), 3);
            Assert.Equal(0.0, singleEngine.GetBridgePreRollDelayMs(secondErm), 3);
        }

        using (var hybridEngine = new LoomLiteEngine())
        using (var tg = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS, bridgeId: "tg", latencyProfile: ActuatorLatencyProfile.Erm))
        {
            tg.Initialize();
            hybridEngine.RegisterBridge(tg);
            Assert.Equal(0.0, hybridEngine.GetBridgePreRollDelayMs(tg), 3);
        }

        // Heterogeneous ERM + EMS with future target_display_time_ns = now + 40 ms:
        // ERM starts 25.95 ms early (at 14.05 ms), EMS fires right at 40 ms.
        ulong nowNs = 2_000_000_000_000UL;
        using var leadEngine = new LoomLiteEngine(monotonicClockNsProvider: () => nowNs);
        leadEngine.RoutingPolicy = new MultiDeviceRoutingPolicy(HybridModality: HybridModalityMode.MirrorAll);
        using var erm = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "erm", latencyProfile: ActuatorLatencyProfile.Erm);
        using var ems = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "ems", latencyProfile: ActuatorLatencyProfile.Ems);
        erm.Initialize();
        ems.Initialize();
        leadEngine.RegisterBridge(erm);
        leadEngine.RegisterBridge(ems);

        var scheduled = LH_EventPacket.CreateKinetic(
            new Vector3(0.25f, 0.40f, 1.0f),
            energy: 0.90f,
            sharpness: 1.0f,
            baseFreqHz: 140f,
            decayMs: 60f,
            spreadRadius: 0.55f,
            flags: LH_Flags.PreferEms);
        scheduled.target_display_time_ns = nowNs + 40_000_000UL;
        leadEngine.EnqueuePacket(in scheduled);

        leadEngine.ProcessTick(10.0); // t = 10 ms < 14.05 ms
        Assert.Equal(0f, erm.LastFrame!.Gains.Max(), 4);
        Assert.Equal(0f, ems.LastFrame!.Gains.Max(), 4);

        leadEngine.ProcessTick(5.0); // t = 15 ms >= 14.05 ms
        Assert.True(erm.LastFrame.Gains.Max() > 0.30f);
        Assert.Equal(0f, ems.LastFrame.Gains.Max(), 4);

        leadEngine.ProcessTick(26.0); // t = 41 ms >= 40 ms
        Assert.True(ems.LastFrame.Gains.Max() > 0.30f);

        // Hot-disconnecting ERM immediately clears EMS delay back to 0 ms.
        erm.Shutdown();
        Assert.Equal(0.0, leadEngine.GetBridgePreRollDelayMs(ems), 3);

        // Extreme and NaN RiseTimeMs profiles clamp cleanly to [0 .. 35 ms].
        using var clampEngine = new LoomLiteEngine();
        using var hugeRise = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "huge", latencyProfile: new ActuatorLatencyProfile(120f, 50f, false));
        using var nanRise = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "nan", latencyProfile: new ActuatorLatencyProfile(float.NaN, 10f, false));
        hugeRise.Initialize();
        nanRise.Initialize();
        clampEngine.RegisterBridge(hugeRise);
        clampEngine.RegisterBridge(nanRise);
        Assert.Equal(0.0, clampEngine.GetBridgePreRollDelayMs(hugeRise), 3);
        Assert.Equal(LoomLiteEngine.MaxPreRollCompensationMs, clampEngine.GetBridgePreRollDelayMs(nanRise), 3);
    }

    [Fact]
    public void DynamicLhfx_InjectsLivePacketTelemetry_ScalesVibro_AndThresholdsEmsLayer()
    {
        using var engine = new LoomLiteEngine();
        using var tg = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS, bridgeId: "tg");
        tg.Initialize();
        engine.RegisterBridge(tg);

        var dynamicAsset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "DamageBullet", Name = "Dynamic Bullet", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = null, SpreadRadius = 0.45f },
            TelemetryBindings = new Dictionary<string, string>
            {
                ["layers.vibro_core.intensity"] = "Clamp($energy * 0.9, 0.0, 1.0)",
                ["layers.ems_shock.intensity"] = "Clamp(($energy - 0.5) * 2.0, 0.0, 1.0)"
            },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "vibro_core",
                    Modality = "vibro",
                    Envelope = new LhfxEnvelope { AttackMs = 1f, DecayMs = 80f, ReleaseMs = 10f },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 0.5f,
                        ["sharpness"] = "$sharpness",
                        ["base_freq_hz"] = "80 + $sharpness * 100",
                        ["spread_radius"] = "Clamp($spread, 0.30, 1.50)",
                        ["decay_ms"] = "Clamp($decay_ms, 50, 220)"
                    }
                },
                new()
                {
                    Id = "ems_shock",
                    Modality = "ems",
                    Envelope = new LhfxEnvelope { AttackMs = 1f, DecayMs = 60f, ReleaseMs = 5f },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = 0.0f,
                        ["frequency_hz"] = 90f,
                        ["pulse_width_us"] = 220f
                    }
                }
            }
        };

        Assert.True(LhfxAssetRegistry.RequiresTelemetryEvaluation(dynamicAsset));
        engine.Assets.RegisterUserOverride(dynamicAsset);
        uint hash = LhfxAssetRegistry.ComputeFnv1aHash("DamageBullet");

        // Weak hit (energy = 0.30): Vibro plays scaled (0.27), EMS formula yields 0 so layer is skipped (no ghost 1 mA pulse).
        var weakHit = LH_EventPacket.CreateKinetic(
            new Vector3(0.25f, 0.40f, 1.0f),
            energy: 0.30f, sharpness: 0.40f, baseFreqHz: 110f, decayMs: 95f, spreadRadius: 0.60f,
            bus: LH_BusID.CriticalImpact, zone: LH_ZoneHint.Torso, effectHash: hash);
        Assert.True(engine.EnqueuePacketWithAssetOverride(in weakHit));

        var weakHist = engine.GetRecentPacketHistory();
        Assert.Single(weakHist);
        Assert.Equal(0.27f, weakHist[0].Energy, 2);
        Assert.Equal(0.60f, weakHist[0].SpreadRadius, 2);
        Assert.Equal(106f, weakHist[0].DecayMs, 1); // 1 (attack) + 95 (clamped decay_ms) + 10 (release)
        Assert.Equal(120f, weakHist[0].BaseFreqHz, 1);

        // Heavy hit (energy = 0.90): Vibro plays at 0.81 and EMS fires at (0.90 - 0.5) * 2 = 0.80 -> 32 mA, 220 us.
        engine.ClearPacketHistory();
        engine.StopAllVoices();
        var heavyHit = weakHit;
        heavyHit.energy = 0.90f;
        heavyHit.attack_sharpness = 0.80f;
        heavyHit.spread_radius = 1.10f;
        heavyHit.decay_ms = 180f;
        Assert.True(engine.EnqueuePacketWithAssetOverride(in heavyHit));

        var heavyHist = engine.GetRecentPacketHistory();
        Assert.Equal(2, heavyHist.Count);
        var emsEntry = heavyHist.Single(h => h.TriggeredEms);
        Assert.Equal(0.80f, emsEntry.Energy, 2);
        var vibroEntry = heavyHist.Single(h => !h.TriggeredEms);
        Assert.Equal(0.81f, vibroEntry.Energy, 2);
        Assert.Equal(1.10f, vibroEntry.SpreadRadius, 2);
        Assert.Equal(160f, vibroEntry.BaseFreqHz, 1);

        engine.ProcessTick(2.0);
        Assert.True(tg.LastFrame!.Ems is { Enabled: true });
        Assert.Equal(220f, tg.LastFrame.Ems!.Value.PulseWidthUs, 1);
        Assert.Equal(32f, tg.LastFrame.Ems!.Value.MaxCurrentMa, 1);
    }

    [Fact]
    public void DynamicLhfx_SupportsDynamicPositionMirroring_DurationScale_ZoneInheritance_AndStaticCompatibility()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40");
        mock.Initialize();
        engine.RegisterBridge(mock);

        // 1. Dynamic exit-echo mirroring (-$pos_z) + duration_scale
        var mirrorAsset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "PierceHit", Name = "Pierce Hit", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = null, SpreadRadius = 0.35f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "entry",
                    Modality = "vibro",
                    Envelope = new LhfxEnvelope { AttackMs = 1f, DecayMs = 50f, ReleaseMs = 5f },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = "$energy",
                        ["duration_scale"] = "Clamp($energy * 2.0, 0.5, 2.0)"
                    }
                },
                new()
                {
                    Id = "exit_echo",
                    Modality = "vibro",
                    TimeOffsetMs = 20f,
                    Envelope = new LhfxEnvelope { AttackMs = 1f, DecayMs = 40f, ReleaseMs = 0f },
                    Parameters = new Dictionary<string, object>
                    {
                        ["intensity"] = "Clamp($energy * 0.7, 0.0, 1.0)",
                        ["pos_z"] = "-$pos_z"
                    }
                }
            }
        };
        engine.Assets.RegisterUserOverride(mirrorAsset);

        var armShot = LH_EventPacket.CreateKinetic(
            new Vector3(0.45f, 0.35f, 0.90f),
            energy: 0.75f, sharpness: 0.80f, baseFreqHz: 120f, decayMs: 60f, spreadRadius: 0.40f,
            bus: LH_BusID.CriticalImpact, zone: LH_ZoneHint.ArmRight,
            effectHash: LhfxAssetRegistry.ComputeFnv1aHash("PierceHit"));
        Assert.True(engine.EnqueuePacketWithAssetOverride(in armShot));

        var hist = engine.GetRecentPacketHistory();
        Assert.Equal(2, hist.Count);
        var exitEntry = hist[0];
        var entryEntry = hist[1];

        Assert.Equal(0.45f, entryEntry.PosX, 2);
        Assert.Equal(0.90f, entryEntry.PosZ, 2);
        Assert.Equal(LH_ZoneHint.ArmRight, entryEntry.Zone);
        Assert.Equal(84f, entryEntry.DecayMs, 1); // (1 + 50 + 5) * 1.5

        Assert.Equal(0.45f, exitEntry.PosX, 2);
        Assert.Equal(-0.90f, exitEntry.PosZ, 2);
        Assert.Equal(LH_ZoneHint.Torso, exitEntry.Zone); // Recomputed from mirrored dynamic position

        // 2. Static .lhfx stays zero-telemetry-eval and plays verbatim.
        var staticAsset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "UiClick", Name = "UI Click", TargetBus = "UI_FEEDBACK" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.4f, 1f), SpreadRadius = 0.25f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "click",
                    Modality = "vibro",
                    Envelope = new LhfxEnvelope { AttackMs = 1f, DecayMs = 40f, ReleaseMs = 0f },
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.85f }
                }
            }
        };
        Assert.False(LhfxAssetRegistry.RequiresTelemetryEvaluation(staticAsset));
        engine.ClearPacketHistory();
        engine.Assets.RegisterUserOverride(staticAsset);

        var quietUi = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.4f, 1f),
            energy: 0.20f,
            effectHash: LhfxAssetRegistry.ComputeFnv1aHash("UiClick"));
        Assert.True(engine.EnqueuePacketWithAssetOverride(in quietUi));
        Assert.Equal(0.85f, engine.GetRecentPacketHistory()[0].Energy, 2);
    }
}
