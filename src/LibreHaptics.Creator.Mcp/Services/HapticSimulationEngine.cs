// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Core.Routing;
using LibreHaptics.Creator.Core.Safety;
using LibreHaptics.Loom.Ballistics;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Splines;
using LibreHaptics.Loom.Waveforms;

namespace LibreHaptics.Creator.Mcp.Services;

public sealed record HapticSimulationRequest(
    string OverlayId = "bhaptics_x40",
    int StepMs = 20,
    int? TotalDurationMs = null,
    Vector3? IncomingPosition = null,
    float? SpreadRadiusOverride = null,
    IReadOnlyDictionary<string, float>? TelemetryOverrides = null,
    IReadOnlyList<string>? OverlayIds = null,
    MultiDeviceRoutingPolicy? RoutingPolicy = null,
    LH_EventPacket? IncomingPacket = null);

public sealed record HapticSimulationFrameSummary(
    float TimeMs,
    Vector3 PositionTcs,
    float SpreadRadius,
    float PeakVibroGain,
    float PeakEmsGain,
    float ActiveFreqHz,
    float ActiveSharpness,
    IReadOnlyList<string> ActiveLayers);

public sealed record HapticActuatorSummary(
    int Index,
    string Name,
    bool IsFront,
    bool IsEms,
    float PeakIntensity,
    float AverageIntensity);

public sealed record HapticEmsSafetySummary(
    bool HasEmsLayers,
    bool AnyLayerExceeded25MicroCoulombs,
    float MaxUnclampedChargeMicroCoulombs,
    int MaxPulseWidthUs);

public sealed record HapticDeviceSimulationSummary(
    string OverlayId,
    int ActuatorCount,
    float PeakEnergy,
    IReadOnlyList<HapticActuatorSummary> TopActuators,
    string AsciiHeatmap);

public sealed record HapticSimulationReport(
    string EffectId,
    string EffectHashHex,
    string OverlayId,
    bool InheritIncomingPosition,
    int ActuatorCount,
    int SampleCount,
    int StepMs,
    float TotalDurationMs,
    IReadOnlyList<string> ValidationIssues,
    IReadOnlyDictionary<string, float> EvaluatedTelemetryBindings,
    HapticEmsSafetySummary EmsSafety,
    float GlobalPeakEnergy,
    IReadOnlyList<HapticActuatorSummary> TopActuators,
    string AsciiHeatmap,
    IReadOnlyList<HapticSimulationFrameSummary> TimelineSamples,
    string? RoutingSummary = null,
    IReadOnlyList<HapticDeviceSimulationSummary>? PerDeviceSummaries = null,
    int BallisticSecondaryVoiceCount = 0);

/// <summary>
/// Headless LHFX simulation engine: evaluates ADSR envelopes, Catmull-Rom trajectories,
/// motor_frames grids, dynamic telemetry formulas (global, per-layer, inline string parameters),
/// WaveTextureModulator shaping, C.2 ballistic secondary voices, and multi-device H-VBAP routing.
/// </summary>
public sealed class HapticSimulationEngine
{
    private static readonly FastFormulaCompiler SharedFormulaCompiler = new();
    private static readonly ConcurrentDictionary<string, Func<TelemetryContext, float>?> FormulaCache = new(StringComparer.Ordinal);

    internal static readonly string[] InlineFormulaKeys =
    [
        "intensity", "sharpness", "base_freq_hz", "frequency_hz", "freq_glide_hz",
        "pulse_width_us", "spread_radius", "decay_ms", "duration_scale",
        "pos_x", "pos_y", "pos_z"
    ];

    private sealed class DeviceBuffer
    {
        public required string OverlayId;
        public required List<ActuatorDefinition> Actuators;
        public required BridgeZoneCoverage Coverage;
        public required bool HasVibro;
        public required float[] Peak;
        public required double[] Sum;
        public required float[] FrameGains;
        public required float[] ScratchGains;
    }

    private sealed record ScheduledBallisticVoice(
        string LayerId,
        LH_EventPacket Packet,
        float StartDelayMs);

    private readonly StudioSafetyInterceptor _safety = new();

