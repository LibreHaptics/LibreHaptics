// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Core.Services;

/// <summary>
/// Pure declarative evaluator for installation state, update checks, button labels,
/// preservePaths deletion guards, and APK signature mismatch messages (zero OS UI dependencies).
/// </summary>
public static class GameInstallEvaluator
{
    private static readonly string[] ProtectedSystemRoots =
    [
        "/",
        "/sdcard",
        "/storage",
        "/storage/emulated",
        "/storage/emulated/0",
        "/sdcard/Android",
        "/sdcard/Android/data",
        "/sdcard/Android/obb",
        "/storage/emulated/0/Android",
        "/storage/emulated/0/Android/data",
        "/storage/emulated/0/Android/obb",
        "/bin",
        "/boot",
        "/dev",
        "/etc",
        "/home",
        "/lib",
        "/lib64",
        "/opt",
        "/proc",
        "/root",
        "/run",
        "/sbin",
        "/sys",
        "/usr",
        "/var",
        "/var/home",
        "/mnt",
        "/media",
        "/tmp",
        "/Applications",
        "/System",
        "/Users",
        "C:",
        "C:/Windows",
        "C:/Program Files",
        "C:/Program Files (x86)",
        "C:/ProgramData",
        "C:/Users"
    ];

    public static GameInstallEvaluation Evaluate(
        GameCatalogEntry entry,
        GameInstallDetectionSnapshot snapshot,
        CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (entry.IsExternalInstall(platform))
        {
            return new GameInstallEvaluation(
                GameDownloadStatus.NotDownloaded,
                IsInstalled: false,
                EffectiveInstalledVersion: string.Empty,
                DetectionSummary: string.Empty,
                StorageAccessRestricted: false,
                ResolvedGameRoot: snapshot.ResolvedGameRoot,
                RuntimeBadge: snapshot.RuntimeBadge,
                ProtonPrefixPath: snapshot.ProtonPrefixPath,
                GameVersionWarning: snapshot.GameVersionWarning,
                IsAutoDetected: snapshot.IsAutoDetected,
                CanLaunchDesktopGame: snapshot.CanLaunchDesktopGame,
                ProtonOverrideStatus: snapshot.ProtonOverrideStatus,
                ProtonLaunchOptionFallback: snapshot.ProtonLaunchOptionFallback,
                MissingModLoaderWarning: snapshot.MissingModLoaderWarning);
        }

        var detectionSpec = entry.GetEffectiveDetectionSpec(platform);
        var matchMode = detectionSpec.GetParsedMatchMode();
        var versionSource = detectionSpec.GetParsedVersionSource();

        bool rulesMatched = false;
        if (snapshot.RuleResults.Count > 0)
        {
            rulesMatched = matchMode == DetectionMatchMode.All
                ? snapshot.RuleResults.All(r => r.Matched)
                : snapshot.RuleResults.Any(r => r.Matched);
        }

        bool metaHasPhysicalEvidence = snapshot.Meta != null &&
                                       (snapshot.MetaPackExists ||
                                        snapshot.AnyTrackedArtifactExists ||
                                        (entry.GetEffectiveArtifacts(platform).Any(a => a.GetParsedKind() == GameArtifactKind.Apk) &&
                                         !string.IsNullOrWhiteSpace(snapshot.SystemApkVersion)));

        bool isInstalled = rulesMatched || metaHasPhysicalEvidence;
        if (!isInstalled)
        {
            return new GameInstallEvaluation(
                GameDownloadStatus.NotDownloaded,
                IsInstalled: false,
                EffectiveInstalledVersion: string.Empty,
                DetectionSummary: string.Empty,
                StorageAccessRestricted: snapshot.StorageAccessRestricted,
                ResolvedGameRoot: snapshot.ResolvedGameRoot,
                RuntimeBadge: snapshot.RuntimeBadge,
                ProtonPrefixPath: snapshot.ProtonPrefixPath,
                GameVersionWarning: snapshot.GameVersionWarning,
                IsAutoDetected: snapshot.IsAutoDetected,
                CanLaunchDesktopGame: snapshot.CanLaunchDesktopGame,
                ProtonOverrideStatus: snapshot.ProtonOverrideStatus,
                ProtonLaunchOptionFallback: snapshot.ProtonLaunchOptionFallback,
                MissingModLoaderWarning: snapshot.MissingModLoaderWarning);
        }

        string effectiveVersion = ResolveEffectiveInstalledVersion(entry, snapshot, versionSource, metaHasPhysicalEvidence, platform);
        string remoteVersion = ResolveEffectiveRemoteVersion(entry, platform);

        bool updateAvailable = !string.IsNullOrWhiteSpace(effectiveVersion) &&
                               GameVersionComparer.IsRemoteNewer(remoteVersion, effectiveVersion);

        var status = updateAvailable
            ? GameDownloadStatus.UpdateAvailable
            : GameDownloadStatus.Downloaded;

        string summary = BuildDetectionSummary(snapshot, effectiveVersion);

        return new GameInstallEvaluation(
            status,
            IsInstalled: true,
            EffectiveInstalledVersion: effectiveVersion,
            DetectionSummary: summary,
            StorageAccessRestricted: snapshot.StorageAccessRestricted,
            ResolvedGameRoot: snapshot.ResolvedGameRoot,
            RuntimeBadge: snapshot.RuntimeBadge,
            ProtonPrefixPath: snapshot.ProtonPrefixPath,
            GameVersionWarning: snapshot.GameVersionWarning,
            IsAutoDetected: snapshot.IsAutoDetected,
            CanLaunchDesktopGame: snapshot.CanLaunchDesktopGame,
            ProtonOverrideStatus: snapshot.ProtonOverrideStatus,
            ProtonLaunchOptionFallback: snapshot.ProtonLaunchOptionFallback,
            MissingModLoaderWarning: snapshot.MissingModLoaderWarning);
    }

