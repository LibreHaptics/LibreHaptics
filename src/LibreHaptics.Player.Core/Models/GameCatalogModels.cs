// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibreHaptics.Player.Core.Models;

/// <summary>
/// Local installation state of a game/mod relative to the remote GitHub catalog.
/// </summary>
public enum GameDownloadStatus
{
    NotDownloaded = 0,
    Downloaded = 1,
    UpdateAvailable = 2
}

/// <summary>
/// Platform target selector for multi-platform catalog entries (Schema v3).
/// </summary>
public enum CatalogTargetPlatform
{
    Standalone = 0,
    Pcvr = 1,
    Pc = 2,
    DesktopAny = 3
}

/// <summary>
/// Single catalog install step/artifact type (Schema v2 / v3).
/// </summary>
public enum GameArtifactKind
{
    LhfxPack = 0,
    Apk = 1,
    ModFile = 2,
    ModZip = 3
}

/// <summary>
/// Game list filter option in the MODS tab.
/// </summary>
public enum GameCatalogFilter
{
    All = 0,
    Downloaded = 1,
    NotDownloaded = 2,
    UpdateAvailable = 3
}

/// <summary>
/// Game list sort option in the MODS tab.
/// </summary>
public enum GameCatalogSort
{
    NameAsc = 0,
    NameDesc = 1,
    StatusPriority = 2
}

/// <summary>
/// Rule matching mode for declarative installation detection.
/// </summary>
public enum DetectionMatchMode
{
    Any = 0,
    All = 1
}

/// <summary>
/// Preferred source when resolving the installed game/mod version.
/// </summary>
public enum DetectionVersionSource
{
    Auto = 0,
    Meta = 1,
    Apk = 2,
    FileName = 3,
    VersionFile = 4
}

/// <summary>
/// Declarative JSON installation detection rule type (Schema v3).
/// </summary>
public enum DetectionRuleType
{
    Apk = 0,
    Directory = 1,
    File = 2,
    FilePrefix = 3,
    VersionFile = 4,
    LhfxPack = 5
}

/// <summary>
/// Per-game-version / per-loader artifact variant override on a Schema v3 install step.
/// </summary>
public sealed class GameInstallArtifactVariant
{
    [JsonPropertyName("gameVersions")]
    public List<string> GameVersions { get; set; } = new();

    [JsonPropertyName("modLoader")]
    public string ModLoader { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("assetPattern")]
    public string AssetPattern { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;
}

/// <summary>
/// Single install step / artifact entry (.lhfxpack, APK, mod_file, or mod_zip archive).
/// Supports Schema v2 (targetPathTemplate) and Schema v3 (targetPath, assetPattern,
/// requiresUninstallOnSignatureMismatch, writeVersionMarker, autoActivate, variants).
/// </summary>
public sealed class GameInstallArtifact
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "lhfxpack";

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("assetPattern")]
    public string AssetPattern { get; set; } = string.Empty;

    [JsonPropertyName("targetPath")]
    public string TargetPath { get; set; } = string.Empty;

    [JsonPropertyName("targetPathTemplate")]
    public string TargetPathTemplate { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;

    [JsonPropertyName("requiresSaf")]
    public bool RequiresSaf { get; set; }

    [JsonPropertyName("replacePrefix")]
    public string ReplacePrefix { get; set; } = string.Empty;

    [JsonPropertyName("writeVersionMarker")]
    public bool WriteVersionMarker { get; set; }

    [JsonPropertyName("autoActivate")]
    public bool AutoActivate { get; set; } = true;

    [JsonPropertyName("requiresUninstallOnSignatureMismatch")]
    public bool RequiresUninstallOnSignatureMismatch { get; set; }

    [JsonPropertyName("stripTopDirectory")]
    public bool StripTopDirectory { get; set; }

    [JsonPropertyName("variants")]
    public List<GameInstallArtifactVariant> Variants { get; set; } = new();

    public GameInstallArtifact WithVariant(GameInstallArtifactVariant variant)
    {
        ArgumentNullException.ThrowIfNull(variant);
        return new GameInstallArtifact
        {
            Kind = Kind,
            FileName = !string.IsNullOrWhiteSpace(variant.FileName) ? variant.FileName : FileName,
            AssetPattern = !string.IsNullOrWhiteSpace(variant.AssetPattern) ? variant.AssetPattern : AssetPattern,
            DownloadUrl = !string.IsNullOrWhiteSpace(variant.DownloadUrl) ? variant.DownloadUrl : DownloadUrl,
            Sha256 = !string.IsNullOrWhiteSpace(variant.Sha256) ? variant.Sha256 : Sha256,
            Version = !string.IsNullOrWhiteSpace(variant.Version) ? variant.Version : Version,
            TargetPath = TargetPath,
            TargetPathTemplate = TargetPathTemplate,
            SafRelativeSubPath = SafRelativeSubPath,
            RequiresSaf = RequiresSaf,
            ReplacePrefix = ReplacePrefix,
            WriteVersionMarker = WriteVersionMarker,
            AutoActivate = AutoActivate,
            RequiresUninstallOnSignatureMismatch = RequiresUninstallOnSignatureMismatch,
            StripTopDirectory = StripTopDirectory,
            Variants = Variants
        };
    }

    public string GetEffectiveTargetPath()
        => !string.IsNullOrWhiteSpace(TargetPath) ? TargetPath.Trim() : (TargetPathTemplate?.Trim() ?? string.Empty);

    public GameArtifactKind GetParsedKind()
    {
        return (Kind?.Trim().ToLowerInvariant()) switch
        {
            "apk" => GameArtifactKind.Apk,
            "mod_file" or "modfile" => GameArtifactKind.ModFile,
            "mod_zip" or "modzip" => GameArtifactKind.ModZip,
            _ => GameArtifactKind.LhfxPack
        };
    }
}

