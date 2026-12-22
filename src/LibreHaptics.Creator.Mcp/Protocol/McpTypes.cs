// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LibreHaptics.Creator.Mcp.Protocol;

public sealed record McpContentBlock(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text);

public sealed record McpToolDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("inputSchema")] JsonElement InputSchema);

public sealed class McpToolCallResult
{
    [JsonPropertyName("content")]
    public List<McpContentBlock> Content { get; init; } = new();

    [JsonPropertyName("isError")]
    public bool IsError { get; init; }

    public static McpToolCallResult OkText(string text) => new()
    {
        IsError = false,
        Content = new List<McpContentBlock> { new("text", text) }
    };

    public static McpToolCallResult OkJson(object payload) => new()
    {
        IsError = false,
        Content = new List<McpContentBlock>
        {
            new("text", JsonSerializer.Serialize(payload, McpJson.IndentedOptions))
        }
    };

    public static McpToolCallResult Error(string message) => new()
    {
        IsError = true,
        Content = new List<McpContentBlock>
        {
            new("text", JsonSerializer.Serialize(new { error = message }, McpJson.IndentedOptions))
        }
    };
}

public sealed record McpResourceDefinition(
    [property: JsonPropertyName("uri")] string Uri,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("mimeType")] string MimeType);

public sealed record McpResourceContents(
    [property: JsonPropertyName("uri")] string Uri,
    [property: JsonPropertyName("mimeType")] string MimeType,
    [property: JsonPropertyName("text")] string Text);

public sealed record McpPromptArgument(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("required")] bool Required);

public sealed record McpPromptDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("arguments")] IReadOnlyList<McpPromptArgument> Arguments);

public sealed record McpPromptMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] McpContentBlock Content);

public sealed record McpPromptResult(
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("messages")] IReadOnlyList<McpPromptMessage> Messages);

public sealed record McpRegisteredTool(
    McpToolDefinition Definition,
    Func<JsonElement?, CancellationToken, Task<McpToolCallResult>> Handler);

public sealed record McpRegisteredResource(
    McpResourceDefinition Definition,
    Func<CancellationToken, Task<McpResourceContents>> Reader);

public sealed record McpRegisteredPrompt(
    McpPromptDefinition Definition,
    Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<McpPromptResult>> Generator);

public sealed class McpServerRegistry
{
    private readonly List<string> _toolOrder = new();
    private readonly Dictionary<string, McpRegisteredTool> _tools = new(StringComparer.Ordinal);
    private readonly List<string> _resourceOrder = new();
    private readonly Dictionary<string, McpRegisteredResource> _resources = new(StringComparer.Ordinal);
    private readonly List<string> _promptOrder = new();
    private readonly Dictionary<string, McpRegisteredPrompt> _prompts = new(StringComparer.Ordinal);

    public void RegisterTool(
        string name,
        string description,
        string inputSchemaJson,
        Func<JsonElement?, CancellationToken, Task<McpToolCallResult>> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var schemaDoc = JsonDocument.Parse(inputSchemaJson);
        var def = new McpToolDefinition(name, description, schemaDoc.RootElement.Clone());
        if (!_tools.ContainsKey(name))
        {
            _toolOrder.Add(name);
        }
        _tools[name] = new McpRegisteredTool(def, handler);
    }

