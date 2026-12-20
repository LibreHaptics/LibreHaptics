// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Core.Services.Desktop;

public sealed record ProtonOverrideInspectResult(
    ProtonOverrideStatus Status,
    IReadOnlyList<string> RequiredOverrides,
    IReadOnlyList<string> PresentOverrides,
    IReadOnlyList<string> MissingOverrides,
    string LaunchOptionFallback,
    string? DetailMessage = null);

public sealed record ProtonOverrideApplyResult(
    bool Success,
    ProtonOverrideStatus Status,
    IReadOnlyList<string> NewlyAdded,
    IReadOnlyList<string> AlreadyPresent,
    string LaunchOptionFallback,
    string? Message = null);

public sealed record ProtonOverrideRemoveResult(
    bool Success,
    ProtonOverrideStatus Status,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Preserved,
    string? WarningMessage = null);

/// <summary>
/// Safe inspector and atomic editor for Wine/Proton <c>user.reg</c> DLL overrides
/// under <c>[Software\\Wine\\DllOverrides]</c>.
/// Preserves existing user overrides, comments, unrelated sections, encoding (UTF-8 without BOM),
/// and line endings, creates a one-time <c>user.reg.lh_bak</c> backup, rejects symlink escapes,
/// and refuses writes while the target game or its wineserver is running.
/// </summary>
public static class ProtonPrefixRegistryService
{
    public const string DllOverridesSectionKey = @"Software\\Wine\\DllOverrides";
    public const string NativeBuiltinValue = "native,builtin";
    public const string BackupFileName = "user.reg.lh_bak";
    public const string UserRegFileName = "user.reg";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static bool TryNormalizeDllName(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        foreach (char c in trimmed)
        {
            if (c < 0x20 || c == 0x7F || c is '/' or '\\' or '"' or '\'')
                return false;
        }

        if (trimmed.Contains("..", StringComparison.Ordinal))
            return false;

        string lower = trimmed.ToLowerInvariant();
        if (lower.EndsWith(".dll", StringComparison.Ordinal))
            lower = lower[..^4];

        if (string.IsNullOrEmpty(lower) || lower.Length > 64)
            return false;

        if (lower.StartsWith('.') || lower.EndsWith('.'))
            return false;

        if (lower.Contains("..", StringComparison.Ordinal))
            return false;

        foreach (char c in lower)
        {
            bool ok = (c >= 'a' && c <= 'z') ||
                      (c >= '0' && c <= '9') ||
                      c is '.' or '_' or '-';
            if (!ok)
                return false;
        }

        normalized = lower;
        return true;
    }

    public static IReadOnlyList<string> NormalizeDllNames(IEnumerable<string>? rawNames)
    {
        ValidateDllNames(rawNames, out var normalized, out _);
        return normalized;
    }

    public static void ValidateDllNames(
        IEnumerable<string>? rawNames,
        out IReadOnlyList<string> normalized,
        out IReadOnlyList<string> invalid)
    {
        var validList = new List<string>();
        var invalidList = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (rawNames != null)
        {
            foreach (string raw in rawNames)
            {
                if (TryNormalizeDllName(raw, out string norm))
                {
                    if (seen.Add(norm))
                        validList.Add(norm);
                }
                else
                {
                    invalidList.Add(raw ?? string.Empty);
                }
            }
        }

        normalized = validList;
        invalid = invalidList;
    }

    public static string BuildLaunchOptionFallback(IEnumerable<string>? rawDllNames)
    {
        var normalized = NormalizeDllNames(rawDllNames);
        if (normalized.Count == 0)
            return string.Empty;

        string overrides = string.Join(";", normalized.Select(name => $"{name}=n,b"));
        return $"WINEDLLOVERRIDES=\"{overrides}\" %command%";
    }