public enum GameInstallMode
{
    Auto = 0,
    InGameModManager = 1,
    Manual = 2
}

/// <summary>
/// Declarative installation steps and optional external installation instructions (Schema v3).
/// </summary>
public sealed class GameInstallSpec
{
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = string.Empty;

    [JsonPropertyName("badge")]
    public string Badge { get; set; } = string.Empty;

    [JsonPropertyName("instructions")]
    public string Instructions { get; set; } = string.Empty;

    [JsonPropertyName("steps")]
    public List<GameInstallArtifact> Steps { get; set; } = new();

    public GameInstallMode GetParsedMode()
    {
        return (Mode?.Trim().ToLowerInvariant()) switch
        {
            "in_game_mod_manager" or "in_game" or "ingame" or "mod_io" => GameInstallMode.InGameModManager,
            "manual" or "external" => GameArtifactModeManual(),
            _ => GameInstallMode.Auto
        };
    }

    private static GameInstallMode GameArtifactModeManual() => GameInstallMode.Manual;
}

/// <summary>
/// Single declarative detection rule entry in Schema v3 JSON.
/// </summary>
public sealed class GameDetectionRule
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "file";

    [JsonPropertyName("packageName")]
    public string PackageName { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("prefix")]
    public string Prefix { get; set; } = string.Empty;

    [JsonPropertyName("extension")]
    public string Extension { get; set; } = string.Empty;

    [JsonPropertyName("requiredFiles")]
    public List<string> RequiredFiles { get; set; } = new();

    [JsonPropertyName("versionRegex")]
    public string VersionRegex { get; set; } = string.Empty;

    [JsonPropertyName("jsonProperty")]
    public string JsonProperty { get; set; } = string.Empty;

    public DetectionRuleType GetParsedType()
    {
        return (Type?.Trim().ToLowerInvariant()) switch
        {
            "apk" => DetectionRuleType.Apk,
            "directory" or "dir" or "folder" => DetectionRuleType.Directory,
            "file_prefix" or "fileprefix" => DetectionRuleType.FilePrefix,
            "version_file" or "versionfile" => DetectionRuleType.VersionFile,
            "lhfxpack" or "pack" => DetectionRuleType.LhfxPack,
            _ => DetectionRuleType.File
        };
    }
}

public sealed class GameDetectionSpec
{
    [JsonPropertyName("matchMode")]
    public string MatchMode { get; set; } = "any";

    [JsonPropertyName("versionSource")]
    public string VersionSource { get; set; } = "auto";

    [JsonPropertyName("rules")]
    public List<GameDetectionRule> Rules { get; set; } = new();

    public DetectionMatchMode GetParsedMatchMode()
    {
        return string.Equals(MatchMode?.Trim(), "all", StringComparison.OrdinalIgnoreCase)
            ? DetectionMatchMode.All
            : DetectionMatchMode.Any;
    }

    public DetectionVersionSource GetParsedVersionSource()
    {
        return (VersionSource?.Trim().ToLowerInvariant()) switch
        {
            "meta" => DetectionVersionSource.Meta,
            "apk" => DetectionVersionSource.Apk,
            "file_name" or "filename" => DetectionVersionSource.FileName,
            "version_file" or "versionfile" => DetectionVersionSource.VersionFile,
            _ => DetectionVersionSource.Auto
        };
    }
}

public sealed class GameUninstallFileRule
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("fileName")]
    public string FileName { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;
}

public sealed class GameUninstallPrefixRule
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("prefix")]
    public string Prefix { get; set; } = string.Empty;

    [JsonPropertyName("safRelativeSubPath")]
    public string SafRelativeSubPath { get; set; } = string.Empty;
}

/// <summary>
/// Declarative uninstallation rules honoring protected preservePaths.
/// </summary>
public sealed class GameUninstallSpec
{
    [JsonPropertyName("uninstallApk")]
    public bool? UninstallApk { get; set; }

    [JsonPropertyName("removeLocalPack")]
    public bool RemoveLocalPack { get; set; } = true;

    [JsonPropertyName("deleteTrackedFiles")]
    public bool DeleteTrackedFiles { get; set; } = true;

