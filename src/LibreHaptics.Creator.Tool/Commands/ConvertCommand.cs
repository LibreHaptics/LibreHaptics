// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LibreHaptics.Core.LHFX.Serialization;
using LibreHaptics.Creator.Converters.Legacy;
using LibreHaptics.Creator.Converters.Optimization;
using LibreHaptics.Creator.Converters.Packaging;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// Command <c>lh-tool convert --input &lt;dir|file&gt; --output &lt;.lhfxpack&gt; --game-id &lt;id&gt; --name &lt;name&gt;</c>
/// (spec 07 §6). Batch-converts a folder of .tact/.owo/.eff_asset files into an .lhfxpack bundle.
/// </summary>
internal static class ConvertCommand
{
    public static Task<int> Execute(string[] args)
    {
        var opts = ParseOptions(args);
        if (opts.TryGetValue("--help", out _) || opts.TryGetValue("-h", out _))
        {
            Console.WriteLine("lh-tool convert --input <file|dir> --output <file.lhfxpack> [--game-id <id>] [--name <name>] [--github <url>]");
            return Task.FromResult(0);
        }

        opts.TryGetValue("--input", out string? input);
        opts.TryGetValue("--output", out string? output);
        opts.TryGetValue("--game-id", out string? gameId);
        opts.TryGetValue("--name", out string? name);
        opts.TryGetValue("--github", out string? github);

        return Task.FromResult(Run(input ?? string.Empty, output ?? string.Empty, gameId ?? "generic", name ?? "Migrated Pack", github));
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--") && i + 1 < args.Length && !args[i + 1].StartsWith("--"))
            {
                dict[a] = args[i + 1];
                i++;
            }
            else
            {
                dict[a] = "true";
            }
        }
        return dict;
    }

    private static int Run(string input, string output, string gameId, string name, string? github)
    {
        if (string.IsNullOrWhiteSpace(input) || !File.Exists(input) && !Directory.Exists(input))
        {
            Console.Error.WriteLine($"Input file or directory not found: {input}");
            return 1;
        }
        if (string.IsNullOrWhiteSpace(output))
        {
            Console.Error.WriteLine("Missing output .lhfxpack path (--output).");
            return 1;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "lh_convert_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        string effectsDir = Path.Combine(tempDir, "effects");
        Directory.CreateDirectory(effectsDir);

        int converted = 0;
        int failed = 0;
        try
        {
            var files = Directory.Exists(input)
                ? Directory.GetFiles(input, "*", SearchOption.AllDirectories)
                    .Where(f =>
                        f.EndsWith(".tact", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".owo", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".eff_asset", StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : new List<string> { input };

            foreach (string file in files)
            {
                try
                {
                    string effectId = Path.GetFileNameWithoutExtension(file);
                    string content = File.ReadAllText(file);
                    var asset = file.EndsWith(".tact", StringComparison.OrdinalIgnoreCase)
                        ? TactToLhfxConverter.Convert(content, effectId)
                        : file.EndsWith(".eff_asset", StringComparison.OrdinalIgnoreCase)
                            ? TrueGearEffAssetConverter.Convert(content, effectId)
                            : OwoToLhfxConverter.Convert(content, effectId);

                    asset = LhfxAssetOptimizer.OptimizeAndValidate(asset);
                    string json = LhfxSerializer.Serialize(asset, indented: true);
                    string outFile = Path.Combine(effectsDir, asset.Metadata.Id + ".lhfx");
                    File.WriteAllText(outFile, json);
                    converted++;
                    Console.WriteLine($"[ok] {Path.GetFileName(file)} -> {asset.Metadata.Id}.lhfx");
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.Error.WriteLine($"[FAIL] {file}: {ex.Message}");
                }
            }

            if (converted == 0)
            {
                Console.Error.WriteLine("No .tact/.owo/.eff_asset files found to convert.");
                return 1;
            }

            string readme = Path.Combine(tempDir, "README.md");
            File.WriteAllText(readme, $"# {name}\n\nPack generated by lh-tool (LibreHaptics Creator).\n");
            byte[] png1x1 = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
            File.WriteAllBytes(Path.Combine(tempDir, "icon.png"), png1x1);

            var manifest = new LhfxManifest
            {
                PackId = $"com.librehaptics.{(gameId ?? "generic").ToLowerInvariant()}",
                Name = name,
                Version = "1.0.0",
                Author = "LH Auto-Migration",
                Description = $"Automatic migration of .tact/.owo/.eff_asset via lh-tool",
                TargetGameId = gameId ?? "generic",
                MinLhVersion = "1.0.0",
                GithubRepository = github ?? string.Empty,
                SupportedHardware = ["bhaptics_x40", "bhaptics_x16", "owo_skin", "truegear", "vcm"]
            };

            string sha = LhfxPackBundler.CreatePack(tempDir, output, manifest);
            Console.WriteLine($"Done: {converted} effects, {failed} errors. SHA-256={sha}");
            var missing = LhfxPackBundler.ValidatePackStructure(output);
            if (missing.Count > 0)
            {
                Console.Error.WriteLine($"Incomplete pack structure: missing {string.Join(", ", missing)}");
                return 1;
            }
            return 0;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
