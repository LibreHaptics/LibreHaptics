// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services.Desktop;
#if WINDOWS_DESKTOP
using LibreHaptics.HAL.Windows;
#endif

namespace LibreHaptics.Player.Desktop.Services;

/// <summary>
/// Full Wave 3 desktop <see cref="IGamePlatformInstaller"/> backed by
/// <see cref="SteamLibraryLocator"/>, <see cref="MinecraftInstanceLocator"/>,
/// and <see cref="DesktopModStorageService"/>.
/// </summary>
public sealed class DesktopGamePlatformInstaller : IGamePlatformInstaller
{
    private static readonly TimeSpan DiscoveryCacheTtl = TimeSpan.FromSeconds(4);

    private readonly object _discoveryLock = new();
    private readonly Func<IProcessWatcher?> _processWatcherProvider;
    private IReadOnlyList<SteamLibraryRoot>? _cachedSteamLibraries;
    private IReadOnlyList<MinecraftInstanceInfo>? _cachedMinecraftInstances;
    private DateTime _discoveryExpiresUtc = DateTime.MinValue;

    public DesktopGamePlatformInstaller(Func<IProcessWatcher?>? processWatcherProvider = null)
    {
        _processWatcherProvider = processWatcherProvider ?? (() => null);
    }

    public bool SupportsApkWorkflow => false;

    public event Action<ApkOperationResult>? ApkInstallCompleted
    {
        add { }
        remove { }
    }

    public event Action<ApkOperationResult>? ApkUninstallCompleted
    {
        add { }
        remove { }
    }

    public event Action<string>? UnknownSourcesRequired
    {
        add { }
        remove { }
    }

    public void InvalidateDiscoveryCache()
    {
        lock (_discoveryLock)
        {
            _discoveryExpiresUtc = DateTime.MinValue;
            _cachedSteamLibraries = null;
            _cachedMinecraftInstances = null;
        }
    }

    public string? TryGetInstalledAppVersion(GameCatalogEntry entry) => null;

    public GameInstallDetectionSnapshot InspectGameDetection(
        string packsStorageDir,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder,
        string? systemAppVersion)
        => InspectGameDetection(packsStorageDir, entry, meta, configuredFolder, systemAppVersion, CatalogTargetPlatform.DesktopAny);

    public GameInstallDetectionSnapshot InspectGameDetection(
        string packsStorageDir,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder,
        string? systemAppVersion,
        CatalogTargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var (steamGame, mcInstance, _) = ResolveDiscoveryForEntry(entry, platform);
        return DesktopModStorageService.InspectGameDetection(
            packsStorageDir,
            entry,
            meta,
            configuredFolder,
            platform,
            steamGame,
            mcInstance,
            isGameRunning: () => ProtonPrefixRegistryService.IsGameRunning(
                entry,
                platform,
                steamGame?.ProtonPrefixPath,
                _processWatcherProvider()));
    }

    public IReadOnlyList<GameInstallArtifact> ResolveInstallArtifacts(
        GameCatalogEntry entry,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!DesktopKnownGameHints.IsMinecraftEntry(entry, platform))
        {
            errorMessage = null;
            return entry.GetEffectiveArtifacts(platform);
        }

        var effectiveMc = !string.IsNullOrWhiteSpace(configuredFolder)
            ? MinecraftInstanceLocator.InspectCustomFolder(configuredFolder)
            : ResolveDiscoveryForEntry(entry, platform).MinecraftInstance;