    public void RegisterResource(
        string uri,
        string name,
        string description,
        string mimeType,
        Func<CancellationToken, Task<McpResourceContents>> reader)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        var def = new McpResourceDefinition(uri, name, description, mimeType);
        if (!_resources.ContainsKey(uri))
        {
            _resourceOrder.Add(uri);
        }
        _resources[uri] = new McpRegisteredResource(def, reader);
    }

    public void RegisterPrompt(
        string name,
        string description,
        IReadOnlyList<McpPromptArgument> arguments,
        Func<IReadOnlyDictionary<string, string>, CancellationToken, Task<McpPromptResult>> generator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var def = new McpPromptDefinition(name, description, arguments);
        if (!_prompts.ContainsKey(name))
        {
            _promptOrder.Add(name);
        }
        _prompts[name] = new McpRegisteredPrompt(def, generator);
    }

    public IReadOnlyList<McpToolDefinition> ListTools()
    {
        var list = new List<McpToolDefinition>(_toolOrder.Count);
        foreach (string name in _toolOrder)
        {
            list.Add(_tools[name].Definition);
        }
        return list;
    }

    public bool TryGetTool(string name, out McpRegisteredTool tool) => _tools.TryGetValue(name, out tool!);

    public IReadOnlyList<McpResourceDefinition> ListResources()
    {
        var list = new List<McpResourceDefinition>(_resourceOrder.Count);
        foreach (string uri in _resourceOrder)
        {
            list.Add(_resources[uri].Definition);
        }
        return list;
    }

    public bool TryGetResource(string uri, out McpRegisteredResource resource) => _resources.TryGetValue(uri, out resource!);

    public IReadOnlyList<McpPromptDefinition> ListPrompts()
    {
        var list = new List<McpPromptDefinition>(_promptOrder.Count);
        foreach (string name in _promptOrder)
        {
            list.Add(_prompts[name].Definition);
        }
        return list;
    }

    public bool TryGetPrompt(string name, out McpRegisteredPrompt prompt) => _prompts.TryGetValue(name, out prompt!);
}

public static class McpJson
{
    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    public static readonly JsonSerializerOptions IndentedOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };
}

public static class McpArg
{
    public static bool TryGetProperty(JsonElement? obj, string name, out JsonElement value)
    {
        if (obj is { ValueKind: JsonValueKind.Object } el && el.TryGetProperty(name, out value))
        {
            return value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined;
        }
        value = default;
        return false;
    }

    public static string? GetString(JsonElement? obj, string name, string? defaultValue = null)
    {
        if (!TryGetProperty(obj, name, out var el)) return defaultValue;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => el.GetRawText(),
            _ => defaultValue
        };
    }

    public static bool GetBool(JsonElement? obj, string name, bool defaultValue = false)
    {
        if (!TryGetProperty(obj, name, out var el)) return defaultValue;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(el.GetString(), out bool b) => b,
            _ => defaultValue
        };
    }

    public static int GetInt(JsonElement? obj, string name, int defaultValue = 0)
    {
        if (!TryGetProperty(obj, name, out var el)) return defaultValue;
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out int i)) return i;
            if (el.TryGetDouble(out double d)) return (int)Math.Round(d);
        }
        if (el.ValueKind == JsonValueKind.String &&
            int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }
        return defaultValue;
    }

    public static float? GetNullableFloat(JsonElement? obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d)) return (float)d;
        if (el.ValueKind == JsonValueKind.String &&
            float.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
        {
            return parsed;
        }
        return null;
    }

    public static float GetFloat(JsonElement? obj, string name, float defaultValue = 0f) =>
        GetNullableFloat(obj, name) ?? defaultValue;

    public static List<string>? GetStringList(JsonElement? obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el) || el.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
        }
        return list;
    }

    public static Dictionary<string, float>? GetFloatDictionary(JsonElement? obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el) || el.ValueKind != JsonValueKind.Object) return null;
        var dict = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out double d))
            {
                dict[prop.Name] = (float)d;
            }
            else if (prop.Value.ValueKind == JsonValueKind.String &&
                     float.TryParse(prop.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
            {
                dict[prop.Name] = parsed;
            }
        }
        return dict;
    }

    public static Dictionary<string, string>? GetStringDictionary(JsonElement? obj, string name)
    {
        if (!TryGetProperty(obj, name, out var el) || el.ValueKind != JsonValueKind.Object) return null;
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                dict[prop.Name] = prop.Value.GetString() ?? string.Empty;
            }
        }
        return dict;
    }
}
