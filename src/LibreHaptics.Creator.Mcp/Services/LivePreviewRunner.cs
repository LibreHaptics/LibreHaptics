// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Creator.Core.IPC;
using LibreHaptics.Creator.Core.Safety;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.Creator.Mcp.Services;

public sealed record LivePreviewResult(
    int PacketsSent,
    float ActualDurationMs,
    string TransportMode,
    bool IsConnected,
    string ChannelName,
    bool EmsSafetyTrimmed,
    float PeakEnergy,
    bool StoppedCleanly,
    LH_Flags LastPacketFlags,
    uint LastEffectHash);

public sealed record LivePreviewStopResult(
    bool EmergencyStopSent,
    bool StopByHashSent,
    uint? StoppedEffectHash,
    string? StoppedEffectHashHex,
    bool SetActiveGameSent,
    string? ActiveGameId,
    string ChannelName);

/// <summary>
/// Runs a bounded live preview of an .lhfx effect over 128 KB IPC SHM or UDP PlayerLite
/// using Wave 6 flags and StudioSafetyInterceptor (software charge cap inspired by IEC 60601-2-10, Q &lt;= 25 uC reference limit;
/// software limits do not certify or replace hardware electrical safety; duration cap &lt;= 5000 ms).
/// </summary>
public sealed class LivePreviewRunner
{
    public const int HardMaxDurationMs = 5000;

    private readonly StudioSafetyInterceptor _safety = new();
    private readonly Func<LivePreviewTransportMode, string, int, string?, IHapticFeedbackDispatcher> _dispatcherFactory;

    public LivePreviewRunner(
        Func<LivePreviewTransportMode, string, int, string?, IHapticFeedbackDispatcher>? dispatcherFactory = null)
    {
        _dispatcherFactory = dispatcherFactory ??
            ((mode, host, port, shm) => new AutoHapticFeedbackDispatcher(mode, host, port, shm));
    }

    public async Task<LivePreviewResult> PlayAsync(
        LhfxAsset asset,
        string? transport = "auto",
        string udpHost = "127.0.0.1",
        int udpPort = 19800,
        string? customShmFilePath = null,
        int maxDurationMs = 2000,
        Vector3? incomingPosition = null,
        IReadOnlyDictionary<string, float>? telemetryOverrides = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(asset);

        int cappedDurationMs = Math.Clamp(maxDurationMs, 20, HardMaxDurationMs);
        var mode = ParseTransportMode(transport);

        using var dispatcher = _dispatcherFactory(mode, udpHost, udpPort, customShmFilePath);
        dispatcher.TryConnect();

        var telemetryCtx = HapticSimulationEngine.BuildTelemetryContext(telemetryOverrides);
        var compiled = HapticSimulationEngine.CompileBindings(asset, telemetryCtx);
        float dynamicEnergy = compiled.TryGetValue("dynamic_energy", out float de) ? Math.Clamp(de, 0f, 2f) : 1.0f;
        float? dynamicSharpness = compiled.TryGetValue("dynamic_sharpness", out float ds) ? Math.Clamp(ds, 0f, 1f) : null;
        float? dynamicFreq = compiled.TryGetValue("dynamic_freq", out float df) ? Math.Clamp(df, 10f, 400f) : null;

        float totalDurationMs = Math.Min(HapticSimulationEngine.ComputeTotalDurationMs(asset), cappedDurationMs);
        const int tickMs = 16; // ~60 Hz
        int packetsSent = 0;
        bool emsTrimmed = false;
        float peakEnergy = 0f;
        LH_Flags lastFlags = LH_Flags.None;
        LH_BusID bus = MapBus(asset.Metadata?.TargetBus);

        float tMs = 0f;
        while (tMs <= totalDurationMs && !ct.IsCancellationRequested)
        {
            float frameVibroEnergy = 0f;
            float frameEmsEnergy = 0f;
            float frameFreq = dynamicFreq ?? 180f;
            float frameSharpness = dynamicSharpness ?? 0.8f;
            bool hasActiveVibro = false;
            bool hasActiveEms = false;
            bool activeBraking = false;
            Vector3 framePos = HapticSimulationEngine.ResolveSpatialPosition(asset, null, tMs, totalDurationMs, incomingPosition);
            float frameSpread = asset.Spatial?.SpreadRadius ?? 0.08f;

            foreach (var layer in asset.Layers)
            {
                if (!layer.Enabled || layer.IsMuted) continue;
                float localMs = tMs - layer.TimeOffsetMs;
                if (localMs < 0f) continue;

                bool isEms = HapticSimulationEngine.IsEmsLayer(layer);
                float gain = 0f;

                if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var frames))
                {
                    float frameDur = SimpleMotorFrameCodec.ComputeTotalDurationMs(frames);
                    if (localMs <= frameDur &&
                        SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(layer, localMs, out var motors) &&
                        motors.Count > 0)
                    {
                        float maxM = 0f;
                        foreach (float mv in motors.Values)
                        {
                            if (mv > maxM) maxM = mv;
                        }
                        gain = Math.Clamp(maxM * dynamicEnergy, 0f, 1f);
                    }
                }
                else
                {
                    var env = layer.Envelope ?? new LhfxEnvelope();
                    float envDur = env.AttackMs + env.DecayMs + env.ReleaseMs;
                    if (localMs <= envDur)
                    {
                        float adsr = EnvelopeCalculator.CalculateAdsrGain(
                            localMs,
                            env.AttackMs,
                            env.DecayMs,
                            env.SustainLevel,
                            env.ReleaseMs,
                            EnvelopeCalculator.ParseCurveType(env.CurveType));
                        float baseInt = HapticSimulationEngine.GetParamFloat(layer.Parameters, "intensity", 0.8f);
                        gain = Math.Clamp(baseInt * adsr * dynamicEnergy, 0f, 1f);
                    }
                }

                if (gain <= 0.001f) continue;

                if (isEms)
                {
                    int pw = Math.Clamp((int)MathF.Round(HapticSimulationEngine.GetParamFloat(layer.Parameters, "pulse_width_us", 180f)), 20, 500);
                    var (safeGain, _, trimmed) = _safety.ValidateEmsPulse(gain, pw);
                    if (trimmed) emsTrimmed = true;
                    gain = safeGain;
                    hasActiveEms = true;
                    frameEmsEnergy = Math.Max(frameEmsEnergy, gain);
                }
                else
                {
                    hasActiveVibro = true;
                    frameVibroEnergy = Math.Max(frameVibroEnergy, gain);
                    if (HapticSimulationEngine.GetParamBool(layer.Parameters, "active_braking", true))
                    {
                        activeBraking = true;
                    }
                }

                framePos = HapticSimulationEngine.ResolveSpatialPosition(asset, layer, tMs, totalDurationMs, incomingPosition);
                frameSpread = HapticSimulationEngine.GetNullableParamFloat(layer.Parameters, "spread_radius")
                    ?? asset.Spatial?.SpreadRadius
                    ?? 0.08f;

                if (!dynamicFreq.HasValue)
                {
                    frameFreq = HapticSimulationEngine.GetParamFloat(layer.Parameters, "base_freq_hz", isEms ? 60f : 180f);
                }
                if (!dynamicSharpness.HasValue)
                {
                    frameSharpness = HapticSimulationEngine.GetParamFloat(layer.Parameters, "sharpness", 0.8f);
                }
            }

