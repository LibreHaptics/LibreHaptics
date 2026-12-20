// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using Microsoft.Win32;

namespace LibreHaptics.HAL.Windows;

/// <summary>
/// Queries Windows Registry keys for installed Steam locations (<c>HKCU</c> and <c>HKLM</c>).
/// </summary>
public static class WindowsSteamRegistryProvider
{
    public static IReadOnlyList<string> GetSteamRoots()
    {
        if (!OperatingSystem.IsWindows())
            return Array.Empty<string>();

        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            try
            {
                string full = Path.GetFullPath(raw.Trim().Replace('/', '\\'));
                if (Directory.Exists(full) && seen.Add(full))
                    roots.Add(full);
            }
            catch
            {
            }
        }

        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (hkcu != null)
            {
                TryAdd(hkcu.GetValue("SteamPath") as string);
                string? exe = hkcu.GetValue("SteamExe") as string;
                if (!string.IsNullOrWhiteSpace(exe))
                    TryAdd(Path.GetDirectoryName(exe.Replace('/', '\\')));
            }
        }
        catch
        {
        }

        string[] hklmPaths =
        [
            @"SOFTWARE\WOW6432Node\Valve\Steam",
            @"SOFTWARE\Valve\Steam"
        ];

        foreach (string subKey in hklmPaths)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(subKey);
                if (key != null)
                {
                    TryAdd(key.GetValue("InstallPath") as string);
                }
            }
            catch
            {
            }
        }

        return roots;
    }
}