        return MinecraftInstanceLocator.ResolveArtifactsForInstance(entry, platform, effectiveMc, out errorMessage);
    }

    public Task<ModInstallResult> InstallModArtifactAsync(
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string localArtifactPath,
        string? configuredFolder,
        CancellationToken ct = default)
        => InstallModArtifactAsync(entry, artifact, localArtifactPath, configuredFolder, CatalogTargetPlatform.DesktopAny, ct);

    public async Task<ModInstallResult> InstallModArtifactAsync(
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string localArtifactPath,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(artifact);

        var (steamGame, mcInstance, _) = ResolveDiscoveryForEntry(entry, platform);
        var result = await DesktopModStorageService.InstallModArtifactAsync(
            entry,
            artifact,
            localArtifactPath,
            configuredFolder,
            platform,
            steamGame,
            mcInstance,
            ct,
            isGameRunning: () => ProtonPrefixRegistryService.IsGameRunning(
                entry,
                platform,
                steamGame?.ProtonPrefixPath,
                _processWatcherProvider())).ConfigureAwait(false);

        InvalidateDiscoveryCache();
        return result;
    }

    public Task<ModUninstallResult> UninstallModArtifactsAsync(
        GameCatalogEntry entry,
        InstalledGameMeta? existingMeta,
        string? configuredFolder,
        CancellationToken ct = default)
        => UninstallModArtifactsAsync(entry, existingMeta, configuredFolder, CatalogTargetPlatform.DesktopAny, ct);

    public async Task<ModUninstallResult> UninstallModArtifactsAsync(
        GameCatalogEntry entry,
        InstalledGameMeta? existingMeta,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var (steamGame, mcInstance, _) = ResolveDiscoveryForEntry(entry, platform);
        var result = await DesktopModStorageService.UninstallModArtifactsAsync(
            entry,
            existingMeta,
            configuredFolder,
            platform,
            steamGame,
            mcInstance,
            ct,
            isGameRunning: () => ProtonPrefixRegistryService.IsGameRunning(
                entry,
                platform,
                steamGame?.ProtonPrefixPath,
                _processWatcherProvider())).ConfigureAwait(false);

        InvalidateDiscoveryCache();
        return result;
    }

    public Task<ProtonOverrideApplyResult> ApplyProtonOverridesAsync(
        GameCatalogEntry entry,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ct.ThrowIfCancellationRequested();

        if (!OperatingSystem.IsLinux())
        {
            return Task.FromResult(new ProtonOverrideApplyResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                Array.Empty<string>(),
                Array.Empty<string>(),
                string.Empty));
        }

        InvalidateDiscoveryCache();
        var (steamGame, _, _) = ResolveDiscoveryForEntry(entry, platform);
        if (steamGame?.UsesProton != true)
        {
            return Task.FromResult(new ProtonOverrideApplyResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                Array.Empty<string>(),
                Array.Empty<string>(),
                string.Empty));
        }

        var normalizedDlls = ProtonPrefixRegistryService.NormalizeDllNames(entry.GetEffectiveProtonSpec(platform)?.DllOverrides);
        if (normalizedDlls.Count == 0)
        {
            return Task.FromResult(new ProtonOverrideApplyResult(
                Success: true,
                ProtonOverrideStatus.NotRequired,
                Array.Empty<string>(),
                Array.Empty<string>(),
                string.Empty));
        }

        var applyRes = ProtonPrefixRegistryService.ApplyOverrides(
            steamGame.ProtonPrefixPath,
            normalizedDlls,
            isGameRunning: () => ProtonPrefixRegistryService.IsGameRunning(
                entry,
                platform,
                steamGame.ProtonPrefixPath,
                _processWatcherProvider()));
        InvalidateDiscoveryCache();
        return Task.FromResult(applyRes);
    }

    public bool TryLaunchGame(GameCatalogEntry entry, string? configuredFolder, out string? errorMessage)
        => TryLaunchGame(entry, configuredFolder, CatalogTargetPlatform.DesktopAny, out errorMessage);

    public bool TryLaunchGame(
        GameCatalogEntry entry,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var (steamGame, mcInstance, steamLibs) = ResolveDiscoveryForEntry(entry, platform);
        int? steamAppId = DesktopKnownGameHints.GetEffectiveSteamAppId(entry, platform);

        if (steamAppId is int appId && appId > 0)
        {
            string steamUri = $"steam://rungameid/{appId}";
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    Process.Start(new ProcessStartInfo(steamUri) { UseShellExecute = true });
                    errorMessage = null;
                    return true;
                }

                if (OperatingSystem.IsLinux())
                {
                    bool useFlatpak = steamGame?.Kind == SteamInstallKind.Flatpak ||
                                      (steamGame == null && steamLibs.Any(l => l.Kind == SteamInstallKind.Flatpak));
                    if (useFlatpak)
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo("flatpak", ["run", "com.valvesoftware.Steam", steamUri])
                            {
                                UseShellExecute = false
                            });
                            errorMessage = null;
                            return true;
                        }
                        catch
                        {
                        }
                    }

                    Process.Start(new ProcessStartInfo("xdg-open", [steamUri])
                    {
                        UseShellExecute = false
                    });
                    errorMessage = null;
                    return true;
                }
            }
            catch (Exception ex)
            {
                errorMessage = $"Failed to launch {entry.Name} via Steam: {ex.Message}";
                return false;
            }
        }

        string? resolvedRoot = DesktopModStorageService.ResolveEffectiveGameRoot(
            entry,
            platform,
            configuredFolder,
            steamGame,
            mcInstance,
            out _,
            out _,
            out _);

        if (!string.IsNullOrWhiteSpace(resolvedRoot) && Directory.Exists(resolvedRoot))
        {
            foreach (string exeName in DesktopKnownGameHints.GetEffectiveExecutableNames(entry, platform))
            {
                string? candidate = SteamLibraryLocator.ResolveRelativeCaseInsensitive(resolvedRoot, exeName);
                if (candidate != null && File.Exists(candidate))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(candidate)
                        {
                            WorkingDirectory = Path.GetDirectoryName(candidate) ?? resolvedRoot,
                            UseShellExecute = OperatingSystem.IsWindows()
                        });
                        errorMessage = null;
                        return true;
                    }
                    catch (Exception ex)
                    {
                        errorMessage = $"Failed to launch '{exeName}': {ex.Message}";
                        return false;
                    }
                }
            }
        }

        errorMessage = $"Direct launch is not configured for {entry.Name}; launch the game from Steam or your launcher.";
        return false;
    }

    public bool InstallApkWithConsent(string gameId, string tempApkPath) => false;
    public bool UninstallApkWithConsent(string gameId, string packageName) => false;
    public void OpenAllFilesAccessSettings() { }

    private (SteamGameInstallation? SteamGame, MinecraftInstanceInfo? MinecraftInstance, IReadOnlyList<SteamLibraryRoot> SteamLibs)
        ResolveDiscoveryForEntry(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        var (steamLibs, mcInstances) = GetOrRefreshDiscovery();

        SteamGameInstallation? steamGame = null;
        if (DesktopKnownGameHints.GetEffectiveSteamAppId(entry, platform) is > 0 ||
            !string.IsNullOrWhiteSpace(DesktopKnownGameHints.GetEffectiveSteamFolderName(entry, platform)) ||
            DesktopKnownGameHints.GetEffectiveInstallPathHints(entry, platform).Count > 0)
        {
            steamGame = SteamLibraryLocator.FindGameForEntry(steamLibs, entry, platform);
        }

        MinecraftInstanceInfo? mcInstance = null;
        if (DesktopKnownGameHints.IsMinecraftEntry(entry, platform))
        {
            string loader = DesktopKnownGameHints.GetEffectiveModLoader(entry, platform);
            mcInstance = MinecraftInstanceLocator.SelectBestInstance(
                mcInstances,
                string.IsNullOrWhiteSpace(loader) ? "fabric" : loader);
        }

        return (steamGame, mcInstance, steamLibs);
    }

    private (IReadOnlyList<SteamLibraryRoot> SteamLibs, IReadOnlyList<MinecraftInstanceInfo> MinecraftInstances) GetOrRefreshDiscovery()
    {
        lock (_discoveryLock)
        {
            DateTime now = DateTime.UtcNow;
            if (_cachedSteamLibraries != null &&
                _cachedMinecraftInstances != null &&
                now < _discoveryExpiresUtc)
            {
                return (_cachedSteamLibraries, _cachedMinecraftInstances);
            }

            IReadOnlyList<SteamLibraryRoot> steamLibs;
            try
            {
                var steamOptions = new SteamDiscoveryOptions(
#if WINDOWS_DESKTOP
                    ExtraSteamRootsProvider: WindowsSteamRegistryProvider.GetSteamRoots
#endif
                );
                steamLibs = SteamLibraryLocator.DiscoverLibraries(steamOptions);
            }
            catch
            {
                steamLibs = Array.Empty<SteamLibraryRoot>();
            }

            IReadOnlyList<MinecraftInstanceInfo> mcInstances;
            try
            {
                mcInstances = MinecraftInstanceLocator.DiscoverInstances();
            }
            catch
            {
                mcInstances = Array.Empty<MinecraftInstanceInfo>();
            }

            _cachedSteamLibraries = steamLibs;
            _cachedMinecraftInstances = mcInstances;
            _discoveryExpiresUtc = now + DiscoveryCacheTtl;
            return (steamLibs, mcInstances);
        }
    }
}