    public HapticSimulationReport Simulate(LhfxAsset asset, HapticSimulationRequest? request = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        request ??= new HapticSimulationRequest();

        var validationIssues = LhfxSerializer.Validate(asset);
        bool useMultiDevice = (request.OverlayIds is { Count: >= 2 }) || request.RoutingPolicy.HasValue;

        var overlayIds = new List<string>();
        if (request.OverlayIds is { Count: > 0 })
        {
            foreach (var rawId in request.OverlayIds)
            {
                if (!string.IsNullOrWhiteSpace(rawId))
                    overlayIds.Add(rawId.Trim());
            }
        }
        if (overlayIds.Count == 0)
        {
            overlayIds.Add(string.IsNullOrWhiteSpace(request.OverlayId) ? "bhaptics_x40" : request.OverlayId.Trim());
        }

        var devices = new List<DeviceBuffer>(overlayIds.Count);
        var coverages = new List<BridgeZoneCoverage>(overlayIds.Count);
        foreach (var id in overlayIds)
        {
            var acts = HardwareTopologyPresets.CreateById(id);
            var cov = MultiDevicePreviewRouter.ComputeTopologyCoverage(acts);
            coverages.Add(cov);
            devices.Add(new DeviceBuffer
            {
                OverlayId = id,
                Actuators = acts,
                Coverage = cov,
                HasVibro = acts.Any(a => !a.IsEms),
                Peak = new float[acts.Count],
                Sum = new double[acts.Count],
                FrameGains = new float[acts.Count],
                ScratchGains = new float[acts.Count]
            });
        }

        var routingPolicy = (request.RoutingPolicy ?? MultiDeviceRoutingPolicy.Default).Normalized();
        var routingContext = MultiDevicePreviewRouter.BuildContext(coverages, in routingPolicy);

        int stepMs = Math.Clamp(request.StepMs, 1, 250);
        var telemetryContext = BuildTelemetryContext(request.TelemetryOverrides, request.IncomingPacket);
        var (evalCtx, compiledBindings, failedBindings) = EvaluateBindingsSequential(asset, telemetryContext);

        float dynamicEnergy = compiledBindings.TryGetValue("dynamic_energy", out float de) ? Math.Clamp(de, 0.0f, 2.0f) : 1.0f;
        float? dynamicSharpness = compiledBindings.TryGetValue("dynamic_sharpness", out float ds) ? Math.Clamp(ds, 0.0f, 1.0f) : null;
        float? dynamicFreq = compiledBindings.TryGetValue("dynamic_freq", out float df) ? Math.Clamp(df, 10.0f, 400.0f) : null;

        float autoDurationMs = ComputeTotalDurationMs(asset);
        float totalDurationMs = request.TotalDurationMs.HasValue
            ? Math.Clamp(request.TotalDurationMs.Value, 10, 10000)
            : Math.Clamp(autoDurationMs, 10.0f, 10000.0f);

        bool hasEmsLayers = false;
        bool anyEmsOver25Uc = false;
        float maxEmsChargeUc = 0f;
        int maxPulseWidthUs = 0;

        var ballisticVoices = new List<ScheduledBallisticVoice>();

        foreach (var layer in asset.Layers)
        {
            if (!layer.Enabled || layer.IsMuted) continue;
            bool isEms = IsEmsLayer(layer);
            if (isEms)
            {
                float resolvedBase = ResolveLayerParameter(layer, "intensity", "energy", 0.5f, evalCtx, compiledBindings, failedBindings);
                float baseIntensity = resolvedBase * dynamicEnergy;
                if (!float.IsFinite(baseIntensity) || baseIntensity <= 0.001f)
                    continue;

                hasEmsLayers = true;
                int pulseWidthUs = Math.Clamp(
                    (int)MathF.Round(ResolveLayerParameter(layer, "pulse_width_us", null, 180f, evalCtx, compiledBindings, failedBindings)),
                    20,
                    500);
                maxPulseWidthUs = Math.Max(maxPulseWidthUs, pulseWidthUs);

                // StudioSafetyInterceptor: I_max = 100 mA -> Q(uC) = (I * PW_us) / 1000
                float qUc = (baseIntensity * 100.0f * pulseWidthUs) / 1000.0f;
                maxEmsChargeUc = Math.Max(maxEmsChargeUc, qUc);

                var (_, _, trimmed) = _safety.ValidateEmsPulse(baseIntensity, pulseWidthUs);
                if (trimmed)
                {
                    anyEmsOver25Uc = true;
                }
            }
            else if (string.Equals(layer.Modality, "vibro", StringComparison.OrdinalIgnoreCase))
            {
                float penDepth = GetParamFloat(layer.Parameters, "penetration_depth", 0f);
                if (penDepth > 0.001f)
                {
                    Vector3 entryPos = ResolveSpatialPosition(asset, layer, layer.TimeOffsetMs, totalDurationMs, request.IncomingPosition, evalCtx, compiledBindings, failedBindings);
                    Vector3 exitDir = new(
                        GetParamFloat(layer.Parameters, "exit_dir_x", 0f),
                        GetParamFloat(layer.Parameters, "exit_dir_y", 0f),
                        GetParamFloat(layer.Parameters, "exit_dir_z", -1f));
                    if (exitDir.LengthSquared() < 1e-6f) exitDir = new Vector3(0f, 0f, -1f);
                    float spread = request.SpreadRadiusOverride
                        ?? ResolveNullableLayerParameter(layer, "spread_radius", "spread", evalCtx, compiledBindings, failedBindings)
                        ?? asset.Spatial?.SpreadRadius
                        ?? 0.15f;
                    float baseInt = Math.Clamp(
                        ResolveLayerParameter(layer, "intensity", "energy", 0.8f, evalCtx, compiledBindings, failedBindings) * dynamicEnergy,
                        0.05f,
                        2.0f);
                    var penPkt = LH_EventPacket.CreatePenetration(
                        entryPos,
                        exitDir,
                        Math.Clamp(penDepth, 0.01f, 1.0f),
                        baseInt,
                        spreadRadius: Math.Clamp(spread, 0.01f, 2.50f),
                        bus: MapBus(asset.Metadata?.TargetBus));
                    if (BallisticTrajectorySolver.IsValidBallisticTrajectoryPacket(in penPkt))
                    {
                        var ballisticResult = BallisticTrajectorySolver.SynthesizeTrajectory(in penPkt);
                        float startDelay = layer.TimeOffsetMs + (float)ballisticResult.Secondary.StartDelayMs;
                        ballisticVoices.Add(new ScheduledBallisticVoice(layer.Id + "_exit", ballisticResult.Secondary.Packet, startDelay));
                        if (!request.TotalDurationMs.HasValue)
                        {
                            float exitEnd = startDelay + ballisticResult.Secondary.Packet.decay_ms;
                            totalDurationMs = Math.Clamp(Math.Max(totalDurationMs, exitEnd), 10f, 10000f);
                        }
                    }
                }
            }
        }

        var timelineSamples = new List<HapticSimulationFrameSummary>();
        float globalPeak = 0f;
        int sampleCount = 0;

        for (float tMs = 0f; tMs <= totalDurationMs + 0.001f; tMs += stepMs)
        {
            for (int d = 0; d < devices.Count; d++)
            {
                Array.Clear(devices[d].FrameGains, 0, devices[d].FrameGains.Length);
            }

            float peakVibro = 0f;
            float peakEms = 0f;
            float frameFreq = dynamicFreq ?? 0f;
            float frameSharpness = dynamicSharpness ?? 0f;
            var activeLayerIds = new List<string>();
            Vector3 primaryPos = ResolveSpatialPosition(asset, null, tMs, totalDurationMs, request.IncomingPosition, evalCtx, compiledBindings, failedBindings);
            float primarySpread = request.SpreadRadiusOverride ?? asset.Spatial?.SpreadRadius ?? 0.08f;

            foreach (var layer in asset.Layers)
            {
                if (!layer.Enabled || layer.IsMuted) continue;
                float localMs = tMs - layer.TimeOffsetMs;
                if (localMs < -0.001f) continue;

                bool layerIsEms = IsEmsLayer(layer);
                float baseIntensity = Math.Clamp(
                    ResolveLayerParameter(layer, "intensity", "energy", 0.8f, evalCtx, compiledBindings, failedBindings),
                    0f,
                    1.5f);
                if (baseIntensity <= 0.001f) continue;

                if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var explicitFrames))
                {
                    float framesDuration = SimpleMotorFrameCodec.ComputeTotalDurationMs(explicitFrames);
                    if (localMs > framesDuration + 0.001f) continue;

                    if (SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(layer, Math.Max(0f, localMs), out var motorMap) &&
                        motorMap.Count > 0)
                    {
                        activeLayerIds.Add(layer.Id);
                        var primaryDevice = devices[0];
                        foreach (var kvp in motorMap)
                        {
                            if (kvp.Key >= 0 && kvp.Key < primaryDevice.Actuators.Count)
                            {
                                float weighted = Math.Clamp(kvp.Value * dynamicEnergy, 0f, 1.0f);
                                primaryDevice.FrameGains[kvp.Key] = Math.Max(primaryDevice.FrameGains[kvp.Key], weighted);
                                if (primaryDevice.Actuators[kvp.Key].IsEms) peakEms = Math.Max(peakEms, weighted);
                                else peakVibro = Math.Max(peakVibro, weighted);
                            }
                        }
                    }
                    continue;
                }

                var env = layer.Envelope ?? new LhfxEnvelope();
                float durScale = Math.Clamp(
                    ResolveLayerParameter(layer, "duration_scale", null, 1.0f, evalCtx, compiledBindings, failedBindings),
                    0.05f,
                    10.0f);
                float rawDecay = ResolveLayerParameter(layer, "decay_ms", null, Math.Max(1f, env.DecayMs), evalCtx, compiledBindings, failedBindings);
                float scaledAttackMs = Math.Max(0f, env.AttackMs * durScale);
                float scaledDecayMs = Math.Max(1f, rawDecay * durScale);
                float scaledReleaseMs = Math.Max(0f, env.ReleaseMs * durScale);
                float envDuration = Math.Max(1f, scaledAttackMs + scaledDecayMs + scaledReleaseMs);
                if (localMs > envDuration + 0.001f) continue;

                var curve = EnvelopeCalculator.ParseCurveType(env.CurveType);
                float adsrGain = EnvelopeCalculator.CalculateAdsrGain(
                    Math.Max(0f, localMs),
                    scaledAttackMs,
                    scaledDecayMs,
                    env.SustainLevel,
                    scaledReleaseMs,
                    curve);

                if (adsrGain <= 0.001f) continue;

                float f0 = Math.Clamp(
                    ResolveLayerParameter(layer, "base_freq_hz", "frequency_hz", layerIsEms ? 60f : 180f, evalCtx, compiledBindings, failedBindings),
                    10f,
                    400f);
                float glide = ResolveNullableLayerParameter(layer, "freq_glide_hz", null, evalCtx, compiledBindings, failedBindings)
                    ?? GetParamFloat(layer.Parameters, "glide_hz", 0f);
                LH_WaveShape waveShape = ParseWaveShape(layer.Parameters);

                float textureMult = WaveTextureModulator.EvaluateMultiplier(
                    waveShape,
                    f0,
                    glide,
                    Math.Max(0f, localMs),
                    envDuration,
                    scaledAttackMs,
                    maxModulationHz: 25.0f,
                    voiceSeed: LH_EffectHash.ComputeFnv1a32(layer.Id));

                float energy = Math.Clamp(baseIntensity * adsrGain * textureMult * dynamicEnergy, 0f, 1.0f);
                if (layerIsEms)
                {
                    int pwUs = Math.Clamp(
                        (int)MathF.Round(ResolveLayerParameter(layer, "pulse_width_us", null, 180f, evalCtx, compiledBindings, failedBindings)),
                        20,
                        500);
                    var (safeIntensity, _, _) = _safety.ValidateEmsPulse(energy, pwUs);
                    energy = safeIntensity;
                }

                Vector3 pos = ResolveSpatialPosition(asset, layer, tMs, totalDurationMs, request.IncomingPosition, evalCtx, compiledBindings, failedBindings);
                float spread = request.SpreadRadiusOverride
                    ?? ResolveNullableLayerParameter(layer, "spread_radius", "spread", evalCtx, compiledBindings, failedBindings)
                    ?? asset.Spatial?.SpreadRadius
                    ?? 0.08f;
                spread = Math.Clamp(spread, 0.01f, 2.50f);

                float layerSharpness = Math.Clamp(
                    ResolveLayerParameter(layer, "sharpness", null, 0.7f, evalCtx, compiledBindings, failedBindings),
                    0f,
                    1f);

                LH_ZoneHint layerZone = ResolveLayerZone(layer, pos);
                LH_Flags layerFlags = layerIsEms
                    ? LH_Flags.PreferEms
                    : (GetParamBool(layer.Parameters, "allow_ems", false) ? LH_Flags.PreferEms : LH_Flags.SuppressEms);
                var voicePacket = LH_EventPacket.CreateKinetic(
                    pos,
                    energy,
                    layerSharpness,
                    f0,
                    envDuration,
                    spread,
                    MapBus(asset.Metadata?.TargetBus),
                    layerZone,
                    layerFlags);

                bool contributed = false;
                for (int d = 0; d < devices.Count; d++)
                {
                    var dev = devices[d];
                    Array.Clear(dev.ScratchGains, 0, dev.ScratchGains.Length);

                    if (useMultiDevice)
                    {
                        MultiDevicePreviewRouter.CalculateRoutedGains(
                            in voicePacket,
                            hasExplicitEmsOverride: layerIsEms,
                            dev.Actuators,
                            in dev.Coverage,
                            in routingContext,
                            in routingPolicy,
                            dev.ScratchGains);
                    }
                    else
                    {
                        HVBAPCalculator.CalculateGains(pos, spread, dev.Actuators, dev.ScratchGains);
                    }

                    for (int i = 0; i < dev.Actuators.Count; i++)
                    {
                        if (!useMultiDevice)
                        {
                            if (layerIsEms && !dev.Actuators[i].IsEms) continue;
                            if (!layerIsEms && dev.Actuators[i].IsEms && dev.HasVibro) continue;
                        }

                        float g = Math.Clamp(dev.ScratchGains[i] * energy, 0f, 1.0f);
                        if (g > 0.001f)
                        {
                            contributed = true;
                            dev.FrameGains[i] = Math.Max(dev.FrameGains[i], g);
                            if (dev.Actuators[i].IsEms) peakEms = Math.Max(peakEms, g);
                            else peakVibro = Math.Max(peakVibro, g);
                        }
                    }
                }

                if (contributed || energy > 0.01f)
                {
                    activeLayerIds.Add(layer.Id);
                    primaryPos = pos;
                    primarySpread = spread;
                    if (!dynamicFreq.HasValue)
                    {
                        float progress = envDuration > 0f ? Math.Clamp(localMs / envDuration, 0f, 1f) : 0f;
                        frameFreq = Math.Max(frameFreq, Math.Clamp(f0 + glide * progress, 10f, 400f));
                    }
                    if (!dynamicSharpness.HasValue)
                    {
                        frameSharpness = Math.Max(frameSharpness, layerSharpness);
                    }
                }
            }

