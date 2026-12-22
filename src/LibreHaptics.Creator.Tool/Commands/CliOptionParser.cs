// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Globalization;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// Minimal zero-dependency CLI option parser for lh-tool subcommands.
/// </summary>
internal sealed class CliOptions
{
    private readonly Dictionary<string, string> _flags;
    public IReadOnlyList<string> Positionals { get; }

    public CliOptions(Dictionary<string, string> flags, List<string> positionals)
    {
        _flags = flags;
        Positionals = positionals;
    }

    public bool HasFlag(string name) => _flags.ContainsKey(name);

    public string? Get(string name) => _flags.TryGetValue(name, out string? v) ? v : null;

    public bool TryGet(string name, out string? value) => _flags.TryGetValue(name, out value);

    public int GetInt(string name, int defaultValue) =>
        _flags.TryGetValue(name, out string? raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)
            ? v
            : defaultValue;

    public float GetFloat(string name, float defaultValue) =>
        _flags.TryGetValue(name, out string? raw) && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v)
            ? v
            : defaultValue;

    public static CliOptions Parse(string[] args, HashSet<string>? booleanFlags = null)
    {
        var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positionals = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                int eq = a.IndexOf('=');
                if (eq > 2)
                {
                    flags[a[..eq]] = a[(eq + 1)..];
                    continue;
                }

                bool isBool = booleanFlags != null && booleanFlags.Contains(a);
                if (!isBool && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    flags[a] = args[i + 1];
                    i++;
                }
                else
                {
                    flags[a] = "true";
                }
            }
            else if (a is "-h")
            {
                flags["-h"] = "true";
            }
            else
            {
                positionals.Add(a);
            }
        }

        return new CliOptions(flags, positionals);
    }
}
