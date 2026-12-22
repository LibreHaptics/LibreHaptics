// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LibreHaptics.Creator.Mcp.Protocol;
using LibreHaptics.Creator.Mcp.Tools;

namespace LibreHaptics.Creator.Tool.Commands;

/// <summary>
/// CLI command that launches the built-in MCP server over stdio: `lh-tool mcp`.
/// </summary>
public static class McpCommand
{
    public static async Task<int> Execute(string[] args)
    {
        foreach (string a in args)
        {
            if (a is "--help" or "-h")
            {
                Console.WriteLine("Usage: lh-tool mcp");
                Console.WriteLine();
                Console.WriteLine("Starts the MCP server (Model Context Protocol, JSON-RPC 2.0 over stdio) for AI agents");
                Console.WriteLine("creating, simulating, and bundling .lhfx / .lhfxpack haptic effects.");
                return 0;
            }
        }

        Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var tools = new LibreHapticsMcpTools();
        var registry = tools.BuildRegistry();
        var server = new McpStdioServer(registry, Console.In, Console.Out, Console.Error);

        try
        {
            await server.RunAsync(cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (IOException ex)
        {
            await Console.Error.WriteLineAsync($"[{McpStdioServer.ServerName}] IO error: {ex.Message}");
            return 1;
        }
    }
}
