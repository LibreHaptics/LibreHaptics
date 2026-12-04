using LibreHaptics.Player.Quest.Models;

namespace LibreHaptics.Player.Quest.Services;

/// <summary>
/// Czysty, w 100% deklaratywny ewaluator stanu instalacji, aktualizacji, etykiet przycisków,
/// ochrony <c>preservePaths</c> oraz komunikatów konfliktu podpisu APK (bez zależności Androida, testowalny na <c>net8.0</c>).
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
        "/storage/emulated/0/Android/obb"
    ];

    /// <summary>
    /// Ewaluuje stan instalacji i dostępności aktualizacji wyłącznie na podstawie reguł JSON wpisu <paramref name="entry"/>
    /// oraz wyników skanu urządzenia <paramref name="snapshot"/>.
    /// </summary>
    public static GameInstallEvaluation Evaluate(GameCatalogEntry entry, GameInstallDetectionSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(snapshot);

        // Tryb zewnętrzny (np. in-game mod manager / mod.io): Player Lite nie zarządza instalacją plików moda
        // i nie powinien mylić wersji APK samej gry z wersją moda.
        if (entry.IsExternalInstall())
        {
            return new GameInstallEvaluation(
                GameDownloadStatus.NotDownloaded,
                IsInstalled: false,
                EffectiveInstalledVersion: string.Empty,
                DetectionSummary: string.Empty,
                StorageAccessRestricted: false);
        }

        var detectionSpec = entry.GetEffectiveDetectionSpec();
        var matchMode = detectionSpec.GetParsedMatchMode();
        var versionSource = detectionSpec.GetParsedVersionSource();

        bool rulesMatched = false;
        if (snapshot.RuleResults.Count > 0)
        {
            rulesMatched = matchMode == DetectionMatchMode.All
                ? snapshot.RuleResults.All(r => r.Matched)
                : snapshot.RuleResults.Any(r => r.Matched);
        }

        // Czy .meta.json nadal ma oparcie w realnych plikach/APK na urządzeniu?
        bool metaHasPhysicalEvidence = snapshot.Meta != null &&
                                       (snapshot.MetaPackExists ||
                                        snapshot.AnyTrackedArtifactExists ||
                                        (entry.GetEffectiveArtifacts().Any(a => a.GetParsedKind() == GameArtifactKind.Apk) &&
                                         !string.IsNullOrWhiteSpace(snapshot.SystemApkVersion)));

        bool isInstalled = rulesMatched || metaHasPhysicalEvidence;
        if (!isInstalled)
        {
            return new GameInstallEvaluation(
                GameDownloadStatus.NotDownloaded,
                IsInstalled: false,
                EffectiveInstalledVersion: string.Empty,
                DetectionSummary: string.Empty,
                StorageAccessRestricted: snapshot.StorageAccessRestricted);
        }

        string effectiveVersion = ResolveEffectiveInstalledVersion(entry, snapshot, versionSource, metaHasPhysicalEvidence);
        string remoteVersion = ResolveEffectiveRemoteVersion(entry);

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
            StorageAccessRestricted: snapshot.StorageAccessRestricted);
    }

    /// <summary>
    /// Formats the primary action button label: <c>Install</c> / <c>Reinstall</c> / <c>Update to vX.Y.Z</c>.
    /// </summary>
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

    /// <summary>
    /// Weryfikuje obecność opcjonalnych wymaganych katalogów/plików oryginalnej gry (<c>requiredGameDataPaths</c>).
    /// Zwraca listę brakujących ścieżek (pusta lista = wszystkie wymagane zasoby istnieją lub brak wymagań).
    /// </summary>
    public static IReadOnlyList<string> FindMissingGameDataPaths(
        GameCatalogEntry entry,
        Func<string, bool>? pathExists = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var required = entry.GetEffectiveRequiredGameDataPaths();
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

        var missing = new List<string>();
        foreach (string path in required)
        {
            if (!check(path))
            {
                missing.Add(path);
            }
        }
        return missing;
    }

    /// <summary>
    /// Detects whether an Android PackageInstaller error indicates an APK signature mismatch.
    /// </summary>
    public static bool IsApkSignatureMismatchError(int packageInstallerStatus, string? statusMessage)
    {
        // PackageInstallStatus.FailureConflict == 5
        if (packageInstallerStatus == 5) return true;
        if (string.IsNullOrWhiteSpace(statusMessage)) return false;

        return statusMessage.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) ||
               statusMessage.Contains("signatures do not match", StringComparison.OrdinalIgnoreCase) ||
               statusMessage.Contains("SIGNATURE", StringComparison.OrdinalIgnoreCase) ||
               statusMessage.Contains("UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Builds a clear signature mismatch notice explicitly listing protected <c>preservePaths</c>.
    /// </summary>
    public static string BuildSignatureMismatchMessage(GameCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var uninstallSpec = entry.GetEffectiveUninstallSpec();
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

    /// <summary>
    /// Weryfikuje, czy ścieżka może być bezpiecznie usunięta podczas deinstalacji moda:
    /// blokuje katalogi systemowe/główne, traversal (<c>..</c>) oraz wszystko objęte listą <paramref name="preservePaths"/>.
    /// </summary>
    public static bool IsSafeDeletionPath(string? candidatePath, IEnumerable<string>? preservePaths)
    {
        if (string.IsNullOrWhiteSpace(candidatePath)) return false;

        string normalized = NormalizePath(candidatePath);
        if (string.IsNullOrEmpty(normalized)) return false;

        // Odrzuć traversal '..'
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == "..")) return false;

        // Odrzuć chronione katalogi systemowe / root
        foreach (string sysRoot in ProtectedSystemRoots)
        {
            if (string.Equals(normalized, NormalizePath(sysRoot), StringComparison.OrdinalIgnoreCase))
                return false;
        }

        // Wymagaj co najmniej głębokości podkatalogu (np. /sdcard/<katalog>/<plik>)
        if (segments.Length < 2) return false;

        if (preservePaths != null)
        {
            foreach (string rawPreserve in preservePaths)
            {
                string preserved = NormalizePath(rawPreserve);
                if (string.IsNullOrEmpty(preserved)) continue;

                // Zablokuj jeśli candidate == preserved, leży WEWNĄTRZ preserved, LUB jest nadrzędnym katalogiem preserved!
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
        while (cleaned.Contains("//", StringComparison.Ordinal))
            cleaned = cleaned.Replace("//", "/", StringComparison.Ordinal);

        // Ujednolić /storage/emulated/0 → /sdcard do porównań ochronnych
        if (cleaned.StartsWith("/storage/emulated/0/", StringComparison.OrdinalIgnoreCase))
            cleaned = "/sdcard/" + cleaned["/storage/emulated/0/".Length..];
        else if (string.Equals(cleaned, "/storage/emulated/0", StringComparison.OrdinalIgnoreCase))
            cleaned = "/sdcard";

        if (cleaned.Length > 1)
            cleaned = cleaned.TrimEnd('/');

        return cleaned;
    }

    private static bool IsSameOrSubPath(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return true;
        return path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveEffectiveRemoteVersion(GameCatalogEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Version))
            return GameVersionComparer.NormalizeRaw(entry.Version);

        string? artifactVer = entry.GetEffectiveArtifacts()
            .Select(a => a.Version)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return GameVersionComparer.NormalizeRaw(artifactVer);
    }

    private static string ResolveEffectiveInstalledVersion(
        GameCatalogEntry entry,
        GameInstallDetectionSnapshot snapshot,
        DetectionVersionSource source,
        bool metaHasPhysicalEvidence)
    {
        string? versionFromVersionFile = snapshot.RuleResults
            .FirstOrDefault(r => r.Matched && r.RuleType == DetectionRuleType.VersionFile && !string.IsNullOrWhiteSpace(r.ExtractedVersion))
            ?.ExtractedVersion;

        string? versionFromFileName = snapshot.RuleResults
            .FirstOrDefault(r => r.Matched && r.RuleType is DetectionRuleType.FilePrefix or DetectionRuleType.File && !string.IsNullOrWhiteSpace(r.ExtractedVersion))
            ?.ExtractedVersion;

        bool hasApkRuleOrStep =
            snapshot.RuleResults.Any(r => r.Matched && r.RuleType == DetectionRuleType.Apk) ||
            entry.GetEffectiveArtifacts().Any(a => a.GetParsedKind() == GameArtifactKind.Apk);

        string? versionFromApk = hasApkRuleOrStep && !string.IsNullOrWhiteSpace(snapshot.SystemApkVersion)
            ? GameVersionComparer.NormalizeRaw(snapshot.SystemApkVersion)
            : null;

        // Sprawdź, czy .meta.json nie jest nieaktualne względem ręcznie podmienionego APK w systemie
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
