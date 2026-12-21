// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Runtime;

namespace LibreHaptics.Player.Tests;

public sealed class MatrixTestAndAthDelayTests : IDisposable
{
    private readonly string _tempDir;

    public MatrixTestAndAthDelayTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lh_matrix_delay_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void TryCreateTestActuatorChannelPacket_MapsTorsoAndArms_AndRejectsOutOfRange()
    {
        Assert.False(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(-1, out _, out _));
        Assert.False(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(42, out _, out _));

        Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(5, out var frontPkt, out string frontKey));
        Assert.Equal("Test:Front_R1C1", frontKey);
        Assert.Equal(LH_ZoneHint.Torso, frontPkt.zone_hint);
        Assert.Equal(LH_BusID.UiFeedback, frontPkt.bus_id);
        Assert.Equal(HardwareTopologyPresets.Torso4x5ColsX[1], frontPkt.entry_pos_x, 4);
        Assert.Equal(HardwareTopologyPresets.Torso4x5RowsY[1], frontPkt.entry_pos_y, 4);
        Assert.Equal(1.0f, frontPkt.entry_pos_z, 4);
        Assert.True((frontPkt.flags & LH_Flags.SuppressEms) != 0);
        Assert.True((frontPkt.flags & LH_Flags.ActiveBraking) != 0);

        Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(20, out var backPkt, out string backKey));
        Assert.Equal("Test:Back_R0C0", backKey);
        Assert.Equal(HardwareTopologyPresets.Torso4x5ColsX[0], backPkt.entry_pos_x, 4);
        Assert.Equal(HardwareTopologyPresets.Torso4x5RowsY[0], backPkt.entry_pos_y, 4);
        Assert.Equal(-1.0f, backPkt.entry_pos_z, 4);
        Assert.True((backPkt.flags & LH_Flags.SuppressEms) != 0);

        Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(40, out var leftPkt, out string leftKey));
        Assert.Equal("Test:ArmLeft", leftKey);
        Assert.Equal(LH_ZoneHint.ArmLeft, leftPkt.zone_hint);
        Assert.Equal(-HardwareTopologyPresets.TrueGearArmEmsX, leftPkt.entry_pos_x, 4);
        Assert.True((leftPkt.flags & LH_Flags.PreferEms) != 0);
        Assert.True((leftPkt.flags & LH_Flags.SuppressVibro) != 0);

        Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(41, out var rightPkt, out string rightKey));
        Assert.Equal("Test:ArmRight", rightKey);
        Assert.Equal(LH_ZoneHint.ArmRight, rightPkt.zone_hint);
        Assert.Equal(HardwareTopologyPresets.TrueGearArmEmsX, rightPkt.entry_pos_x, 4);
        Assert.True((rightPkt.flags & LH_Flags.PreferEms) != 0);
        Assert.True((rightPkt.flags & LH_Flags.SuppressVibro) != 0);
    }

    [Fact]
    public void ClickedChannelPackets_TargetExactMotorOnTrueGear_AndArmOnHybridAndTactosy()
    {
        // Front motor 5 on TrueGear hybrid vest
        using (var engine = new LoomLiteEngine())
        using (var tg = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS, bridgeId: "tg"))
        {
            tg.Initialize();
            engine.RegisterBridge(tg);

            Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(5, out var pkt5, out string key5));
            engine.EnqueuePacket(in pkt5, sourceKey: key5);
            engine.ProcessTick(10.0);

            var gains = tg.LastFrame!.Gains;
            int peakIdx = IndexOfMax(gains, 0, 40);
            Assert.Equal(5, peakIdx);
            Assert.True(gains[5] > 0.30f);
            Assert.Equal(0f, MaxRange(gains, 20, 40), 4);
            Assert.False(tg.LastFrame.Ems is { Enabled: true });
        }

        // Back motor 20 on TrueGear hybrid vest
        using (var engine = new LoomLiteEngine())
        using (var tg = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS, bridgeId: "tg"))
        {
            tg.Initialize();
            engine.RegisterBridge(tg);

            Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(20, out var pkt20, out string key20));
            engine.EnqueuePacket(in pkt20, sourceKey: key20);
            engine.ProcessTick(10.0);

            var gains = tg.LastFrame!.Gains;
            int peakIdx = IndexOfMax(gains, 0, 40);
            Assert.Equal(20, peakIdx);
            Assert.True(gains[20] > 0.30f);
            Assert.Equal(0f, MaxRange(gains, 0, 20), 4);
            Assert.False(tg.LastFrame.Ems is { Enabled: true });
        }

        // Left arm channel 40 on TrueGear hybrid: EMS active, torso motors suppressed
        using (var engine = new LoomLiteEngine())
        using (var tg = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS, bridgeId: "tg"))
        {
            tg.Initialize();
            engine.RegisterBridge(tg);

            Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(40, out var pktLeft, out string keyLeft));
            engine.EnqueuePacket(in pktLeft, sourceKey: keyLeft);
            engine.ProcessTick(10.0);

            Assert.True(tg.LastFrame!.Ems is { Enabled: true });
            Assert.True(tg.LastFrame.Gains[40] > 0.30f);
            Assert.Equal(0f, tg.LastFrame.Gains[41], 4);
            Assert.Equal(0f, MaxRange(tg.LastFrame.Gains, 0, 40), 4);
        }

        // Left arm channel 40 on non-hybrid bHaptics X40 + Tactosy Left: Tactosy active, torso silent
        using (var engine = new LoomLiteEngine())
        using (var x40 = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "x40"))
        using (var tactosyL = new MockHardwareBridge(DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true), SupportedModalities.Vibration, bridgeId: "tactosy_l"))
        {
            x40.Initialize();
            tactosyL.Initialize();
            engine.RegisterBridge(x40);
            engine.RegisterBridge(tactosyL);

            Assert.True(LoomRuntimeHost.TryCreateTestActuatorChannelPacket(40, out var pktLeft, out string keyLeft));
            engine.EnqueuePacket(in pktLeft, sourceKey: keyLeft);
            engine.ProcessTick(10.0);

            Assert.True(tactosyL.LastFrame!.Gains.Max() > 0.30f);
            Assert.Equal(0f, x40.LastFrame!.Gains.Max(), 4);
        }
    }

    [Fact]
    public void TriggerTestActuatorChannel_RespectsKillSwitchAndBounds()
    {
        var appPaths = new TestTempAppPaths(Path.Combine(_tempDir, "host_app"));
        var caps = PlatformCapabilities.CreateDesktop(OperatingSystem.IsWindows(), appPaths.DefaultPacksDirectory);
        using var host = new LoomRuntimeHost(appPaths, caps);
        var cfg = PlayerConfigStore.CreateDefault(caps, appPaths.DefaultPacksDirectory);
        cfg.EnableSharedMemoryIpc = false;
        cfg.LocalUdpEventPort = 0;

        host.Initialize(cfg);
        Assert.NotNull(host.Engine);

        Assert.False(host.TriggerTestActuatorChannel(-1));
        Assert.False(host.TriggerTestActuatorChannel(42));
        Assert.True(host.TriggerTestActuatorChannel(0));

        host.TriggerEmergencyKillSwitch();
        Assert.False(host.TriggerTestActuatorChannel(5));
        Assert.False(host.TriggerTestActuatorChannel(40));
    }

    [Fact]
    public void AthOutputDelay_PersistsAndClampsTo0Through300Ms()
    {
        var dir = Path.Combine(_tempDir, "cfg");
        Directory.CreateDirectory(dir);
        var cfg = new PlayerConfig { AudioToHapticsDelayMs = 175 };
        PlayerConfigStore.Save(dir, cfg);

        var loaded = PlayerConfigStore.Load(dir);
        Assert.Equal(175, loaded.AudioToHapticsDelayMs);

        var built = LoomRuntimeHost.BuildAthSettings(loaded);
        Assert.Equal(175, built.OutputDelayMs);

        var proc = new AudioToHapticsProcessor(48000);
        proc.UpdateSettings(built);
        Assert.Equal(175, proc.CurrentOutputDelayMs);

        var lowCfg = new PlayerConfig { AudioToHapticsDelayMs = -50 };
        Assert.Equal(0, LoomRuntimeHost.BuildAthSettings(lowCfg).OutputDelayMs);
        proc.UpdateSettings(built with { OutputDelayMs = -20 });
        Assert.Equal(0, proc.CurrentOutputDelayMs);

        var highCfg = new PlayerConfig { AudioToHapticsDelayMs = 999 };
        Assert.Equal(AudioToHapticsProcessor.MaxOutputDelayMs, LoomRuntimeHost.BuildAthSettings(highCfg).OutputDelayMs);
        proc.UpdateSettings(built with { OutputDelayMs = 999 });
        Assert.Equal(AudioToHapticsProcessor.MaxOutputDelayMs, proc.CurrentOutputDelayMs);
    }

    [Fact]
    public void DelayedVoiceCap_IsSeparateFromActiveVoiceCap_SoAthDelayNeverEvictsActiveVoices()
    {
        using var engine = new LoomLiteEngine();
        using var vest = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, bridgeId: "vest");
        vest.Initialize();
        engine.RegisterBridge(vest);

        // Enqueue an active Environment voice
        var activePkt = LH_EventPacket.CreateKinetic(
            new Vector3(0.25f, 0.40f, 1.0f),
            energy: 0.90f,
            sharpness: 0.90f,
            baseFreqHz: 100f,
            decayMs: 200f,
            spreadRadius: 0.50f,
            bus: LH_BusID.Environment,
            zone: LH_ZoneHint.Torso);
        engine.EnqueuePacket(in activePkt, startDelayMs: 0.0, sourceKey: "ActiveEnv");
        engine.ProcessTick(10.0);
        Assert.True(vest.LastFrame!.Gains.Max() > 0.30f);

        // Flood with 24 delayed Environment voices (> MaxPolyphonyPerBus = 16, < MaxDelayedVoicesPerBus = 64)
        for (int i = 0; i < 24; i++)
        {
            var delayedPkt = LH_EventPacket.CreateKinetic(
                new Vector3(-0.25f, -0.40f, 1.0f),
                energy: 0.85f,
                sharpness: 0.90f,
                baseFreqHz: 100f,
                decayMs: 120f,
                spreadRadius: 0.50f,
                bus: LH_BusID.Environment,
                zone: LH_ZoneHint.Torso);
            engine.EnqueuePacket(in delayedPkt, startDelayMs: 250.0, sourceKey: $"DelayedAth:{i}");
        }

        // At t = 20 ms: the original active voice must still be alive and driving the vest
        engine.ProcessTick(10.0);
        Assert.True(engine.IsKeyActive("ActiveEnv"));
        Assert.True(vest.LastFrame!.Gains.Max() > 0.25f);

        // Advance past the 250 ms delay window: delayed voices should now fire
        engine.ProcessTick(250.0);
        Assert.True(vest.LastFrame!.Gains.Max() > 0.25f);
    }

    private static int IndexOfMax(float[] values, int start, int count)
    {
        int bestIdx = start;
        float bestVal = values[start];
        for (int i = start + 1; i < start + count; i++)
        {
            if (values[i] > bestVal)
            {
                bestVal = values[i];
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static float MaxRange(float[] values, int start, int endExclusive)
    {
        float max = 0f;
        for (int i = start; i < endExclusive; i++)
        {
            if (values[i] > max)
                max = values[i];
        }
        return max;
    }

    private sealed class TestTempAppPaths : IAppPaths
    {
        public string ConfigDirectory { get; }
        public string CacheDirectory { get; }
        public string LogsDirectory { get; }
        public string DefaultPacksDirectory { get; }
        public string UserOverridesDirectory { get; }
        public string RuntimeDirectory { get; }

        public TestTempAppPaths(string root)
        {
            ConfigDirectory = Path.Combine(root, "config");
            CacheDirectory = Path.Combine(root, "cache");
            LogsDirectory = Path.Combine(root, "logs");
            DefaultPacksDirectory = Path.Combine(root, "packs");
            UserOverridesDirectory = Path.Combine(root, "overrides");
            RuntimeDirectory = Path.Combine(root, "runtime");

            Directory.CreateDirectory(ConfigDirectory);
            Directory.CreateDirectory(CacheDirectory);
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(DefaultPacksDirectory);
            Directory.CreateDirectory(UserOverridesDirectory);
            Directory.CreateDirectory(RuntimeDirectory);
        }
    }
}
