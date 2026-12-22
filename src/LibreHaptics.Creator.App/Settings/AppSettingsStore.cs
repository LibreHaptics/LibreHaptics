// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Creator.App.Settings
{
    /// <summary>
    /// Persisted live preview connection settings stored in <c>settings.json</c>.
    /// </summary>
    public sealed record PreviewSettings(
        string TransportMode = "AutoShmThenUdp",
        string UdpEndpoint = "127.0.0.1:19800",
        string ActiveGameId = "creator_preview",
        IReadOnlyList<string>? RecentUdpEndpoints = null);

    /// <summary>
    /// Persistent application settings store (settings.json).
    /// Cross-platform path via SpecialFolder.ApplicationData (Windows %AppData%, Linux/macOS ~/.config).
    /// </summary>
    public static class AppSettingsStore
    {
        private const string CompanyDir = "LibreHaptics";
        private const string AppDir = "LibreHapticsCreator";
        private const string FileName = "settings.json";
        private const string LanguageKey = "language";
        private const string TransportModeKey = "preview_transport_mode";
        private const string UdpEndpointKey = "preview_udp_endpoint";
        private const string ActiveGameIdKey = "preview_active_game_id";
        private const string RecentUdpEndpointsKey = "preview_recent_udp_endpoints";
        private const int MaxRecentEndpoints = 8;

        public static string SettingsFilePath
        {
            get
            {
                string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrWhiteSpace(baseDir))
                {
                    baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                }

                string candidate = Path.Combine(baseDir, CompanyDir, AppDir, FileName);
                try
                {
                    string? dir = Path.GetDirectoryName(candidate);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    return candidate;
                }
                catch
                {
                    // Fallback for read-only ~/.config environments (e.g., sandboxed tests).
                    string tempDir = Path.Combine(Path.GetTempPath(), CompanyDir, AppDir);
                    try { Directory.CreateDirectory(tempDir); } catch { }
                    return Path.Combine(tempDir, FileName);
                }
            }
        }

        public static string LoadLanguage(string fallback = "en") => "en";

        public static void SaveLanguage(string language)
        {
            UpdateSettingsObject(root =>
            {
                root[LanguageKey] = "en";
            }, customFilePath: null);
        }

        public static PreviewSettings LoadPreviewSettings(string? customFilePath = null)
        {
            string defaultEndpoint = $"{LH_IpcConstants.DefaultUdpHost}:{LH_IpcConstants.DefaultUdpPort}";
            try
            {
                string path = string.IsNullOrWhiteSpace(customFilePath) ? SettingsFilePath : customFilePath;
                if (!File.Exists(path))
                {
                    return new PreviewSettings(UdpEndpoint: defaultEndpoint, RecentUdpEndpoints: new[] { defaultEndpoint });
                }

                var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                if (root == null)
                {
                    return new PreviewSettings(UdpEndpoint: defaultEndpoint, RecentUdpEndpoints: new[] { defaultEndpoint });
                }

                string mode = root[TransportModeKey]?.GetValue<string>() ?? "AutoShmThenUdp";
                string endpoint = root[UdpEndpointKey]?.GetValue<string>() ?? defaultEndpoint;
                string gameId = root[ActiveGameIdKey]?.GetValue<string>() ?? "creator_preview";

                var recents = new List<string>();
                if (root[RecentUdpEndpointsKey] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        string? s = item?.GetValue<string>()?.Trim();
                        if (!string.IsNullOrWhiteSpace(s) && !recents.Contains(s, StringComparer.OrdinalIgnoreCase))
                        {
                            recents.Add(s);
                        }
                    }
                }
                if (recents.Count == 0)
                {
                    recents.Add(defaultEndpoint);
                }

                return new PreviewSettings(
                    string.IsNullOrWhiteSpace(mode) ? "AutoShmThenUdp" : mode.Trim(),
                    string.IsNullOrWhiteSpace(endpoint) ? defaultEndpoint : endpoint.Trim(),
                    string.IsNullOrWhiteSpace(gameId) ? "creator_preview" : gameId.Trim(),
                    recents);
            }
            catch
            {
                return new PreviewSettings(UdpEndpoint: defaultEndpoint, RecentUdpEndpoints: new[] { defaultEndpoint });
            }
        }

        public static void SavePreviewSettings(PreviewSettings settings, string? customFilePath = null)
        {
            if (settings == null) return;
            UpdateSettingsObject(root =>
            {
                root[LanguageKey] = "en";
                root[TransportModeKey] = string.IsNullOrWhiteSpace(settings.TransportMode) ? "AutoShmThenUdp" : settings.TransportMode.Trim();
                root[UdpEndpointKey] = string.IsNullOrWhiteSpace(settings.UdpEndpoint)
                    ? $"{LH_IpcConstants.DefaultUdpHost}:{LH_IpcConstants.DefaultUdpPort}"
                    : settings.UdpEndpoint.Trim();
                root[ActiveGameIdKey] = string.IsNullOrWhiteSpace(settings.ActiveGameId) ? "creator_preview" : settings.ActiveGameId.Trim();

                var merged = new List<string>();
                string currentEndpoint = root[UdpEndpointKey]!.GetValue<string>();
                merged.Add(currentEndpoint);

                if (settings.RecentUdpEndpoints != null)
                {
                    foreach (var ep in settings.RecentUdpEndpoints)
                    {
                        string trimmed = ep?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(trimmed) && !merged.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                        {
                            merged.Add(trimmed);
                            if (merged.Count >= MaxRecentEndpoints) break;
                        }
                    }
                }

                var jsonArr = new JsonArray();
                foreach (var ep in merged)
                {
                    jsonArr.Add(ep);
                }
                root[RecentUdpEndpointsKey] = jsonArr;
            }, customFilePath);
        }

        private static void UpdateSettingsObject(Action<JsonObject> mutate, string? customFilePath)
        {
            try
            {
                string path = string.IsNullOrWhiteSpace(customFilePath) ? SettingsFilePath : customFilePath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                JsonObject root = new();
                if (File.Exists(path))
                {
                    try
                    {
                        if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing)
                        {
                            root = existing;
                        }
                    }
                    catch
                    {
                        // Corrupt file: overwrite from scratch.
                        root = new JsonObject();
                    }
                }

                mutate(root);
                string json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch
            {
                // Settings persistence failure must never crash the application.
            }
        }
    }
}
