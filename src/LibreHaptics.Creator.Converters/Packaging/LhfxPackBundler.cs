// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LibreHaptics.Creator.Converters.Packaging
{
    /// <summary>
    /// Generator spakowanych paczek dystrybucyjnych .lhfxpack.
    /// Tworzy archiwum ZIP o normatywnej strukturze (spec 07):
    /// manifest.json, icon.png (256x256), README.md, effects/, overrides/, plugins/win-x64|linux-x64.
    /// Paczka zawiera plik .sha256 (towarzyszące) ORAZ pole checksum_sha256 w manifest.json.
    /// </summary>
    public static class LhfxPackBundler
    {
        /// <summary>
        /// Zestawia paczkę <c>.lhfxpack</c> z katalogu źródłowego. Metoda NIE mutuje katalogu źródłowego.
        /// Kontrakt sum kontrolnych (wariant A):
        /// <list type="bullet">
        /// <item><c>manifest.json:checksum_sha256</c> — SHA-256 deterministycznego payloadu
        /// (posortowane <c>effects/*.lhfx</c>), stabilne między buildami;</item>
        /// <item>plik towarzyszący <c>.sha256</c> — SHA-256 finalnego archiwum ZIP
        /// (weryfikacja integralności dystrybucji).</item>
        /// </list>
        /// Archiwum jest deterministyczne: wpisy sortowane, stałe znaczniki czasu,
        /// dzięki czemu powtarzalny build daje identyczny hash.
        /// Struktura paczki (spec 07 §2.1):
        /// - manifest.json (root)
        /// - icon.png (256x256) — jeśli obecny w źródlach
        /// - README.md — jeśli obecny w źródłach
        /// - effects/*.lhfx — efekty (.lhfx z dowolnych katalogów źródłowych, mapowane do effects/)
        /// - overrides/ — zachowywane bez zmian (np. &lt;game-id&gt;/name_mappings.json)
        /// - plugins/win-x64|linux-x64 — zachowywane bez zmian
        /// </summary>
        public static string CreatePack(string sourceDirectory, string outputPackPath, LhfxManifest manifest)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
            ArgumentException.ThrowIfNullOrWhiteSpace(outputPackPath);
            ArgumentNullException.ThrowIfNull(manifest);

            if (!Directory.Exists(sourceDirectory))
                throw new DirectoryNotFoundException($"Katalog źródłowy nie istnieje: {sourceDirectory}");

            string? outDir = Path.GetDirectoryName(outputPackPath);
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            // Zliczamy pliki efektów .lhfx w katalogu źródłowym
            var effectFiles = Directory.GetFiles(sourceDirectory, "*.lhfx", SearchOption.AllDirectories);
            manifest.EffectCount = effectFiles.Length;

            // Suma payloadu: deterministyczny hash posortowanych efektów (stabilny między buildami).
            manifest.ChecksumSha256 = ComputeEffectsPayloadSha256(sourceDirectory);
            CreateZipFromDirectory(sourceDirectory, outputPackPath, manifest);

            string archiveHash = ComputeFileSha256(outputPackPath);

            File.WriteAllText(outputPackPath + ".sha256", archiveHash);
            return archiveHash;
        }

        /// <summary>
        /// Oblicza SHA-256 payloadu efektów: posortowane leksykograficznie pliki
        /// <c>effects/*.lhfx</c> (po mapowaniu z 1:1 z <see cref="CreateZipFromDirectory"/>)
        /// łączone jako <c>nazwa + 0x00 + zawartość + 0x00</c>.
        /// </summary>
        public static string ComputeEffectsPayloadSha256(string sourceDirectory)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);

            var effectEntries = EnumeratePackEntries(sourceDirectory)
                .Where(e => e.ArchiveName.StartsWith("effects/", StringComparison.OrdinalIgnoreCase)
                    && e.ArchiveName.EndsWith(".lhfx", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.ArchiveName, StringComparer.Ordinal)
                .ToList();

            using var sha256 = SHA256.Create();
            foreach (var entry in effectEntries)
            {
                byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(entry.ArchiveName);
                sha256.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
                sha256.TransformBlock(new byte[] { 0 }, 0, 1, null, 0);
                byte[] content = File.ReadAllBytes(entry.SourcePath);
                if (content.Length > 0)
                {
                    sha256.TransformBlock(content, 0, content.Length, null, 0);
                }
                sha256.TransformBlock(new byte[] { 0 }, 0, 1, null, 0);
            }
            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            byte[] hash = sha256.Hash ?? Array.Empty<byte>();
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private sealed record PackEntry(string SourcePath, string ArchiveName);

        private static List<PackEntry> EnumeratePackEntries(string sourceDirectory)
        {
            string manifestSrcFull = Path.GetFullPath(Path.Combine(sourceDirectory, "manifest.json"));

            var entries = new List<PackEntry>();

            // Normatywne pliki root
            string iconSrc = Path.Combine(sourceDirectory, "icon.png");
            if (File.Exists(iconSrc))
            {
                entries.Add(new PackEntry(iconSrc, "icon.png"));
            }

            string readmeSrc = Path.Combine(sourceDirectory, "README.md");
            if (File.Exists(readmeSrc))
            {
                entries.Add(new PackEntry(readmeSrc, "README.md"));
            }

            foreach (string file in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
            {
                string full = Path.GetFullPath(file);
                if (string.Equals(full, manifestSrcFull, StringComparison.OrdinalIgnoreCase)) continue;

                string rel = Path.GetRelativePath(sourceDirectory, file);
                // Pliki .lhfx lądują w effects/ (relatywne), pozostałe zachowują ścieżkę
                string archiveName;
                string lowerRel = rel.ToLowerInvariant();
                if (lowerRel.EndsWith(".lhfx") && !lowerRel.StartsWith("effects/"))
                {
                    archiveName = Path.Combine("effects", Path.GetFileName(rel));
                    // Upewnij się, że folder effects istnieje w archiwum (ZIP tworzy wpisy automatycznie)
                }
                else
                {
                    archiveName = rel;
                }
                // Pomijamy artefakty buildowe
                if (archiveName.Contains("/bin/") || archiveName.Contains("\\bin\\") ||
                    archiveName.Contains("/obj/") || archiveName.Contains("\\obj\\"))
                    continue;

                entries.Add(new PackEntry(file, archiveName.Replace('\\', '/')));
            }

            return entries;
        }

        private static readonly DateTimeOffset DeterministicEntryTimestamp =
            new(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        private static void CreateZipFromDirectory(string sourceDirectory, string outputPackPath, LhfxManifest manifest)
        {
            if (File.Exists(outputPackPath)) File.Delete(outputPackPath);

            string manifestJson = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });

            using var archive = ZipFile.Open(outputPackPath, ZipArchiveMode.Create);
            var manifestEntry = archive.CreateEntry("manifest.json");
            manifestEntry.LastWriteTime = DeterministicEntryTimestamp;
            using (var ms = manifestEntry.Open())
            using (var writer = new StreamWriter(ms))
            {
                writer.Write(manifestJson);
            }

            string packSelfFull = Path.GetFullPath(outputPackPath);

            foreach (var entry in EnumeratePackEntries(sourceDirectory)
                .OrderBy(e => e.ArchiveName, StringComparer.Ordinal))
            {
                if (string.Equals(Path.GetFullPath(entry.SourcePath), packSelfFull, StringComparison.OrdinalIgnoreCase)) continue;

                // LastWriteTime MUSI być ustawione przed Open() (tryb Create blokuje mutację po otwarciu).
                var zipEntry = archive.CreateEntry(entry.ArchiveName, CompressionLevel.Optimal);
                zipEntry.LastWriteTime = DeterministicEntryTimestamp;
                using (var dest = zipEntry.Open())
                using (var src = File.OpenRead(entry.SourcePath))
                {
                    src.CopyTo(dest);
                }
            }

            // Zapisz strukturę: effects/, overrides/, plugins/ tworzone implicit przez wpisy plików
        }

        private static string ComputeFileSha256(string filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            byte[] hash = sha256.ComputeHash(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static bool VerifyPackChecksum(string packPath)
        {
            if (!File.Exists(packPath)) return false;

            string shaFile = packPath + ".sha256";
            if (File.Exists(shaFile))
            {
                string expectedHash = File.ReadAllText(shaFile).Trim().ToLowerInvariant();
                string actualHash = ComputeFileSha256(packPath);
                if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else
            {
                return false;
            }

            try
            {
                using var archive = ZipFile.OpenRead(packPath);
                var entry = archive.GetEntry("manifest.json");
                if (entry == null) return false;

                using var stream = entry.Open();
                using var reader = new StreamReader(stream);
                string manifestText = reader.ReadToEnd();
                using var doc = JsonDocument.Parse(manifestText);
                if (!doc.RootElement.TryGetProperty("checksum_sha256", out var checksumProp))
                    return false;

                string embedded = checksumProp.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(embedded) || embedded == new string('0', 64))
                    return false;

                // Manifest przechowuje hash payloadu (stabilny), sidecar — hash archiwum.
                // Oba muszą się zgadzać niezależnie.
                string recomputedPayloadHash = RecomputePayloadHashFromPack(archive);
                return string.Equals(embedded, recomputedPayloadHash, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string RecomputePayloadHashFromPack(ZipArchive archive)
        {
            var effectEntries = archive.Entries
                .Where(e => e.FullName.StartsWith("effects/", StringComparison.OrdinalIgnoreCase)
                    && e.FullName.EndsWith(".lhfx", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.Ordinal)
                .ToList();

            using var sha256 = SHA256.Create();
            foreach (var entry in effectEntries)
            {
                byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(entry.FullName);
                sha256.TransformBlock(nameBytes, 0, nameBytes.Length, null, 0);
                sha256.TransformBlock(new byte[] { 0 }, 0, 1, null, 0);
                using var s = entry.Open();
                byte[] content = ReadAllBytes(s);
                if (content.Length > 0)
                {
                    sha256.TransformBlock(content, 0, content.Length, null, 0);
                }
                sha256.TransformBlock(new byte[] { 0 }, 0, 1, null, 0);
            }
            sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            byte[] hash = sha256.Hash ?? Array.Empty<byte>();
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        /// <summary>
        /// Waliduje normatywną strukturę paczki .lhfxpack (spec 07 §2.1).
        /// Zwraca listę brakujących elementów (pusta = poprawna).
        /// </summary>
        public static List<string> ValidatePackStructure(string packPath)
        {
            var missing = new List<string>();
            if (!File.Exists(packPath)) { missing.Add("pack_not_found"); return missing; }

            try
            {
                using var archive = ZipFile.OpenRead(packPath);
                bool hasManifest = archive.GetEntry("manifest.json") != null;
                if (!hasManifest) missing.Add("manifest.json");

                bool hasEffects = false;
                foreach (var entry in archive.Entries)
                {
                    if (entry.FullName.StartsWith("effects/", StringComparison.OrdinalIgnoreCase) && entry.FullName.EndsWith(".lhfx", StringComparison.OrdinalIgnoreCase))
                    {
                        hasEffects = true;
                        break;
                    }
                }
                if (!hasEffects) missing.Add("effects/*.lhfx");
            }
            catch
            {
                missing.Add("archive_corrupt");
            }
            return missing;
        }
    }
}
