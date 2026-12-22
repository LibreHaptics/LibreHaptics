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
/// Publicly invocable CLI entry point for lh-tool (used by Program.Main and unit tests).
/// </summary>
public static class CliApp
{
    public static Task<int> RunAsync(string[] args, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var outWriter = stdout ?? Console.Out;
        var errWriter = stderr ?? Console.Error;

        var root = new RootCommand("LibreHaptics Creator - batch tool and MCP server (lh-tool)", outWriter, errWriter);
        root.AddCommand("convert", ConvertCommand.Execute);
        root.AddCommand("validate", ValidateCommand.Execute);
        root.AddCommand("optimize", OptimizeCommand.Execute);
        root.AddCommand("simulate", SimulateCommand.Execute);
        root.AddCommand("pack", PackCommand.Execute);
        root.AddCommand("audio", AudioCommand.Execute);
        root.AddCommand("hash", HashCommand.Execute);
        root.AddCommand("mcp", (cmdArgs, _, _) => McpCommand.Execute(cmdArgs));
        return root.InvokeAsync(args);
    }
}

/// <summary>
/// Batch CLI tool lh-tool (spec 07 §6).
/// </summary>
internal static class Program
{
    public static Task<int> Main(string[] args) => CliApp.RunAsync(args);
}

/// <summary>
/// Minimal zero-dependency CLI parser (zero new dependencies beyond the .NET 8 BCL).
/// </summary>
internal sealed class RootCommand
{
    private readonly Dictionary<string, Func<string[], TextWriter, TextWriter, Task<int>>> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;

    public RootCommand(string description, TextWriter stdout, TextWriter stderr)
    {
        Description = description;
        _stdout = stdout;
        _stderr = stderr;
    }

    public string Description { get; }

    public void AddCommand(string name, Func<string[], TextWriter, TextWriter, Task<int>> handler) => _commands[name] = handler;

    public async Task<int> InvokeAsync(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            _stdout.WriteLine(Description);
            _stdout.WriteLine();
            foreach (var name in _commands.Keys)
                _stdout.WriteLine($"  lh-tool {name} --help");
            _stdout.WriteLine();
            _stdout.WriteLine("Examples:");
            _stdout.WriteLine("  lh-tool hash Flashlight Shotgun2x");
            _stdout.WriteLine("  lh-tool validate --input effects/damage_bullet.lhfx");
            _stdout.WriteLine("  lh-tool simulate --input effects/damage_bullet.lhfx --overlays truegear_vest,bhaptics_tactosy_arms");
            _stdout.WriteLine("  lh-tool convert --input ./bHaptics --output ./Pack.lhfxpack --game-id mygame --name \"My Game Pack\"");
            return 0;
        }

        if (!_commands.TryGetValue(args[0], out var handler))
        {
            _stderr.WriteLine($"Unknown command: {args[0]}. Available: {string.Join(", ", _commands.Keys)}");
            return 1;
        }

        var rest = args.Skip(1).ToArray();
        return await handler(rest, _stdout, _stderr);
    }
}
