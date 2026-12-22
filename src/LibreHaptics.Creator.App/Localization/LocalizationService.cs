// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;

namespace LibreHaptics.Creator.App.Localization
{
    /// <summary>
    /// Centralized English-only UI string service backed by EmbeddedResource Strings.en.json.
    /// Accessed from AXAML via {x:Static loc:LocalizationService.Instance}.
    /// </summary>
    public sealed class LocalizationService : NotifyBase
    {
        public static LocalizationService Instance { get; } = new LocalizationService();

        private readonly Dictionary<string, string> _en = new(StringComparer.Ordinal);

        private LocalizationService()
        {
            LoadEmbedded("LibreHaptics.Creator.App.Localization.Strings.en.json", _en);
        }

        public AppLanguage CurrentLanguage => AppLanguage.En;

        public bool IsEnglish => true;

        /// <summary>
        /// Returns the localized English text for the key, or the key itself if missing.
        /// </summary>
        public string this[string key]
        {
            get
            {
                if (string.IsNullOrEmpty(key)) return string.Empty;
                if (_en.TryGetValue(key, out string? v) && !string.IsNullOrEmpty(v)) return v;
                return key;
            }
        }

        public string Get(string key) => this[key];

        public string GetPrimary(string key) => this[key];

        public bool HasKey(string key) => _en.ContainsKey(key);

        public IReadOnlyCollection<string> AllKeys => _en.Keys;

        private static void LoadEmbedded(string resourceName, Dictionary<string, string> target)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using var stream = asm.GetManifestResourceStream(resourceName);
                if (stream == null) return;
                using var reader = new System.IO.StreamReader(stream);
                string json = reader.ReadToEnd();
                using var doc = JsonDocument.Parse(json);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        target[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }
            }
            catch
            {
                // Missing resource leaves the dictionary empty; indexer falls back to returning the key.
            }
        }
    }
}