            // Evaluate delayed C.2 ballistic secondary voices
            for (int b = 0; b < ballisticVoices.Count; b++)
            {
                var bv = ballisticVoices[b];
                float ageMs = tMs - bv.StartDelayMs;
                float durMs = Math.Max(10f, bv.Packet.decay_ms);
                if (ageMs < 0f || ageMs > durMs) continue;

                float envGain = EnvelopeCalculator.CalculateAdsrGain(
                    ageMs, 2f, durMs, 0f, 0f, EnvelopeCurveType.ExponentialDecay);
                float energy = Math.Clamp(bv.Packet.energy * envGain, 0f, 1.0f);
                if (energy <= 0.001f) continue;

                var bPos = new Vector3(bv.Packet.entry_pos_x, bv.Packet.entry_pos_y, bv.Packet.entry_pos_z);
                float bSpread = Math.Clamp(bv.Packet.spread_radius, 0.01f, 2.50f);
                bool contributed = false;

                for (int d = 0; d < devices.Count; d++)
                {
                    var dev = devices[d];
                    Array.Clear(dev.ScratchGains, 0, dev.ScratchGains.Length);

                    if (useMultiDevice)
                    {
                        var bvPkt = bv.Packet;
                        MultiDevicePreviewRouter.CalculateRoutedGains(
                            in bvPkt,
                            hasExplicitEmsOverride: false,
                            dev.Actuators,
                            in dev.Coverage,
                            in routingContext,
                            in routingPolicy,
                            dev.ScratchGains);
                    }
                    else
                    {
                        HVBAPCalculator.CalculateGains(bPos, bSpread, dev.Actuators, dev.ScratchGains);
                    }

                    for (int i = 0; i < dev.Actuators.Count; i++)
                    {
                        if (dev.Actuators[i].IsEms && dev.HasVibro) continue;
                        float g = Math.Clamp(dev.ScratchGains[i] * energy, 0f, 1.0f);
                        if (g > 0.001f)
                        {
                            contributed = true;
                            dev.FrameGains[i] = Math.Max(dev.FrameGains[i], g);
                            peakVibro = Math.Max(peakVibro, g);
                        }
                    }
                }

                if (contributed)
                {
                    activeLayerIds.Add(bv.LayerId);
                }
            }

