// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Converters.Optimization;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// Command <c>lh-tool optimize --input &lt;in.lhfx&gt; --output &lt;out.lhfx&gt; [--allow-mute-override] [--compact]</c>.
/// Runs <see cref="LhfxAssetOptimizer.OptimizeAndValidate"/> and strips editor-only fields.
/// </summary>
internal static class OptimizeCommand
{
    private static readonly HashSet<string> BoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "--allow-mute-override", "--compact"
    };

    public static Task<int> Execute(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var opts = CliOptions.Parse(args, BoolFlags);
        if (opts.HasFlag("--help") || opts.HasFlag("-h"))
        {
            stdout.WriteLine("lh-tool optimize --input <in.lhfx> --output <out.lhfx> [--allow-mute-override] [--compact]");
            return Task.FromResult(0);
        }

        string? input = opts.Get("--input");
        string? output = opts.Get("--output");
        if (string.IsNullOrWhiteSpace(input) || !File.Exists(input))
        {
            stderr.WriteLine($"Input .lhfx file not found: {input}");
            return Task.FromResult(1);
        }
        if (string.IsNullOrWhiteSpace(output))
        {
            stderr.WriteLine("Missing output path (--output).");
            return Task.FromResult(1);
        }

        try
        {
            var source = LhfxSerializer.DeserializeFromFile(input);
            var optimized = LhfxAssetOptimizer.OptimizeAndValidate(
                source,
                stripDisabledLayers: true,
                stripMutedLayers: true,
                allowMuteOverride: opts.HasFlag("--allow-mute-override"));

            bool indented = !opts.HasFlag("--compact");
            string json = LhfxSerializer.Serialize(optimized, indented: indented);
            var node = JsonNode.Parse(json)?.AsObject()
                ?? throw new InvalidOperationException("Failed to serialize optimized .lhfx JSON.");

            if (node["layers"] is JsonArray layers)
            {
                foreach (var item in layers)
                {
                    if (item is JsonObject obj)
                    {
                        obj.Remove("is_muted");
                        obj.Remove("is_solo");
                        obj.Remove("track_id");
                    }
                }
            }

            string? outDir = Path.GetDirectoryName(Path.GetFullPath(output));
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            string finalJson = node.ToJsonString(new JsonSerializerOptions { WriteIndented = indented });
            File.WriteAllText(output, finalJson);
            stdout.WriteLine($"Optimized {Path.GetFileName(input)} -> {output} ({optimized.Layers.Count} layer(s))");
            return Task.FromResult(0);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Optimize failed: {ex.Message}");
            return Task.FromResult(1);
        }
    }
}
