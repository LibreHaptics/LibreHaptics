// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Numerics;
using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Runtime;

namespace LibreHaptics.Player.Tests;

public sealed class MultiDeviceRoutingTests
{
    private static List<ActuatorDefinition> CreateSyntheticTorsoHybridTopology()
    {
        var list = new List<ActuatorDefinition>(DeviceTopologies.CreateBhapticsX40());
        list.Add(new ActuatorDefinition(
            index: 40,
            hwId: "synthetic_hybrid",
            name: "Torso_EMS_Front",
            pos: new Vector3(0.0f, 0.25f, 1.0f),
            zone: LH_ZoneHint.Torso,
            isFront: true,
            isEms: true));
        list.Add(new ActuatorDefinition(
            index: 41,
            hwId: "synthetic_hybrid",
            name: "Torso_EMS_Back",
            pos: new Vector3(0.0f, 0.25f, -1.0f),
            zone: LH_ZoneHint.Torso,
            isFront: false,
            isEms: true));
        return list;
    }

    private sealed class CustomRoutingStrategyStub : IMultiDeviceRoutingStrategy
    {
        public string StrategyId { get; }
        public string DisplayName => "Custom Test Strategy";
        public string Description => "Test stub verifying extensible strategy dispatch.";
        public int ResolveCallCount { get; private set; }

        public CustomRoutingStrategyStub(string strategyId)
        {
            StrategyId = strategyId;
        }

        public VoiceBridgeRoutingDecision ResolveVoiceRouting(
            in LH_EventPacket packet,
            bool hasExplicitEmsOverride,
            in BridgeZoneCoverage bridgeCoverage,
            in MultiDeviceRoutingContext context,
            in MultiDeviceRoutingPolicy policy)
        {
            ResolveCallCount++;
            return new VoiceBridgeRoutingDecision(
                VibroScale: 0.25f,
                AllowEmsOnBridge: false,
                SuppressSyntheticFallback: false,
                EffectiveHybridContext: false,
                UseGentleArmSpill: false);
        }

        public ulong ComputeBridgeRoutingCacheKey(
            in BridgeZoneCoverage bridgeCoverage,
            in MultiDeviceRoutingContext context,
            in MultiDeviceRoutingPolicy policy)
            => 0x000ABCDEF12345UL;

        public string FormatRoutingSummary(
            in MultiDeviceRoutingContext context,
            in MultiDeviceRoutingPolicy policy)
            => $"CustomStrategy:{StrategyId} ({context.ConnectedBridgeCount})";
    }

    [Fact]
    public void ScenarioA_SingleVest_BhapticsFallback_OwoSolo_AndDetachedTrueGearArmBands()
    {
        // A1) bHaptics X40 solo: arm packet retains full shoulder fallback (> 0.35).
        float x40SoloArmPeak;
        using (var engine = new LoomLiteEngine())
        using (var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration))
        {
            x40.Initialize();
            engine.RegisterBridge(x40);

            var armPkt = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: 0.90f,
                sharpness: 0.80f,
                baseFreqHz: 150f,
                decayMs: 120f,
                spreadRadius: 0.20f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.PreferEms);
            engine.EnqueuePacket(in armPkt);
            engine.ProcessTick(5.0);

