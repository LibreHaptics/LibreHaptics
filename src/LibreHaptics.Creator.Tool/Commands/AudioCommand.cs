// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Audio.Analysis;
using LibreHaptics.Creator.Audio.Decoders;
using LibreHaptics.Creator.Audio.Mapping;
using LibreHaptics.Creator.Converters.Optimization;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// Command <c>lh-tool audio --input &lt;file.wav&gt; --output &lt;file.lhfx&gt; [options]</c>.
/// Decodes WAV audio, detects spectral transients, maps haptic layers, and exports a validated .lhfx asset.
/// </summary>
internal static class AudioCommand
{
    private static readonly HashSet<string> BoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "--no-ems", "--no-subbass"
    };

    public static Task<int> Execute(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var opts = CliOptions.Parse(args, BoolFlags);
        if (opts.HasFlag("--help") || opts.HasFlag("-h"))
        {
            stdout.WriteLine("lh-tool audio --input <file.wav> --output <file.lhfx> [--id <effect_id>]");
            stdout.WriteLine("              [--threshold 0.30] [--debounce-ms 45] [--no-ems] [--no-subbass]");
            return Task.FromResult(0);
        }

        string? input = opts.Get("--input");
        string? output = opts.Get("--output");
        if (string.IsNullOrWhiteSpace(input) || !File.Exists(input))
        {
            stderr.WriteLine($"Input WAV file not found: {input}");
            return Task.FromResult(1);
        }
        if (string.IsNullOrWhiteSpace(output))
        {
            stderr.WriteLine("Missing output .lhfx path (--output).");
            return Task.FromResult(1);
        }

        try
        {
            float threshold = Math.Clamp(opts.GetFloat("--threshold", 0.30f), 0.01f, 2.0f);
            float debounceMs = Math.Clamp(opts.GetFloat("--debounce-ms", 45.0f), 5.0f, 1000.0f);
            bool genEms = !opts.HasFlag("--no-ems");
            bool genSubBass = !opts.HasFlag("--no-subbass");
            string effectId = opts.Get("--id") ?? Path.GetFileNameWithoutExtension(output);

            byte[] wavBytes = File.ReadAllBytes(input);
            var decoded = WavAudioDecoder.Decode(wavBytes);
            var analyzer = new AudioSpectralAnalyzer();
            var transients = analyzer.DetectTransients(decoded.Samples, decoded.SampleRate, threshold, debounceMs);
            var layers = AudioToHapticMapper.MapTransientsToLayers(transients, generateEmsSnap: genEms, generateSubBass: genSubBass);

            if (layers.Count == 0)
            {
                stderr.WriteLine($"No transients detected in '{Path.GetFileName(input)}' (try lowering --threshold).");
                return Task.FromResult(1);
            }

            var asset = new LhfxAsset
            {
                LhfxVersion = "1.1",
                Metadata = new LhfxMetadata
                {
                    Id = effectId,
                    Name = Path.GetFileNameWithoutExtension(input),
                    Author = "lh-tool",
                    TargetBus = "CRITICAL_IMPACT",
                    Priority = 7
                },
                Spatial = new LhfxSpatial
                {
                    Mode = "tcs_point",
                    DefaultPosition = new LhfxPosition(0f, 0.25f, 1.0f),
                    SpreadRadius = 0.45f
                },
                Layers = layers
            };

            asset = LhfxAssetOptimizer.OptimizeAndValidate(asset);
            string json = LhfxSerializer.Serialize(asset, indented: true);

            string? outDir = Path.GetDirectoryName(Path.GetFullPath(output));
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }
            File.WriteAllText(output, json);

            stdout.WriteLine($"Generated {output}: {transients.Count} transient(s), {asset.Layers.Count} layer(s) ({decoded.DurationMs:F0} ms audio).");
            return Task.FromResult(0);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Audio conversion failed: {ex.Message}");
            return Task.FromResult(1);
        }
    }
}
