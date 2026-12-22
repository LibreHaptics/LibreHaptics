// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Core.Routing;
using LibreHaptics.Creator.Mcp.Services;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// Command <c>lh-tool simulate --input &lt;file.lhfx&gt; [options]</c>.
/// Reuses <see cref="HapticSimulationEngine"/> for single- and multi-device H-VBAP simulation.
/// </summary>
internal static class SimulateCommand
{
    private static readonly HashSet<string> BoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "--json"
    };

    public static Task<int> Execute(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var opts = CliOptions.Parse(args, BoolFlags);
        if (opts.HasFlag("--help") || opts.HasFlag("-h"))
        {
            stdout.WriteLine("lh-tool simulate --input <file.lhfx> [--overlay bhaptics_x40] [--overlays id1,id2]");
            stdout.WriteLine("                 [--zone-fallback SmartOffload|AlwaysMirror|StrictZones]");
            stdout.WriteLine("                 [--hybrid SmartCrossover|ExclusiveSplit|LayeredBoost|MirrorAll]");
            stdout.WriteLine("                 [--vibro-ducking 0.4] [--step-ms 20]");
            stdout.WriteLine("                 [--packet-energy 1.0] [--packet-sharpness 0.8] [--packet-spread 0.35]");
            stdout.WriteLine("                 [--packet-decay-ms 80] [--packet-freq 140] [--json]");
            return Task.FromResult(0);
        }

        string? input = opts.Get("--input") ?? (opts.Positionals.Count > 0 ? opts.Positionals[0] : null);
        if (string.IsNullOrWhiteSpace(input) || !File.Exists(input))
        {
            stderr.WriteLine($"Input .lhfx file not found: {input}");
            return Task.FromResult(1);
        }

        try
        {
            var asset = LhfxSerializer.DeserializeFromFile(input);
            string overlay = opts.Get("--overlay") ?? "bhaptics_x40";
            IReadOnlyList<string>? overlays = null;
            if (opts.TryGet("--overlays", out string? csv) && !string.IsNullOrWhiteSpace(csv))
            {
                var split = csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (split.Count > 0)
                {
                    overlays = split;
                    overlay = split[0];
                }
            }

            var zoneFallback = ZoneFallbackMode.SmartOffload;
            if (opts.TryGet("--zone-fallback", out string? zfRaw) &&
                Enum.TryParse<ZoneFallbackMode>(zfRaw, ignoreCase: true, out var zfParsed))
            {
                zoneFallback = zfParsed;
            }

            var hybridMode = HybridModalityMode.SmartCrossover;
            if (opts.TryGet("--hybrid", out string? hmRaw) &&
                Enum.TryParse<HybridModalityMode>(hmRaw, ignoreCase: true, out var hmParsed))
            {
                hybridMode = hmParsed;
            }

            float ducking = Math.Clamp(opts.GetFloat("--vibro-ducking", 0.40f), 0f, 1f);
            int stepMs = Math.Clamp(opts.GetInt("--step-ms", 20), 1, 250);

            LH_EventPacket? incomingPacket = null;
            if (opts.HasFlag("--packet-energy") || opts.HasFlag("--packet-sharpness") ||
                opts.HasFlag("--packet-spread") || opts.HasFlag("--packet-decay-ms") || opts.HasFlag("--packet-freq"))
            {
                incomingPacket = LH_EventPacket.CreateKinetic(
                    new Vector3(0f, 0.2f, 1.0f),
                    Math.Clamp(opts.GetFloat("--packet-energy", 1.0f), 0f, 2.0f),
                    Math.Clamp(opts.GetFloat("--packet-sharpness", 0.8f), 0f, 1.0f),
                    Math.Clamp(opts.GetFloat("--packet-freq", 140.0f), 10f, 400f),
                    Math.Clamp(opts.GetFloat("--packet-decay-ms", 80.0f), 1f, 5000f),
                    Math.Clamp(opts.GetFloat("--packet-spread", 0.35f), 0.01f, 2.50f));
            }

            var policy = new MultiDeviceRoutingPolicy(zoneFallback, hybridMode, ducking, AntiTetanusVibroFallback: true);
            var req = new HapticSimulationRequest(
                OverlayId: overlay,
                StepMs: stepMs,
                OverlayIds: overlays,
                RoutingPolicy: policy,
                IncomingPacket: incomingPacket);

            var report = new HapticSimulationEngine().Simulate(asset, req);

            if (opts.HasFlag("--json"))
            {
                stdout.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                return Task.FromResult(0);
            }

            stdout.WriteLine($"Effect: {report.EffectId} ({report.EffectHashHex})");
            stdout.WriteLine($"Overlay: {report.OverlayId} ({report.ActuatorCount} actuators) | Duration: {report.TotalDurationMs:F0} ms | Peak: {report.GlobalPeakEnergy:F2}");
            if (!string.IsNullOrWhiteSpace(report.RoutingSummary))
            {
                stdout.WriteLine($"Routing: {report.RoutingSummary}");
            }
            if (report.BallisticSecondaryVoiceCount > 0)
            {
                stdout.WriteLine($"Ballistic C.2 secondary voices: {report.BallisticSecondaryVoiceCount}");
            }
            if (report.EmsSafety.HasEmsLayers)
            {
                stdout.WriteLine($"EMS software cap (25 uC ref): max={report.EmsSafety.MaxUnclampedChargeMicroCoulombs:F1} uC, exceeded={report.EmsSafety.AnyLayerExceeded25MicroCoulombs}");
            }
            if (report.ValidationIssues.Count > 0)
            {
                stdout.WriteLine("Validation issues:");
                foreach (var issue in report.ValidationIssues)
                    stdout.WriteLine($"  - {issue}");
            }
            stdout.WriteLine();
            stdout.WriteLine("Top actuators:");
            foreach (var a in report.TopActuators.Take(8))
            {
                stdout.WriteLine($"  [{a.Index,3}] {a.Name,-18} {(a.IsEms ? "EMS" : "VIB")} peak={a.PeakIntensity:F2} avg={a.AverageIntensity:F2}");
            }
            stdout.WriteLine();
            stdout.WriteLine(report.AsciiHeatmap);

            if (report.PerDeviceSummaries is { Count: > 1 })
            {
                foreach (var dev in report.PerDeviceSummaries)
                {
                    stdout.WriteLine();
                    stdout.WriteLine($"--- Device: {dev.OverlayId} ({dev.ActuatorCount} actuators, peak={dev.PeakEnergy:F2}) ---");
                    stdout.WriteLine(dev.AsciiHeatmap);
                }
            }

            return Task.FromResult(0);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Simulation failed: {ex.Message}");
            return Task.FromResult(1);
        }
    }
}
