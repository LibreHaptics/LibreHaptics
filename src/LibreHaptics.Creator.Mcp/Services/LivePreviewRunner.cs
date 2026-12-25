// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Linq;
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
        CancellationToken ct = default,
        LH_EventPacket? incomingPacket = null)
    {
        ArgumentNullException.ThrowIfNull(asset);

        int cappedDurationMs = Math.Clamp(maxDurationMs, 20, HardMaxDurationMs);
        var mode = ParseTransportMode(transport);

        using var dispatcher = _dispatcherFactory(mode, udpHost, udpPort, customShmFilePath);
        dispatcher.TryConnect();

        var telemetryCtx = HapticSimulationEngine.BuildTelemetryContext(telemetryOverrides, incomingPacket);
        var (evalCtx, compiled, failedBindings) = HapticSimulationEngine.EvaluateBindingsSequential(asset, telemetryCtx);
        float dynamicEnergy = compiled.TryGetValue("dynamic_energy", out float de) ? Math.Clamp(de, 0f, 2f) : 1.0f;
        float? dynamicSharpness = compiled.TryGetValue("dynamic_sharpness", out float ds) ? Math.Clamp(ds, 0f, 1f) : null;
        float? dynamicFreq = compiled.TryGetValue("dynamic_freq", out float df) ? Math.Clamp(df, 10f, 400f) : null;

        float totalDurationMs = Math.Min(HapticSimulationEngine.ComputeTotalDurationMs(asset), cappedDurationMs);
        const int tickMs = 16; // ~60 Hz
        int packetsSent = 0;
        bool emsTrimmed = false;
        float peakEnergy = 0f;
        LH_Flags lastFlags = LH_Flags.None;
        uint lastHash = SafeHapticIpcClient.CreatorPreviewEffectHash;
        var activeHashes = new HashSet<uint>();
        var activeZoneByHash = new Dictionary<uint, LH_ZoneHint>();
        var previousFrameHashes = new HashSet<uint>();
        bool singleLayerAsset = asset.Layers.Count(l => l.Enabled && !l.IsMuted) <= 1;
        LH_BusID bus = MapBus(asset.Metadata?.TargetBus);

        float tMs = 0f;
        while (tMs <= totalDurationMs && !ct.IsCancellationRequested)
        {
            var frameEntries = new List<(uint Hash, LhfxLayer Layer, float Gain, bool IsEms, bool ActiveBraking, bool AllowEms, Vector3 Pos, float Spread, LH_ZoneHint Zone, float Freq, float Glide, float Sharpness, LH_WaveShape WaveShape, float RemainingMs)>();
            float frameVibroEnergy = 0f;
            float frameEmsEnergy = 0f;

            foreach (var layer in asset.Layers)
            {
                if (!layer.Enabled || layer.IsMuted) continue;
                float localMs = tMs - layer.TimeOffsetMs;
                if (localMs < 0f) continue;

                bool isEms = HapticSimulationEngine.IsEmsLayer(layer);
                float gain = 0f;
                float remainingMs = tickMs;
                Vector3 layerPos = HapticSimulationEngine.ResolveSpatialPosition(asset, layer, tMs, totalDurationMs, incomingPosition, evalCtx, compiled, failedBindings);
                float layerSpread = HapticSimulationEngine.GetNullableParamFloat(layer.Parameters, "spread_radius")
                    ?? asset.Spatial?.SpreadRadius
                    ?? 0.08f;
                LH_ZoneHint? motorClusterZone = null;

                if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var frames))
                {
                    float frameDur = SimpleMotorFrameCodec.ComputeTotalDurationMs(frames);
                    if (localMs <= frameDur &&
                        SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(layer, localMs, out var motors) &&
                        motors.Count > 0)
                    {
                        remainingMs = Math.Max(10f, frameDur - localMs);
                        float maxM = 0f;
                        foreach (float mv in motors.Values)
                        {
                            if (mv > maxM) maxM = mv;
                        }
                        gain = Math.Clamp(maxM * dynamicEnergy, 0f, 1f);

                        string matchOverlay = layer.DeviceFilter?.FirstOrDefault() ?? "bhaptics_x40";
                        var topology = HardwareTopologyPresets.CreateById(matchOverlay);
                        var byIdx = topology.ToDictionary(a => a.Index);
                        Vector3 sum = Vector3.Zero;
                        float wSum = 0f;
                        var matched = new List<ActuatorDefinition>(motors.Count);
                        foreach (var kv in motors)
                        {
                            if (kv.Value > 0.005f && byIdx.TryGetValue(kv.Key, out var act))
                            {
                                sum += act.PositionTcs * kv.Value;
                                wSum += kv.Value;
                                matched.Add(act);
                            }
                        }
                        if (wSum > 0f)
                        {
                            layerPos = sum / wSum;
                            float maxDist = 0.12f;
                            foreach (var act in matched)
                            {
                                float d = Vector3.Distance(layerPos, act.PositionTcs);
                                if (d > maxDist) maxDist = d;
                            }
                            if (HapticSimulationEngine.GetNullableParamFloat(layer.Parameters, "spread_radius") == null)
                            {
                                layerSpread = Math.Clamp(maxDist, 0.08f, 0.50f);
                            }
                            if (matched.Select(a => a.Zone).Distinct().Count() == 1)
                            {
                                motorClusterZone = matched[0].Zone;
                            }
                        }
                    }
                }
                else
                {
                    var env = layer.Envelope ?? new LhfxEnvelope();
                    float durScale = Math.Clamp(ResolveLayerFloat(layer, "duration_scale", null, 1.0f, evalCtx, compiled), 0.05f, 10.0f);
                    float rawDecay = ResolveLayerFloat(layer, "decay_ms", null, Math.Max(1f, env.DecayMs), evalCtx, compiled);
                    float scaledAttackMs = Math.Max(0f, env.AttackMs * durScale);
                    float scaledDecayMs = Math.Max(1f, rawDecay * durScale);
                    float scaledReleaseMs = Math.Max(0f, env.ReleaseMs * durScale);
                    float envDur = Math.Max(1f, scaledAttackMs + scaledDecayMs + scaledReleaseMs);
                    if (localMs <= envDur)
                    {
                        remainingMs = Math.Max(10f, envDur - localMs);
                        float adsr = EnvelopeCalculator.CalculateAdsrGain(
                            localMs,
                            scaledAttackMs,
                            scaledDecayMs,
                            env.SustainLevel,
                            scaledReleaseMs,
                            EnvelopeCalculator.ParseCurveType(env.CurveType));
                        float baseInt = ResolveLayerFloat(layer, "intensity", "energy", 0.8f, evalCtx, compiled);
                        gain = Math.Clamp(baseInt * adsr * dynamicEnergy, 0f, 1f);
                    }
                }

                if (gain <= 0.001f) continue;

                bool activeBraking = false;
                bool allowEms = false;
                if (isEms)
                {
                    int pw = Math.Clamp((int)MathF.Round(ResolveLayerFloat(layer, "pulse_width_us", null, 180f, evalCtx, compiled)), 20, 500);
                    var (safeGain, _, trimmed) = _safety.ValidateEmsPulse(gain, pw);
                    if (trimmed) emsTrimmed = true;
                    gain = safeGain;
                    frameEmsEnergy = Math.Max(frameEmsEnergy, gain);
                }
                else
                {
                    frameVibroEnergy = Math.Max(frameVibroEnergy, gain);
                    activeBraking = HapticSimulationEngine.GetParamBool(layer.Parameters, "active_braking", true);
                    allowEms = HapticSimulationEngine.GetParamBool(layer.Parameters, "allow_ems", false);
                }

                LH_ZoneHint layerZone = !string.IsNullOrWhiteSpace(layer.ZoneHint)
                    ? HapticSimulationEngine.ResolveLayerZone(layer, layerPos)
                    : (motorClusterZone ?? HapticSimulationEngine.ResolveLayerZone(layer, layerPos));
                float layerFreq = dynamicFreq ?? ResolveLayerFloat(layer, "base_freq_hz", "frequency_hz", isEms ? 60f : 180f, evalCtx, compiled);
                float layerGlide = ResolveLayerFloat(layer, "freq_glide_hz", "glide_hz", 0f, evalCtx, compiled);
                float layerSharpness = dynamicSharpness ?? ResolveLayerFloat(layer, "sharpness", null, 0.8f, evalCtx, compiled);
                LH_WaveShape layerWave = HapticSimulationEngine.ParseWaveShape(layer.Parameters);

                frameEntries.Add((SafeHapticIpcClient.ComputePreviewLayerHash(layer.Id), layer, gain, isEms, activeBraking, allowEms, layerPos, Math.Clamp(layerSpread, 0.01f, 2.50f), layerZone, layerFreq, layerGlide, layerSharpness, layerWave, remainingMs));
            }

            float combinedEnergy = Math.Max(frameVibroEnergy, frameEmsEnergy);
            peakEnergy = Math.Max(peakEnergy, combinedEnergy);

            var currentFrameHashes = new HashSet<uint>();
            foreach (var e in frameEntries)
            {
                uint packetHash = singleLayerAsset ? SafeHapticIpcClient.CreatorPreviewEffectHash : e.Hash;
                currentFrameHashes.Add(packetHash);
            }

            foreach (uint staleHash in previousFrameHashes)
            {
                if (!currentFrameHashes.Contains(staleHash))
                {
                    var stopStale = LH_EventPacket.CreateStopByHash(staleHash, asControlPacket: false);
                    dispatcher.SendPacket(in stopStale);
                    activeZoneByHash.Remove(staleHash);
                }
            }

            previousFrameHashes.Clear();
            foreach (uint h in currentFrameHashes)
            {
                previousFrameHashes.Add(h);
            }

            // Skip silent frames (e.g. tMs=0 under normalized ExponentialDecay attack) so we never emit
            // bogus zero-energy frames with fallback SuppressEms flags on EMS-only effects.
            if (frameEntries.Count == 0)
            {
                tMs += tickMs;
                if (tMs <= totalDurationMs)
                {
                    await Task.Delay(tickMs, ct);
                }
                continue;
            }

            foreach (var e in frameEntries)
            {
                uint packetHash = singleLayerAsset ? SafeHapticIpcClient.CreatorPreviewEffectHash : e.Hash;
                LH_Flags flags = LH_Flags.BypassLimiter | LH_Flags.ReplaceByHash;
                if (e.Zone == LH_ZoneHint.Head) flags |= LH_Flags.Headshot;
                if (e.IsEms)
                {
                    flags |= LH_Flags.PreferEms | LH_Flags.SuppressVibro;
                }
                else
                {
                    if (e.ActiveBraking) flags |= LH_Flags.ActiveBraking;
                    flags |= e.AllowEms ? LH_Flags.PreferEms : LH_Flags.SuppressEms;
                }

                if (activeZoneByHash.TryGetValue(packetHash, out var prevZone) && prevZone != e.Zone)
                {
                    var stopPrev = LH_EventPacket.CreateStopByHash(packetHash, asControlPacket: false);
                    dispatcher.SendPacket(in stopPrev);
                }

                float packetDecayMs = Math.Clamp(Math.Min(tickMs * 1.5f, e.RemainingMs + 8f), 16f, 40f);
                var packet = LH_EventPacket.CreateKinetic(
                    position: e.Pos,
                    energy: e.Gain,
                    sharpness: e.Sharpness,
                    baseFreqHz: e.Freq,
                    decayMs: packetDecayMs,
                    spreadRadius: e.Spread,
                    bus: bus,
                    zone: e.Zone,
                    flags: flags,
                    effectHash: packetHash);
                packet.freq_glide_hz = Math.Clamp(e.Glide, -300f, 300f);
                packet.wave_shape = e.WaveShape;

                if (dispatcher.SendPacket(in packet))
                {
                    packetsSent++;
                    lastFlags = flags;
                    lastHash = packetHash;
                    activeHashes.Add(packetHash);
                    activeZoneByHash[packetHash] = e.Zone;
                }
            }

            tMs += tickMs;
            if (tMs <= totalDurationMs)
            {
                await Task.Delay(tickMs, ct);
            }
        }

        bool stoppedCleanly = true;
        activeHashes.Add(SafeHapticIpcClient.CreatorPreviewEffectHash);
        foreach (uint hash in activeHashes)
        {
            var stopPkt = LH_EventPacket.CreateStopByHash(hash, asControlPacket: false);
            if (!dispatcher.SendPacket(in stopPkt))
            {
                stoppedCleanly = false;
            }
        }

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
            LastEffectHash: lastHash);
    }

    private static float ResolveLayerFloat(
        LhfxLayer layer,
        string primaryKey,
        string? aliasKey,
        float fallback,
        LibreHaptics.Core.LHFX.Compiler.TelemetryContext evalCtx,
        Dictionary<string, float> bindings)
    {
        if (bindings.TryGetValue($"layers.{layer.Id}.{primaryKey}", out float lp)) return lp;
        if (aliasKey != null && bindings.TryGetValue($"layers.{layer.Id}.{aliasKey}", out float la)) return la;

        if (layer.Parameters != null)
        {
            if (layer.Parameters.TryGetValue(primaryKey, out var rawP) && rawP is string sP &&
                !float.TryParse(sP.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) &&
                HapticSimulationEngine.TryEvaluateFormula(sP, evalCtx, out float evalP))
            {
                return evalP;
            }

            float? numP = HapticSimulationEngine.GetNullableParamFloat(layer.Parameters, primaryKey);
            if (numP.HasValue) return numP.Value;

            if (aliasKey != null)
            {
                float? numA = HapticSimulationEngine.GetNullableParamFloat(layer.Parameters, aliasKey);
                if (numA.HasValue) return numA.Value;
            }
        }

        return fallback;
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
}
