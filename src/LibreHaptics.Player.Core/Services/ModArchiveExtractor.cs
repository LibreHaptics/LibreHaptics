// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.IO.Compression;
using System.Security.Cryptography;

namespace LibreHaptics.Player.Core.Services;

public sealed record ValidatedArchiveEntry(
    string EntryFullName,
    string NormalizedRelativePath,
    string EffectiveRelativePath,
    bool IsDirectory,
    long DeclaredLength);

/// <summary>
/// Safe ZIP mod extraction utilities with Zip-Slip path traversal protection,
/// ZIP-bomb limits, symlink/reparse-point escape guards, atomic writes, and SHA-256 verification.
/// </summary>
public static class ModArchiveExtractor
{
    public const int DefaultMaxEntries = 4096;
    public const long DefaultMaxTotalUncompressedBytes = 1024L * 1024L * 1024L;

    private static readonly string ValidationRoot =
        OperatingSystem.IsWindows() ? @"C:\lh_saf_root\" : "/lh_saf_root/";

    /// <summary>
    /// Validates and normalizes a relative ZIP entry path, rejecting rooted paths, drive prefixes, and '..'.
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
    /// Resolves the canonical filesystem path for an existing directory, falling back to full path.
    /// </summary>
    public static string ResolveCanonicalDirectoryPath(string directoryPath)
    {
        string full = Path.GetFullPath(directoryPath);
        try
        {
            if (Directory.Exists(full))
            {
                var info = new DirectoryInfo(full);
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved != null)
                    return Path.GetFullPath(resolved.FullName);
            }
        }
        catch
        {
        }
        return full;
    }

    /// <summary>
    /// Verifies that <paramref name="targetPath"/> stays inside <paramref name="rootDirectory"/> and
    /// does not traverse any symbolic link or reparse point below <paramref name="rootDirectory"/>.
    /// </summary>
    public static void EnsureNoSymlinkEscape(string targetPath, string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        string rootFull = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string canonicalRoot = ResolveCanonicalDirectoryPath(rootFull).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootPrefix = rootFull + Path.DirectorySeparatorChar;
        string canonicalRootPrefix = canonicalRoot + Path.DirectorySeparatorChar;
        string targetFull = Path.GetFullPath(targetPath);

        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(targetFull, rootFull, cmp) && !targetFull.StartsWith(rootPrefix, cmp))
        {
            throw new InvalidDataException($"Target path '{targetPath}' escapes root '{rootDirectory}'.");
        }

        if (string.Equals(targetFull, rootFull, cmp))
            return;

        string relative = Path.GetRelativePath(rootFull, targetFull);
        string[] segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        string probe = rootFull;
        foreach (string seg in segments)
        {
            if (seg == ".") continue;
            if (seg == "..")
                throw new InvalidDataException($"Path traversal segment rejected in '{targetPath}'.");

            probe = Path.Combine(probe, seg);

            var fileInfo = new FileInfo(probe);
            if (fileInfo.LinkTarget != null)
            {
                string resolvedLink = ResolveLinkFullPath(probe, fileInfo);
                throw new InvalidDataException(
                    $"Symbolic link escape blocked at '{probe}' -> '{resolvedLink}'.");
            }

            var dirInfo = new DirectoryInfo(probe);
            if (dirInfo.LinkTarget != null)
            {
                string resolvedLink = ResolveLinkFullPath(probe, dirInfo);
                throw new InvalidDataException(
                    $"Symbolic link directory blocked at '{probe}' -> '{resolvedLink}'.");
            }

            try
            {
                if (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"Reparse-point file blocked at '{probe}'.");
                if (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"Reparse-point directory blocked at '{probe}'.");
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch
            {
            }

            string probeCanonical = Path.GetFullPath(probe);
            if (!probeCanonical.StartsWith(rootPrefix, cmp) && !probeCanonical.StartsWith(canonicalRootPrefix, cmp))
                throw new InvalidDataException($"Resolved path '{probeCanonical}' escapes root '{canonicalRoot}'.");
        }
    }

    private static string ResolveLinkFullPath(string probe, FileSystemInfo info)
    {
        try
        {
            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            if (resolved != null)
                return Path.GetFullPath(resolved.FullName);
        }
        catch
        {
        }
        return info.LinkTarget ?? probe;
    }

    /// <summary>
    /// Pre-validates an entire ZIP archive against Zip-Slip traversal, symlink entries,
    /// entry count bounds, and uncompressed size bounds before touching the destination directory.
    /// </summary>
    public static IReadOnlyList<ValidatedArchiveEntry> ValidateArchive(
        string zipPath,
        bool stripTopDirectory = false,
        int maxEntries = DefaultMaxEntries,
        long maxTotalUncompressedBytes = DefaultMaxTotalUncompressedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > maxEntries)
        {
            throw new InvalidDataException(
                $"ZIP archive exceeds maximum entry limit ({archive.Entries.Count} > {maxEntries}).");
        }

        var rawList = new List<(string RawName, string SafeRel, bool IsDir, long DeclaredLength)>(archive.Entries.Count);
        long declaredTotal = 0;

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName) || entry.FullName is "./" or ".\\")
                continue;

            int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000)
                throw new InvalidDataException($"Forbidden symbolic link entry in ZIP archive: '{entry.FullName}'.");

            string safeRel = NormalizeSafeRelativePath(entry.FullName);
            bool isDir = string.IsNullOrEmpty(entry.Name) ||
                         entry.FullName.EndsWith('/') ||
                         entry.FullName.EndsWith('\\');

            long entryLen = Math.Max(0L, entry.Length);
            declaredTotal += entryLen;
            if (declaredTotal > maxTotalUncompressedBytes)
            {
                throw new InvalidDataException(
                    $"ZIP archive exceeds maximum uncompressed size limit ({maxTotalUncompressedBytes} bytes).");
            }

            rawList.Add((entry.FullName, safeRel, isDir, entryLen));
        }

        string? commonTopPrefix = null;
        if (stripTopDirectory && rawList.Count > 0)
        {
            string? firstTop = null;
            bool allShareSameTop = true;
            bool hasNestedEntry = false;

            foreach (var item in rawList)
            {
                int slash = item.SafeRel.IndexOf('/');
                string topSeg = slash >= 0 ? item.SafeRel[..slash] : item.SafeRel;
                if (slash < 0 && !item.IsDir)
                {
                    allShareSameTop = false;
                    break;
                }

                if (slash >= 0)
                    hasNestedEntry = true;

                if (firstTop == null)
                    firstTop = topSeg;
                else if (!string.Equals(firstTop, topSeg, StringComparison.Ordinal))
                {
                    allShareSameTop = false;
                    break;
                }
            }

            if (allShareSameTop && hasNestedEntry && !string.IsNullOrEmpty(firstTop))
                commonTopPrefix = firstTop + "/";
        }

        var results = new List<ValidatedArchiveEntry>(rawList.Count);
        foreach (var item in rawList)
        {
            string effectiveRel = item.SafeRel;
            if (commonTopPrefix != null)
            {
                if (string.Equals(item.SafeRel + "/", commonTopPrefix, StringComparison.Ordinal))
                    continue;

                if (item.SafeRel.StartsWith(commonTopPrefix, StringComparison.Ordinal))
                    effectiveRel = item.SafeRel[commonTopPrefix.Length..];
            }

            if (string.IsNullOrWhiteSpace(effectiveRel))
                continue;

            results.Add(new ValidatedArchiveEntry(
                EntryFullName: item.RawName,
                NormalizedRelativePath: item.SafeRel,
                EffectiveRelativePath: effectiveRel,
                IsDirectory: item.IsDir,
                DeclaredLength: item.DeclaredLength));
        }

        return results;
    }

    /// <summary>
    /// Safely extracts all entries from <paramref name="zipPath"/> to <paramref name="destinationDir"/>
    /// after pre-validating against Zip-Slip traversal, ZIP bombs, and symlink escapes, using atomic file replacement.
    /// </summary>
    public static IReadOnlyList<string> ExtractSafeToDirectory(
        string zipPath,
        string destinationDir,
        bool stripTopDirectory = false,
        int maxEntries = DefaultMaxEntries,
        long maxTotalUncompressedBytes = DefaultMaxTotalUncompressedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDir);

        var validated = ValidateArchive(zipPath, stripTopDirectory, maxEntries, maxTotalUncompressedBytes);

        string destFull = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        Directory.CreateDirectory(destFull);
        string destPrefix = destFull + Path.DirectorySeparatorChar;

        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        using var archive = ZipFile.OpenRead(zipPath);
        var entryByRawName = new Dictionary<string, ZipArchiveEntry>(archive.Entries.Count, StringComparer.Ordinal);
        foreach (var rawEntry in archive.Entries)
        {
            entryByRawName.TryAdd(rawEntry.FullName, rawEntry);
        }

        // Pre-validate every target path against root bounds and symlink escapes before mutating files
        foreach (var v in validated)
        {
            string targetFull = Path.GetFullPath(Path.Combine(destFull, v.EffectiveRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetFull.StartsWith(destPrefix, cmp))
                throw new InvalidDataException($"Zip-Slip attack detected for entry: '{v.EntryFullName}'.");

            EnsureNoSymlinkEscape(targetFull, destFull);
        }

        var extractedPaths = new List<string>(validated.Count);
        long actualStreamedTotal = 0;
        byte[] buffer = new byte[81920];

        foreach (var v in validated)
        {
            string targetFull = Path.GetFullPath(Path.Combine(destFull, v.EffectiveRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            EnsureNoSymlinkEscape(targetFull, destFull);

            if (v.IsDirectory)
            {
                Directory.CreateDirectory(targetFull);
                continue;
            }

            if (!entryByRawName.TryGetValue(v.EntryFullName, out var entry))
                continue;

            string? parentDir = Path.GetDirectoryName(targetFull);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
                EnsureNoSymlinkEscape(parentDir, destFull);
            }

            string tempPath = targetFull + ".lh_tmp_" + Guid.NewGuid().ToString("N");
            try
            {
                using (var src = entry.Open())
                using (var dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        actualStreamedTotal += read;
                        if (actualStreamedTotal > maxTotalUncompressedBytes)
                        {
                            throw new InvalidDataException(
                                $"ZIP archive exceeded uncompressed extraction limit ({maxTotalUncompressedBytes} bytes).");
                        }

                        dst.Write(buffer, 0, read);
                    }
                }

                MoveAtomicallyWithLockMessage(tempPath, targetFull);
                extractedPaths.Add(targetFull);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
        }

        return extractedPaths;
    }

    internal static void MoveAtomicallyWithLockMessage(string tempSourcePath, string destinationPath)
    {
        try
        {
            File.Move(tempSourcePath, destinationPath, overwrite: true);
        }
        catch (IOException ex) when (IsFileInUseException(ex))
        {
            throw new IOException(
                $"Cannot update '{Path.GetFileName(destinationPath)}' because the file is locked by a running game or process. Close the game and try again.",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(
                $"Access denied while updating '{Path.GetFileName(destinationPath)}'. Close any running game using this file or run with appropriate permissions.",
                ex);
        }
    }

    internal static bool IsFileInUseException(IOException ex)
    {
        int hr = ex.HResult;
        // ERROR_SHARING_VIOLATION (0x80070020), ERROR_LOCK_VIOLATION (0x80070021)
        return hr == unchecked((int)0x80070020) ||
               hr == unchecked((int)0x80070021) ||
               (ex.Message?.Contains("being used by another process", StringComparison.OrdinalIgnoreCase) ?? false);
    }

    /// <summary>
    /// Safely iterates over validated file entries in a ZIP stream (for SAF DocumentsContract writes).
    /// </summary>
    public static IEnumerable<(string SafeRelativePath, ZipArchiveEntry Entry)> EnumerateSafeEntries(Stream zipStream)
    {
        ArgumentNullException.ThrowIfNull(zipStream);

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);

        if (archive.Entries.Count > DefaultMaxEntries)
            throw new InvalidDataException($"ZIP archive exceeds maximum entry limit ({archive.Entries.Count} > {DefaultMaxEntries}).");

        var fileEntries = new List<(string SafeRelativePath, ZipArchiveEntry Entry)>(archive.Entries.Count);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName) || entry.FullName is "./" or ".\\")
                continue;

            int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000)
                throw new InvalidDataException($"Forbidden symbolic link entry in ZIP archive: '{entry.FullName}'.");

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
