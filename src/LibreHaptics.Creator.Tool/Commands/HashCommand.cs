// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// Command <c>lh-tool hash &lt;effectName...&gt; [--json]</c> computing canonical 32-bit FNV-1a effect hashes.
/// </summary>
internal static class HashCommand
{
    private static readonly HashSet<string> BoolFlags = new(StringComparer.OrdinalIgnoreCase) { "--help", "-h", "--json" };

    public static Task<int> Execute(string[] args, TextWriter stdout, TextWriter stderr)
    {
        var opts = CliOptions.Parse(args, BoolFlags);
        if (opts.HasFlag("--help") || opts.HasFlag("-h"))
        {
            stdout.WriteLine("lh-tool hash <effectId> [effectId2 ...] [--json]");
            return Task.FromResult(0);
        }

        if (opts.Positionals.Count == 0)
        {
            stderr.WriteLine("Missing effect name argument(s). Usage: lh-tool hash <effectId> [effectId2 ...] [--json]");
            return Task.FromResult(1);
        }

        bool asJson = opts.HasFlag("--json");
        var entries = new List<object>(opts.Positionals.Count);
        foreach (string name in opts.Positionals)
        {
            uint hash = LH_EffectHash.ComputeFnv1a32(name);
            string hex = LH_EffectHash.ComputeHex(name);
            if (asJson)
            {
                entries.Add(new { name, hash, hex });
            }
            else
            {
                stdout.WriteLine($"{name}\t{hex}\t{hash}");
            }
        }

        if (asJson)
        {
            stdout.WriteLine(JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }));
        }

        return Task.FromResult(0);
    }
}
