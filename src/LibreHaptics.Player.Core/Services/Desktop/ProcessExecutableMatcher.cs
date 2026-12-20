// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;

namespace LibreHaptics.Player.Core.Services.Desktop;

/// <summary>
/// Cross-platform executable name normalization and matching helpers used by
/// <c>LinuxProcessWatcher</c> (including 15-char <c>/proc/&lt;pid&gt;/comm</c> truncation,
/// extensionless <c>.exe</c> stems, and Wine/Proton command lines).
/// </summary>
public static class ProcessExecutableMatcher
{
    public static void PopulateWatchedMap(
        IReadOnlyDictionary<string, IReadOnlyList<string>> gameExecutables,
        IDictionary<string, string> watchedMap)
    {
        ArgumentNullException.ThrowIfNull(gameExecutables);
        ArgumentNullException.ThrowIfNull(watchedMap);

        watchedMap.Clear();
        foreach (var kvp in gameExecutables)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Value == null)
                continue;

            foreach (string rawExe in kvp.Value)
            {
                string normalized = NormalizeExecutableName(rawExe);
                if (string.IsNullOrEmpty(normalized) || DesktopKnownGameHints.IsGenericRuntimeProcessName(normalized))
                    continue;

                watchedMap[normalized] = kvp.Key;

                if (normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    string stem = normalized[..^4];
                    if (!string.IsNullOrWhiteSpace(stem) && !DesktopKnownGameHints.IsGenericRuntimeProcessName(stem))
                    {
                        watchedMap.TryAdd(stem, kvp.Key);
                    }
                }
            }
        }
    }

    public static bool TryMatchComm(
        string? commText,
        IReadOnlyDictionary<string, string> watchedMap,
        out string? gameId,
        out string? procName)
    {
        gameId = null;
        procName = null;

        string normalized = NormalizeExecutableName(commText);
        if (string.IsNullOrEmpty(normalized) || DesktopKnownGameHints.IsGenericRuntimeProcessName(normalized))
            return false;

        if (watchedMap.TryGetValue(normalized, out string? exactMatch))
        {
            gameId = exactMatch;
            procName = commText?.Trim() ?? normalized;
            return true;
        }

        // Linux /proc/<pid>/comm truncates process names at 15 chars (TASK_COMM_LEN - 1)
        if (normalized.Length == 15)
        {
            foreach (var kvp in watchedMap)
            {
                string keyStem = kvp.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? kvp.Key[..^4]
                    : kvp.Key;
                if (keyStem.Length >= 15 &&
                    keyStem.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
                {
                    gameId = kvp.Value;
                    procName = commText?.Trim() ?? normalized;
                    return true;
                }
            }
        }

        return false;
    }

    public static bool TryMatchCmdlineBytes(
        ReadOnlySpan<byte> cmdlineBytes,
        IReadOnlyDictionary<string, string> watchedMap,
        out string? gameId,
        out string? procName)
    {
        gameId = null;
        procName = null;
        if (cmdlineBytes.IsEmpty)
            return false;

        int start = 0;
        for (int i = 0; i <= cmdlineBytes.Length; i++)
        {
            if (i < cmdlineBytes.Length && cmdlineBytes[i] != 0)
                continue;

            if (i > start)
            {
                string arg = Encoding.UTF8.GetString(cmdlineBytes[start..i]).Trim();
                if (TryMatchCmdlineArgument(arg, watchedMap, out gameId, out procName))
                    return true;
            }

            start = i + 1;
        }

        return false;
    }

    public static bool TryMatchCmdlineArgument(
        string? rawArg,
        IReadOnlyDictionary<string, string> watchedMap,
        out string? gameId,
        out string? procName)
    {
        gameId = null;
        procName = null;

        if (string.IsNullOrWhiteSpace(rawArg))
            return false;

        string direct = NormalizeExecutableName(rawArg);
        if (!string.IsNullOrEmpty(direct) &&
            !DesktopKnownGameHints.IsGenericRuntimeProcessName(direct) &&
            watchedMap.TryGetValue(direct, out string? foundDirect))
        {
            gameId = foundDirect;
            procName = direct;
            return true;
        }

        // Wine / Proton may merge Windows path + CLI flags into one cmdline token, e.g.
        // "Z:\\games\\BladeAndSorcery.exe -vrmode openxr"
        int exeIdx = rawArg.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            int endIdx = exeIdx + 4;
            if (endIdx == rawArg.Length || char.IsWhiteSpace(rawArg[endIdx]) || rawArg[endIdx] is '"' or '\'')
            {
                string exeSlice = rawArg[..endIdx];
                string extracted = NormalizeExecutableName(exeSlice);
                if (!string.IsNullOrEmpty(extracted) &&
                    !DesktopKnownGameHints.IsGenericRuntimeProcessName(extracted) &&
                    watchedMap.TryGetValue(extracted, out string? foundExtracted))
                {
                    gameId = foundExtracted;
                    procName = extracted;
                    return true;
                }
            }
        }

        return false;
    }

    public static string NormalizeExecutableName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        string trimmed = raw.Trim().Trim('"', '\'');
        int lastSlash = Math.Max(trimmed.LastIndexOf('/'), trimmed.LastIndexOf('\\'));
        if (lastSlash >= 0 && lastSlash + 1 < trimmed.Length)
            trimmed = trimmed[(lastSlash + 1)..];

        return trimmed.Trim();
    }
}