    public static string FormatPrimaryActionLabel(GameDownloadStatus status, string? remoteVersion)
    {
        return status switch
        {
            GameDownloadStatus.NotDownloaded => "Install",
            GameDownloadStatus.UpdateAvailable => string.IsNullOrWhiteSpace(remoteVersion)
                ? "Update"
                : $"Update to {GameVersionComparer.FormatDisplayVersion(remoteVersion)}",
            _ => "Reinstall"
        };
    }

    public static IReadOnlyList<string> FindMissingGameDataPaths(
        GameCatalogEntry entry,
        Func<string, bool>? pathExists = null,
        CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone,
        string? baseRoot = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var required = entry.GetEffectiveRequiredGameDataPaths(platform);
        if (required.Count == 0)
            return Array.Empty<string>();

        Func<string, bool> check = pathExists ?? (static p =>
        {
            try
            {
                return Directory.Exists(p) || File.Exists(p);
            }
            catch
            {
                return false;
            }
        });

        string? normalizedRoot = !string.IsNullOrWhiteSpace(baseRoot) ? baseRoot.Trim() : null;
        var missing = new List<string>();
        foreach (string path in required)
        {
            string probePath = path;
            if (!Path.IsPathRooted(path) && !string.IsNullOrEmpty(normalizedRoot))
            {
                string candidate = Path.Combine(normalizedRoot, path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
                if (check(candidate) || pathExists != null)
                {
                    probePath = candidate;
                }
                else
                {
                    probePath = Desktop.SteamLibraryLocator.ResolveRelativeCaseInsensitive(normalizedRoot, path) ?? candidate;
                }
            }

            if (!check(probePath))
            {
                missing.Add(path);
            }
        }
        return missing;
    }

    public static bool IsApkSignatureMismatchError(int packageInstallerStatus, string? statusMessage)
    {
        if (packageInstallerStatus == 5) return true;
        if (string.IsNullOrWhiteSpace(statusMessage)) return false;

        return statusMessage.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) ||
               statusMessage.Contains("signatures do not match", StringComparison.OrdinalIgnoreCase) ||
               statusMessage.Contains("SIGNATURE", StringComparison.OrdinalIgnoreCase) ||
               statusMessage.Contains("UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase);
    }

    public static string BuildSignatureMismatchMessage(
        GameCatalogEntry entry,
        CatalogTargetPlatform platform = CatalogTargetPlatform.Standalone)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var uninstallSpec = entry.GetEffectiveUninstallSpec(platform);
        var preserved = uninstallSpec.PreservePaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (preserved.Count > 0)
        {
            string joined = string.Join(", ", preserved);
            return $"APK signature mismatch for {entry.Name} (installed build was signed with a different key, e.g. SideQuest). " +
                   $"Click \"Uninstall\", then click \"Install\" again — your data and saves in {joined} will remain untouched.";
        }

        return $"APK signature mismatch for {entry.Name} (installed build comes from a different source). " +
               $"Click \"Uninstall\" to remove the previous version, then click \"Install\".";
    }