    [JsonPropertyName("deleteFiles")]
    public List<GameUninstallFileRule> DeleteFiles { get; set; } = new();

    [JsonPropertyName("deletePrefixes")]
    public List<GameUninstallPrefixRule> DeletePrefixes { get; set; } = new();

    [JsonPropertyName("deleteFolders")]
    public List<string> DeleteFolders { get; set; } = new();

    [JsonPropertyName("preservePaths")]
    public List<string> PreservePaths { get; set; } = new();
}

/// <summary>
/// Status of Wine/Proton DLL overrides in <c>user.reg</c> for a catalog entry on Linux.
/// </summary>
public enum ProtonOverrideStatus
{
    NotRequired = 0,
    Configured = 1,
    NeedsApply = 2,
    PrefixMissing = 3,
    GameRunning = 4
}

/// <summary>
/// Declarative specification of a required mod loader (e.g. BepInEx, MelonLoader, UE4SS)
/// for Windows games launched through Steam Proton on Linux.
/// </summary>
public sealed class GameProtonRequiredLoaderSpec
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("detectPath")]
    public string DetectPath { get; set; } = string.Empty;

    [JsonPropertyName("pluginsPath")]
    public string? PluginsPath { get; set; }

    [JsonPropertyName("downloadUrl")]
    public string? DownloadUrl { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("targetPath")]
    public string? TargetPath { get; set; }

    [JsonPropertyName("stripTopDirectory")]
    public bool StripTopDirectory { get; set; }
}

/// <summary>
/// Declarative Steam Proton configuration inside <c>targets.pcvr</c> / <c>targets.pc</c> (Schema v3).
/// </summary>
public sealed class GameProtonSpec
{
    [JsonPropertyName("dllOverrides")]
    public List<string> DllOverrides { get; set; } = new();

    [JsonPropertyName("requiredLoader")]
    public GameProtonRequiredLoaderSpec? RequiredLoader { get; set; }
}

/// <summary>
/// Per-platform target configuration (standalone, pcvr, pc).
/// </summary>
public sealed class GamePlatformTargetSpec
{
    [JsonPropertyName("androidPackageName")]
    public string? AndroidPackageName { get; set; }

    [JsonPropertyName("launchAfterInstall")]
    public bool? LaunchAfterInstall { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("steamAppId")]
    public int? SteamAppId { get; set; }

    [JsonPropertyName("steamFolderName")]
    public string? SteamFolderName { get; set; }

    [JsonPropertyName("executableNames")]
    public List<string>? ExecutableNames { get; set; }

    [JsonPropertyName("executables")]
    public List<string>? Executables { get; set; }

    [JsonPropertyName("modLoader")]
    public string? ModLoader { get; set; }

    [JsonPropertyName("loader")]
    public string? Loader { get; set; }

    [JsonPropertyName("installPathHints")]
    public List<string>? InstallPathHints { get; set; }

    [JsonPropertyName("protonSupport")]
    public string? ProtonSupport { get; set; }

    [JsonPropertyName("externalUrl")]
    public string? ExternalUrl { get; set; }

    [JsonPropertyName("releaseUrl")]
    public string? ReleaseUrl { get; set; }

    [JsonPropertyName("modPageUrl")]
    public string? ModPageUrl { get; set; }

    [JsonPropertyName("targetScope")]
    public string? TargetScope { get; set; }

    [JsonPropertyName("detection")]
    public GameDetectionSpec? Detection { get; set; }

    [JsonPropertyName("install")]
    public GameInstallSpec? Install { get; set; }

    [JsonPropertyName("artifacts")]
    public List<GameInstallArtifact>? Artifacts { get; set; }

    [JsonPropertyName("uninstall")]
    public GameUninstallSpec? Uninstall { get; set; }

    [JsonPropertyName("requiredGameDataPaths")]
    public List<string>? RequiredGameDataPaths { get; set; }

    [JsonPropertyName("proton")]
    public GameProtonSpec? Proton { get; set; }
}

/// <summary>
/// Multi-platform target section in Schema v3: standalone, pcvr, and pc.
/// </summary>
public sealed class GamePlatformTargets
{
    [JsonPropertyName("standalone")]
    public GamePlatformTargetSpec? Standalone { get; set; }

    [JsonPropertyName("pcvr")]
    public GamePlatformTargetSpec? Pcvr { get; set; }

    [JsonPropertyName("pc")]
    public GamePlatformTargetSpec? Pc { get; set; }
}

/// <summary>
/// Single game/mod catalog entry (Schema v1, v2, and v3).
/// </summary>
public sealed class GameCatalogEntry
{
    [JsonPropertyName("schemaVersion")]
    public int? SchemaVersion { get; set; }

    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = "Community";

    [JsonPropertyName("protocols")]
    public List<string> Protocols { get; set; } = new();

    [JsonPropertyName("categories")]
    public List<string> Categories { get; set; } = new();

    [JsonPropertyName("manifestUrl")]
    public string ManifestUrl { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("releaseUrl")]
    public string ReleaseUrl { get; set; } = string.Empty;

