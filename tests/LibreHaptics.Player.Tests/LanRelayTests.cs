// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Net;
using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Tests;

public sealed class LanRelayTests
{
    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate())
                return true;
            await Task.Delay(15);
        }
        return predicate();
    }

    [Fact]
    public void Protocol_RoundtripsHapticEventWithAllOptionalSections_AndZeroesDisplayTime()
    {
        byte[] key = LanRelayProtocol.ComputeAuthKey("4821");
        var packet = LH_EventPacket.CreateKinetic(
            new Vector3(0.25f, -0.35f, 1.0f),
            energy: 0.88f,
            sharpness: 0.92f,
            baseFreqHz: 145f,
            decayMs: 130f,
            spreadRadius: 0.45f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso,
            flags: LH_Flags.ActiveBraking | LH_Flags.PreferEms,
            effectHash: 0x12345678u);
        packet.target_display_time_ns = 999_999_999_999UL;

        var ems = new EmsFrameParameters(32.5f, 85f, 210f, Enabled: true);
        var env = new VoiceEnvelopeOverride(4f, 95f, 0.35f, 40f, EnvelopeCurveType.ExponentialDecay);
        byte[] buf = new byte[LanRelayProtocol.MaxPacketBytes];

        int len = LanRelayProtocol.EncodeHapticEvent(buf, key, in packet, 12.5, ems, env, "LHFX:ShotgunBlast");
        ReadOnlySpan<byte> wire = buf.AsSpan(0, len);

        Assert.True(LanRelayProtocol.TryDecodeHeader(wire, out var type, out byte flags, out _, out var payload));
        Assert.Equal(LanRelayMessageType.HapticEvent, type);
        Assert.True(LanRelayProtocol.TryVerifyAuthenticatedDatagram(wire, key));
        Assert.False(LanRelayProtocol.TryVerifyAuthenticatedDatagram(wire, LanRelayProtocol.ComputeAuthKey("9999")));

        // Tampering with a single byte must invalidate the HMAC tag
        byte[] tampered = wire.ToArray();
        tampered[^1] ^= 0x01;
        Assert.False(LanRelayProtocol.TryVerifyAuthenticatedDatagram(tampered, key));

        Assert.True(LanRelayProtocol.TryDecodeHapticEvent(flags, payload, out var decoded));
        Assert.Equal(0UL, decoded.Packet.target_display_time_ns);
        Assert.Equal(0x12345678u, decoded.Packet.effect_hash);
        Assert.Equal(0.88f, decoded.Packet.energy, 4);
        Assert.Equal(12.5, decoded.StartDelayMs, 3);
        Assert.Equal(ems, decoded.EmsOverride);
        Assert.Equal(env, decoded.EnvelopeOverride);
        Assert.Equal("LHFX:ShotgunBlast", decoded.SourceKey);
    }

    [Fact]
    public void Protocol_RoundtripsControlHeartbeatAndDiscoveryMessages_AndRejectsTruncatedFrames()
    {
        byte[] key = LanRelayProtocol.ComputeAuthKey("1357");
        byte[] buf = new byte[LanRelayProtocol.MaxPacketBytes];

        int ctrlLen = LanRelayProtocol.EncodeControl(buf, key, LanRelayControlOp.SetActiveGame, 0xCAFEBABEu, "steam-hl2vr");
        Assert.True(LanRelayProtocol.TryDecodeHeader(buf.AsSpan(0, ctrlLen), out var ctrlType, out byte ctrlFlags, out _, out var ctrlPayload));
        Assert.Equal(LanRelayMessageType.Control, ctrlType);
        Assert.True(LanRelayProtocol.TryVerifyAuthenticatedDatagram(buf.AsSpan(0, ctrlLen), key));
        Assert.True(LanRelayProtocol.TryDecodeControl(ctrlFlags, ctrlPayload, out var ctrl));
        Assert.Equal(LanRelayControlOp.SetActiveGame, ctrl.Op);
        Assert.Equal(0xCAFEBABEu, ctrl.EffectHash);
        Assert.Equal("steam-hl2vr", ctrl.GameId);

        int pingLen = LanRelayProtocol.EncodeHeartbeatPing(buf, key, 123456789L, "DESKTOP-RIG");
        Assert.True(LanRelayProtocol.TryDecodeHeader(buf.AsSpan(0, pingLen), out var pingType, out _, out _, out var pingPayload));
        Assert.Equal(LanRelayMessageType.HeartbeatPing, pingType);
        Assert.True(LanRelayProtocol.TryDecodeHeartbeatPing(pingPayload, out var ping));
        Assert.Equal(123456789L, ping.TimestampTicks);
        Assert.Equal("DESKTOP-RIG", ping.SenderName);

        int pongLen = LanRelayProtocol.EncodeHeartbeatPong(buf, key, 123456789L, authRejected: false, receiverKillSwitchActive: true, "Meta Quest", "TrueGear + Arms EMS");
        Assert.True(LanRelayProtocol.TryDecodeHeader(buf.AsSpan(0, pongLen), out var pongType, out byte pongFlags, out _, out var pongPayload));
        Assert.Equal(LanRelayMessageType.HeartbeatPong, pongType);
        Assert.True(LanRelayProtocol.TryVerifyAuthenticatedDatagram(buf.AsSpan(0, pongLen), key));
        Assert.True(LanRelayProtocol.TryDecodeHeartbeatPong(pongFlags, pongPayload, out var pong));
        Assert.False(pong.AuthRejected);
        Assert.True(pong.ReceiverKillSwitchActive);
        Assert.Equal("Meta Quest", pong.ReceiverName);
        Assert.Equal("TrueGear + Arms EMS", pong.ConnectedDevicesSummary);

        int probeLen = LanRelayProtocol.EncodeDiscoveryProbe(buf, 42u, 19999);
        Assert.True(LanRelayProtocol.TryDecodeHeader(buf.AsSpan(0, probeLen), out var probeType, out _, out _, out var probePayload));
        Assert.Equal(LanRelayMessageType.DiscoveryProbe, probeType);
        Assert.True(LanRelayProtocol.TryDecodeDiscoveryProbe(probePayload, out var probe));
        Assert.Equal(42u, probe.Nonce);
        Assert.Equal((ushort)19999, probe.ReplyPort);

        int annLen = LanRelayProtocol.EncodeDiscoveryAnnounce(buf, 42u, 19801, pinRequired: true, isQuest: true, "Meta Quest 3", "TactSuit X40");
        Assert.True(LanRelayProtocol.TryDecodeHeader(buf.AsSpan(0, annLen), out var annType, out byte annFlags, out _, out var annPayload));
        Assert.Equal(LanRelayMessageType.DiscoveryAnnounce, annType);
        Assert.True(LanRelayProtocol.TryDecodeDiscoveryAnnounce(annFlags, annPayload, out var ann));
        Assert.True(ann.PinRequired);
        Assert.True(ann.IsQuest);
        Assert.Equal("Meta Quest 3", ann.DeviceName);
        Assert.Equal("TactSuit X40", ann.ConnectedDevicesSummary);

        // Truncated header / payload must fail safely
        Assert.False(LanRelayProtocol.TryDecodeHeader(buf.AsSpan(0, 5), out _, out _, out _, out _));
        Assert.False(LanRelayProtocol.TryDecodeHapticEvent(0, new byte[10], out _));
    }

    [Fact]
    public void NetworkHelper_AllowsPrivateLanAndLoopback_AndRejectsPublicAddresses()
    {
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Loopback));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.IPv6Loopback));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("192.168.1.42")));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("10.0.0.5")));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("172.16.10.2")));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("172.31.255.254")));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("169.254.1.2")));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("fe80::1")));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("fd12:3456:789a::1")));
        Assert.True(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("::ffff:192.168.1.10")));

        Assert.False(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("8.8.8.8")));
        Assert.False(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("1.1.1.1")));
        Assert.False(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("172.15.255.255")));
        Assert.False(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("172.32.0.1")));
        Assert.False(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("2001:4860:4860::8888")));
        Assert.False(LanNetworkHelper.IsAllowedLanAddress(IPAddress.Parse("::ffff:8.8.8.8")));

        string pin = LanNetworkHelper.GenerateRandomPin();
        Assert.Equal(4, pin.Length);
        Assert.True(int.TryParse(pin, out int numeric) && numeric is >= 1000 and <= 9999);
    }

    [Fact]
    public async Task EndToEnd_PcResolvesLhfxOnce_ForwardsToQuest_AndRespectsSuppressLocalHardware()
    {
        using var pcEngine = new LoomLiteEngine();
        using var pcBridge = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40(), SupportedModalities.Vibration, "pc");
        pcBridge.Initialize();
        pcEngine.RegisterBridge(pcBridge);

        using var questEngine = new LoomLiteEngine();
        using var questBridge = new MockHardwareBridge(DeviceTopologies.CreateTrueGearVest(), SupportedModalities.Vibration | SupportedModalities.EMS, "quest");
        questBridge.Initialize();
        questEngine.RegisterBridge(questBridge);

        // Register .lhfx override ONLY on PC; Quest must still receive the resolved EMS + Vibro layers.
        var asset = new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = "RelayTestImpact", Name = "Relay Test Impact", TargetBus = "CRITICAL_IMPACT" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0.0f, 0.3f, 1.0f), SpreadRadius = 0.50f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "vibro",
                    Modality = "vibro",
                    Envelope = new LhfxEnvelope { AttackMs = 1f, DecayMs = 120f, ReleaseMs = 10f },
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.9f, ["sharpness"] = 0.85f }
                },
                new()
                {
                    Id = "ems",
                    Modality = "ems",
                    Envelope = new LhfxEnvelope { AttackMs = 1f, DecayMs = 80f, ReleaseMs = 5f },
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f, ["frequency_hz"] = 95f, ["pulse_width_us"] = 200f }
                }
            }
        };
        pcEngine.Assets.RegisterUserOverride(asset);
        uint hash = LhfxAssetRegistry.ComputeFnv1aHash("RelayTestImpact");

        string? announcedGame = null;
        using var receiver = new LanRelayReceiver(
            questEngine,
            pin: "2468",
            deviceDisplayName: "Meta Quest 3",
            isQuestDevice: true,
            connectedDevicesSummaryProvider: () => "TrueGear + Arms EMS",
            onActiveGameAnnounced: g => announcedGame = g,
            listenPort: 0,
            bindAddress: IPAddress.Loopback,
            enableDiscoveryResponder: false);
        receiver.Start();

        using var sender = new LanRelaySender("127.0.0.1", receiver.BoundPort, "2468", "PC-Desktop");
        sender.Start();

        pcEngine.RawPacketEnqueued += (in LH_EventPacket pkt, EmsFrameParameters? ems, double delayMs, string? key, VoiceEnvelopeOverride? env)
            => sender.SendHapticEvent(in pkt, ems, delayMs, key, env);
        pcEngine.EffectStoppedByHash += sender.SendStopByHash;

        Assert.True(await WaitUntilAsync(() => sender.IsPeerConnected));
        var senderSnap = sender.GetSnapshot();
        Assert.Equal("Meta Quest 3", senderSnap.PeerName);
        Assert.Equal("TrueGear + Arms EMS", senderSnap.RemoteDevicesSummary);
        Assert.True(senderSnap.RttMs >= 0.0 && senderSnap.RttMs < 500.0);

        // Relay-only mode: PC local bridge must stay silent while Quest plays both resolved layers.
        pcEngine.SuppressLocalHardwareOutput = true;
        var trigger = LH_EventPacket.CreateKinetic(
            new Vector3(0.0f, 0.3f, 1.0f),
            energy: 0.7f,
            sharpness: 0.8f,
            baseFreqHz: 120f,
            decayMs: 90f,
            spreadRadius: 0.4f,
            effectHash: hash);
        pcEngine.EnqueuePacket(in trigger);

        Assert.True(await WaitUntilAsync(() => receiver.ReceivedPacketCount >= 2));

        pcEngine.ProcessTick(10.0);
        // Transitioning SuppressLocalHardwareOutput to true emits an immediate EmergencyStop zero frame;
        // no haptic SubmitFrame is sent while relay-only mode is active.
        Assert.NotNull(pcBridge.LastFrame);
        Assert.True(pcBridge.LastFrame!.IsEmergencyStop);
        Assert.Equal(0f, pcBridge.LastFrame.Gains.Max(), 4);

        questEngine.ProcessTick(10.0);
        Assert.NotNull(questBridge.LastFrame);
        Assert.True(questBridge.LastFrame!.Gains.Max() > 0.25f);
        Assert.True(questBridge.LastFrame.Ems is { Enabled: true });

        // Mirror mode: both PC and Quest receive frames.
        pcEngine.SuppressLocalHardwareOutput = false;
        pcEngine.EnqueuePacket(in trigger);
        Assert.True(await WaitUntilAsync(() => receiver.ReceivedPacketCount >= 4));
        pcEngine.ProcessTick(10.0);
        Assert.NotNull(pcBridge.LastFrame);
        Assert.False(pcBridge.LastFrame!.IsEmergencyStop);
        Assert.True(pcBridge.LastFrame.Gains.Max() > 0.20f);

        // StopByHash, SetActiveGame, KillSwitch, ResetKillSwitch propagation.
        pcEngine.StopByHash(hash);
        Assert.True(await WaitUntilAsync(() =>
        {
            questEngine.ProcessTick(5.0);
            return questEngine.ActiveVoiceCount == 0;
        }));

        sender.SendSetActiveGame("steam-hl2vr");
        Assert.True(await WaitUntilAsync(() => string.Equals(announcedGame, "steam-hl2vr", StringComparison.Ordinal)));

        sender.SendKillSwitch();
        Assert.True(await WaitUntilAsync(() => questEngine.Safety.IsKillSwitchActive));

        sender.SendResetKillSwitch();
        Assert.True(await WaitUntilAsync(() => !questEngine.Safety.IsKillSwitchActive));
    }

    [Fact]
    public async Task WrongPin_IsRejectedByReceiver_AndReportedToSender()
    {
        using var questEngine = new LoomLiteEngine();
        using var receiver = new LanRelayReceiver(
            questEngine,
            pin: "7777",
            deviceDisplayName: "Meta Quest",
            isQuestDevice: true,
            listenPort: 0,
            bindAddress: IPAddress.Loopback,
            enableDiscoveryResponder: false);
        receiver.Start();

        using var badSender = new LanRelaySender("127.0.0.1", receiver.BoundPort, "1111", "Bad-PC");
        badSender.Start();

        var packet = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.2f, 1f), 0.9f, 0.9f, 120f, 100f, 0.3f);
        badSender.SendHapticEvent(in packet, null, 0.0, "Test", null);

        Assert.True(await WaitUntilAsync(() => receiver.AuthRejectedCount >= 1 && badSender.AuthRejectedByRemote));
        Assert.Equal(0, receiver.ReceivedPacketCount);
        Assert.False(badSender.IsPeerConnected);
        Assert.Equal(0, questEngine.ActiveVoiceCount);
    }

    [Fact]
    public async Task DiscoveryClient_FindsLoopbackReceiver()
    {
        using var questEngine = new LoomLiteEngine();
        using var receiver = new LanRelayReceiver(
            questEngine,
            pin: "5555",
            deviceDisplayName: "Quest 3 Test",
            isQuestDevice: true,
            connectedDevicesSummaryProvider: () => "TactSuit X40",
            listenPort: 0,
            discoveryPort: 0,
            bindAddress: IPAddress.Loopback,
            enableDiscoveryResponder: true);
        receiver.Start();
        Assert.True(receiver.BoundDiscoveryPort > 0);

        var hosts = await LanRelayDiscoveryClient.DiscoverAsync(
            discoveryPort: receiver.BoundDiscoveryPort,
            timeoutMs: 600,
            explicitProbeTargets: [IPAddress.Loopback]);

        var match = Assert.Single(hosts, h => h.Port == receiver.BoundPort);
        Assert.Equal("Quest 3 Test", match.DeviceName);
        Assert.Equal("TactSuit X40", match.ConnectedDevicesSummary);
        Assert.True(match.IsQuest);
        Assert.True(match.PinRequired);
    }
}
