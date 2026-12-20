// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Runtime.Versioning;
using Microsoft.Win32;

namespace LibreHaptics.HAL.Windows;

/// <summary>
/// Manages Windows user login autostart via <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsAutostartHelper
{
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LibreHapticsPlayer";

    public static bool SetAutostartEnabled(bool enabled, bool startMinimized, out string? errorMessage)
    {
        errorMessage = null;
        if (!OperatingSystem.IsWindows())
        {
            errorMessage = "Windows registry autostart is only supported on Windows.";
            return false;
        }

        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunSubKey, writable: true);
            if (key == null)
            {
                errorMessage = "Unable to open HKCU Run registry key.";
                return false;
            }

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return true;
            }

            string? executable = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executable))
            {
                errorMessage = "Unable to resolve application executable path for autostart.";
                return false;
            }

            string fileNameNoExt = Path.GetFileNameWithoutExtension(executable);
            if (string.Equals(fileNameNoExt, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "Autostart is available for packaged/published builds (not direct 'dotnet' host launches).";
                return false;
            }

            string command = startMinimized ? $"\"{executable}\" --minimized" : $"\"{executable}\"";
            key.SetValue(ValueName, command, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to update Windows autostart: {ex.Message}";
            return false;
        }
    }
}