    public static ProtonOverrideInspectResult InspectOverrides(
        string? protonPrefixPath,
        IEnumerable<string>? requiredDllNames,
        Func<bool>? isGameRunning = null)
    {
        var required = NormalizeDllNames(requiredDllNames);
        if (required.Count == 0)
        {
            return new ProtonOverrideInspectResult(
                ProtonOverrideStatus.NotRequired,
                Array.Empty<string>(),
                Array.Empty<string>(),
                Array.Empty<string>(),
                string.Empty);
        }

        string fallback = BuildLaunchOptionFallback(required);
        if (!TryResolveSafeUserRegPath(protonPrefixPath, out string prefixFull, out string userRegPath, out string? pathError, out bool prefixMissing))
        {
            if (prefixMissing)
            {
                return new ProtonOverrideInspectResult(
                    ProtonOverrideStatus.PrefixMissing,
                    required,
                    Array.Empty<string>(),
                    required,
                    fallback,
                    $"Proton prefix not initialized yet. Launch the game once or add Steam Launch Options: {fallback}");
            }

            return new ProtonOverrideInspectResult(
                ProtonOverrideStatus.NeedsApply,
                required,
                Array.Empty<string>(),
                required,
                fallback,
                pathError);
        }

        string content;
        try
        {
            content = File.ReadAllText(userRegPath, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return new ProtonOverrideInspectResult(
                ProtonOverrideStatus.NeedsApply,
                required,
                Array.Empty<string>(),
                required,
                fallback,
                $"Could not read Proton user.reg in '{prefixFull}': {ex.Message}");
        }

        var doc = ParseUserReg(content);
        var presentKeys = CollectPresentNormalizedOverrideKeys(doc);
        var present = new List<string>();
        var missing = new List<string>();

        foreach (string dll in required)
        {
            if (presentKeys.Contains(dll))
                present.Add(dll);
            else
                missing.Add(dll);
        }

        if (missing.Count == 0)
        {
            return new ProtonOverrideInspectResult(
                ProtonOverrideStatus.Configured,
                required,
                present,
                missing,
                fallback);
        }

        if (SafeInvokeIsGameRunning(isGameRunning))
        {
            return new ProtonOverrideInspectResult(
                ProtonOverrideStatus.GameRunning,
                required,
                present,
                missing,
                fallback,
                "Close the running game before updating Proton user.reg (wineserver overwrites user.reg on exit).");
        }

        return new ProtonOverrideInspectResult(
            ProtonOverrideStatus.NeedsApply,
            required,
            present,
            missing,
            fallback,
            $"Missing Proton DLL override(s): {string.Join(", ", missing)}.");
    }

    public static ProtonOverrideApplyResult ApplyOverrides(
        string? protonPrefixPath,
        IEnumerable<string>? requiredDllNames,
        Func<bool>? isGameRunning = null)
    {
        var required = NormalizeDllNames(requiredDllNames);
        if (required.Count == 0)
        {
            return new ProtonOverrideApplyResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                Array.Empty<string>(),
                Array.Empty<string>(),
                string.Empty);
        }

        string fallback = BuildLaunchOptionFallback(required);
        if (!TryResolveSafeUserRegPath(protonPrefixPath, out string prefixFull, out string userRegPath, out string? pathError, out bool prefixMissing))
        {
            if (prefixMissing)
            {
                return new ProtonOverrideApplyResult(
                    Success: false,
                    ProtonOverrideStatus.PrefixMissing,
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    fallback,
                    $"Proton prefix not found (launch the game once through Proton first). Steam Launch Options fallback: {fallback}");
            }

            return new ProtonOverrideApplyResult(
                Success: false,
                ProtonOverrideStatus.NeedsApply,
                Array.Empty<string>(),
                Array.Empty<string>(),
                fallback,
                pathError);
        }

        if (SafeInvokeIsGameRunning(isGameRunning))
        {
            return new ProtonOverrideApplyResult(
                Success: false,
                ProtonOverrideStatus.GameRunning,
                Array.Empty<string>(),
                Array.Empty<string>(),
                fallback,
                "Close the running game before updating Proton user.reg (wineserver overwrites user.reg on exit).");
        }

        string content;
        try
        {
            content = File.ReadAllText(userRegPath, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return new ProtonOverrideApplyResult(
                Success: false,
                ProtonOverrideStatus.NeedsApply,
                Array.Empty<string>(),
                Array.Empty<string>(),
                fallback,
                $"Could not read Proton user.reg: {ex.Message}");
        }

        var doc = ParseUserReg(content);
        var presentKeys = CollectPresentNormalizedOverrideKeys(doc);
        var newlyAdded = new List<string>();
        var alreadyPresent = new List<string>();

        foreach (string dll in required)
        {
            if (presentKeys.Contains(dll))
                alreadyPresent.Add(dll);
            else
                newlyAdded.Add(dll);
        }

        if (newlyAdded.Count == 0)
        {
            return new ProtonOverrideApplyResult(
                Success: true,
                ProtonOverrideStatus.Configured,
                newlyAdded,
                alreadyPresent,
                fallback,
                "Proton DLL overrides already configured.");
        }

        // Re-check symlink safety right before writing
        string backupPath = Path.Combine(prefixFull, BackupFileName);
        string tempPath = Path.Combine(prefixFull, $"{UserRegFileName}.lh_tmp_{Guid.NewGuid():N}");
        try
        {
            ModArchiveExtractor.EnsureNoSymlinkEscape(userRegPath, prefixFull);
            ModArchiveExtractor.EnsureNoSymlinkEscape(backupPath, prefixFull);
            ModArchiveExtractor.EnsureNoSymlinkEscape(tempPath, prefixFull);

            if (!File.Exists(backupPath))
            {
                File.Copy(userRegPath, backupPath, overwrite: false);
            }

            string updatedContent = InsertOverrides(doc, newlyAdded);
            File.WriteAllText(tempPath, updatedContent, Utf8NoBom);
            ModArchiveExtractor.MoveAtomicallyWithLockMessage(tempPath, userRegPath);

            return new ProtonOverrideApplyResult(
                Success: true,
                ProtonOverrideStatus.Configured,
                newlyAdded,
                alreadyPresent,
                fallback,
                $"Applied Proton DLL override(s): {string.Join(", ", newlyAdded)}.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return new ProtonOverrideApplyResult(
                Success: false,
                ProtonOverrideStatus.NeedsApply,
                Array.Empty<string>(),
                alreadyPresent,
                fallback,
                $"Failed to update Proton user.reg: {ex.Message}");
        }
    }

    public static ProtonOverrideRemoveResult RemoveOverrides(
        string? protonPrefixPath,
        IEnumerable<string>? appliedOverridesToRemove,
        Func<bool>? isGameRunning = null)
    {
        var targets = NormalizeDllNames(appliedOverridesToRemove);
        if (targets.Count == 0)
        {
            return new ProtonOverrideRemoveResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                Array.Empty<string>(),
                Array.Empty<string>());
        }

        if (!TryResolveSafeUserRegPath(protonPrefixPath, out string prefixFull, out string userRegPath, out string? pathError, out bool prefixMissing))
        {
            if (prefixMissing)
            {
                return new ProtonOverrideRemoveResult(
                    Success: true,
                    ProtonOverrideStatus.PrefixMissing,
                    Array.Empty<string>(),
                    targets);
            }

            return new ProtonOverrideRemoveResult(
                Success: false,
                ProtonOverrideStatus.NeedsApply,
                Array.Empty<string>(),
                targets,
                pathError);
        }

        if (SafeInvokeIsGameRunning(isGameRunning))
        {
            return new ProtonOverrideRemoveResult(
                Success: false,
                ProtonOverrideStatus.GameRunning,
                Array.Empty<string>(),
                targets,
                "Could not remove Proton DLL overrides from user.reg while the game is running. Close the game and remove them manually if needed.");
        }

        string content;
        try
        {
            content = File.ReadAllText(userRegPath, Utf8NoBom);
        }
        catch (Exception ex)
        {
            return new ProtonOverrideRemoveResult(
                Success: false,
                ProtonOverrideStatus.NeedsApply,
                Array.Empty<string>(),
                targets,
                $"Could not read Proton user.reg while removing overrides: {ex.Message}");
        }

        var doc = ParseUserReg(content);
        if (doc.SectionStartIndex < 0)
        {
            return new ProtonOverrideRemoveResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                Array.Empty<string>(),
                Array.Empty<string>());
        }

