// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using LibreHaptics.Core.LHFX.Models;

namespace LibreHaptics.Core.LHFX.Serialization
{
    /// <summary>
    /// Szybki i bezpieczny serializer/deserializer plików .lhfx w oparciu o System.Text.Json.
    /// </summary>
    public static class LhfxSerializer
    {
        private static readonly JsonSerializerOptions DefaultOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly HashSet<string> SupportedVersions = new(StringComparer.OrdinalIgnoreCase)
        {
            "1.0-RC1",
            "1.0",
            "1.1"
        };

        /// <summary>
        /// Serializuje obiekt LhfxAsset do zformatowanego ciągu JSON zgodnego z LHFX v1.1.
        /// </summary>
        public static string Serialize(LhfxAsset asset, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(asset);

            var options = indented ? DefaultOptions : new JsonSerializerOptions(DefaultOptions) { WriteIndented = false };
            return JsonSerializer.Serialize(asset, options);
        }

        /// <summary>
        /// Deserializuje plik tekstowy JSON do modelu LhfxAsset.
        /// </summary>
        public static LhfxAsset Deserialize(string json)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(json);

            var asset = JsonSerializer.Deserialize<LhfxAsset>(json, DefaultOptions)
                ?? throw new JsonException("Nie udało się zdeserializować obiektu LhfxAsset z podanego JSON.");

            return asset;
        }

        /// <summary>
        /// Wczytuje i parsuje plik .lhfx z dysku.
        /// </summary>
        public static LhfxAsset DeserializeFromFile(string filePath)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"Plik efektu LHFX nie istnieje: {filePath}", filePath);

            string json = File.ReadAllText(filePath);
            return Deserialize(json);
        }

        /// <summary>
        /// Zapisuje zasób LhfxAsset do pliku .lhfx.
        /// </summary>
        public static void SerializeToFile(LhfxAsset asset, string filePath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(asset);
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = Serialize(asset, indented);
            File.WriteAllText(filePath, json);
        }

        /// <summary>
        /// Rygorystyczna walidacja poprawności danych schematu LHFX (v1.0-RC1 / v1.0 / v1.1).
        /// Zwraca listę znalezionych błędów lub pustą listę, gdy plik jest w 100% poprawny.
        /// </summary>
        public static List<string> Validate(LhfxAsset asset)
        {
            ArgumentNullException.ThrowIfNull(asset);
            var errors = new List<string>();

            if (string.IsNullOrWhiteSpace(asset.LhfxVersion))
                errors.Add("Brak wymaganej wersji standardu (lhfx_version).");
            else if (!SupportedVersions.Contains(asset.LhfxVersion.Trim()))
                errors.Add($"Nieobsługiwana wersja standardu lhfx_version: '{asset.LhfxVersion}' (dozwolone: 1.0-RC1, 1.0, 1.1).");

            if (asset.Metadata == null)
            {
                errors.Add("Brak sekcji metadata.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(asset.Metadata.Id))
                    errors.Add("Metadata: Wymagane unikalne pole 'id'.");

                if (asset.Metadata.Priority < 0 || asset.Metadata.Priority > 10)
                    errors.Add("Metadata: Priorytet musi zawierać się w przedziale 0..10.");

                if (string.IsNullOrWhiteSpace(asset.Metadata.TargetBus))
                    errors.Add("Metadata: Wymagane pole 'target_bus'.");
            }

            if (asset.Spatial == null)
            {
                errors.Add("Brak sekcji spatial.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(asset.Spatial.Mode))
                    errors.Add("Spatial: Wymagane pole 'mode'.");

                if (asset.Spatial.SpreadRadius < 0.01f || asset.Spatial.SpreadRadius > 2.50f)
                    errors.Add("Spatial: 'spread_radius' poza dopuszczalnym zakresem fizycznym [0.01 .. 2.50 m].");

                if (asset.Spatial.Keyframes != null)
                {
                    for (int k = 1; k < asset.Spatial.Keyframes.Count; k++)
                    {
                        if (asset.Spatial.Keyframes[k].TimeMs < asset.Spatial.Keyframes[k - 1].TimeMs)
                        {
                            errors.Add($"Spatial: Keyframes nie są posortowane monotonicznie (pozycja {k}).");
                            break;
                        }
                    }
                }

                if (asset.Spatial.Mode == "tcs_path"
                    && (asset.Spatial.Keyframes == null || asset.Spatial.Keyframes.Count < 2))
                {
                    errors.Add("Spatial: tryb 'tcs_path' wymaga co najmniej 2 klatek kluczowych (keyframes).");
                }
            }

            if (asset.Layers == null || asset.Layers.Count == 0)
            {
                errors.Add("Zasób LHFX musi posiadać co najmniej jedną zdefiniowaną warstwę (layers).");
            }
            else
            {
                for (int i = 0; i < asset.Layers.Count; i++)
                {
                    var layer = asset.Layers[i];
                    if (string.IsNullOrWhiteSpace(layer.Id))
                        errors.Add($"Warstwa [{i}]: Brak identyfikatora warstwy.");

                    if (string.IsNullOrWhiteSpace(layer.Modality))
                        errors.Add($"Warstwa [{i}]: Brak zdefiniowanej modalności (vibro, ems, thermal, pressure).");

                    if (layer.Envelope == null)
                    {
                        errors.Add($"Warstwa [{i}]: Brak sekcji envelope.");
                    }
                    else
                    {
                        if (layer.Envelope.AttackMs < 0f || layer.Envelope.DecayMs < 0f || layer.Envelope.ReleaseMs < 0f)
                            errors.Add($"Warstwa [{i}]: Czasy obwiedni ADSR nie mogą być ujemne.");
                        if (layer.Envelope.SustainLevel < 0f || layer.Envelope.SustainLevel > 1f)
                            errors.Add($"Warstwa [{i}]: SustainLevel musi być w zakresie 0..1.");
                    }

                    if (layer.Parameters == null)
                        errors.Add($"Warstwa [{i}]: Brak sekcji parameters.");

                    if (layer.TimeOffsetMs < 0f)
                        errors.Add($"Warstwa [{i}]: TimeOffsetMs nie może być ujemny.");
                }
            }

            return errors;
        }
    }
}
