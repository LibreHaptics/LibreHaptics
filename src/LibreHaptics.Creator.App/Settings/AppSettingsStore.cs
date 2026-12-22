// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace LibreHaptics.Creator.App.Settings
{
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
            try
            {
                string path = SettingsFilePath;
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                Dictionary<string, string> data = new(StringComparer.OrdinalIgnoreCase);

                // Preserve unrelated keys if the settings file already exists.
                if (File.Exists(path))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(path));
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            data[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        }
                    }
                    catch
                    {
                        // Corrupt file: overwrite from scratch.
                    }
                }

                data[LanguageKey] = "en";
                string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch
            {
                // Settings persistence failure must never crash the application.
            }
        }
    }
}