            float frameMax = 0f;
            for (int d = 0; d < devices.Count; d++)
            {
                var dev = devices[d];
                for (int i = 0; i < dev.Actuators.Count; i++)
                {
                    float val = dev.FrameGains[i];
                    if (val > dev.Peak[i]) dev.Peak[i] = val;
                    dev.Sum[i] += val;
                    if (val > frameMax) frameMax = val;
                }
            }
            globalPeak = Math.Max(globalPeak, frameMax);
            sampleCount++;

            if (timelineSamples.Count < 64)
            {
                timelineSamples.Add(new HapticSimulationFrameSummary(
                    MathF.Round(tMs, 2),
                    primaryPos,
                    MathF.Round(primarySpread, 4),
                    MathF.Round(peakVibro, 4),
                    MathF.Round(peakEms, 4),
                    MathF.Round(frameFreq, 2),
                    MathF.Round(frameSharpness, 4),
                    activeLayerIds));
            }
        }

        var perDeviceSummaries = new List<HapticDeviceSimulationSummary>(devices.Count);
        foreach (var dev in devices)
        {
            var summaries = BuildActuatorSummaries(dev.Actuators, dev.Peak, dev.Sum, sampleCount);
            float devPeak = dev.Peak.Length > 0 ? dev.Peak.Max() : 0f;
            string devAscii = RenderAsciiHeatmap(dev.OverlayId, dev.Actuators, dev.Peak);
            perDeviceSummaries.Add(new HapticDeviceSimulationSummary(
                dev.OverlayId,
                dev.Actuators.Count,
                MathF.Round(devPeak, 4),
                summaries,
                devAscii));
        }

        var primary = perDeviceSummaries[0];
        string effectId = asset.Metadata?.Id ?? string.Empty;

        return new HapticSimulationReport(
            EffectId: effectId,
            EffectHashHex: LH_EffectHash.ComputeHex(effectId),
            OverlayId: primary.OverlayId,
            InheritIncomingPosition: asset.Spatial?.DefaultPosition is null,
            ActuatorCount: primary.ActuatorCount,
            SampleCount: sampleCount,
            StepMs: stepMs,
            TotalDurationMs: MathF.Round(totalDurationMs, 2),
            ValidationIssues: validationIssues,
            EvaluatedTelemetryBindings: compiledBindings,
            EmsSafety: new HapticEmsSafetySummary(
                hasEmsLayers,
                anyEmsOver25Uc,
                MathF.Round(maxEmsChargeUc, 2),
                maxPulseWidthUs),
            GlobalPeakEnergy: MathF.Round(globalPeak, 4),
            TopActuators: primary.TopActuators,
            AsciiHeatmap: primary.AsciiHeatmap,
            TimelineSamples: timelineSamples,
            RoutingSummary: useMultiDevice ? MultiDevicePreviewRouter.FormatRoutingSummary(in routingContext, in routingPolicy) : null,
            PerDeviceSummaries: useMultiDevice ? perDeviceSummaries : null,
            BallisticSecondaryVoiceCount: ballisticVoices.Count);
    }

    private static List<HapticActuatorSummary> BuildActuatorSummaries(
        IReadOnlyList<ActuatorDefinition> actuators,
        float[] peak,
        double[] sum,
        int sampleCount)
    {
        var all = new List<HapticActuatorSummary>(actuators.Count);
        for (int i = 0; i < actuators.Count; i++)
        {
            float avg = sampleCount > 0 ? (float)(sum[i] / sampleCount) : 0f;
            all.Add(new HapticActuatorSummary(
                actuators[i].Index,
                actuators[i].Name,
                actuators[i].IsFront,
                actuators[i].IsEms,
                MathF.Round(peak[i], 4),
                MathF.Round(avg, 4)));
        }

        return all
            .Where(a => a.PeakIntensity > 0.001f)
            .OrderByDescending(a => a.PeakIntensity)
            .Take(12)
            .ToList();
    }

    public static TelemetryContext BuildTelemetryContext(
        IReadOnlyDictionary<string, float>? overrides,
        LH_EventPacket? incomingPacket = null)
    {
        var ctx = new TelemetryContext();
        if (incomingPacket.HasValue)
        {
            var pkt = incomingPacket.Value;
            ctx.PopulateFromPacket(in pkt);
        }

        if (overrides != null)
        {
            foreach (var kvp in overrides)
            {
                ctx.SetVariable(kvp.Key, kvp.Value);
            }
        }
        return ctx;
    }

    public static Dictionary<string, float> CompileBindings(LhfxAsset asset, TelemetryContext context)
    {
        var (_, evaluated, _) = EvaluateBindingsSequential(asset, context);
        return evaluated;
    }

    internal static (TelemetryContext Context, Dictionary<string, float> Evaluated, HashSet<string> Failed) EvaluateBindingsSequential(
        LhfxAsset asset,
        TelemetryContext sourceContext)
    {
        var evalCtx = new TelemetryContext();
        evalCtx.CopyFrom(sourceContext);
        var evaluated = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (asset.TelemetryBindings == null || asset.TelemetryBindings.Count == 0)
            return (evalCtx, evaluated, failed);

        foreach (var kvp in asset.TelemetryBindings)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key) || string.IsNullOrWhiteSpace(kvp.Value)) continue;
            string cleanKey = kvp.Key.Trim().TrimStart('$');

            if (TryEvaluateFormula(kvp.Value, evalCtx, out float val))
            {
                evaluated[cleanKey] = val;
                evalCtx.SetVariable(cleanKey, val);
            }
            else
            {
                failed.Add(cleanKey);
            }
        }

        return (evalCtx, evaluated, failed);
    }

    internal static bool TryEvaluateFormula(string expression, TelemetryContext context, out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(expression)) return false;

        var compiled = FormulaCache.GetOrAdd(expression, static expr =>
        {
            try
            {
                return SharedFormulaCompiler.Compile(expr).Evaluate;
            }
            catch
            {
                return null;
            }
        });

        if (compiled == null) return false;
        float res = compiled(context);
        if (!float.IsFinite(res)) return false;
        value = res;
        return true;
    }

    private static float ResolveLayerParameter(
        LhfxLayer layer,
        string primaryKey,
        string? aliasKey,
        float fallback,
        TelemetryContext evalCtx,
        Dictionary<string, float> bindings,
        HashSet<string> failedBindings)
    {
        float val = ResolveNullableLayerParameter(layer, primaryKey, aliasKey, evalCtx, bindings, failedBindings) ?? fallback;
        return float.IsFinite(val) ? val : fallback;
    }

    private static float? ResolveNullableLayerParameter(
        LhfxLayer layer,
        string primaryKey,
        string? aliasKey,
        TelemetryContext evalCtx,
        Dictionary<string, float> bindings,
        HashSet<string> failedBindings)
    {
        float? val = null;
        if (layer.Parameters != null)
        {
            if (TryReadFloatOrFormula(layer.Parameters, primaryKey, evalCtx, failedBindings, out float p))
                val = p;
            else if (aliasKey != null && TryReadFloatOrFormula(layer.Parameters, aliasKey, evalCtx, failedBindings, out float a))
                val = a;
        }

        if (bindings.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(layer.Id))
            {
                if (bindings.TryGetValue($"layers.{layer.Id}.{primaryKey}", out float lp)) return lp;
                if (aliasKey != null && bindings.TryGetValue($"layers.{layer.Id}.{aliasKey}", out float la)) return la;
            }
            if (bindings.TryGetValue(primaryKey, out float gp)) return gp;
            if (aliasKey != null && bindings.TryGetValue(aliasKey, out float ga)) return ga;
        }

        return val;
    }

    private static bool TryReadFloatOrFormula(
        Dictionary<string, object> parameters,
        string key,
        TelemetryContext evalCtx,
        HashSet<string> failedBindings,
        out float value)
    {
        value = 0f;
        if (!parameters.TryGetValue(key, out object? raw) || raw is null) return false;

        if (raw is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Number && je.TryGetDouble(out double d))
            {
                value = (float)d;
                return double.IsFinite(d);
            }
            if (je.ValueKind == JsonValueKind.String)
                return ParseOrEvaluateString(je.GetString(), evalCtx, failedBindings, out value);
            return false;
        }

        if (raw is string s) return ParseOrEvaluateString(s, evalCtx, failedBindings, out value);
        if (raw is float f) { value = f; return float.IsFinite(f); }
        if (raw is double db) { value = (float)db; return double.IsFinite(db); }
        if (raw is int iv) { value = iv; return true; }
        if (raw is long lv) { value = lv; return true; }
        if (raw is decimal dec) { value = (float)dec; return true; }
        return ParseOrEvaluateString(raw.ToString(), evalCtx, failedBindings, out value);
    }

    private static bool ParseOrEvaluateString(
        string? raw,
        TelemetryContext evalCtx,
        HashSet<string> failedBindings,
        out float value)
    {
        value = 0f;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw.Trim();
        if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
        {
            value = parsed;
            return float.IsFinite(parsed);
        }

        foreach (var bad in failedBindings)
        {
            if (trimmed.Contains(bad, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return TryEvaluateFormula(trimmed, evalCtx, out value);
    }

    internal static LH_WaveShape ParseWaveShape(Dictionary<string, object>? parameters)
    {
        if (parameters == null || !parameters.TryGetValue("wave_shape", out var raw) || raw is null)
            return LH_WaveShape.Sine;
        string? s = raw is JsonElement je && je.ValueKind == JsonValueKind.String ? je.GetString() : raw.ToString();
        return s?.Trim().ToLowerInvariant() switch
        {
            "triangle" => LH_WaveShape.Triangle,
            "square" => LH_WaveShape.Square,
            "noise" => LH_WaveShape.Noise,
            "impulse" => LH_WaveShape.Impulse,
            _ => LH_WaveShape.Sine
        };
    }

    internal static LH_ZoneHint ResolveLayerZone(LhfxLayer layer, Vector3 pos)
    {
        if (!string.IsNullOrWhiteSpace(layer.ZoneHint) &&
            Enum.TryParse<LH_ZoneHint>(layer.ZoneHint.Trim(), ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed))
        {
            return parsed;
        }
        return new LibreHaptics.Common.Coordinates.TcsVector3(pos.X, pos.Y, pos.Z).DetermineZoneHint();
    }

    private static LH_BusID MapBus(string? targetBus) =>
        (targetBus?.Trim().ToUpperInvariant()) switch
        {
            "CRITICAL_IMPACT" => LH_BusID.CriticalImpact,
            "WEAPON_RECOIL" => LH_BusID.WeaponRecoil,
            "ENVIRONMENT" => LH_BusID.Environment,
            "PLAYER_VITALS" => LH_BusID.PlayerVitals,
            "UI_FEEDBACK" => LH_BusID.UiFeedback,
            _ => LH_BusID.CriticalImpact
        };

    public static float ComputeTotalDurationMs(LhfxAsset asset)
    {
        float maxMs = 0f;
        foreach (var layer in asset.Layers)
        {
            if (!layer.Enabled || layer.IsMuted) continue;
            float layerLen;
            if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var frames))
            {
                layerLen = SimpleMotorFrameCodec.ComputeTotalDurationMs(frames);
            }
            else
            {
                var env = layer.Envelope ?? new LhfxEnvelope();
                layerLen = env.AttackMs + env.DecayMs + env.ReleaseMs;
            }
            maxMs = Math.Max(maxMs, layer.TimeOffsetMs + layerLen);
        }

        if (asset.Spatial?.Keyframes is { Count: > 0 } kfs)
        {
            maxMs = Math.Max(maxMs, kfs.Max(k => k.TimeMs));
        }

        return Math.Clamp(maxMs, 10f, 10000f);
    }

    public static Vector3 ResolveSpatialPosition(
        LhfxAsset asset,
        LhfxLayer? layer,
        float tMs,
        float totalDurationMs,
        Vector3? incomingPosition) =>
        ResolveSpatialPosition(asset, layer, tMs, totalDurationMs, incomingPosition, null, null, null);

    internal static Vector3 ResolveSpatialPosition(
        LhfxAsset asset,
        LhfxLayer? layer,
        float tMs,
        float totalDurationMs,
        Vector3? incomingPosition,
        TelemetryContext? evalCtx,
        Dictionary<string, float>? bindings,
        HashSet<string>? failedBindings)
    {
        if (layer?.Parameters != null &&
            (layer.Parameters.ContainsKey("pos_x") || layer.Parameters.ContainsKey("pos_y") || layer.Parameters.ContainsKey("pos_z")))
        {
            Vector3 fallbackPos = asset.Spatial?.DefaultPosition is { } dpBase
                ? new Vector3(dpBase.X, dpBase.Y, dpBase.Z)
                : (incomingPosition ?? new Vector3(0f, 0f, 1f));

            if (evalCtx != null && bindings != null && failedBindings != null)
            {
                return new Vector3(
                    Math.Clamp(ResolveLayerParameter(layer, "pos_x", null, fallbackPos.X, evalCtx, bindings, failedBindings), -2f, 2f),
                    Math.Clamp(ResolveLayerParameter(layer, "pos_y", null, fallbackPos.Y, evalCtx, bindings, failedBindings), -2f, 2f),
                    Math.Clamp(ResolveLayerParameter(layer, "pos_z", null, fallbackPos.Z, evalCtx, bindings, failedBindings), -1f, 1f));
            }

            return new Vector3(
                GetParamFloat(layer.Parameters, "pos_x", fallbackPos.X),
                GetParamFloat(layer.Parameters, "pos_y", fallbackPos.Y),
                GetParamFloat(layer.Parameters, "pos_z", fallbackPos.Z));
        }

        if (asset.Spatial?.Keyframes is { Count: >= 2 } kfs)
        {
            var points = kfs.Select(k => new Vector3(k.Position.X, k.Position.Y, k.Position.Z)).ToList();
            float endMs = Math.Max(1f, Math.Max(kfs[^1].TimeMs, totalDurationMs));
            float normT = Math.Clamp(tMs / endMs, 0f, 1f);
            return CatmullRomSpline.EvaluatePath(points, normT);
        }

        if (asset.Spatial?.Keyframes is { Count: 1 } single)
        {
            return new Vector3(single[0].Position.X, single[0].Position.Y, single[0].Position.Z);
        }

        if (asset.Spatial?.DefaultPosition is { } dp)
        {
            return new Vector3(dp.X, dp.Y, dp.Z);
        }

        return incomingPosition ?? new Vector3(0f, 0f, 1f);
    }

    public static bool IsEmsLayer(LhfxLayer layer)
    {
        if (string.Equals(layer.Modality, "ems", StringComparison.OrdinalIgnoreCase)) return true;
        return GetParamBool(layer.Parameters, "allow_ems", false);
    }

    public static float GetParamFloat(Dictionary<string, object>? parameters, string key, float defaultValue) =>
        GetNullableParamFloat(parameters, key) ?? defaultValue;

    public static float? GetNullableParamFloat(Dictionary<string, object>? parameters, string key)
    {
        if (parameters == null || !parameters.TryGetValue(key, out object? raw) || raw is null)
            return null;

        if (raw is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Number && je.TryGetDouble(out double d)) return (float)d;
            if (je.ValueKind == JsonValueKind.String &&
                float.TryParse(je.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                return parsed;
            }
            return null;
        }

        if (raw is float f) return f;
        if (raw is double db) return (float)db;
        if (raw is int iv) return iv;
        if (raw is long lv) return lv;
        if (raw is decimal dec) return (float)dec;
        if (float.TryParse(raw.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float s)) return s;
        return null;
    }

    public static bool GetParamBool(Dictionary<string, object>? parameters, string key, bool defaultValue)
    {
        if (parameters == null || !parameters.TryGetValue(key, out object? raw) || raw is null) return defaultValue;
        if (raw is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.True) return true;
            if (je.ValueKind == JsonValueKind.False) return false;
            if (je.ValueKind == JsonValueKind.String && bool.TryParse(je.GetString(), out bool b)) return b;
            return defaultValue;
        }
        if (raw is bool bVal) return bVal;
        return bool.TryParse(raw.ToString(), out bool parsed) ? parsed : defaultValue;
    }

    private static string RenderAsciiHeatmap(
        string overlayId,
        IReadOnlyList<ActuatorDefinition> actuators,
        float[] peaks)
    {
        string norm = overlayId.Trim().ToLowerInvariant();
        if ((norm is "bhaptics_x40" or "x40" or "truegear_vest" or "truegear") && actuators.Count >= 40)
        {
            var sb = new StringBuilder();
            sb.AppendLine("FRONT (4x5)                BACK (4x5)");
            for (int r = 0; r < 5; r++)
            {
                sb.Append(' ');
                for (int c = 0; c < 4; c++)
                {
                    int idx = r * 4 + c;
                    sb.Append($"{IntensityGlyph(peaks[idx])}{Math.Clamp((int)MathF.Round(peaks[idx] * 9), 0, 9)} ");
                }
                sb.Append("   |   ");
                for (int c = 0; c < 4; c++)
                {
                    int idx = 20 + r * 4 + c;
                    sb.Append($"{IntensityGlyph(peaks[idx])}{Math.Clamp((int)MathF.Round(peaks[idx] * 9), 0, 9)} ");
                }
                sb.AppendLine();
            }

            if (actuators.Count >= 42)
            {
                sb.AppendLine($"EMS BICEPS: L={peaks[40]:P0}, R={peaks[41]:P0}");
            }
            return sb.ToString().TrimEnd();
        }

        var generic = new StringBuilder();
        for (int i = 0; i < actuators.Count; i++)
        {
            if (peaks[i] > 0.001f || actuators.Count <= 16)
            {
                generic.AppendLine($"{actuators[i].Name,-20} [{(actuators[i].IsEms ? "EMS" : "VIB")}] {peaks[i]:P0}");
            }
        }
        return generic.Length > 0 ? generic.ToString().TrimEnd() : "(no active actuators)";
    }

    private static char IntensityGlyph(float v) => v switch
    {
        <= 0.01f => '.',
        <= 0.25f => ':',
        <= 0.55f => '+',
        <= 0.80f => '#',
        _ => '@'
    };
}