            x40SoloArmPeak = x40.LastFrame!.Gains.Max();
            Assert.True(x40SoloArmPeak > 0.35f);
        }

        // A2) OWO solo: SuppressEms still fires EMS so a solo EMS vest is never silenced.
        using (var engine = new LoomLiteEngine())
        using (var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS))
        {
            owo.Initialize();
            engine.RegisterBridge(owo);

            var softPkt = LH_EventPacket.CreateKinetic(
                new Vector3(0.0f, 0.25f, 1.0f),
                energy: 0.80f,
                sharpness: 0.40f,
                baseFreqHz: 100f,
                decayMs: 120f,
                spreadRadius: 0.55f,
                bus: LH_BusID.Environment,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.SuppressEms);
            engine.EnqueuePacket(in softPkt);
            engine.ProcessTick(5.0);

            Assert.NotNull(owo.LastFrame?.Ems);
            Assert.True(owo.LastFrame!.Ems!.Value.Enabled);
            Assert.True(owo.LastFrame.Gains.Max() > 0.20f);
        }

        // A3) TrueGear solo: disconnected arm EMS bands revert from gentle spill (0.62) to full fallback (0.85).
        float connectedSpillPeak;
        float detachedFallbackPeak;
        using (var engine = new LoomLiteEngine())
        using (var tg = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS))
        {
            tg.Initialize();
            engine.RegisterBridge(tg);

            var shot = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: 0.85f,
                sharpness: 0.80f,
                baseFreqHz: 150f,
                decayMs: 120f,
                spreadRadius: 0.15f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.PreferEms);

            engine.EnqueuePacket(in shot);
            engine.ProcessTick(5.0);
            connectedSpillPeak = tg.LastFrame!.Gains.Take(40).Max();

            tg.LiveZoneCoverageOverride = new BridgeZoneCoverage(HapticZoneMask.Torso, HapticZoneMask.None, IsDedicatedAccessory: false);
            engine.EnqueuePacket(in shot);
            engine.ProcessTick(5.0);
            detachedFallbackPeak = tg.LastFrame!.Gains.Take(40).Max();
            Assert.Equal(0f, tg.LastFrame.Gains[41]);
        }

        Assert.True(detachedFallbackPeak > connectedSpillPeak + 0.12f,
            $"Expected detached arm bands to fall back stronger ({detachedFallbackPeak:F3}) than gentle spill ({connectedSpillPeak:F3}).");
    }

    [Fact]
    public void ScenarioB_DualVest_BhapticsPlusOwo_ModesAndAntiTetanusFallback()
    {
        float RunPreferEms(HybridModalityMode mode, out EmsFrameParameters? owoEms, out float owoPeak, float ducking = 0.40f)
        {
            using var engine = new LoomLiteEngine();
            engine.RoutingPolicy = new MultiDeviceRoutingPolicy(
                ZoneFallbackMode.SmartOffload,
                mode,
                VibroDuckingUnderEms: ducking,
                AntiTetanusVibroFallback: true);
            using var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40");
            using var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "owo");
            x40.Initialize();
            owo.Initialize();
            engine.RegisterBridge(x40);
            engine.RegisterBridge(owo);

            var hit = LH_EventPacket.CreateKinetic(
                new Vector3(0.0f, 0.25f, 1.0f),
                energy: 0.90f,
                sharpness: 0.85f,
                baseFreqHz: 110f,
                decayMs: 120f,
                spreadRadius: 0.55f,
                bus: LH_BusID.CriticalImpact,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.PreferEms);
            engine.EnqueuePacket(in hit);
            engine.ProcessTick(5.0);

            owoEms = owo.LastFrame?.Ems;
            owoPeak = owo.LastFrame?.Gains.Max() ?? 0f;
            return x40.LastFrame?.Gains.Max() ?? 0f;
        }

        // SuppressEms: X40 plays 100%, OWO stays completely silent under SmartCrossover.
        using (var engine = new LoomLiteEngine())
        using (var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40"))
        using (var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "owo"))
        {
            x40.Initialize();
            owo.Initialize();
            engine.RegisterBridge(x40);
            engine.RegisterBridge(owo);

            var ambient = LH_EventPacket.CreateKinetic(
                new Vector3(0.0f, 0.25f, 1.0f),
                energy: 0.80f,
                sharpness: 0.40f,
                baseFreqHz: 90f,
                decayMs: 150f,
                spreadRadius: 0.65f,
                bus: LH_BusID.Environment,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.SuppressEms);
            engine.EnqueuePacket(in ambient);
            engine.ProcessTick(25.0);

            Assert.True(x40.LastFrame!.Gains.Max() > 0.25f);
            Assert.Null(owo.LastFrame!.Ems);
            Assert.Equal(0f, owo.LastFrame.Gains.Max());
        }

        // PreferEms across all 4 hybrid modes.
        float vibroLayered = RunPreferEms(HybridModalityMode.LayeredBoost, out var emsLayered, out float owoLayeredPeak);
        float vibroSmart = RunPreferEms(HybridModalityMode.SmartCrossover, out var emsSmart, out float owoSmartPeak, ducking: 0.40f);
        float vibroExclusive = RunPreferEms(HybridModalityMode.ExclusiveSplit, out var emsExclusive, out float owoExclusivePeak);

        Assert.True(emsLayered is { Enabled: true } && owoLayeredPeak > 0.20f);
        Assert.True(emsSmart is { Enabled: true } && owoSmartPeak > 0.20f);
        Assert.True(emsExclusive is { Enabled: true } && owoExclusivePeak > 0.20f);

        Assert.True(vibroSmart > 0.05f && vibroSmart < vibroLayered * 0.65f,
            $"Expected SmartCrossover vibro ({vibroSmart:F3}) to be ducked under LayeredBoost ({vibroLayered:F3}).");
        Assert.Equal(0f, vibroExclusive);

        // MirrorAll allows even SuppressEms to fire on OWO independently.
        using (var engine = new LoomLiteEngine())
        {
            engine.RoutingPolicy = new MultiDeviceRoutingPolicy(HybridModality: HybridModalityMode.MirrorAll);
            using var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40");
            using var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "owo");
            x40.Initialize();
            owo.Initialize();
            engine.RegisterBridge(x40);
            engine.RegisterBridge(owo);

            var ambient = LH_EventPacket.CreateKinetic(
                new Vector3(0.0f, 0.25f, 1.0f),
                energy: 0.80f,
                sharpness: 0.30f,
                baseFreqHz: 90f,
                decayMs: 120f,
                spreadRadius: 0.65f,
                bus: LH_BusID.Environment,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.SuppressEms);
            engine.EnqueuePacket(in ambient);
            engine.ProcessTick(35.0);

            Assert.True(x40.LastFrame!.Gains.Max() > 0.25f);
            Assert.True(owo.LastFrame!.Ems is { Enabled: true });
            Assert.True(owo.LastFrame.Gains.Max() > 0.20f);
        }

        // X40 + OWO on ArmRight (WeaponRecoil + PreferEms): gentle shoulder spill (not 0% offload) on X40.
        float soloX40Arm;
        using (var soloEngine = new LoomLiteEngine())
        using (var soloX40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "solo_x40"))
        {
            soloX40.Initialize();
            soloEngine.RegisterBridge(soloX40);
            var shot = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: 0.85f,
                sharpness: 0.80f,
                baseFreqHz: 150f,
                decayMs: 120f,
                spreadRadius: 0.20f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.PreferEms);
            soloEngine.EnqueuePacket(in shot);
            soloEngine.ProcessTick(5.0);
            soloX40Arm = soloX40.LastFrame!.Gains.Max();
        }

        using (var engine = new LoomLiteEngine())
        using (var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40"))
        using (var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "owo"))
        {
            x40.Initialize();
            owo.Initialize();
            engine.RegisterBridge(x40);
            engine.RegisterBridge(owo);

            var shot = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: 0.85f,
                sharpness: 0.80f,
                baseFreqHz: 150f,
                decayMs: 120f,
                spreadRadius: 0.20f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.PreferEms);
            engine.EnqueuePacket(in shot);
            engine.ProcessTick(5.0);

            float dualX40Arm = x40.LastFrame!.Gains.Max();
            Assert.True(owo.LastFrame!.Ems is { Enabled: true });
            Assert.True(dualX40Arm > 0.15f && dualX40Arm < soloX40Arm - 0.10f,
                $"Expected gentle shoulder spill ({dualX40Arm:F3}) lower than solo fallback ({soloX40Arm:F3}).");
        }

        // Anti-Tetanus graceful fallback in ExclusiveSplit: after 2500 ms continuous EMS, X40 recovers full Vibro.
        using (var engine = new LoomLiteEngine())
        {
            engine.Safety.UserMaxCurrentMa = 40f;
            engine.RoutingPolicy = new MultiDeviceRoutingPolicy(
                ZoneFallbackMode.SmartOffload,
                HybridModalityMode.ExclusiveSplit,
                VibroDuckingUnderEms: 0.0f,
                AntiTetanusVibroFallback: true);
            using var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40");
            using var owo = new MockHardwareBridge(DeviceTopologies.CreateOwoSkin10(), SupportedModalities.EMS, bridgeId: "owo");
            x40.Initialize();
            owo.Initialize();
            engine.RegisterBridge(x40);
            engine.RegisterBridge(owo);

            var sustained = LH_EventPacket.CreateKinetic(
                new Vector3(0.25f, 0.40f, 1.0f),
                energy: 0.90f,
                sharpness: 0.85f,
                baseFreqHz: 80f,
                decayMs: 10000f,
                spreadRadius: 0.65f,
                bus: LH_BusID.CriticalImpact,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.PreferEms | LH_Flags.Sustained);
            engine.EnqueuePacket(in sustained, new EmsFrameParameters(35f, 80f, 200f, true));

            engine.Safety.NotifyPacketReceived();
            engine.ProcessTick(20.0);
            Assert.Equal(0f, x40.LastFrame!.Gains.Max());
            Assert.True(owo.LastFrame!.Ems is { Enabled: true });

            for (int i = 0; i < 52; i++)
            {
                engine.Safety.NotifyPacketReceived();
                engine.ProcessTick(50.0);
                if (engine.Safety.IsAntiTetanusResting)
                    break;
            }

            Assert.True(engine.Safety.IsAntiTetanusResting);
            engine.Safety.NotifyPacketReceived();
            engine.ProcessTick(20.0);

            Assert.True(x40.LastFrame!.Gains.Max() > 0.25f, "Vibro vest must take over during Anti-Tetanus rest.");
            Assert.True(owo.LastFrame!.Ems is null or { Enabled: false });
            Assert.Equal(0f, owo.LastFrame.Gains.Max());
        }
    }

    [Fact]
    public void ScenarioB2_SingleSyntheticHybridTorsoVest_CoordinatesVibroAndEmsPerPolicy()
    {
        var hybridTopo = CreateSyntheticTorsoHybridTopology();

        using var engine = new LoomLiteEngine();
        using var hybrid = new MockHardwareBridge(hybridTopo, SupportedModalities.Vibration | SupportedModalities.EMS, bridgeId: "hybrid");
        hybrid.Initialize();
        engine.RegisterBridge(hybrid);

        var sharp = LH_EventPacket.CreateKinetic(
            new Vector3(0.0f, 0.25f, 1.0f),
            energy: 0.90f,
            sharpness: 0.85f,
            baseFreqHz: 110f,
            decayMs: 120f,
            spreadRadius: 0.55f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.PreferEms);

        engine.RoutingPolicy = new MultiDeviceRoutingPolicy(HybridModality: HybridModalityMode.LayeredBoost);
        engine.EnqueuePacket(in sharp);
        engine.ProcessTick(5.0);
        float layeredVibro = hybrid.LastFrame!.Gains.Take(40).Max();
        Assert.True(hybrid.LastFrame.Gains[40] > 0.20f);

        engine.StopAllVoices();
        engine.RoutingPolicy = new MultiDeviceRoutingPolicy(HybridModality: HybridModalityMode.SmartCrossover, VibroDuckingUnderEms: 0.40f);
        engine.EnqueuePacket(in sharp);
        engine.ProcessTick(5.0);
        float smartVibro = hybrid.LastFrame!.Gains.Take(40).Max();
        Assert.True(hybrid.LastFrame.Gains[40] > 0.20f);
        Assert.True(smartVibro > 0.05f && smartVibro < layeredVibro * 0.65f);

        engine.StopAllVoices();
        engine.RoutingPolicy = new MultiDeviceRoutingPolicy(HybridModality: HybridModalityMode.ExclusiveSplit);
        engine.EnqueuePacket(in sharp);
        engine.ProcessTick(5.0);
        Assert.Equal(0f, hybrid.LastFrame!.Gains.Take(40).Max());
        Assert.True(hybrid.LastFrame.Gains[40] > 0.20f);

        engine.StopAllVoices();
        var soft = sharp;
        soft.flags = LH_Flags.SuppressEms;
        engine.EnqueuePacket(in soft);
        engine.ProcessTick(5.0);
        Assert.True(hybrid.LastFrame!.Gains.Take(40).Max() > 0.25f);
        Assert.Equal(0f, hybrid.LastFrame.Gains[40]);
        Assert.Null(hybrid.LastFrame.Ems);
    }

    [Fact]
    public void ScenarioC_VestPlusTactosy_SmartOffload_HotDisconnect_AndTrueGearArmCrossover()
    {
        // C1) bHaptics X40 + Tactosy L/R with SmartOffload and hot-disconnect of Tactosy L.
        using (var engine = new LoomLiteEngine())
        using (var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40"))
        using (var tactL = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true), SupportedModalities.Vibration, bridgeId: "tact_l"))
        using (var tactR = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactosyArm(isLeft: false), SupportedModalities.Vibration, bridgeId: "tact_r"))
        {
            x40.Initialize();
            tactL.Initialize();
            tactR.Initialize();
            engine.RegisterBridge(x40);
            engine.RegisterBridge(tactL);
            engine.RegisterBridge(tactR);

            // Wide spread ArmRight must still be completely suppressed on X40 (zero synthetic fallback or bleed).
            var rightArm = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: 0.90f,
                sharpness: 0.80f,
                baseFreqHz: 150f,
                decayMs: 250f,
                spreadRadius: 1.20f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.SuppressEms);
            engine.EnqueuePacket(in rightArm);
            engine.ProcessTick(5.0);

            Assert.True(tactR.LastFrame!.Gains.Max() > 0.40f);
            Assert.Equal(0f, tactL.LastFrame!.Gains.Max());
            Assert.Equal(0f, x40.LastFrame!.Gains.Max());

            // Explicit Torso packet still plays normally on X40.
            var torsoHit = LH_EventPacket.CreateKinetic(
                new Vector3(0.40f, 0.45f, 1.0f),
                energy: 0.85f,
                sharpness: 0.80f,
                baseFreqHz: 120f,
                decayMs: 120f,
                spreadRadius: 0.45f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.SuppressEms);
            engine.StopAllVoices();
            engine.EnqueuePacket(in torsoHit);
            engine.ProcessTick(5.0);
            Assert.True(x40.LastFrame!.Gains.Max() > 0.30f);

            // Enqueue ArmLeft while Tactosy L is connected, then hot-disconnect Tactosy L.
            var leftArm = LH_EventPacket.CreateKinetic(
                new Vector3(-1.40f, 0.35f, 0.25f),
                energy: 0.90f,
                sharpness: 0.80f,
                baseFreqHz: 150f,
                decayMs: 300f,
                spreadRadius: 0.25f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmLeft,
                flags: LH_Flags.SuppressEms);
            engine.StopAllVoices();
            engine.EnqueuePacket(in leftArm);
            engine.ProcessTick(5.0);
            Assert.True(tactL.LastFrame!.Gains.Max() > 0.40f);
            Assert.Equal(0f, x40.LastFrame!.Gains.Max());

            // Hot-disconnect invalidates cache on the active voice immediately.
            tactL.Shutdown();
            engine.ProcessTick(5.0);
            Assert.True(x40.LastFrame!.Gains.Max() > 0.30f, "ArmLeft must return immediately to X40 left shoulder after Tactosy L disconnects.");
            Assert.Equal(0f, tactR.LastFrame!.Gains.Max());

            // ArmRight stays exclusively offloaded to Tactosy R.
            engine.StopAllVoices();
            engine.EnqueuePacket(in rightArm);
            engine.ProcessTick(5.0);
            Assert.True(tactR.LastFrame!.Gains.Max() > 0.40f);
            Assert.Equal(0f, x40.LastFrame!.Gains.Max());

            // AlwaysMirror restores synthetic fallback onto X40.
            engine.RoutingPolicy = new MultiDeviceRoutingPolicy(ZoneFallback: ZoneFallbackMode.AlwaysMirror);
            engine.ProcessTick(5.0);
            Assert.True(x40.LastFrame!.Gains.Max() > 0.30f);
            Assert.True(tactR.LastFrame!.Gains.Max() > 0.40f);
        }

        // StrictZones prevents vest fallback even without accessories connected.
        using (var engine = new LoomLiteEngine())
        using (var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40"))
        {
            engine.RoutingPolicy = new MultiDeviceRoutingPolicy(ZoneFallback: ZoneFallbackMode.StrictZones);
            x40.Initialize();
            engine.RegisterBridge(x40);

            var armHit = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: 0.90f,
                sharpness: 0.80f,
                baseFreqHz: 150f,
                decayMs: 120f,
                spreadRadius: 0.30f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.SuppressEms);
            engine.EnqueuePacket(in armHit);
            engine.ProcessTick(5.0);
            Assert.Equal(0f, x40.LastFrame!.Gains.Max());
        }

        // C2) TrueGear + Tactosy L/R crossover on arms with torso offload.
        using (var engine = new LoomLiteEngine())
        using (var tg = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS, bridgeId: "tg"))
        using (var tactL = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true), SupportedModalities.Vibration, bridgeId: "tact_l"))
        using (var tactR = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactosyArm(isLeft: false), SupportedModalities.Vibration, bridgeId: "tact_r"))
        {
            tg.Initialize();
            tactL.Initialize();
            tactR.Initialize();
            engine.RegisterBridge(tg);
            engine.RegisterBridge(tactL);
            engine.RegisterBridge(tactR);

            var sharpArmR = LH_EventPacket.CreateKinetic(
                new Vector3(1.40f, 0.35f, 0.25f),
                energy: 0.90f,
                sharpness: 0.85f,
                baseFreqHz: 150f,
                decayMs: 120f,
                spreadRadius: 0.25f,
                bus: LH_BusID.WeaponRecoil,
                zone: LH_ZoneHint.ArmRight,
                flags: LH_Flags.PreferEms);
            engine.EnqueuePacket(in sharpArmR);
            engine.ProcessTick(5.0);

            float tactRDucked = tactR.LastFrame!.Gains.Max();
            Assert.True(tg.LastFrame!.Gains[41] > 0.40f);
            Assert.Equal(0f, tg.LastFrame.Gains.Take(40).Max());
            Assert.True(tactRDucked > 0.05f);

            var softArmR = sharpArmR;
            softArmR.flags = LH_Flags.SuppressEms;
            engine.StopAllVoices();
            engine.EnqueuePacket(in softArmR);
            engine.ProcessTick(5.0);

            float tactRFull = tactR.LastFrame!.Gains.Max();
            Assert.Equal(0f, tg.LastFrame!.Gains[41]);
            Assert.Equal(0f, tg.LastFrame.Gains.Take(40).Max());
            Assert.True(tactRFull > tactRDucked * 1.4f,
                $"Expected SuppressEms Tactosy R ({tactRFull:F3}) higher than SmartCrossover ducked ({tactRDucked:F3}).");
        }
    }

    [Fact]
    public void DualChannelForceTubeStock_IsolatesRightAndLeftShots()
    {
        using var engine = new LoomLiteEngine();
        using var stock = new MockHardwareBridge(
            HardwareTopologyPresets.CreateForceTubeStock(),
            SupportedModalities.Vibration,
            bridgeId: "forcetube");
        stock.Initialize();
        engine.RegisterBridge(stock);

        var rightShot = LH_EventPacket.CreateKinetic(
            new Vector3(1.75f, 0.10f, 0.30f),
            energy: 0.90f,
            sharpness: 0.90f,
            baseFreqHz: 150f,
            decayMs: 90f,
            spreadRadius: 0.20f,
            bus: LH_BusID.WeaponRecoil,
            zone: LH_ZoneHint.HandRight,
            flags: LH_Flags.SuppressEms);
        engine.EnqueuePacket(in rightShot);
        engine.ProcessTick(5.0);

        Assert.True(stock.LastFrame!.Gains[0] > 0.40f, "Stock_R (index 0) must fire on right-hand recoil.");
        Assert.Equal(0f, stock.LastFrame.Gains[1]);
    }

    [Fact]
    public void RoutingStrategyRegistry_SupportsPluggableCustomStrategies_AndSafeFallback()
    {
        string customId = $"test_custom_routing_{Guid.NewGuid():N}";
        var customStrategy = new CustomRoutingStrategyStub(customId);
        MultiDeviceRoutingStrategyRegistry.Register(customStrategy);

        using var engine = new LoomLiteEngine();
        using var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40");
        x40.Initialize();
        engine.RegisterBridge(x40);

        engine.RoutingPolicy = new MultiDeviceRoutingPolicy(StrategyId: customId);
        Assert.Same(customStrategy, engine.RoutingStrategy);
        Assert.Equal($"CustomStrategy:{customId} (1)", engine.GetRoutingSummary());

        var pulse = LH_EventPacket.CreateKinetic(
            new Vector3(0.0f, 0.25f, 1.0f),
            energy: 0.80f,
            sharpness: 0.80f,
            baseFreqHz: 120f,
            decayMs: 120f,
            spreadRadius: 0.45f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso);
        engine.EnqueuePacket(in pulse);
        engine.ProcessTick(5.0);
        Assert.True(customStrategy.ResolveCallCount >= 1);
        float customPeak = x40.LastFrame!.Gains.Max();

        // Unknown StrategyId safely falls back to SmartCrossoverRoutingStrategy.
        engine.RoutingPolicy = new MultiDeviceRoutingPolicy(StrategyId: "non_existent_strategy_xyz");
        Assert.Same(SmartCrossoverRoutingStrategy.Instance, engine.RoutingStrategy);
        engine.ProcessTick(5.0);
        float defaultPeak = x40.LastFrame!.Gains.Max();
        Assert.True(defaultPeak > customPeak * 2.0f);
    }

    [Fact]
    public void PlayerConfig_LegacyJsonDefaults_RoundTrip_AndApplyRoutingPolicy()
    {
        const string legacyJson = """
        {
          "EmsMaxCurrentMa": 35.0
        }
        """;
        var legacyCfg = JsonSerializer.Deserialize<PlayerConfig>(legacyJson)!;
        Assert.Equal(ZoneFallbackMode.SmartOffload, legacyCfg.ZoneFallbackMode);
        Assert.Equal(HybridModalityMode.SmartCrossover, legacyCfg.HybridModalityMode);
        Assert.Equal((byte)40, legacyCfg.VibroDuckingUnderEmsPct);
        Assert.True(legacyCfg.AntiTetanusVibroFallback);
        Assert.Equal(MultiDeviceRoutingPolicy.DefaultStrategyId, legacyCfg.RoutingStrategyId);

        legacyCfg.ZoneFallbackMode = ZoneFallbackMode.StrictZones;
        legacyCfg.HybridModalityMode = HybridModalityMode.ExclusiveSplit;
        legacyCfg.VibroDuckingUnderEmsPct = 25;
        legacyCfg.AntiTetanusVibroFallback = false;
        legacyCfg.RoutingStrategyId = "smart_crossover_v1";

        var roundTripped = JsonSerializer.Deserialize<PlayerConfig>(JsonSerializer.Serialize(legacyCfg))!;
        Assert.Equal(ZoneFallbackMode.StrictZones, roundTripped.ZoneFallbackMode);
        Assert.Equal(HybridModalityMode.ExclusiveSplit, roundTripped.HybridModalityMode);
        Assert.Equal((byte)25, roundTripped.VibroDuckingUnderEmsPct);
        Assert.False(roundTripped.AntiTetanusVibroFallback);
        Assert.Equal("smart_crossover_v1", roundTripped.RoutingStrategyId);

        using var engine = new LoomLiteEngine();
        LoomRuntimeHost.ApplyRoutingPolicy(engine, roundTripped);
        Assert.Equal(ZoneFallbackMode.StrictZones, engine.RoutingPolicy.ZoneFallback);
        Assert.Equal(HybridModalityMode.ExclusiveSplit, engine.RoutingPolicy.HybridModality);
        Assert.Equal(0.25f, engine.RoutingPolicy.VibroDuckingUnderEms, 3);
        Assert.False(engine.RoutingPolicy.AntiTetanusVibroFallback);
        Assert.Equal("smart_crossover_v1", engine.RoutingPolicy.StrategyId);

        foreach (var defaults in new[] { MultiDeviceRoutingPolicy.Default, new MultiDeviceRoutingPolicy() })
        {
            Assert.Equal(ZoneFallbackMode.SmartOffload, defaults.ZoneFallback);
            Assert.Equal(HybridModalityMode.SmartCrossover, defaults.HybridModality);
            Assert.Equal(0.40f, defaults.VibroDuckingUnderEms, 3);
            Assert.True(defaults.AntiTetanusVibroFallback);
            Assert.Equal(MultiDeviceRoutingPolicy.DefaultStrategyId, defaults.StrategyId);
        }
    }
}