    public static bool IsSafeDeletionPath(
        string? candidatePath,
        IEnumerable<string>? preservePaths,
        string? forbiddenExactRoot = null)
    {
        if (string.IsNullOrWhiteSpace(candidatePath)) return false;

        string normalized = NormalizePath(candidatePath);
        if (string.IsNullOrEmpty(normalized)) return false;

        bool isUnc = normalized.StartsWith("//", StringComparison.Ordinal);
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == "..")) return false;

        if (isUnc && segments.Length < 3) return false;
        if (segments.Length == 1 && segments[0].Length == 2 && segments[0][1] == ':') return false;

        foreach (string sysRoot in ProtectedSystemRoots)
        {
            if (string.Equals(normalized, NormalizePath(sysRoot), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        string userHome = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!string.IsNullOrEmpty(userHome) &&
            string.Equals(normalized, userHome, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (segments.Length < 2) return false;

        string lastSeg = segments[^1];
        if (string.Equals(lastSeg, "steamapps", StringComparison.OrdinalIgnoreCase) ||
            (segments.Length >= 2 &&
             string.Equals(segments[^2], "steamapps", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(lastSeg, "common", StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(lastSeg, ".minecraft", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(forbiddenExactRoot))
        {
            string normalizedForbidden = NormalizePath(forbiddenExactRoot);
            if (!string.IsNullOrEmpty(normalizedForbidden) &&
                IsSameOrSubPath(normalizedForbidden, normalized))
            {
                return false;
            }
        }

        if (preservePaths != null)
        {
            foreach (string rawPreserve in preservePaths)
            {
                string preserved = NormalizePath(rawPreserve);
                if (string.IsNullOrEmpty(preserved)) continue;

                if (IsSameOrSubPath(normalized, preserved) || IsSameOrSubPath(preserved, normalized))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string cleaned = path.Trim().Replace('\\', '/');
        bool isUnc = cleaned.StartsWith("//", StringComparison.Ordinal);

        while (cleaned.Contains("//", StringComparison.Ordinal))
            cleaned = cleaned.Replace("//", "/", StringComparison.Ordinal);

        if (isUnc)
            cleaned = "/" + cleaned;

        if (cleaned.StartsWith("/storage/emulated/0/", StringComparison.OrdinalIgnoreCase))
            cleaned = "/sdcard/" + cleaned["/storage/emulated/0/".Length..];
        else if (string.Equals(cleaned, "/storage/emulated/0", StringComparison.OrdinalIgnoreCase))
            cleaned = "/sdcard";

        if (cleaned.Length > 2 || (!isUnc && cleaned.Length > 1))
            cleaned = cleaned.TrimEnd('/');

        return cleaned;
    }

    private static bool IsSameOrSubPath(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return true;
        return path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveEffectiveRemoteVersion(GameCatalogEntry entry, CatalogTargetPlatform platform)
    {
        if (!string.IsNullOrWhiteSpace(entry.Version))
            return GameVersionComparer.NormalizeRaw(entry.Version);

        string? artifactVer = entry.GetEffectiveArtifacts(platform)
            .Select(a => a.Version)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return GameVersionComparer.NormalizeRaw(artifactVer);
    }

    private static string ResolveEffectiveInstalledVersion(
        GameCatalogEntry entry,
        GameInstallDetectionSnapshot snapshot,
        DetectionVersionSource source,
        bool metaHasPhysicalEvidence,
        CatalogTargetPlatform platform)
    {
        string? versionFromVersionFile = snapshot.RuleResults
            .FirstOrDefault(r => r.Matched && r.RuleType == DetectionRuleType.VersionFile && !string.IsNullOrWhiteSpace(r.ExtractedVersion))
            ?.ExtractedVersion;

        string? versionFromFileName = snapshot.RuleResults
            .FirstOrDefault(r => r.Matched && r.RuleType is DetectionRuleType.FilePrefix or DetectionRuleType.File && !string.IsNullOrWhiteSpace(r.ExtractedVersion))
            ?.ExtractedVersion;

        bool hasApkRuleOrStep =
            snapshot.RuleResults.Any(r => r.Matched && r.RuleType == DetectionRuleType.Apk) ||
            entry.GetEffectiveArtifacts(platform).Any(a => a.GetParsedKind() == GameArtifactKind.Apk);

        string? versionFromApk = hasApkRuleOrStep && !string.IsNullOrWhiteSpace(snapshot.SystemApkVersion)
            ? GameVersionComparer.NormalizeRaw(snapshot.SystemApkVersion)
            : null;

        bool apkChangedExternally = snapshot.Meta != null &&
                                    hasApkRuleOrStep &&
                                    !string.IsNullOrWhiteSpace(snapshot.Meta.InstalledApkVersion) &&
                                    !string.IsNullOrWhiteSpace(snapshot.SystemApkVersion) &&
                                    GameVersionComparer.Compare(snapshot.Meta.InstalledApkVersion, snapshot.SystemApkVersion) != 0;

        string? versionFromMeta = metaHasPhysicalEvidence &&
                                  !apkChangedExternally &&
                                  !string.IsNullOrWhiteSpace(snapshot.Meta?.Version)
            ? GameVersionComparer.NormalizeRaw(snapshot.Meta.Version)
            : null;

        return source switch
        {
            DetectionVersionSource.Meta => versionFromMeta ?? versionFromVersionFile ?? versionFromFileName ?? versionFromApk ?? string.Empty,
            DetectionVersionSource.Apk => versionFromApk ?? versionFromMeta ?? versionFromVersionFile ?? versionFromFileName ?? string.Empty,
            DetectionVersionSource.FileName => versionFromFileName ?? versionFromVersionFile ?? versionFromMeta ?? versionFromApk ?? string.Empty,
            DetectionVersionSource.VersionFile => versionFromVersionFile ?? versionFromFileName ?? versionFromMeta ?? versionFromApk ?? string.Empty,
            _ => versionFromMeta ?? versionFromVersionFile ?? versionFromFileName ?? versionFromApk ?? string.Empty
        };
    }

    private static string BuildDetectionSummary(GameInstallDetectionSnapshot snapshot, string effectiveVersion)
    {
        var parts = new List<string>();
        foreach (var r in snapshot.RuleResults)
        {
            if (!r.Matched) continue;
            string loc = !string.IsNullOrWhiteSpace(r.MatchedLocation)
                ? r.MatchedLocation
                : r.RuleType.ToString();
            if (!parts.Contains(loc, StringComparer.OrdinalIgnoreCase))
                parts.Add(loc);
        }

        if (parts.Count == 0 && snapshot.MetaPackExists)
            parts.Add(".lhfxpack profile");

        string joined = string.Join(" + ", parts);
        if (string.IsNullOrEmpty(joined)) return string.Empty;

        return string.IsNullOrWhiteSpace(effectiveVersion)
            ? $"Detected: {joined}"
            : $"Detected: {joined} ({GameVersionComparer.FormatDisplayVersion(effectiveVersion)})";
    }
}
