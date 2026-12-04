using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

/// <summary>
/// Testy rozszerzeń ABI v1.1+ (bity 6..9 flag, ramki kontrolne UDP 19800, Postel's Law).
/// </summary>
public sealed class LoomWave6AbiAndControlTests
{
    [Fact]
    public void ReplaceByHash_ReplacesMatchingHashAndZoneVoice_WithoutTouchingOtherZones()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        const uint hashA = 0x11223344u;
        const uint hashB = 0x55667788u;

        var p1 = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, 1f),
            energy: 0.7f,
            sharpness: 0.8f,
            baseFreqHz: 120f,
            decayMs: 250f,
            spreadRadius: 0.5f,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.ReplaceByHash);
        p1.effect_hash = hashA;

        var pOtherHash = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, -1f),
            energy: 0.5f,
            sharpness: 0.8f,
            baseFreqHz: 100f,
            decayMs: 250f,
            spreadRadius: 0.5f,
            zone: LH_ZoneHint.Torso);
        pOtherHash.effect_hash = hashB;

        engine.EnqueuePacket(in p1);
        engine.EnqueuePacket(in pOtherHash);
        engine.ProcessTick(10.0);
        Assert.Equal(2, engine.ActiveVoiceCount);

        // Kolejne dwa pakiety z tym samym hashA + Torso + ReplaceByHash nie mogą zwiększyć polifonii
        engine.EnqueuePacket(in p1);
        engine.ProcessTick(10.0);
        engine.EnqueuePacket(in p1);
        engine.ProcessTick(10.0);

        Assert.Equal(2, engine.ActiveVoiceCount);
    }

    [Fact]
    public void StopByHash_RemovesMatchingActiveVoicesOnly()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        const uint hashLoop = 0xCAFEBABEu;
        const uint hashOther = 0x0BADF00Du;

        var pLoop = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, 1f),
            energy: 0.8f,
            decayMs: 500f,
            spreadRadius: 0.6f,
            zone: LH_ZoneHint.Torso);
        pLoop.effect_hash = hashLoop;

        var pOther = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, -1f),
            energy: 0.8f,
            decayMs: 500f,
            spreadRadius: 0.6f,
            zone: LH_ZoneHint.Torso);
        pOther.effect_hash = hashOther;

        engine.EnqueuePacket(in pLoop);
        engine.EnqueuePacket(in pOther);
        engine.ProcessTick(10.0);
        Assert.Equal(2, engine.ActiveVoiceCount);

        // Pakiet z flagą StopByHash natychmiast kasuje głos hashLoop, zostawiając hashOther
        var stopPkt = new LH_EventPacket
        {
            payload_type = LH_PayloadType.Parametric,
            flags = LH_Flags.StopByHash,
            effect_hash = hashLoop
        };
        engine.EnqueuePacket(in stopPkt);
        engine.ProcessTick(5.0);

        Assert.Equal(1, engine.ActiveVoiceCount);
    }

    [Fact]
    public void SustainedFlag_ArmsSafetyWatchdogOnParametricPacket()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        var sustained = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, 1f),
            energy: 0.8f,
            decayMs: 400f,
            spreadRadius: 0.6f,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.Sustained);

        engine.EnqueuePacket(in sustained);
        engine.ProcessTick(10.0);
        Assert.False(engine.Safety.IsWatchdogTimedOut);

        // Bez dalszych pakietów po > 100 ms SafetyWatchdog musi wygasić głos Sustained
        engine.ProcessTick(60.0);
        engine.ProcessTick(60.0);
        Assert.True(engine.Safety.IsWatchdogTimedOut);
        Assert.NotNull(mock.LastFrame);
        Assert.All(mock.LastFrame!.Gains, g => Assert.Equal(0.0f, g, 4));
    }

    [Fact]
    public void SuppressVibro_ZerosTorsoVibroMotors_WhilePreservingArmEmsOnHybridTopology()
    {
        using var engine = new LoomLiteEngine();
        var topo = DeviceTopologies.CreateTrueGearVest();
        using var mock = new MockHardwareBridge(topo);
        mock.Initialize();
        engine.RegisterBridge(mock);

        // Prawy przedramię EMS + szeroki spread, ale z SuppressVibro + PreferEms
        var emsOnly = LH_EventPacket.CreateKinetic(
            new Vector3(1.0f, 0.2f, 0.2f),
            energy: 0.9f,
            sharpness: 0.9f,
            baseFreqHz: 110f,
            decayMs: 120f,
            spreadRadius: 1.5f,
            bus: LH_BusID.WeaponRecoil,
            zone: LH_ZoneHint.ArmRight,
            flags: LH_Flags.PreferEms | LH_Flags.SuppressVibro);

        engine.EnqueuePacket(in emsOnly);
        engine.ProcessTick(10.0);

        Assert.NotNull(mock.LastFrame);
        float maxVibro = 0f;
        float maxEms = 0f;
        for (int i = 0; i < topo.Count; i++)
        {
            float g = mock.LastFrame!.Gains[i];
            if (topo[i].IsEms)
                maxEms = Math.Max(maxEms, g);
            else
                maxVibro = Math.Max(maxVibro, g);
        }

        Assert.Equal(0.0f, maxVibro, 4);
        Assert.True(maxEms > 0.2f, $"Expected EMS channel active with SuppressVibro, got {maxEms}");
    }

    [Fact]
    public void UnknownPayloadType_IsSafelyIgnoredByEngine()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        var futurePacket = new LH_EventPacket
        {
            payload_type = (LH_PayloadType)99,
            energy = 1.0f,
            decay_ms = 200f,
            spread_radius = 1.0f
        };

        engine.EnqueuePacket(in futurePacket);
        engine.ProcessTick(10.0);

        Assert.Equal(0, engine.ActiveVoiceCount);
    }

    [Fact]
    public async Task UdpEventReceiver_ControlPackets_AnnounceActiveGameAndStopByHash()
    {
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var receiver = new UdpEventReceiver(engine, listenPort: 0);
        string? announcedGame = null;
        receiver.ActiveGameAnnounced += gameId => announcedGame = gameId;
        receiver.Start();

        using var sender = new UdpClient();
        var endpoint = new IPEndPoint(IPAddress.Loopback, receiver.BoundPort);

        // 1. Control: SetActiveGame("standalone-CSVR") -> odpala event, nie tworzy głosu haptycznego
        byte[] setGameBytes = UdpEventReceiver.BuildSetActiveGameControlPacket("standalone-CSVR");
        Assert.Equal(64, setGameBytes.Length);
        await sender.SendAsync(setGameBytes, setGameBytes.Length, endpoint);

        bool gotGame = SpinWait.SpinUntil(() => announcedGame == "standalone-CSVR", 1500);
        Assert.True(gotGame, $"Expected ActiveGameAnnounced='standalone-CSVR', got '{announcedGame}'");
        engine.ProcessTick(5.0);
        Assert.Equal(0, engine.ActiveVoiceCount);

        // 2. Control: StopByHash zatrzymuje aktywny głos o pasującym hashu
        const uint targetHash = 0xAABBCCDDu;
        var voicePkt = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, 1f),
            energy: 0.9f,
            decayMs: 400f,
            spreadRadius: 0.6f);
        voicePkt.effect_hash = targetHash;
        engine.EnqueuePacket(in voicePkt);
        engine.ProcessTick(10.0);
        Assert.Equal(1, engine.ActiveVoiceCount);

        var stopControl = new LH_EventPacket
        {
            payload_type = LH_PayloadType.Control,
            pcm_offset = (uint)LH_ControlOp.StopByHash,
            effect_hash = targetHash
        };
        byte[] stopBytes = new byte[64];
        MemoryMarshal.Write(stopBytes, in stopControl);
        await sender.SendAsync(stopBytes, stopBytes.Length, endpoint);

        bool stopped = SpinWait.SpinUntil(() => engine.ActiveVoiceCount == 0, 1500);
        Assert.True(stopped, "Expected Control StopByHash UDP packet to stop active voice");
    }
}
