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

namespace LibreHaptics.Creator.Mcp;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Enforce clean UTF-8 without BOM so JSON-RPC stdio frames are never corrupted by encoding preambles.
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