    [JsonPropertyName("externalUrl")]
    public string ExternalUrl { get; set; } = string.Empty;

    [JsonPropertyName("modPageUrl")]
    public string ModPageUrl { get; set; } = string.Empty;

    [JsonPropertyName("packageFileName")]
    public string PackageFileName { get; set; } = string.Empty;

    [JsonPropertyName("androidPackageName")]
    public string AndroidPackageName { get; set; } = string.Empty;

    [JsonPropertyName("launchAfterInstall")]
    public bool LaunchAfterInstall { get; set; }

    [JsonPropertyName("artifacts")]
    public List<GameInstallArtifact> Artifacts { get; set; } = new();

    [JsonPropertyName("detection")]
    public GameDetectionSpec? Detection { get; set; }

    [JsonPropertyName("install")]
    public GameInstallSpec? Install { get; set; }

    [JsonPropertyName("uninstall")]
    public GameUninstallSpec? Uninstall { get; set; }

    [JsonPropertyName("requiredGameDataPaths")]
    public List<string> RequiredGameDataPaths { get; set; } = new();

    [JsonPropertyName("targets")]
    public GamePlatformTargets? Targets { get; set; }

    public GamePlatformTargetSpec? ResolveTargetSpec(CatalogTargetPlatform platform)
    {
        return platform switch
        {
            CatalogTargetPlatform.Standalone => Targets?.Standalone,
            CatalogTargetPlatform.Pcvr => Targets?.Pcvr ?? Targets?.Pc,
            CatalogTargetPlatform.Pc => Targets?.Pc ?? Targets?.Pcvr,
            CatalogTargetPlatform.DesktopAny => Targets?.Pcvr ?? Targets?.Pc,
            _ => Targets?.Standalone
        };
    }

