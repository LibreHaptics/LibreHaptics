// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Desktop.Services;

/// <summary>
/// Resolves standard desktop directories following XDG Base Directory on Linux/macOS
/// and KnownFolders (<c>%APPDATA%</c> / <c>%LOCALAPPDATA%</c>) on Windows.
/// </summary>
public sealed class DesktopAppPaths : IAppPaths
{
    public string ConfigDirectory { get; }
    public string CacheDirectory { get; }
    public string LogsDirectory { get; }
    public string DefaultPacksDirectory { get; }
    public string UserOverridesDirectory { get; }
    public string RuntimeDirectory { get; }

    public DesktopAppPaths()
    {
        if (OperatingSystem.IsWindows())
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrWhiteSpace(roaming))
                roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Roaming");

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");

            ConfigDirectory = Path.Combine(roaming, "LibreHaptics");
            string localBase = Path.Combine(local, "LibreHaptics");
            CacheDirectory = Path.Combine(localBase, "cache");
            LogsDirectory = Path.Combine(localBase, "logs");
            DefaultPacksDirectory = Path.Combine(localBase, "packs");
            UserOverridesDirectory = Path.Combine(localBase, "overrides");
            RuntimeDirectory = Path.Combine(localBase, "runtime");
        }
        else
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                home = Path.GetTempPath();

            string xdgConfig = ResolveEnvDir("XDG_CONFIG_HOME", Path.Combine(home, ".config"));
            string xdgCache = ResolveEnvDir("XDG_CACHE_HOME", Path.Combine(home, ".cache"));
            string xdgData = ResolveEnvDir("XDG_DATA_HOME", Path.Combine(home, ".local", "share"));

            string dataBase = Path.Combine(xdgData, "LibreHaptics");
            ConfigDirectory = Path.Combine(xdgConfig, "LibreHaptics");
            CacheDirectory = Path.Combine(xdgCache, "LibreHaptics");
            LogsDirectory = Path.Combine(dataBase, "logs");
            DefaultPacksDirectory = Path.Combine(dataBase, "packs");
            UserOverridesDirectory = Path.Combine(dataBase, "overrides");

            string? xdgRuntime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            if (!string.IsNullOrWhiteSpace(xdgRuntime))
            {
                RuntimeDirectory = Path.Combine(xdgRuntime.Trim(), "librehaptics");
            }
            else
            {
                string userToken = SanitizeFileToken(Environment.UserName);
                RuntimeDirectory = Path.Combine(Path.GetTempPath(), $"librehaptics-{userToken}");
            }
        }

        EnsureDirectoriesCreated();
    }

    private void EnsureDirectoriesCreated()
    {
        TryCreate(ConfigDirectory);
        TryCreate(CacheDirectory);
        TryCreate(LogsDirectory);
        TryCreate(DefaultPacksDirectory);
        TryCreate(UserOverridesDirectory);
        TryCreate(RuntimeDirectory);
    }

    private static string ResolveEnvDir(string envVar, string fallback)
    {
        string? raw = Environment.GetEnvironmentVariable(envVar);
        return string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
    }

    private static string SanitizeFileToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "user";

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "user";
    }

    private static void TryCreate(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path))
                Directory.CreateDirectory(path);
        }
        catch
        {
            // Non-fatal: downstream consumers report I/O errors cleanly
        }
    }
}
