// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.Linq;

namespace LibreHaptics.Creator.App.Settings
{
    /// <summary>
    /// Reads the 3D model license notice (CC-BY-4.0, credit.txt).
    /// Distributed alongside the application (models/credit.txt, CopyToOutputDirectory).
    /// </summary>
    public static class ModelCreditsService
    {
        public const string CreditsRelativePath = "models/credit.txt";

        /// <summary>Built-in fallback - same content as credit.txt in the repository.</summary>
        public const string FallbackText =
            "\"HUMAN_BODY\" (https://skfb.ly/oonHG) by vistaalienprime is licensed under " +
            "Creative Commons Attribution (http://creativecommons.org/licenses/by/4.0/).";

        /// <summary>Searches for credit.txt: app directory -> CWD -> CWD/PROJEKT -> Assets (dev).</summary>
        public static string? FindCreditsPath()
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, CreditsRelativePath),
                Path.Combine(AppContext.BaseDirectory, "credit.txt"),
                Path.Combine(Directory.GetCurrentDirectory(), CreditsRelativePath),
                Path.Combine(Directory.GetCurrentDirectory(), "credit.txt"),
                Path.Combine(Directory.GetCurrentDirectory(), "PROJEKT", "credit.txt"),
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "src", "LibreHaptics.Creator.App", "Assets", "models", "credit.txt"),
            };
            return candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
        }

        /// <summary>Full license notice text (file or fallback). Never empty.</summary>
        public static string GetCreditsText()
        {
            try
            {
                string? path = FindCreditsPath();
                if (path != null)
                {
                    string text = File.ReadAllText(path).Trim();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
            catch
            {
                // Fallback below.
            }
            return FallbackText;
        }
    }
}