            float combinedEnergy = Math.Max(frameVibroEnergy, frameEmsEnergy);
            peakEnergy = Math.Max(peakEnergy, combinedEnergy);

            // Skip silent frames (e.g. tMs=0 under normalized ExponentialDecay attack) so we never emit
            // bogus zero-energy frames with fallback SuppressEms flags on EMS-only effects.
            if (!hasActiveEms && !hasActiveVibro)
            {
                tMs += tickMs;
                if (tMs <= totalDurationMs)
                {
                    await Task.Delay(tickMs, ct);
                }
                continue;
            }

            LH_Flags flags;
            if (hasActiveEms && !hasActiveVibro)
            {
                flags = LH_Flags.BypassLimiter | LH_Flags.ReplaceByHash | LH_Flags.PreferEms | LH_Flags.SuppressVibro;
            }
            else if (hasActiveEms && hasActiveVibro)
            {
                flags = LH_Flags.BypassLimiter | LH_Flags.ReplaceByHash | (activeBraking ? LH_Flags.ActiveBraking : LH_Flags.None) | LH_Flags.PreferEms;
            }
            else
            {
                flags = LH_Flags.BypassLimiter | LH_Flags.ReplaceByHash | (activeBraking ? LH_Flags.ActiveBraking : LH_Flags.None) | LH_Flags.SuppressEms;
            }

            // Use the dedicated Creator preview hash so Player replaces the live preview voice in-place
            // and stops it cleanly via StopByHash without colliding with real game effect hashes.
            var packet = LH_EventPacket.CreateKinetic(
                position: framePos,
                energy: combinedEnergy,
                sharpness: frameSharpness,
                baseFreqHz: frameFreq,
                decayMs: tickMs * 1.5f,
                spreadRadius: frameSpread,
                bus: bus,
                zone: MapZoneHint(framePos),
                flags: flags,
                effectHash: SafeHapticIpcClient.CreatorPreviewEffectHash);

