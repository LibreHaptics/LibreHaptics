using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Core.Abstractions;

public sealed record ModInstallResult(
    bool Success,
    bool NeedsSafFolderSelection,
    bool NeedsAllFilesPermission,
    string TargetFolderDisplay,
    IReadOnlyList<string> InstalledFiles,
    string? ErrorMessage = null);

public sealed record ModUninstallResult(
    int DeletedFilesCount,
    int SkippedProtectedCount,
    string? WarningMessage = null);

public sealed record ApkOperationResult(
    string? GameId,
    bool Success,
    bool IsSignatureMismatch,
    string? ErrorMessage);

/// <summary>
/// Platform-specific game/mod installation, detection, uninstallation, and launching abstraction.
/// </summary>
public interface IGamePlatformInstaller
{
    bool SupportsApkWorkflow { get; }

    event Action<ApkOperationResult>? ApkInstallCompleted;
    event Action<ApkOperationResult>? ApkUninstallCompleted;
    event Action<string>? UnknownSourcesRequired;

    string? TryGetInstalledAppVersion(GameCatalogEntry entry);

    GameInstallDetectionSnapshot InspectGameDetection(
        string packsStorageDir,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder,
        string? systemAppVersion);

    GameInstallDetectionSnapshot InspectGameDetection(
        string packsStorageDir,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder,
        string? systemAppVersion,
        CatalogTargetPlatform platform)
        => InspectGameDetection(packsStorageDir, entry, meta, configuredFolder, systemAppVersion);

    Task<ModInstallResult> InstallModArtifactAsync(
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string localArtifactPath,
        string? configuredFolder,
        CancellationToken ct = default);

    Task<ModInstallResult> InstallModArtifactAsync(
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string localArtifactPath,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        CancellationToken ct = default)
        => InstallModArtifactAsync(entry, artifact, localArtifactPath, configuredFolder, ct);

    Task<ModUninstallResult> UninstallModArtifactsAsync(
        GameCatalogEntry entry,
        InstalledGameMeta? existingMeta,
        string? configuredFolder,
        CancellationToken ct = default);

    Task<ModUninstallResult> UninstallModArtifactsAsync(
        GameCatalogEntry entry,
        InstalledGameMeta? existingMeta,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        CancellationToken ct = default)
        => UninstallModArtifactsAsync(entry, existingMeta, configuredFolder, ct);

    bool TryLaunchGame(GameCatalogEntry entry, string? configuredFolder, out string? errorMessage);

    bool TryLaunchGame(GameCatalogEntry entry, string? configuredFolder, CatalogTargetPlatform platform, out string? errorMessage)
        => TryLaunchGame(entry, configuredFolder, out errorMessage);
    bool InstallApkWithConsent(string gameId, string tempApkPath);
    bool UninstallApkWithConsent(string gameId, string packageName);
    void OpenAllFilesAccessSettings();
}
