using System.IO.Compression;
using System.Security.Cryptography;

namespace LibreHaptics.Player.Quest.Services;

/// <summary>
/// Bezpieczne narzędzia rozpakowywania archiwów modów (.zip) z pełną ochroną przed atakiem Zip-Slip
/// oraz weryfikacją integralności plików za pomocą SHA-256.
/// </summary>
public static class ModArchiveExtractor
{
    private static readonly string ValidationRoot =
        OperatingSystem.IsWindows() ? @"C:\lh_saf_root\" : "/lh_saf_root/";

    /// <summary>
    /// Weryfikuje i normalizuje ścieżkę względną wpisu w archiwum ZIP.
    /// Odrzuca ścieżki bezwzględne, prefiksy napędów oraz segmenty <c>..</c> (Zip-Slip).
    /// </summary>
    public static string NormalizeSafeRelativePath(string rawEntryFullName)
    {
        if (string.IsNullOrWhiteSpace(rawEntryFullName))
            throw new InvalidDataException("Empty path entry in ZIP archive.");

        string normalized = rawEntryFullName.Replace('\\', '/').Trim();

        if (normalized.StartsWith('/') || normalized.Contains(':') || Path.IsPathRooted(normalized))
            throw new InvalidDataException($"Forbidden absolute path in ZIP archive: '{rawEntryFullName}'.");

        var rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
            throw new InvalidDataException($"Invalid path entry in ZIP archive: '{rawEntryFullName}'.");

        var cleanSegments = new List<string>(rawSegments.Length);
        foreach (string seg in rawSegments)
        {
            if (seg == "..")
                throw new InvalidDataException($"Zip-Slip directory traversal detected: '{rawEntryFullName}'.");

            if (seg == ".")
                continue;

            cleanSegments.Add(seg);
        }

        if (cleanSegments.Count == 0)
            throw new InvalidDataException($"Invalid directory entry in ZIP archive: '{rawEntryFullName}'.");

        string relative = string.Join('/', cleanSegments);
        string resolved = Path.GetFullPath(Path.Combine(ValidationRoot, relative));
        if (!resolved.StartsWith(ValidationRoot, StringComparison.Ordinal))
            throw new InvalidDataException($"ZIP path escapes destination root: '{rawEntryFullName}'.");

        return relative;
    }

    /// <summary>
    /// Bezpiecznie rozpakowuje wszystkie pliki z archiwum <paramref name="zipPath"/> do <paramref name="destinationDir"/>.
    /// Przed zapisaniem jakiegokolwiek pliku sprawdza wszystkie wpisy pod kątem Zip-Slip.
    /// </summary>
    public static IReadOnlyList<string> ExtractSafeToDirectory(string zipPath, string destinationDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDir);

        string destFull = Path.GetFullPath(destinationDir);
        string destPrefix = destFull.EndsWith(Path.DirectorySeparatorChar)
            ? destFull
            : destFull + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);

        // Przebieg 1: walidacja wszystkich wpisów przed zapisem na dysk
        var validated = new List<(string SafeRelPath, ZipArchiveEntry Entry)>(archive.Entries.Count);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName) || entry.FullName is "./" or ".\\")
                continue;

            string safeRel = NormalizeSafeRelativePath(entry.FullName);
            string targetFull = Path.GetFullPath(Path.Combine(destFull, safeRel.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetFull.StartsWith(destPrefix, StringComparison.Ordinal))
                throw new InvalidDataException($"Zip-Slip attack detected for entry: '{entry.FullName}'.");

            validated.Add((safeRel, entry));
        }

        Directory.CreateDirectory(destFull);
        var extractedPaths = new List<string>(validated.Count);

        foreach (var (safeRel, entry) in validated)
        {
            string targetFull = Path.GetFullPath(Path.Combine(destFull, safeRel.Replace('/', Path.DirectorySeparatorChar)));

            // Wpis będący katalogiem (puste Name)
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(targetFull);
                continue;
            }

            string? parentDir = Path.GetDirectoryName(targetFull);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            using var src = entry.Open();
            using var dst = File.Create(targetFull);
            src.CopyTo(dst);
            extractedPaths.Add(targetFull);
        }

        return extractedPaths;
    }

    /// <summary>
    /// Bezpiecznie iteruje po wpisach plikowych strumienia ZIP (do zapisu np. przez SAF DocumentsContract).
    /// Weryfikuje wszystkie wpisy pod kątem Zip-Slip przed zwróceniem pierwszego pliku.
    /// </summary>
    public static IEnumerable<(string SafeRelativePath, ZipArchiveEntry Entry)> EnumerateSafeEntries(Stream zipStream)
    {
        ArgumentNullException.ThrowIfNull(zipStream);

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

        var fileEntries = new List<(string SafeRelativePath, ZipArchiveEntry Entry)>(archive.Entries.Count);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName) || entry.FullName is "./" or ".\\")
                continue;

            string safeRel = NormalizeSafeRelativePath(entry.FullName);
            if (!string.IsNullOrEmpty(entry.Name))
            {
                fileEntries.Add((safeRel, entry));
            }
        }

        foreach (var item in fileEntries)
        {
            yield return item;
        }
    }

    public static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            useAsync: true);

        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static async Task<bool> VerifySha256Async(string filePath, string? expectedHex, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expectedHex))
            return true;

        string actualHex = await ComputeSha256HexAsync(filePath, ct).ConfigureAwait(false);
        return string.Equals(actualHex, expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