    public IReadOnlyList<string> GetEffectiveRequiredGameDataPaths(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        var target = ResolveTargetSpec(platform);
        var source = target?.RequiredGameDataPaths is { Count: > 0 } targetPaths
            ? targetPaths
            : RequiredGameDataPaths;

        if (source == null || source.Count == 0)
            return Array.Empty<string>();

        return source
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public bool IsApplicableToStandalone() => IsApplicableTo(CatalogTargetPlatform.Standalone);

    public bool IsApplicableTo(CatalogTargetPlatform platform)
    {
        if (platform == CatalogTargetPlatform.Standalone)
        {
            if (Targets?.Standalone != null)
                return true;

            bool hasNonStandaloneTargets = Targets?.Pcvr != null || Targets?.Pc != null;

            bool hasRootStandaloneConfig =
                (Install?.Steps is { Count: > 0 }) ||
                (Artifacts is { Count: > 0 }) ||
                !string.IsNullOrWhiteSpace(DownloadUrl) ||
                !string.IsNullOrWhiteSpace(PackageFileName) ||
                !string.IsNullOrWhiteSpace(AndroidPackageName) ||
                Detection != null;

            if (Categories is { Count: > 0 })
            {
                bool explicitlyStandalone = Categories.Any(c =>
                    string.Equals(c?.Trim(), "standalone", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c?.Trim(), "quest", StringComparison.OrdinalIgnoreCase));
                if (explicitlyStandalone)
                    return true;

                bool explicitlyPcOnly = Categories.Any(c =>
                    string.Equals(c?.Trim(), "pcvr", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c?.Trim(), "pc", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c?.Trim(), "pc-flat", StringComparison.OrdinalIgnoreCase));
                if (explicitlyPcOnly && !hasRootStandaloneConfig)
                    return false;
            }

            if (hasNonStandaloneTargets && !hasRootStandaloneConfig)
                return false;

            return true;
        }

        // Desktop targets (PCVR / PC)
        if (platform == CatalogTargetPlatform.Pcvr)
        {
            if (Targets?.Pcvr != null) return true;
        }
        else if (platform == CatalogTargetPlatform.Pc)
        {
            if (Targets?.Pc != null) return true;
        }
        else if (Targets?.Pcvr != null || Targets?.Pc != null)
        {
            return true;
        }

        bool hasRootDesktopFallback =
            (Install?.Steps is { Count: > 0 }) ||
            (Artifacts is { Count: > 0 }) ||
            !string.IsNullOrWhiteSpace(DownloadUrl) ||
            !string.IsNullOrWhiteSpace(PackageFileName) ||
            Detection != null;

        if (Categories is { Count: > 0 })
        {
            bool wantsPcvr = platform is CatalogTargetPlatform.Pcvr or CatalogTargetPlatform.DesktopAny &&
                             Categories.Any(c => string.Equals(c?.Trim(), "pcvr", StringComparison.OrdinalIgnoreCase));
            bool wantsPc = platform is CatalogTargetPlatform.Pc or CatalogTargetPlatform.DesktopAny &&
                           Categories.Any(c =>
                               string.Equals(c?.Trim(), "pc", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(c?.Trim(), "pc-flat", StringComparison.OrdinalIgnoreCase));
            if (wantsPcvr || wantsPc)
                return true;

            bool explicitlyStandaloneOnly = Categories.Any(c =>
                string.Equals(c?.Trim(), "standalone", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c?.Trim(), "quest", StringComparison.OrdinalIgnoreCase));
            if (explicitlyStandaloneOnly)
                return false;
        }

        return Targets?.Standalone == null &&
               string.IsNullOrWhiteSpace(AndroidPackageName) &&
               hasRootDesktopFallback;
    }

    public string GetEffectiveAndroidPackageName(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        if (platform != CatalogTargetPlatform.Standalone)
            return string.Empty;

        if (!string.IsNullOrWhiteSpace(Targets?.Standalone?.AndroidPackageName))
            return Targets.Standalone.AndroidPackageName.Trim();
        return AndroidPackageName?.Trim() ?? string.Empty;
    }

    public bool GetEffectiveLaunchAfterInstall(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
        => ResolveTargetSpec(platform)?.LaunchAfterInstall ?? LaunchAfterInstall;

    public GameInstallSpec? GetEffectiveInstallSpec(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
        => ResolveTargetSpec(platform)?.Install ?? Install;

    public GameInstallMode GetEffectiveInstallMode(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
        => GetEffectiveInstallSpec(platform)?.GetParsedMode() ?? GameInstallMode.Auto;

    public bool IsExternalInstall(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
        => GetEffectiveInstallMode(platform) != GameInstallMode.Auto;

    public string GetEffectiveInstallInstructions(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
        => GetEffectiveInstallSpec(platform)?.Instructions?.Trim() ?? string.Empty;

    public string GetEffectiveNote(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
        => ResolveTargetSpec(platform)?.Note?.Trim() ?? string.Empty;

    public int? GetEffectiveSteamAppId(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        if (platform == CatalogTargetPlatform.Standalone)
            return null;

        var target = ResolveTargetSpec(platform);
        return target?.SteamAppId ?? Targets?.Pcvr?.SteamAppId ?? Targets?.Pc?.SteamAppId;
    }

    public string GetEffectiveSteamFolderName(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        if (platform == CatalogTargetPlatform.Standalone)
            return string.Empty;

        var target = ResolveTargetSpec(platform);
        string? name = !string.IsNullOrWhiteSpace(target?.SteamFolderName)
            ? target.SteamFolderName
            : (!string.IsNullOrWhiteSpace(Targets?.Pcvr?.SteamFolderName)
                ? Targets.Pcvr.SteamFolderName
                : Targets?.Pc?.SteamFolderName);
        return name?.Trim() ?? string.Empty;
    }

    public IReadOnlyList<string> GetEffectiveExecutableNames(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        if (platform == CatalogTargetPlatform.Standalone)
            return Array.Empty<string>();

        var target = ResolveTargetSpec(platform);
        var combined = new List<string>();

        static void AppendList(List<string> dst, IEnumerable<string>? src)
        {
            if (src == null) return;
            foreach (string raw in src)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    string trimmed = raw.Trim();
                    if (!dst.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                        dst.Add(trimmed);
                }
            }
        }

        AppendList(combined, target?.ExecutableNames);
        AppendList(combined, target?.Executables);
        return combined;
    }

    public string GetEffectiveModLoader(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        if (platform == CatalogTargetPlatform.Standalone)
            return string.Empty;

        var target = ResolveTargetSpec(platform);
        if (!string.IsNullOrWhiteSpace(target?.ModLoader))
            return target.ModLoader.Trim();
        if (!string.IsNullOrWhiteSpace(target?.Loader))
            return target.Loader.Trim();
        return string.Empty;
    }

    public IReadOnlyList<string> GetEffectiveInstallPathHints(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        if (platform == CatalogTargetPlatform.Standalone)
            return Array.Empty<string>();

        var target = ResolveTargetSpec(platform);
        if (target?.InstallPathHints is not { Count: > 0 } hints)
            return Array.Empty<string>();

        return hints
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public string GetEffectiveProtonSupport(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        if (platform == CatalogTargetPlatform.Standalone)
            return string.Empty;

        return ResolveTargetSpec(platform)?.ProtonSupport?.Trim() ?? string.Empty;
    }

    public GameProtonSpec? GetEffectiveProtonSpec(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        if (platform == CatalogTargetPlatform.Standalone)
            return null;

        return ResolveTargetSpec(platform)?.Proton;
    }

    public string GetEffectiveReleasesUrl(CatalogTargetPlatform platform = CatalogTargetPlatform.DesktopAny)
    {
        var target = ResolveTargetSpec(platform);
        string?[] explicitCandidates =
        [
            target?.ReleaseUrl,
            target?.ModPageUrl,
            target?.ExternalUrl,
            ReleaseUrl,
            ModPageUrl,
            ExternalUrl
        ];

        foreach (string? candidate in explicitCandidates)
        {
            if (TryNormalizeHttpUrl(candidate, out string normalized))
                return normalized;
        }

        if (TryDeriveGitHubReleasesUrl(ManifestUrl, out string fromManifest))
            return fromManifest;

        foreach (var artifact in GetEffectiveArtifacts(platform))
        {
            if (TryDeriveGitHubReleasesUrl(artifact.DownloadUrl, out string fromArtifact))
                return fromArtifact;
        }

        return string.Empty;
    }

    private static bool TryNormalizeHttpUrl(string? raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) &&
            (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            normalized = uri.AbsoluteUri;
            return true;
        }

        return false;
    }

    private static bool TryDeriveGitHubReleasesUrl(string? rawUrl, out string releasesUrl)
    {
        releasesUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string host = uri.Host;
        if (!string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, "raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
            return false;

        releasesUrl = $"https://github.com/{segments[0]}/{segments[1]}/releases";
        return true;
    }

    public string GetEffectiveInstallBadge(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        string? custom = GetEffectiveInstallSpec(platform)?.Badge?.Trim();
        if (!string.IsNullOrWhiteSpace(custom))
            return custom;

        return GetEffectiveInstallMode(platform) switch
        {
            GameInstallMode.InGameModManager => "IN-GAME MOD",
            GameInstallMode.Manual => "MANUAL",
            _ => string.Empty
        };
    }

    public IReadOnlyList<GameInstallArtifact> GetEffectiveArtifacts(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        var target = ResolveTargetSpec(platform);

        if (target?.Install?.Steps is { Count: > 0 } targetSteps)
            return targetSteps;

        if (target?.Artifacts is { Count: > 0 } targetArtifacts)
            return targetArtifacts;

        if (Install?.Steps is { Count: > 0 } rootSteps)
            return rootSteps;

        if (Artifacts is { Count: > 0 })
            return Artifacts;

        if (IsExternalInstall(platform))
            return Array.Empty<GameInstallArtifact>();

        string safeId = SanitizeFileName(Id);
        string fileName = string.IsNullOrWhiteSpace(PackageFileName)
            ? $"{safeId}.lhfxpack"
            : PackageFileName;

        return
        [
            new GameInstallArtifact
            {
                Kind = "lhfxpack",
                FileName = fileName,
                DownloadUrl = DownloadUrl ?? string.Empty,
                AutoActivate = true
            }
        ];
    }

    public GameDetectionSpec GetEffectiveDetectionSpec(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        var target = ResolveTargetSpec(platform);

        if (target?.Detection is { Rules.Count: > 0 } targetDetection)
            return targetDetection;

        if (Detection is { Rules.Count: > 0 })
            return Detection;

        var synthesized = new GameDetectionSpec
        {
            MatchMode = target?.Detection?.MatchMode ?? Detection?.MatchMode ?? "any",
            VersionSource = target?.Detection?.VersionSource ?? Detection?.VersionSource ?? "auto"
        };

        var artifacts = GetEffectiveArtifacts(platform);
        string pkg = GetEffectiveAndroidPackageName(platform);

        foreach (var artifact in artifacts)
        {
            var kind = artifact.GetParsedKind();
            string targetPath = artifact.GetEffectiveTargetPath();

            if (kind == GameArtifactKind.Apk && !string.IsNullOrWhiteSpace(pkg))
            {
                synthesized.Rules.Add(new GameDetectionRule
                {
                    Type = "apk",
                    PackageName = pkg
                });
            }
            else if (kind is GameArtifactKind.ModFile or GameArtifactKind.ModZip)
            {
                if (!string.IsNullOrWhiteSpace(artifact.ReplacePrefix))
                {
                    synthesized.Rules.Add(new GameDetectionRule
                    {
                        Type = "file_prefix",
                        Path = targetPath,
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        Prefix = artifact.ReplacePrefix,
                        Extension = Path.GetExtension(artifact.FileName)
                    });
                }
                else if (!string.IsNullOrWhiteSpace(artifact.FileName) && kind == GameArtifactKind.ModFile)
                {
                    synthesized.Rules.Add(new GameDetectionRule
                    {
                        Type = "file",
                        Path = targetPath,
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        FileName = artifact.FileName
                    });
                }

                if (artifact.WriteVersionMarker && !string.IsNullOrWhiteSpace(Id))
                {
                    synthesized.Rules.Add(new GameDetectionRule
                    {
                        Type = "version_file",
                        Path = targetPath,
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        FileName = GetVersionMarkerFileName(Id)
                    });
                }
            }
        }

        if (synthesized.Rules.Count == 0)
        {
            var packArtifact = artifacts.FirstOrDefault(a => a.GetParsedKind() == GameArtifactKind.LhfxPack);
            string packFile = !string.IsNullOrWhiteSpace(packArtifact?.FileName)
                ? packArtifact.FileName
                : (!string.IsNullOrWhiteSpace(PackageFileName)
                    ? PackageFileName
                    : $"{SanitizeFileName(Id)}.lhfxpack");

            synthesized.Rules.Add(new GameDetectionRule
            {
                Type = "lhfxpack",
                FileName = packFile
            });
        }

        return synthesized;
    }

    public GameUninstallSpec GetEffectiveUninstallSpec(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        var raw = ResolveTargetSpec(platform)?.Uninstall ?? Uninstall;
        var artifacts = GetEffectiveArtifacts(platform);
        bool installsApk = platform == CatalogTargetPlatform.Standalone &&
                           artifacts.Any(a => a.GetParsedKind() == GameArtifactKind.Apk);

        var spec = new GameUninstallSpec
        {
            UninstallApk = raw?.UninstallApk ?? installsApk,
            RemoveLocalPack = raw?.RemoveLocalPack ?? true,
            DeleteTrackedFiles = raw?.DeleteTrackedFiles ?? true,
            DeleteFiles = raw?.DeleteFiles != null ? new List<GameUninstallFileRule>(raw.DeleteFiles) : new(),
            DeletePrefixes = raw?.DeletePrefixes != null ? new List<GameUninstallPrefixRule>(raw.DeletePrefixes) : new(),
            DeleteFolders = raw?.DeleteFolders != null ? new List<string>(raw.DeleteFolders) : new(),
            PreservePaths = raw?.PreservePaths != null ? new List<string>(raw.PreservePaths) : new()
        };

        if (spec.DeletePrefixes.Count == 0)
        {
            foreach (var artifact in artifacts)
            {
                if (artifact.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip &&
                    !string.IsNullOrWhiteSpace(artifact.ReplacePrefix))
                {
                    spec.DeletePrefixes.Add(new GameUninstallPrefixRule
                    {
                        Path = artifact.GetEffectiveTargetPath(),
                        SafRelativeSubPath = artifact.SafRelativeSubPath,
                        Prefix = artifact.ReplacePrefix
                    });
                }
            }
        }

        return spec;
    }

    public bool RequiresSignatureMismatchUninstallNotice(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        return platform == CatalogTargetPlatform.Standalone &&
               GetEffectiveArtifacts(platform).Any(a =>
                   a.GetParsedKind() == GameArtifactKind.Apk && a.RequiresUninstallOnSignatureMismatch);
    }

    public bool UsesModFoldersOrSaf(CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        if (IsExternalInstall(platform))
            return false;

        if (GetEffectiveArtifacts(platform).Any(a => a.GetParsedKind() is GameArtifactKind.ModFile or GameArtifactKind.ModZip))
            return true;

        var detection = GetEffectiveDetectionSpec(platform);
        return detection.Rules.Any(r =>
            r.GetParsedType() is DetectionRuleType.File or DetectionRuleType.FilePrefix or DetectionRuleType.VersionFile
            && (!string.IsNullOrWhiteSpace(r.SafRelativeSubPath) || platform != CatalogTargetPlatform.Standalone));
    }

    public static string GetVersionMarkerFileName(string gameId)
        => $".lh_mod_{SanitizeFileName(gameId)}.version";

    public static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "game_pack";
        var chars = raw.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
        return new string(chars).ToLowerInvariant();
    }

    public static string SanitizeSingleFileName(string? raw, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            string normalized = raw.Trim().Replace('\\', '/');
            string fileName = Path.GetFileName(normalized);
            if (!string.IsNullOrWhiteSpace(fileName) &&
                fileName != "." &&
                fileName != ".." &&
                !fileName.Contains('/') &&
                !fileName.Contains('\\'))
            {
                return fileName;
            }
        }
        return fallback;
    }

    public void ResolveRelativeUrls(string? baseManifestUrl)
    {
        if (string.IsNullOrWhiteSpace(baseManifestUrl) ||
            !Uri.TryCreate(baseManifestUrl.Trim(), UriKind.Absolute, out var baseUri))
        {
            return;
        }

        ManifestUrl = ResolveSingleUrl(baseUri, ManifestUrl);
        DownloadUrl = ResolveSingleUrl(baseUri, DownloadUrl);
        ReleaseUrl = ResolveSingleUrl(baseUri, ReleaseUrl);
        ExternalUrl = ResolveSingleUrl(baseUri, ExternalUrl);
        ModPageUrl = ResolveSingleUrl(baseUri, ModPageUrl);

        static void ResolveList(Uri b, IEnumerable<GameInstallArtifact>? list)
        {
            if (list == null) return;
            foreach (var a in list)
            {
                a.DownloadUrl = ResolveSingleUrl(b, a.DownloadUrl);
                if (a.Variants != null)
                {
                    foreach (var v in a.Variants)
                    {
                        if (v != null)
                            v.DownloadUrl = ResolveSingleUrl(b, v.DownloadUrl);
                    }
                }
            }
        }

        static void ResolveTarget(Uri b, GamePlatformTargetSpec? spec)
        {
            if (spec == null) return;
            spec.ReleaseUrl = ResolveOptionalUrl(b, spec.ReleaseUrl);
            spec.ExternalUrl = ResolveOptionalUrl(b, spec.ExternalUrl);
            spec.ModPageUrl = ResolveOptionalUrl(b, spec.ModPageUrl);
            if (spec.Proton?.RequiredLoader != null)
            {
                spec.Proton.RequiredLoader.DownloadUrl = ResolveOptionalUrl(b, spec.Proton.RequiredLoader.DownloadUrl);
            }
            ResolveList(b, spec.Install?.Steps);
            ResolveList(b, spec.Artifacts);
        }

        ResolveList(baseUri, Artifacts);
        ResolveList(baseUri, Install?.Steps);
        ResolveTarget(baseUri, Targets?.Standalone);
        ResolveTarget(baseUri, Targets?.Pcvr);
        ResolveTarget(baseUri, Targets?.Pc);
    }

    private static string? ResolveOptionalUrl(Uri baseUri, string? rawUrl)
        => string.IsNullOrWhiteSpace(rawUrl) ? rawUrl : ResolveSingleUrl(baseUri, rawUrl);

    private static string ResolveSingleUrl(Uri baseUri, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return string.Empty;
        string trimmed = rawUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out _)) return trimmed;
        return Uri.TryCreate(baseUri, trimmed, out var combined) ? combined.AbsoluteUri : trimmed;
    }
}

public sealed class GameCatalogEnvelope
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 3;

    [JsonPropertyName("games")]
    public List<GameCatalogEntry> Games { get; set; } = new();

    public static List<GameCatalogEntry> ParseCatalogJson(string json, string? sourceUrl = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<GameCatalogEntry>();
        string trimmed = json.TrimStart();

        if (trimmed.StartsWith('['))
        {
            var list = JsonSerializer.Deserialize<List<GameCatalogEntry>>(trimmed, JsonOptions) ?? new List<GameCatalogEntry>();
            foreach (var e in list) e.ResolveRelativeUrls(sourceUrl);
            return list;
        }

        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            return new List<GameCatalogEntry>();

        if (doc.RootElement.TryGetProperty("games", out var gamesEl) && gamesEl.ValueKind == JsonValueKind.Array)
        {
            var envelope = JsonSerializer.Deserialize<GameCatalogEnvelope>(trimmed, JsonOptions);
            var entries = envelope?.Games ?? new List<GameCatalogEntry>();
            foreach (var e in entries) e.ResolveRelativeUrls(sourceUrl);
            return entries;
        }

        if (doc.RootElement.TryGetProperty("id", out _))
        {
            var single = JsonSerializer.Deserialize<GameCatalogEntry>(trimmed, JsonOptions);
            if (single != null && !string.IsNullOrWhiteSpace(single.Id))
            {
                single.ResolveRelativeUrls(sourceUrl);
                return [single];
            }
        }

        return new List<GameCatalogEntry>();
    }

    public static GameCatalogEntry? ParseSingleManifestJson(string json, string? manifestUrl = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var entry = JsonSerializer.Deserialize<GameCatalogEntry>(json, JsonOptions);
        if (entry == null) return null;
        entry.ResolveRelativeUrls(manifestUrl);
        return entry;
    }
}

public sealed class InstalledGameMeta
{
    public string Id { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string LocalPackPath { get; set; } = string.Empty;
    public string InstalledTargetFolder { get; set; } = string.Empty;
    public List<string> InstalledArtifactFiles { get; set; } = new();
    public List<string> AppliedProtonDllOverrides { get; set; } = new();
    public string InstalledApkVersion { get; set; } = string.Empty;
    public DateTime InstalledUtc { get; set; } = DateTime.UtcNow;
}

public sealed record RuleMatchResult(
    DetectionRuleType RuleType,
    bool Matched,
    string? ExtractedVersion = null,
    string? MatchedLocation = null);

public sealed record GameInstallDetectionSnapshot(
    InstalledGameMeta? Meta,
    bool MetaPackExists,
    bool AnyTrackedArtifactExists,
    string? SystemApkVersion,
    IReadOnlyList<RuleMatchResult> RuleResults,
    bool StorageAccessRestricted = false,
    string? ResolvedGameRoot = null,
    string? RuntimeBadge = null,
    string? ProtonPrefixPath = null,
    string? GameVersionWarning = null,
    bool IsAutoDetected = false,
    bool CanLaunchDesktopGame = false,
    ProtonOverrideStatus ProtonOverrideStatus = ProtonOverrideStatus.NotRequired,
    string? ProtonLaunchOptionFallback = null,
    string? MissingModLoaderWarning = null);

public sealed record GameInstallEvaluation(
    GameDownloadStatus Status,
    bool IsInstalled,
    string EffectiveInstalledVersion,
    string DetectionSummary,
    bool StorageAccessRestricted,
    IReadOnlyList<string>? MissingGameDataPaths = null,
    string? ResolvedGameRoot = null,
    string? RuntimeBadge = null,
    string? ProtonPrefixPath = null,
    string? GameVersionWarning = null,
    bool IsAutoDetected = false,
    bool CanLaunchDesktopGame = false,
    ProtonOverrideStatus ProtonOverrideStatus = ProtonOverrideStatus.NotRequired,
    string? ProtonLaunchOptionFallback = null,
    string? MissingModLoaderWarning = null);