        var removeSet = new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
        var removed = new List<string>();
        var keptLines = new List<string>(doc.Lines.Count);

        for (int i = 0; i < doc.Lines.Count; i++)
        {
            string line = doc.Lines[i];
            if (i > doc.SectionStartIndex && i < doc.SectionEndIndex &&
                TryParseEntryKey(line, out string rawKey) &&
                !rawKey.StartsWith('*') &&
                TryNormalizeDllName(rawKey, out string normalizedKey) &&
                removeSet.Contains(normalizedKey))
            {
                if (!removed.Contains(normalizedKey, StringComparer.OrdinalIgnoreCase))
                    removed.Add(normalizedKey);
                continue;
            }

            keptLines.Add(line);
        }

        if (removed.Count == 0)
        {
            return new ProtonOverrideRemoveResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                removed,
                Array.Empty<string>());
        }

        string tempPath = Path.Combine(prefixFull, $"{UserRegFileName}.lh_tmp_{Guid.NewGuid():N}");
        try
        {
            ModArchiveExtractor.EnsureNoSymlinkEscape(userRegPath, prefixFull);
            ModArchiveExtractor.EnsureNoSymlinkEscape(tempPath, prefixFull);

            string updated = JoinLines(keptLines, doc.NewLine, doc.EndsWithNewLine);
            File.WriteAllText(tempPath, updated, Utf8NoBom);
            ModArchiveExtractor.MoveAtomicallyWithLockMessage(tempPath, userRegPath);

            return new ProtonOverrideRemoveResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                removed,
                Array.Empty<string>());
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return new ProtonOverrideRemoveResult(
                Success: false,
                ProtonOverrideStatus.NeedsApply,
                Array.Empty<string>(),
                targets,
                $"Failed to remove Proton DLL override(s) from user.reg: {ex.Message}");
        }
    }

    public static bool IsGameRunning(
        GameCatalogEntry entry,
        CatalogTargetPlatform platform,
        string? protonPrefixPath = null,
        IProcessWatcher? processWatcher = null,
        string? procRoot = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (processWatcher != null &&
            !string.IsNullOrWhiteSpace(processWatcher.ActiveGameId) &&
            string.Equals(processWatcher.ActiveGameId.Trim(), entry.Id?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? effectiveProcRoot = !string.IsNullOrWhiteSpace(procRoot)
            ? procRoot
            : (OperatingSystem.IsLinux() ? "/proc" : null);

        if (string.IsNullOrWhiteSpace(effectiveProcRoot) || !Directory.Exists(effectiveProcRoot))
            return false;

        var watchedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exeNames = DesktopKnownGameHints.GetEffectiveExecutableNames(entry, platform);
        if (exeNames.Count > 0 && !string.IsNullOrWhiteSpace(entry.Id))
        {
            var dict = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [entry.Id] = exeNames
            };
            ProcessExecutableMatcher.PopulateWatchedMap(dict, watchedMap);
        }

        string? canonicalPrefix = null;
        if (!string.IsNullOrWhiteSpace(protonPrefixPath))
        {
            canonicalPrefix = ModArchiveExtractor.ResolveCanonicalDirectoryPath(protonPrefixPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        if (watchedMap.Count == 0 && string.IsNullOrEmpty(canonicalPrefix))
            return false;

        try
        {
            foreach (string procDir in Directory.EnumerateDirectories(effectiveProcRoot))
            {
                string pidName = Path.GetFileName(procDir);
                if (string.IsNullOrEmpty(pidName) || !char.IsAsciiDigit(pidName[0]))
                    continue;

                if (!int.TryParse(pidName, out _))
                    continue;

                if (MatchesRunningProcess(procDir, watchedMap, canonicalPrefix))
                    return true;
            }
        }
        catch
        {
            // Transient /proc enumeration errors are expected as processes exit
        }

        return false;
    }

    private static bool MatchesRunningProcess(
        string procDir,
        Dictionary<string, string> watchedMap,
        string? canonicalPrefix)
    {
        try
        {
            string? comm = null;
            string commPath = Path.Combine(procDir, "comm");
            if (File.Exists(commPath))
            {
                comm = File.ReadAllText(commPath).Trim();
                if (watchedMap.Count > 0 &&
                    ProcessExecutableMatcher.TryMatchComm(comm, watchedMap, out _, out _))
                {
                    return true;
                }
            }

            if (watchedMap.Count > 0)
            {
                string cmdlinePath = Path.Combine(procDir, "cmdline");
                if (File.Exists(cmdlinePath))
                {
                    byte[] bytes = File.ReadAllBytes(cmdlinePath);
                    if (ProcessExecutableMatcher.TryMatchCmdlineBytes(bytes, watchedMap, out _, out _))
                        return true;
                }
            }

            if (!string.IsNullOrEmpty(canonicalPrefix) &&
                !string.IsNullOrEmpty(comm) &&
                comm.StartsWith("wineserver", StringComparison.OrdinalIgnoreCase))
            {
                string environPath = Path.Combine(procDir, "environ");
                if (File.Exists(environPath) &&
                    EnvironmentContainsWinePrefix(File.ReadAllBytes(environPath), canonicalPrefix))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Race when a process exits or permission denied on other users' PIDs
        }

        return false;
    }

    private static bool EnvironmentContainsWinePrefix(ReadOnlySpan<byte> environBytes, string canonicalPrefix)
    {
        int start = 0;
        for (int i = 0; i <= environBytes.Length; i++)
        {
            if (i < environBytes.Length && environBytes[i] != 0)
                continue;

            if (i > start)
            {
                string entry = Encoding.UTF8.GetString(environBytes[start..i]);
                if (entry.StartsWith("WINEPREFIX=", StringComparison.Ordinal))
                {
                    string rawPrefix = entry["WINEPREFIX=".Length..].Trim();
                    if (!string.IsNullOrEmpty(rawPrefix))
                    {
                        string envCanonical = ModArchiveExtractor.ResolveCanonicalDirectoryPath(rawPrefix)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (string.Equals(envCanonical, canonicalPrefix, StringComparison.Ordinal))
                            return true;
                    }
                }
            }

            start = i + 1;
        }

        return false;
    }

    private static bool TryResolveSafeUserRegPath(
        string? protonPrefixPath,
        out string prefixFull,
        out string userRegPath,
        out string? errorMessage,
        out bool prefixMissing)
    {
        prefixFull = string.Empty;
        userRegPath = string.Empty;
        errorMessage = null;
        prefixMissing = false;

        if (string.IsNullOrWhiteSpace(protonPrefixPath))
        {
            prefixMissing = true;
            return false;
        }

        try
        {
            prefixFull = Path.GetFullPath(protonPrefixPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex)
        {
            errorMessage = $"Invalid Proton prefix path '{protonPrefixPath}': {ex.Message}";
            return false;
        }

        if (!Directory.Exists(prefixFull))
        {
            prefixMissing = true;
            return false;
        }

        userRegPath = Path.Combine(prefixFull, UserRegFileName);
        try
        {
            ModArchiveExtractor.EnsureNoSymlinkEscape(userRegPath, prefixFull);
        }
        catch (Exception ex)
        {
            errorMessage = $"Refusing unsafe Proton user.reg path: {ex.Message}";
            return false;
        }

        if (!File.Exists(userRegPath))
        {
            prefixMissing = true;
            return false;
        }

        return true;
    }

    private static bool SafeInvokeIsGameRunning(Func<bool>? isGameRunning)
    {
        if (isGameRunning == null)
            return false;

        try
        {
            return isGameRunning();
        }
        catch
        {
            return false;
        }
    }

    private sealed record ParsedUserReg(
        List<string> Lines,
        string NewLine,
        bool EndsWithNewLine,
        int SectionStartIndex,
        int SectionEndIndex);

    private static ParsedUserReg ParseUserReg(string content)
    {
        string newLine = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        bool endsWithNewLine = content.EndsWith('\n');

        var lines = new List<string>();
        if (content.Length > 0)
        {
            int pos = 0;
            while (pos < content.Length)
            {
                int lfIdx = content.IndexOf('\n', pos);
                if (lfIdx < 0)
                {
                    string tail = content[pos..];
                    if (tail.EndsWith('\r'))
                        tail = tail[..^1];
                    lines.Add(tail);
                    break;
                }

                int end = lfIdx;
                if (end > pos && content[end - 1] == '\r')
                    end--;

                lines.Add(content[pos..end]);
                pos = lfIdx + 1;
            }
        }

        int sectionStart = -1;
        int sectionEnd = lines.Count;

        for (int i = 0; i < lines.Count; i++)
        {
            if (TryParseSectionHeader(lines[i], out string sectionName))
            {
                if (sectionStart < 0)
                {
                    if (string.Equals(sectionName, DllOverridesSectionKey, StringComparison.OrdinalIgnoreCase))
                    {
                        sectionStart = i;
                    }
                }
                else
                {
                    sectionEnd = i;
                    break;
                }
            }
        }

        return new ParsedUserReg(lines, newLine, endsWithNewLine, sectionStart, sectionEnd);
    }

    private static bool TryParseSectionHeader(string line, out string sectionName)
    {
        sectionName = string.Empty;
        ReadOnlySpan<char> trimmed = line.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '[')
            return false;

        int closeIdx = trimmed.IndexOf(']');
        if (closeIdx <= 1)
            return false;

        sectionName = trimmed[1..closeIdx].ToString().Trim();
        return sectionName.Length > 0;
    }

    private static bool TryParseEntryKey(string line, out string rawKey)
    {
        rawKey = string.Empty;
        string trimmed = line.TrimStart();
        if (trimmed.Length < 4 || trimmed[0] != '"')
            return false;

        if (trimmed[0] is ';' or '#')
            return false;

        int closeQuote = trimmed.IndexOf('"', 1);
        if (closeQuote <= 1)
            return false;

        int eqIdx = closeQuote + 1;
        while (eqIdx < trimmed.Length && char.IsWhiteSpace(trimmed[eqIdx]))
            eqIdx++;

        if (eqIdx >= trimmed.Length || trimmed[eqIdx] != '=')
            return false;

        rawKey = trimmed[1..closeQuote];
        return true;
    }

    private static HashSet<string> CollectPresentNormalizedOverrideKeys(ParsedUserReg doc)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.SectionStartIndex < 0)
            return keys;

        for (int i = doc.SectionStartIndex + 1; i < doc.SectionEndIndex; i++)
        {
            if (!TryParseEntryKey(doc.Lines[i], out string rawKey))
                continue;

            string candidate = rawKey.StartsWith('*') ? rawKey[1..] : rawKey;
            if (TryNormalizeDllName(candidate, out string normalized))
            {
                keys.Add(normalized);
            }
        }

        return keys;
    }

    private static string InsertOverrides(ParsedUserReg doc, IReadOnlyList<string> newDllNames)
    {
        var lines = new List<string>(doc.Lines);
        if (doc.SectionStartIndex < 0)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                lines.Add(string.Empty);

            long unixTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lines.Add($"[{DllOverridesSectionKey}] {unixTs}");
            foreach (string dll in newDllNames)
            {
                lines.Add($"\"{dll}\"=\"{NativeBuiltinValue}\"");
            }

            return JoinLines(lines, doc.NewLine, endsWithNewLine: true);
        }

        int insertAt = doc.SectionEndIndex;
        while (insertAt > doc.SectionStartIndex + 1 && string.IsNullOrWhiteSpace(lines[insertAt - 1]))
        {
            insertAt--;
        }

        for (int i = 0; i < newDllNames.Count; i++)
        {
            lines.Insert(insertAt + i, $"\"{newDllNames[i]}\"=\"{NativeBuiltinValue}\"");
        }

        return JoinLines(lines, doc.NewLine, doc.EndsWithNewLine);
    }

    private static string JoinLines(List<string> lines, string newLine, bool endsWithNewLine)
    {
        if (lines.Count == 0)
            return string.Empty;

        string joined = string.Join(newLine, lines);
        return endsWithNewLine ? joined + newLine : joined;
    }
}
