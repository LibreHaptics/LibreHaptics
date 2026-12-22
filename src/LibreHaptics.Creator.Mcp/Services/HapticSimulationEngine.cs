// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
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
using LibreHaptics.Creator.Core.Safety;
using LibreHaptics.Loom.Envelopes;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Splines;

namespace LibreHaptics.Creator.Mcp.Services;

public sealed record HapticSimulationRequest(
    string OverlayId = "bhaptics_x40",
    int StepMs = 20,
    int? TotalDurationMs = null,
    Vector3? IncomingPosition = null,
    float? SpreadRadiusOverride = null,
    IReadOnlyDictionary<string, float>? TelemetryOverrides = null);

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
    IReadOnlyList<HapticSimulationFrameSummary> TimelineSamples);

/// <summary>
/// Headless LHFX simulation engine: evaluates ADSR envelopes, Catmull-Rom trajectories,
/// motor_frames grids, telemetry formulas, and H-VBAP distribution on virtual hardware topologies.
/// </summary>
public sealed class HapticSimulationEngine
{
    private readonly StudioSafetyInterceptor _safety = new();

    public HapticSimulationReport Simulate(LhfxAsset asset, HapticSimulationRequest? request = null)
    {
        ArgumentNullException.ThrowIfNull(asset);
        request ??= new HapticSimulationRequest();

        var validationIssues = LhfxSerializer.Validate(asset);
        var actuators = HardwareTopologyPresets.CreateById(request.OverlayId);
        int actuatorCount = actuators.Count;
        bool hasVibroActuators = actuators.Any(a => !a.IsEms);

        int stepMs = Math.Clamp(request.StepMs, 1, 250);
        var telemetryContext = BuildTelemetryContext(request.TelemetryOverrides);
        var compiledBindings = CompileBindings(asset, telemetryContext);

        float dynamicEnergy = compiledBindings.TryGetValue("dynamic_energy", out float de) ? Math.Clamp(de, 0.0f, 2.0f) : 1.0f;
        float? dynamicSharpness = compiledBindings.TryGetValue("dynamic_sharpness", out float ds) ? Math.Clamp(ds, 0.0f, 1.0f) : null;
        float? dynamicFreq = compiledBindings.TryGetValue("dynamic_freq", out float df) ? Math.Clamp(df, 10.0f, 400.0f) : null;

        float autoDurationMs = ComputeTotalDurationMs(asset);
        float totalDurationMs = request.TotalDurationMs.HasValue
            ? Math.Clamp(request.TotalDurationMs.Value, 10, 10000)
            : Math.Clamp(autoDurationMs, 10.0f, 10000.0f);

        float[] peakPerActuator = new float[actuatorCount];
        double[] sumPerActuator = new double[actuatorCount];
        float[] scratchGains = new float[actuatorCount];
        float[] frameGains = new float[actuatorCount];

        bool hasEmsLayers = false;
        bool anyEmsOver25Uc = false;
        float maxEmsChargeUc = 0f;
        int maxPulseWidthUs = 0;

        foreach (var layer in asset.Layers)
        {
            if (!layer.Enabled || layer.IsMuted) continue;
            bool isEms = IsEmsLayer(layer);
            if (!isEms) continue;

            hasEmsLayers = true;
            float baseIntensity = GetParamFloat(layer.Parameters, "intensity", 0.5f) * dynamicEnergy;
            int pulseWidthUs = Math.Clamp((int)MathF.Round(GetParamFloat(layer.Parameters, "pulse_width_us", 180f)), 20, 500);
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

        var timelineSamples = new List<HapticSimulationFrameSummary>();
        float globalPeak = 0f;
        int sampleCount = 0;

        for (float tMs = 0f; tMs <= totalDurationMs + 0.001f; tMs += stepMs)
        {
            Array.Clear(frameGains, 0, frameGains.Length);
            float peakVibro = 0f;
            float peakEms = 0f;
            float frameFreq = dynamicFreq ?? 0f;
            float frameSharpness = dynamicSharpness ?? 0f;
            var activeLayerIds = new List<string>();
            Vector3 primaryPos = ResolveSpatialPosition(asset, null, tMs, totalDurationMs, request.IncomingPosition);
            float primarySpread = request.SpreadRadiusOverride ?? asset.Spatial?.SpreadRadius ?? 0.08f;

            foreach (var layer in asset.Layers)
            {
                if (!layer.Enabled || layer.IsMuted) continue;
                float localMs = tMs - layer.TimeOffsetMs;
                if (localMs < -0.001f) continue;

                bool layerIsEms = IsEmsLayer(layer);
                float baseIntensity = Math.Clamp(GetParamFloat(layer.Parameters, "intensity", 0.8f), 0f, 1.5f);

                if (SimpleMotorFrameCodec.TryGetExplicitFrames(layer, out var explicitFrames))
                {
                    float framesDuration = SimpleMotorFrameCodec.ComputeTotalDurationMs(explicitFrames);
                    if (localMs > framesDuration + 0.001f) continue;

                    if (SimpleMotorFrameCodec.EvaluateMotorsAtLocalTime(layer, Math.Max(0f, localMs), out var motorMap) &&
                        motorMap.Count > 0)
                    {
                        activeLayerIds.Add(layer.Id);
                        foreach (var kvp in motorMap)
                        {
                            if (kvp.Key >= 0 && kvp.Key < actuatorCount)
                            {
                                float weighted = Math.Clamp(kvp.Value * dynamicEnergy, 0f, 1.0f);
                                frameGains[kvp.Key] = Math.Max(frameGains[kvp.Key], weighted);
                                if (actuators[kvp.Key].IsEms)
                                {
                                    peakEms = Math.Max(peakEms, weighted);
                                }
                                else
                                {
                                    peakVibro = Math.Max(peakVibro, weighted);
                                }
                            }
                        }
                    }
                    continue;
                }

                var env = layer.Envelope ?? new LhfxEnvelope();
                float envDuration = env.AttackMs + env.DecayMs + env.ReleaseMs;
                if (localMs > envDuration + 0.001f) continue;

                var curve = EnvelopeCalculator.ParseCurveType(env.CurveType);
                float adsrGain = EnvelopeCalculator.CalculateAdsrGain(
                    Math.Max(0f, localMs),
                    env.AttackMs,
                    env.DecayMs,
                    env.SustainLevel,
                    env.ReleaseMs,
                    curve);

                if (adsrGain <= 0.001f) continue;

                float energy = Math.Clamp(baseIntensity * adsrGain * dynamicEnergy, 0f, 1.0f);
                if (layerIsEms)
                {
                    int pwUs = Math.Clamp((int)MathF.Round(GetParamFloat(layer.Parameters, "pulse_width_us", 180f)), 20, 500);
                    var (safeIntensity, _, _) = _safety.ValidateEmsPulse(energy, pwUs);
                    energy = safeIntensity;
                }

                Vector3 pos = ResolveSpatialPosition(asset, layer, tMs, totalDurationMs, request.IncomingPosition);
                float spread = request.SpreadRadiusOverride
                    ?? GetNullableParamFloat(layer.Parameters, "spread_radius")
                    ?? asset.Spatial?.SpreadRadius
                    ?? 0.08f;

                Array.Clear(scratchGains, 0, scratchGains.Length);
                HVBAPCalculator.CalculateGains(pos, Math.Clamp(spread, 0.01f, 2.50f), actuators, scratchGains);

                bool contributed = false;
                for (int i = 0; i < actuatorCount; i++)
                {
                    if (layerIsEms && !actuators[i].IsEms)
                    {
                        continue;
                    }
                    if (!layerIsEms && actuators[i].IsEms && hasVibroActuators)
                    {
                        continue;
                    }
                    float g = Math.Clamp(scratchGains[i] * energy, 0f, 1.0f);
                    if (g > 0.001f)
                    {
                        contributed = true;
                        frameGains[i] = Math.Max(frameGains[i], g);
                        if (actuators[i].IsEms) peakEms = Math.Max(peakEms, g);
                        else peakVibro = Math.Max(peakVibro, g);
                    }
                }

                if (contributed || energy > 0.01f)
                {
                    activeLayerIds.Add(layer.Id);
                    primaryPos = pos;
                    primarySpread = spread;
                    if (!dynamicFreq.HasValue)
                    {
                        float f0 = GetParamFloat(layer.Parameters, "base_freq_hz", layerIsEms ? 60f : 180f);
                        float glide = GetNullableParamFloat(layer.Parameters, "freq_glide_hz")
                            ?? GetParamFloat(layer.Parameters, "glide_hz", 0f);
                        float progress = envDuration > 0f ? Math.Clamp(localMs / envDuration, 0f, 1f) : 0f;
                        frameFreq = Math.Max(frameFreq, Math.Clamp(f0 + glide * progress, 10f, 400f));
                    }
                    if (!dynamicSharpness.HasValue)
                    {
                        frameSharpness = Math.Max(frameSharpness, GetParamFloat(layer.Parameters, "sharpness", 0.7f));
                    }
                }
            }

            float frameMax = 0f;
            for (int i = 0; i < actuatorCount; i++)
            {
                float val = frameGains[i];
                if (val > peakPerActuator[i]) peakPerActuator[i] = val;
                sumPerActuator[i] += val;
                if (val > frameMax) frameMax = val;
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

        var actuatorSummaries = new List<HapticActuatorSummary>(actuatorCount);
        for (int i = 0; i < actuatorCount; i++)
        {
            float avg = sampleCount > 0 ? (float)(sumPerActuator[i] / sampleCount) : 0f;
            actuatorSummaries.Add(new HapticActuatorSummary(
                actuators[i].Index,
                actuators[i].Name,
                actuators[i].IsFront,
                actuators[i].IsEms,
                MathF.Round(peakPerActuator[i], 4),
                MathF.Round(avg, 4)));
        }

        var topActuators = actuatorSummaries
            .Where(a => a.PeakIntensity > 0.001f)
            .OrderByDescending(a => a.PeakIntensity)
            .Take(12)
            .ToList();

        string effectId = asset.Metadata?.Id ?? string.Empty;
        string ascii = RenderAsciiHeatmap(request.OverlayId, actuators, peakPerActuator);

        return new HapticSimulationReport(
            EffectId: effectId,
            EffectHashHex: LH_EffectHash.ComputeHex(effectId),
            OverlayId: request.OverlayId,
            InheritIncomingPosition: asset.Spatial?.DefaultPosition is null,
            ActuatorCount: actuatorCount,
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
            TopActuators: topActuators,
            AsciiHeatmap: ascii,
            TimelineSamples: timelineSamples);
    }

    public static TelemetryContext BuildTelemetryContext(IReadOnlyDictionary<string, float>? overrides)
    {
        var ctx = new TelemetryContext();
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
        var result = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        if (asset.TelemetryBindings == null || asset.TelemetryBindings.Count == 0)
        {
            return result;
        }

        var compiler = new FastFormulaCompiler();
        foreach (var kvp in asset.TelemetryBindings)
        {
            if (string.IsNullOrWhiteSpace(kvp.Value)) continue;
            try
            {
                var compiled = compiler.Compile(kvp.Value);
                result[kvp.Key] = compiled.Evaluate(context);
            }
            catch
            {
                // Keep simulation resilient when custom game variables appear
            }
        }
        return result;
    }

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
        Vector3? incomingPosition)
    {
        if (layer?.Parameters != null &&
            layer.Parameters.ContainsKey("pos_x") &&
            layer.Parameters.ContainsKey("pos_y") &&
            layer.Parameters.ContainsKey("pos_z"))
        {
            return new Vector3(
                GetParamFloat(layer.Parameters, "pos_x", 0f),
                GetParamFloat(layer.Parameters, "pos_y", 0f),
                GetParamFloat(layer.Parameters, "pos_z", 1f));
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
        {
            return null;
        }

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
