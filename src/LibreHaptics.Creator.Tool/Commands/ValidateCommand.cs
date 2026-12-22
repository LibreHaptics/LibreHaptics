// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using LibreHaptics.Core.LHFX.Compiler;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Core.Safety;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// Command <c>lh-tool validate --input &lt;file.lhfx|dir&gt; [--json] [--allow-mute-override]</c>.
/// Checks LHFX schema, AST formula compilation (global bindings and inline layer parameters),
/// and software EMS charge cap warnings (Q &lt;= 25 uC reference limit).
/// </summary>
internal static class ValidateCommand
{
    private static readonly HashSet<string> BoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "--json", "--allow-mute-override"
    };

    private static readonly string[] InlineFormulaKeys =
    [
        "intensity", "sharpness", "base_freq_hz", "freq_glide_hz",
        "spread_radius", "decay_ms", "duration_scale", "pulse_width_us", "frequency_hz"
    ];

    public static Task<int> Execute(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var opts = CliOptions.Parse(args, BoolFlags);
        if (opts.HasFlag("--help") || opts.HasFlag("-h"))
        {
            stdout.WriteLine("lh-tool validate --input <file.lhfx|dir> [--json] [--allow-mute-override]");
            return Task.FromResult(0);
        }

        string? input = opts.Get("--input") ?? (opts.Positionals.Count > 0 ? opts.Positionals[0] : null);
        if (string.IsNullOrWhiteSpace(input) || (!File.Exists(input) && !Directory.Exists(input)))
        {
            stderr.WriteLine($"Input file or directory not found: {input}");
            return Task.FromResult(1);
        }

        bool allowMute = opts.HasFlag("--allow-mute-override");
        bool asJson = opts.HasFlag("--json");

        var files = Directory.Exists(input)
            ? Directory.GetFiles(input, "*.lhfx", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string> { input };

        if (files.Count == 0)
        {
            stderr.WriteLine($"No .lhfx files found in: {input}");
            return Task.FromResult(1);
        }

        var compiler = new FastFormulaCompiler();
        var results = new List<ValidationFileResult>(files.Count);
        bool anyFailed = false;

        foreach (string file in files)
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            string effectId = Path.GetFileNameWithoutExtension(file);

            try
            {
                var asset = LhfxSerializer.DeserializeFromFile(file);
                effectId = asset.Metadata?.Id ?? effectId;

                _ = LhfxAssetOptimizer.OptimizeAndValidate(asset, allowMuteOverride: allowMute);

                if (asset.TelemetryBindings != null)
                {
                    foreach (var kv in asset.TelemetryBindings)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Value))
                        {
                            errors.Add($"Empty telemetry binding expression for '{kv.Key}'.");
                            continue;
                        }
                        try
                        {
                            _ = compiler.Compile(kv.Value);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"Invalid telemetry_bindings['{kv.Key}'] formula: {ex.Message}");
                        }
                    }
                }

                if (asset.Layers != null)
                {
                    var safety = new StudioSafetyInterceptor();
                    foreach (var layer in asset.Layers)
                    {
                        if (layer.Parameters == null) continue;

                        foreach (string key in InlineFormulaKeys)
                        {
                            if (!layer.Parameters.TryGetValue(key, out var raw) || raw == null) continue;
                            string? str = raw is JsonElement je && je.ValueKind == JsonValueKind.String
                                ? je.GetString()
                                : raw as string;
                            if (string.IsNullOrWhiteSpace(str)) continue;
                            if (float.TryParse(str.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;
                            try
                            {
                                _ = compiler.Compile(str);
                            }
                            catch (Exception ex)
                            {
                                errors.Add($"Layer '{layer.Id}' parameter '{key}' formula error: {ex.Message}");
                            }
                        }

                        if (string.Equals(layer.Modality, "ems", StringComparison.OrdinalIgnoreCase))
                        {
                            float intensity = TryReadFloat(layer.Parameters, "intensity", 1.0f);
                            int pwUs = (int)MathF.Round(TryReadFloat(layer.Parameters, "pulse_width_us", 200f));
                            var (safeInt, _, trimmed) = safety.ValidateEmsPulse(Math.Clamp(intensity, 0f, 1f), pwUs);
                            if (trimmed)
                            {
                                float q = Math.Clamp(intensity, 0f, 1f) * 100f * pwUs * 0.001f;
                                warnings.Add($"Layer '{layer.Id}' EMS charge {q:F1} uC exceeds software reference cap {StudioSafetyInterceptor.MaxChargeMicroCoulombs:F0} uC (clamped intensity={safeInt:F2}).");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }

            bool ok = errors.Count == 0;
            if (!ok) anyFailed = true;
            results.Add(new ValidationFileResult(file, effectId, ok, errors, warnings));
        }

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                valid = !anyFailed,
                fileCount = results.Count,
                results
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            foreach (var r in results)
            {
                stdout.WriteLine($"[{(r.Valid ? "OK" : "FAIL")}] {Path.GetFileName(r.File)} ({r.EffectId})");
                foreach (var w in r.Warnings) stdout.WriteLine($"  WARN: {w}");
                foreach (var e in r.Errors) stderr.WriteLine($"  ERROR: {e}");
            }
        }

        return Task.FromResult(anyFailed ? 1 : 0);
    }

    private static float TryReadFloat(Dictionary<string, object> parameters, string key, float fallback)
    {
        if (!parameters.TryGetValue(key, out var raw) || raw == null) return fallback;
        if (raw is float f) return float.IsFinite(f) ? f : fallback;
        if (raw is double d) return double.IsFinite(d) ? (float)d : fallback;
        if (raw is int i) return i;
        if (raw is long l) return l;
        if (raw is JsonElement je && je.ValueKind == JsonValueKind.Number && je.TryGetSingle(out float jf)) return jf;
        return fallback;
    }

    private sealed record ValidationFileResult(
        string File,
        string EffectId,
        bool Valid,
        IReadOnlyList<string> Errors,
        IReadOnlyList<string> Warnings);
}
