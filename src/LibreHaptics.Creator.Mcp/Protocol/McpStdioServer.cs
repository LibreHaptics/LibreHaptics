// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LibreHaptics.Creator.Mcp.Protocol;

/// <summary>
/// Minimal, hot-path zero-allocation JSON-RPC 2.0 server over stdio compliant with MCP (2024-11-05 and 2025-03-26).
/// </summary>
public sealed class McpStdioServer
{
    public const string ServerName = "librehaptics-creator-mcp";
    public const string ServerVersion = "1.1.0";

    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26",
        "2025-06-18"
    };

    private readonly McpServerRegistry _registry;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly TextWriter _log;

    public McpStdioServer(
        McpServerRegistry registry,
        TextReader? input = null,
        TextWriter? output = null,
        TextWriter? logOutput = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
        _log = logOutput ?? Console.Error;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        await _log.WriteLineAsync($"[{ServerName}] Ready on stdio (LHFX v1.1 / ABI v1.1 Wave 6).");
        while (!ct.IsCancellationRequested)
        {
            string? line = await _input.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            string? response = await ProcessLineAsync(line, ct);
            if (response is not null)
            {
                await _output.WriteLineAsync(response);
                await _output.FlushAsync(ct);
            }
        }
    }

    public async Task<string?> ProcessLineAsync(string rawLine, CancellationToken ct = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawLine);
        }
        catch (JsonException ex)
        {
            return BuildErrorResponse(null, -32700, $"Parse error: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return BuildErrorResponse(null, -32600, "Invalid Request: root JSON must be an object.");
            }

            bool hasId = root.TryGetProperty("id", out JsonElement idElement);
            JsonElement? clonedId = hasId ? idElement.Clone() : null;

            string? method = root.TryGetProperty("method", out JsonElement methodEl) && methodEl.ValueKind == JsonValueKind.String
                ? methodEl.GetString()
                : null;

            bool isNotification = !hasId || (method?.StartsWith("notifications/", StringComparison.Ordinal) ?? false);

            if (string.IsNullOrWhiteSpace(method))
            {
                return isNotification
                    ? null
                    : BuildErrorResponse(clonedId, -32600, "Invalid Request: missing string 'method'.");
            }

            if (isNotification)
            {
                // Notifications never produce JSON-RPC responses.
                return null;
            }

            JsonElement? @params = null;
            if (root.TryGetProperty("params", out JsonElement paramsEl))
            {
                if (paramsEl.ValueKind != JsonValueKind.Object &&
                    paramsEl.ValueKind != JsonValueKind.Null &&
                    paramsEl.ValueKind != JsonValueKind.Undefined)
                {
                    return BuildErrorResponse(clonedId, -32602, "Invalid params: expected JSON object.");
                }
                if (paramsEl.ValueKind == JsonValueKind.Object)
                {
                    @params = paramsEl;
                }
            }

            try
            {
                object? resultPayload = method switch
                {
                    "initialize" => HandleInitialize(@params),
                    "ping" => new { },
                    "tools/list" => new { tools = _registry.ListTools() },
                    "tools/call" => await HandleToolCallAsync(@params, ct),
                    "resources/list" => new { resources = _registry.ListResources() },
                    "resources/templates/list" => new { resourceTemplates = Array.Empty<object>() },
                    "resources/read" => await HandleResourceReadAsync(@params, ct),
                    "prompts/list" => new { prompts = _registry.ListPrompts() },
                    "prompts/get" => await HandlePromptGetAsync(@params, ct),
                    _ => throw new JsonRpcDispatchException(-32601, $"Method not found: '{method}'.")
                };

                return BuildSuccessResponse(clonedId, resultPayload);
            }
            catch (JsonRpcDispatchException rpcEx)
            {
                return BuildErrorResponse(clonedId, rpcEx.Code, rpcEx.Message);
            }
            catch (Exception ex)
            {
                await _log.WriteLineAsync($"[{ServerName}] Unhandled error in '{method}': {ex.Message}");
                return BuildErrorResponse(clonedId, -32603, $"Internal error: {ex.Message}");
            }
        }
    }

    private static object HandleInitialize(JsonElement? @params)
    {
        string? requestedVersion = McpArg.GetString(@params, "protocolVersion");
        string negotiatedVersion = requestedVersion != null && SupportedProtocolVersions.Contains(requestedVersion)
            ? requestedVersion
            : "2025-03-26";

        return new
        {
            protocolVersion = negotiatedVersion,
            capabilities = new
            {
                tools = new { listChanged = false },
                resources = new { subscribe = false, listChanged = false },
                prompts = new { listChanged = false }
            },
            serverInfo = new
            {
                name = ServerName,
                version = ServerVersion
            },
            instructions = "LibreHaptics Creator MCP Server: design, validate, optimize, H-VBAP simulate, live-preview (SHM/UDP), and bundle .lhfx/.lhfxpack haptic effects."
        };
    }

    private async Task<object> HandleToolCallAsync(JsonElement? @params, CancellationToken ct)
    {
        string? name = McpArg.GetString(@params, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new JsonRpcDispatchException(-32602, "Invalid params: missing required 'name' in tools/call.");
        }

        if (!_registry.TryGetTool(name, out var tool))
        {
            throw new JsonRpcDispatchException(-32602, $"Unknown tool: '{name}'.");
        }

        JsonElement? toolArgs = null;
        if (@params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("arguments", out var argsEl))
        {
            if (argsEl.ValueKind != JsonValueKind.Object &&
                argsEl.ValueKind != JsonValueKind.Null &&
                argsEl.ValueKind != JsonValueKind.Undefined)
            {
                throw new JsonRpcDispatchException(-32602, "Invalid params: 'arguments' must be an object.");
            }
            if (argsEl.ValueKind == JsonValueKind.Object)
            {
                toolArgs = argsEl;
            }
        }

        try
        {
            return await tool.Handler(toolArgs, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return McpToolCallResult.Error(ex.Message);
        }
    }

    private async Task<object> HandleResourceReadAsync(JsonElement? @params, CancellationToken ct)
    {
        string? uri = McpArg.GetString(@params, "uri");
        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new JsonRpcDispatchException(-32602, "Invalid params: missing required 'uri' in resources/read.");
        }

        if (!_registry.TryGetResource(uri, out var resource))
        {
            throw new JsonRpcDispatchException(-32602, $"Unknown resource URI: '{uri}'.");
        }

        var contents = await resource.Reader(ct);
        return new { contents = new[] { contents } };
    }

    private async Task<object> HandlePromptGetAsync(JsonElement? @params, CancellationToken ct)
    {
        string? name = McpArg.GetString(@params, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new JsonRpcDispatchException(-32602, "Invalid params: missing required 'name' in prompts/get.");
        }

        if (!_registry.TryGetPrompt(name, out var prompt))
        {
            throw new JsonRpcDispatchException(-32602, $"Unknown prompt: '{name}'.");
        }

        var args = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (@params is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty("arguments", out var argsEl))
        {
            if (argsEl.ValueKind != JsonValueKind.Object &&
                argsEl.ValueKind != JsonValueKind.Null &&
                argsEl.ValueKind != JsonValueKind.Undefined)
            {
                throw new JsonRpcDispatchException(-32602, "Invalid params: prompt 'arguments' must be an object.");
            }

            if (argsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in argsEl.EnumerateObject())
                {
                    args[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? string.Empty
                        : prop.Value.GetRawText();
                }
            }
        }

        return await prompt.Generator(args, ct);
    }

    private static string BuildSuccessResponse(JsonElement? id, object? result)
    {
        var envelope = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result ?? new { }
        };
        return JsonSerializer.Serialize(envelope, McpJson.CompactOptions);
    }

    private static string BuildErrorResponse(JsonElement? id, int code, string message)
    {
        var envelope = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new { code, message }
        };
        return JsonSerializer.Serialize(envelope, McpJson.CompactOptions);
    }

    private sealed class JsonRpcDispatchException : Exception
    {
        public int Code { get; }

        public JsonRpcDispatchException(int code, string message) : base(message)
        {
            Code = code;
        }
    }
}
