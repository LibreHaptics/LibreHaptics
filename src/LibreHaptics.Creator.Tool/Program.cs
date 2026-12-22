// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LibreHaptics.Creator.Tool.Commands;

namespace LibreHaptics.Creator.Tool;

/// <summary>
/// Batch CLI tool lh-tool (spec 07 §6).
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var root = new RootCommand("LibreHaptics Creator - batch tool and MCP server (lh-tool)");
        root.AddCommand("convert", ConvertCommand.Execute);
        root.AddCommand("mcp", McpCommand.Execute);
        return await root.InvokeAsync(args);
    }
}

/// <summary>
/// Minimal zero-dependency CLI parser (System.CommandLine omitted -
/// the dotnet CLI is not required to run the tool; zero new
/// native dependencies beyond the .NET 8 BCL).
/// </summary>
internal sealed class RootCommand
{
    private readonly Dictionary<string, Func<string[], Task<int>>> _commands = new(StringComparer.OrdinalIgnoreCase);

    public RootCommand(string description) { Description = description; }

    public string Description { get; }

    public void AddCommand(string name, Func<string[], Task<int>> handler) => _commands[name] = handler;

    public async Task<int> InvokeAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Console.WriteLine(Description);
            Console.WriteLine();
            foreach (var name in _commands.Keys)
                Console.WriteLine($"  lh-tool {name} --help");
            Console.WriteLine();
            Console.WriteLine("Examples:");
            Console.WriteLine("  lh-tool convert --input \"D:/Games/BeatSaber/UserData/bHaptics\" --output \"D:/LH/Packs/BeatSaber.lhfxpack\" --game-id \"beatsaber\" --name \"Beat Saber Auto-Migrated Pack\"");
            return 0;
        }

        if (!_commands.TryGetValue(args[0], out var handler))
        {
            Console.Error.WriteLine($"Unknown command: {args[0]}. Available: {string.Join(", ", _commands.Keys)}");
            return 1;
        }

        var rest = args.Skip(1).ToArray();
        return await handler(rest);
    }
}