            if (dispatcher.SendPacket(in packet))
            {
                packetsSent++;
                lastFlags = flags;
            }

            tMs += tickMs;
            if (tMs <= totalDurationMs)
            {
                await Task.Delay(tickMs, ct);
            }
        }

        var stopPkt = LH_EventPacket.CreateStopByHash(SafeHapticIpcClient.CreatorPreviewEffectHash, asControlPacket: false);
        bool stoppedCleanly = dispatcher.SendPacket(in stopPkt);

        return new LivePreviewResult(
            PacketsSent: packetsSent,
            ActualDurationMs: MathF.Round(totalDurationMs, 2),
            TransportMode: mode.ToString(),
            IsConnected: dispatcher.IsConnected,
            ChannelName: dispatcher.ChannelName,
            EmsSafetyTrimmed: emsTrimmed,
            PeakEnergy: MathF.Round(peakEnergy, 4),
            StoppedCleanly: stoppedCleanly,
            LastPacketFlags: lastFlags,
            LastEffectHash: SafeHapticIpcClient.CreatorPreviewEffectHash);
    }

    public LivePreviewStopResult Stop(
        string? transport = "auto",
        string udpHost = "127.0.0.1",
        int udpPort = 19800,
        string? customShmFilePath = null,
        string? stopEffectId = null,
        string? activeGameId = null)
    {
        var mode = ParseTransportMode(transport);
        using var dispatcher = _dispatcherFactory(mode, udpHost, udpPort, customShmFilePath);
        dispatcher.TryConnect();
        dispatcher.EmergencyStop();

        bool stopByHashSent = false;
        uint? stoppedHash = null;
        string? stoppedHex = null;

        if (!string.IsNullOrWhiteSpace(stopEffectId))
        {
            uint hash = LH_EffectHash.ComputeFnv1a32(stopEffectId);
            var stopParam = LH_EventPacket.CreateStopByHash(hash, asControlPacket: false);
            var stopCtrl = LH_EventPacket.CreateStopByHash(hash, asControlPacket: true);
            bool p1 = dispatcher.SendPacket(in stopParam);
            bool p2 = dispatcher.SendPacket(in stopCtrl);
            stopByHashSent = p1 || p2;
            stoppedHash = hash;
            stoppedHex = LH_EffectHash.FormatHex(hash);
        }

        bool activeGameSent = false;
        if (!string.IsNullOrWhiteSpace(activeGameId))
        {
            byte[] controlBytes = LH_EventPacket.CreateSetActiveGameControlBytes(activeGameId);
            LH_EventPacket ctrlPacket = MemoryMarshal.Read<LH_EventPacket>(controlBytes);
            activeGameSent = dispatcher.SendPacket(in ctrlPacket);
        }

        return new LivePreviewStopResult(
            EmergencyStopSent: true,
            StopByHashSent: stopByHashSent,
            StoppedEffectHash: stoppedHash,
            StoppedEffectHashHex: stoppedHex,
            SetActiveGameSent: activeGameSent,
            ActiveGameId: string.IsNullOrWhiteSpace(activeGameId) ? null : activeGameId.Trim(),
            ChannelName: dispatcher.ChannelName);
    }

    public static LivePreviewTransportMode ParseTransportMode(string? transport) =>
        (transport?.Trim().ToLowerInvariant()) switch
        {
            "shm" or "shared_memory" => LivePreviewTransportMode.ShmOnly,
            "udp" or "playerlite" => LivePreviewTransportMode.UdpOnly,
            _ => LivePreviewTransportMode.AutoShmThenUdp
        };

    public static LH_BusID MapBus(string? targetBus) =>
        (targetBus?.Trim().ToUpperInvariant()) switch
        {
            "CRITICAL_IMPACT" => LH_BusID.CriticalImpact,
            "WEAPON_RECOIL" => LH_BusID.WeaponRecoil,
            "ENVIRONMENT" => LH_BusID.Environment,
            "PLAYER_VITALS" => LH_BusID.PlayerVitals,
            "UI_FEEDBACK" => LH_BusID.UiFeedback,
            _ => LH_BusID.CriticalImpact
        };

    private static LH_ZoneHint MapZoneHint(Vector3 pos)
    {
        if (pos.Y > 1.0f) return LH_ZoneHint.Head;
        if (pos.Y < -1.0f) return LH_ZoneHint.Feet;
        if (pos.X > 1.45f) return LH_ZoneHint.HandRight;
        if (pos.X < -1.45f) return LH_ZoneHint.HandLeft;
        if (pos.X > 0.90f) return LH_ZoneHint.ArmRight;
        if (pos.X < -0.90f) return LH_ZoneHint.ArmLeft;
        return LH_ZoneHint.Torso;
    }
}
