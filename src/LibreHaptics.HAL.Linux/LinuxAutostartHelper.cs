// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;

namespace LibreHaptics.HAL.Linux;

/// <summary>
/// Manages XDG Autostart desktop entry (<c>~/.config/autostart/org.librehaptics.player.desktop</c>).
/// </summary>
public static class LinuxAutostartHelper
{
    public const string DesktopEntryFileName = "org.librehaptics.player.desktop";

    public static string GetDesktopEntryPath()
    {
        string configRoot = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(configRoot))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            configRoot = Path.Combine(home, ".config");
        }

        return Path.Combine(configRoot, "autostart", DesktopEntryFileName);
    }

    public static bool SetAutostartEnabled(bool enabled, bool startMinimized, out string? errorMessage)
    {
        errorMessage = null;
        if (!OperatingSystem.IsLinux())
        {
            errorMessage = "Linux autostart is only supported on Linux hosts.";
            return false;
        }

        try
        {
            string entryPath = GetDesktopEntryPath();
            if (!enabled)
            {
                if (File.Exists(entryPath))
                    File.Delete(entryPath);
                return true;
            }

            string? executable = ResolveExecutablePath();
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

            string? parent = Path.GetDirectoryName(entryPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            string escapedExec = QuoteDesktopExecArg(executable);
            string execLine = startMinimized ? $"{escapedExec} --minimized" : escapedExec;

            var sb = new StringBuilder();
            sb.AppendLine("[Desktop Entry]");
            sb.AppendLine("Type=Application");
            sb.AppendLine("Version=1.0");
            sb.AppendLine("Name=LibreHaptics Player");
            sb.AppendLine("Comment=Tactile Haptics Engine and Device Bridge");
            sb.AppendLine($"Exec={execLine}");
            sb.AppendLine("Terminal=false");
            sb.AppendLine("Categories=AudioVideo;Utility;");
            sb.AppendLine("X-GNOME-Autostart-enabled=true");

            File.WriteAllText(entryPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to update Linux autostart: {ex.Message}";
            return false;
        }
    }

    private static string? ResolveExecutablePath()
    {
        string? appImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
        if (!string.IsNullOrWhiteSpace(appImagePath) && File.Exists(appImagePath))
            return Path.GetFullPath(appImagePath);

        return Environment.ProcessPath;
    }

    private static string QuoteDesktopExecArg(string path)
    {
        string escaped = path
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("%", "%%");
        return $"\"{escaped}\"";
    }
}
