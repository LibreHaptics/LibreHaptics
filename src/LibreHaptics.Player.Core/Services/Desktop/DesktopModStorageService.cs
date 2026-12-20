// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text.Json;
using System.Text.RegularExpressions;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Core.Services.Desktop;

/// <summary>
/// Pure filesystem storage, detection, safe atomic installation, and 5-step uninstallation
/// engine for PCVR and flat PC mods (Steam, Proton, Flatpak, Minecraft launchers, or custom folders).
/// </summary>
public static class DesktopModStorageService
{
    public static string? ResolveEffectiveGameRoot(
        GameCatalogEntry entry,
        CatalogTargetPlatform platform,
        string? configuredFolder,
        SteamGameInstallation? steamGame,
        MinecraftInstanceInfo? minecraftInstance,
        out bool isAutoDetected,
        out string? runtimeBadge,
        out string? protonPrefixPath)
    {
        ArgumentNullException.ThrowIfNull(entry);

        bool isMinecraft = DesktopKnownGameHints.IsMinecraftEntry(entry, platform);

        if (!string.IsNullOrWhiteSpace(configuredFolder))
        {
            isAutoDetected = false;
            string customFull = Path.GetFullPath(configuredFolder.Trim());

            if (isMinecraft)
            {
                var customMc = MinecraftInstanceLocator.InspectCustomFolder(customFull);
                runtimeBadge = customMc?.RuntimeBadge ?? "CUSTOM";
                protonPrefixPath = null;
                return customFull;
            }

            if (steamGame != null &&
                string.Equals(
                    GameInstallEvaluator.NormalizePath(customFull),
                    GameInstallEvaluator.NormalizePath(steamGame.GameDirectory),
                    StringComparison.OrdinalIgnoreCase))
            {
                runtimeBadge = steamGame.RuntimeBadge;
                protonPrefixPath = steamGame.ProtonPrefixPath;
            }
            else
            {
                runtimeBadge = steamGame?.RuntimeBadge ?? "CUSTOM";
                protonPrefixPath = steamGame?.ProtonPrefixPath;
            }

            return customFull;
        }

        if (isMinecraft && minecraftInstance != null)
        {
            isAutoDetected = true;
            runtimeBadge = minecraftInstance.RuntimeBadge;
            protonPrefixPath = null;
            return minecraftInstance.RootDirectory;
        }

        if (steamGame != null)
        {
            isAutoDetected = true;
            runtimeBadge = steamGame.RuntimeBadge;
            protonPrefixPath = steamGame.ProtonPrefixPath;
            return steamGame.GameDirectory;
        }

        isAutoDetected = false;
        runtimeBadge = null;
        protonPrefixPath = null;
        return null;
    }

    /// <summary>
    /// Anchors a catalog-relative subpath onto <paramref name="gameRoot"/> while deduplicating
    /// trailing overlapping segments (e.g. picking <c>.../mods</c> directly when <c>targetPath</c> is <c>mods</c>)
    /// and matching existing directory casing case-insensitively on Linux.
    /// </summary>
    public static string ResolveAnchoredDirectory(string gameRoot, string? rawCatalogSubPath, bool resolveExistingSegments = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameRoot);

        string rootFull = Path.GetFullPath(gameRoot.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(rawCatalogSubPath))
            return rootFull;

        string subNorm = rawCatalogSubPath.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(subNorm))
            return rootFull;

        if (Path.IsPathRooted(rawCatalogSubPath.Trim()) || subNorm.Contains(':'))
            throw new InvalidDataException($"Absolute targetPath is not permitted inside Desktop mod manifests: '{rawCatalogSubPath}'.");

        string[] subSegments = subNorm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in subSegments)
        {
            if (seg == "..")
                throw new InvalidDataException($"Path traversal is not permitted in catalog subpath: '{rawCatalogSubPath}'.");
        }

        string[] rootSegments = GameInstallEvaluator.NormalizePath(rootFull)
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        int overlap = FindSuffixPrefixOverlap(rootSegments, subSegments);
        string current = rootFull;

        for (int i = overlap; i < subSegments.Length; i++)
        {
            string seg = subSegments[i];
            if (seg == ".")
                continue;

            if (resolveExistingSegments && Directory.Exists(current))
            {
                string? existing = SteamLibraryLocator.FindExistingSubDirectoryCaseInsensitive(current, seg);
                if (existing != null)
                {
                    current = existing;
                    continue;
                }
            }

            current = Path.Combine(current, seg);
        }

        string resolvedFull = Path.GetFullPath(current);
        ModArchiveExtractor.EnsureNoSymlinkEscape(resolvedFull, rootFull);
        return resolvedFull;
    }

    public static GameInstallDetectionSnapshot InspectGameDetection(
        string packsStorageDir,
        GameCatalogEntry entry,
        InstalledGameMeta? meta,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        SteamGameInstallation? steamGame = null,
        MinecraftInstanceInfo? minecraftInstance = null,
        Func<bool>? isGameRunning = null,
        bool? overrideIsLinux = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        bool isLinux = overrideIsLinux ?? OperatingSystem.IsLinux();

        string? resolvedRoot = ResolveEffectiveGameRoot(
            entry,
            platform,
            configuredFolder,
            steamGame,
            minecraftInstance,
            out bool isAutoDetected,
            out string? runtimeBadge,
            out string? protonPrefixPath);

        string defaultPackName = $"{GameCatalogEntry.SanitizeFileName(entry.Id)}.lhfxpack";
        string entryPackFileName = GameCatalogEntry.SanitizeSingleFileName(entry.PackageFileName, defaultPackName);
        string effectivePackPath = !string.IsNullOrWhiteSpace(meta?.LocalPackPath)
            ? meta.LocalPackPath
            : (!string.IsNullOrWhiteSpace(packsStorageDir) ? Path.Combine(packsStorageDir, entryPackFileName) : string.Empty);

        bool metaPackExists = !string.IsNullOrWhiteSpace(effectivePackPath) && File.Exists(effectivePackPath);
        bool anyTrackedArtifactExists = meta?.InstalledArtifactFiles?.Any(path =>
            !string.IsNullOrWhiteSpace(path) && File.Exists(path)) ?? false;

        var detectionSpec = entry.GetEffectiveDetectionSpec(platform);
        var ruleResults = new List<RuleMatchResult>(detectionSpec.Rules.Count);
        string? detectedModFileName = null;

        foreach (var rule in detectionSpec.Rules)
        {
            var ruleType = rule.GetParsedType();
            if (ruleType == DetectionRuleType.LhfxPack)
            {
                string packName = string.IsNullOrWhiteSpace(rule.FileName)
                    ? entryPackFileName
                    : GameCatalogEntry.SanitizeSingleFileName(rule.FileName, entryPackFileName);
                string candidate = !string.IsNullOrWhiteSpace(packsStorageDir) ? Path.Combine(packsStorageDir, packName) : string.Empty;
                bool exists = !string.IsNullOrEmpty(candidate) && File.Exists(candidate);
                ruleResults.Add(new RuleMatchResult(
                    ruleType,
                    exists,
                    MatchedLocation: exists ? packName : null));
                continue;
            }

            if (string.IsNullOrWhiteSpace(resolvedRoot) || !Directory.Exists(resolvedRoot))
            {
                ruleResults.Add(new RuleMatchResult(ruleType, false));
                continue;
            }

            ruleResults.Add(EvaluateFilesystemRule(resolvedRoot, rule, ruleType, ref detectedModFileName));
        }

        string? versionWarning = null;
        if (DesktopKnownGameHints.IsMinecraftEntry(entry, platform))
        {
            var inspectedMc = !string.IsNullOrWhiteSpace(configuredFolder)
                ? MinecraftInstanceLocator.InspectCustomFolder(configuredFolder)
                : minecraftInstance;

            versionWarning = MinecraftInstanceLocator.EvaluateVersionCompatibility(
                entry,
                platform,
                inspectedMc,
                detectedModFileName ?? meta?.InstalledArtifactFiles?.FirstOrDefault());
        }

        bool canLaunchDesktop = DesktopKnownGameHints.GetEffectiveSteamAppId(entry, platform) is > 0 &&
                                (steamGame != null || (!string.IsNullOrWhiteSpace(resolvedRoot) && Directory.Exists(resolvedRoot)));

        ProtonOverrideStatus protonOverrideStatus = ProtonOverrideStatus.NotRequired;
        string? protonLaunchOptionFallback = null;
        string? missingModLoaderWarning = null;

        if (isLinux && steamGame?.UsesProton == true)
        {
            var protonSpec = entry.GetEffectiveProtonSpec(platform);
            if (protonSpec?.RequiredLoader != null &&
                !string.IsNullOrWhiteSpace(protonSpec.RequiredLoader.DetectPath) &&
                !string.IsNullOrWhiteSpace(resolvedRoot) &&
                Directory.Exists(resolvedRoot))
            {
                string detectPath = protonSpec.RequiredLoader.DetectPath.Trim();
                bool loaderPresent = false;
                try
                {
                    string? foundLoader = SteamLibraryLocator.ResolveRelativeCaseInsensitive(resolvedRoot, detectPath);
                    if (foundLoader != null && (File.Exists(foundLoader) || Directory.Exists(foundLoader)))
                    {
                        ModArchiveExtractor.EnsureNoSymlinkEscape(foundLoader, resolvedRoot);
                        loaderPresent = true;
                    }
                }
                catch
                {
                    loaderPresent = false;
                }

                if (!loaderPresent)
                {
                    string loaderName = string.IsNullOrWhiteSpace(protonSpec.RequiredLoader.Name)
                        ? "Required mod loader"
                        : protonSpec.RequiredLoader.Name.Trim();
                    missingModLoaderWarning =
                        $"Required mod loader '{loaderName}' not found (missing '{detectPath}'). Install it before launching.";
                }
            }

            if (protonSpec?.DllOverrides is { Count: > 0 } rawDlls)
            {
                var inspect = ProtonPrefixRegistryService.InspectOverrides(protonPrefixPath, rawDlls, isGameRunning);
                protonOverrideStatus = inspect.Status;
                protonLaunchOptionFallback = string.IsNullOrWhiteSpace(inspect.LaunchOptionFallback)
                    ? null
                    : inspect.LaunchOptionFallback;
            }
        }

        return new GameInstallDetectionSnapshot(
            Meta: meta,
            MetaPackExists: metaPackExists,
            AnyTrackedArtifactExists: anyTrackedArtifactExists,
            SystemApkVersion: null,
            RuleResults: ruleResults,
            StorageAccessRestricted: false,
            ResolvedGameRoot: resolvedRoot,
            RuntimeBadge: runtimeBadge,
            ProtonPrefixPath: protonPrefixPath,
            GameVersionWarning: versionWarning,
            IsAutoDetected: isAutoDetected,
            CanLaunchDesktopGame: canLaunchDesktop,
            ProtonOverrideStatus: protonOverrideStatus,
            ProtonLaunchOptionFallback: protonLaunchOptionFallback,
            MissingModLoaderWarning: missingModLoaderWarning);
    }

    public static async Task<ModInstallResult> InstallModArtifactAsync(
        GameCatalogEntry entry,
        GameInstallArtifact artifact,
        string localArtifactPath,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        SteamGameInstallation? steamGame = null,
        MinecraftInstanceInfo? minecraftInstance = null,
        CancellationToken ct = default,
        Func<bool>? isGameRunning = null,
        bool? overrideIsLinux = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(artifact);
        bool isLinux = overrideIsLinux ?? OperatingSystem.IsLinux();

        if (string.IsNullOrWhiteSpace(localArtifactPath) || !File.Exists(localArtifactPath))
        {
            return new ModInstallResult(
                false,
                false,
                false,
                string.Empty,
                Array.Empty<string>(),
                "Downloaded mod file is missing on disk.");
        }

        string? resolvedRoot = ResolveEffectiveGameRoot(
            entry,
            platform,
            configuredFolder,
            steamGame,
            minecraftInstance,
            out _,
            out _,
            out _);

        if (string.IsNullOrWhiteSpace(resolvedRoot) || !Directory.Exists(resolvedRoot))
        {
            return new ModInstallResult(
                Success: false,
                NeedsSafFolderSelection: true,
                NeedsAllFilesPermission: false,
                TargetFolderDisplay: string.Empty,
                InstalledFiles: Array.Empty<string>(),
                ErrorMessage: $"Could not auto-detect game folder for {entry.Name}. Select the game folder to continue.");
        }

        // Defensive SHA-256 verification before modifying any game files
        if (!string.IsNullOrWhiteSpace(artifact.Sha256))
        {
            bool valid = await ModArchiveExtractor.VerifySha256Async(localArtifactPath, artifact.Sha256, ct).ConfigureAwait(false);
            if (!valid)
            {
                return new ModInstallResult(
                    false,
                    false,
                    false,
                    resolvedRoot,
                    Array.Empty<string>(),
                    $"SHA-256 verification failed for '{Path.GetFileName(localArtifactPath)}'.");
            }
        }

        string rootFull = Path.GetFullPath(resolvedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var uninstallSpec = entry.GetEffectiveUninstallSpec(platform);
        var preservePaths = AnchorPreservePaths(rootFull, uninstallSpec.PreservePaths);

        string targetDir;
        try
        {
            targetDir = ResolveAnchoredDirectory(rootFull, artifact.GetEffectiveTargetPath());
            ModArchiveExtractor.EnsureNoSymlinkEscape(targetDir, rootFull);
        }
        catch (Exception ex)
        {
            return new ModInstallResult(false, false, false, rootFull, Array.Empty<string>(), ex.Message);
        }

        var kind = artifact.GetParsedKind();
        var installedFiles = new List<string>();

        try
        {
            if (kind == GameArtifactKind.ModZip)
            {
                // Pre-validate archive BEFORE removing any previous replacePrefix files
                _ = ModArchiveExtractor.ValidateArchive(localArtifactPath, stripTopDirectory: artifact.StripTopDirectory);

                Directory.CreateDirectory(targetDir);
                DeletePrefixedFilesInDirectory(targetDir, rootFull, artifact.ReplacePrefix, preservePaths);

                var extracted = ModArchiveExtractor.ExtractSafeToDirectory(
                    localArtifactPath,
                    targetDir,
                    stripTopDirectory: artifact.StripTopDirectory);
                installedFiles.AddRange(extracted);
            }
            else
            {
                Directory.CreateDirectory(targetDir);
                ModArchiveExtractor.EnsureNoSymlinkEscape(targetDir, rootFull);

                string safeFile = GameCatalogEntry.SanitizeSingleFileName(
                    artifact.FileName,
                    Path.GetFileName(localArtifactPath));
                string destFile = Path.Combine(targetDir, safeFile);
                ModArchiveExtractor.EnsureNoSymlinkEscape(destFile, rootFull);

                string tempDest = destFile + ".lh_tmp_" + Guid.NewGuid().ToString("N");
                try
                {
                    await using (var src = new FileStream(localArtifactPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                    await using (var dst = new FileStream(tempDest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                    }

                    // Delete previous prefix matches (including old versions of the same mod) after copy succeeds
                    DeletePrefixedFilesInDirectory(targetDir, rootFull, artifact.ReplacePrefix, preservePaths, excludePath: destFile);
                    ModArchiveExtractor.MoveAtomicallyWithLockMessage(tempDest, destFile);
                    installedFiles.Add(destFile);
                }
                catch
                {
                    try { if (File.Exists(tempDest)) File.Delete(tempDest); } catch { }
                    throw;
                }
            }

            if (artifact.WriteVersionMarker && !string.IsNullOrWhiteSpace(entry.Id))
            {
                string markerName = GameCatalogEntry.GetVersionMarkerFileName(entry.Id);
                string markerPath = Path.Combine(targetDir, markerName);
                ModArchiveExtractor.EnsureNoSymlinkEscape(markerPath, rootFull);

                string markerTmp = markerPath + ".lh_tmp_" + Guid.NewGuid().ToString("N");
                try
                {
                    await File.WriteAllTextAsync(markerTmp, entry.Version?.Trim() ?? "1.0.0", ct).ConfigureAwait(false);
                    ModArchiveExtractor.MoveAtomicallyWithLockMessage(markerTmp, markerPath);
                    installedFiles.Add(markerPath);
                }
                catch
                {
                    try { if (File.Exists(markerTmp)) File.Delete(markerTmp); } catch { }
                    throw;
                }
            }

            IReadOnlyList<string>? appliedProtonOverrides = null;
            ProtonOverrideStatus protonOverrideStatus = ProtonOverrideStatus.NotRequired;
            string? protonNotice = null;

            if (isLinux && steamGame?.UsesProton == true)
            {
                var protonSpec = entry.GetEffectiveProtonSpec(platform);
                var normalizedDlls = ProtonPrefixRegistryService.NormalizeDllNames(protonSpec?.DllOverrides);
                if (normalizedDlls.Count > 0)
                {
                    if (!string.IsNullOrWhiteSpace(steamGame.ProtonPrefixPath))
                    {
                        var applyRes = ProtonPrefixRegistryService.ApplyOverrides(
                            steamGame.ProtonPrefixPath,
                            normalizedDlls,
                            isGameRunning);
                        appliedProtonOverrides = applyRes.NewlyAdded;
                        protonOverrideStatus = applyRes.Status;
                        protonNotice = applyRes.Status == ProtonOverrideStatus.Configured ? null : applyRes.Message;
                    }
                    else
                    {
                        string fallback = ProtonPrefixRegistryService.BuildLaunchOptionFallback(normalizedDlls);
                        protonOverrideStatus = ProtonOverrideStatus.PrefixMissing;
                        protonNotice =
                            $"Proton prefix not found (launch the game once through Proton first). Steam Launch Options fallback: {fallback}";
                    }
                }
            }

            return new ModInstallResult(
                Success: true,
                NeedsSafFolderSelection: false,
                NeedsAllFilesPermission: false,
                TargetFolderDisplay: rootFull,
                InstalledFiles: installedFiles,
                AppliedProtonDllOverrides: appliedProtonOverrides,
                ProtonOverrideStatus: protonOverrideStatus,
                ProtonNoticeMessage: protonNotice);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ModInstallResult(
                Success: false,
                NeedsSafFolderSelection: false,
                NeedsAllFilesPermission: false,
                TargetFolderDisplay: rootFull,
                InstalledFiles: installedFiles,
                ErrorMessage: ex.Message);
        }
    }

    public static Task<ModUninstallResult> UninstallModArtifactsAsync(
        GameCatalogEntry entry,
        InstalledGameMeta? existingMeta,
        string? configuredFolder,
        CatalogTargetPlatform platform,
        SteamGameInstallation? steamGame = null,
        MinecraftInstanceInfo? minecraftInstance = null,
        CancellationToken ct = default,
        Func<bool>? isGameRunning = null,
        bool? overrideIsLinux = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ct.ThrowIfCancellationRequested();
        bool isLinux = overrideIsLinux ?? OperatingSystem.IsLinux();

        string? resolvedRoot = ResolveEffectiveGameRoot(
            entry,
            platform,
            configuredFolder,
            steamGame,
            minecraftInstance,
            out _,
            out _,
            out string? protonPrefixPath);

        if (string.IsNullOrWhiteSpace(resolvedRoot) && !string.IsNullOrWhiteSpace(existingMeta?.InstalledTargetFolder))
            resolvedRoot = existingMeta.InstalledTargetFolder;

        string? rootFull = !string.IsNullOrWhiteSpace(resolvedRoot)
            ? Path.GetFullPath(resolvedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : null;

        var uninstallSpec = entry.GetEffectiveUninstallSpec(platform);
        var preservePaths = rootFull != null
            ? AnchorPreservePaths(rootFull, uninstallSpec.PreservePaths)
            : uninstallSpec.PreservePaths;

        int deletedCount = 0;
        int skippedProtected = 0;
        var warnings = new List<string>();
        var deletedTracker = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void TryDeleteFileGuarded(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return;

            string full = Path.GetFullPath(filePath);
            if (!GameInstallEvaluator.IsSafeDeletionPath(full, preservePaths, rootFull))
            {
                skippedProtected++;
                return;
            }

            if (rootFull != null && IsInsideOrSameDir(full, rootFull))
            {
                try
                {
                    ModArchiveExtractor.EnsureNoSymlinkEscape(full, rootFull);
                }
                catch (Exception ex)
                {
                    skippedProtected++;
                    if (warnings.Count < 3) warnings.Add(ex.Message);
                    return;
                }
            }

            if (!File.Exists(full))
                return;

            if (!deletedTracker.Add(full))
                return;

            try
            {
                File.Delete(full);
                deletedCount++;
            }
            catch (IOException ex) when (ModArchiveExtractor.IsFileInUseException(ex))
            {
                warnings.Add($"Could not delete '{Path.GetFileName(full)}' because it is in use by a running game. Close the game and retry.");
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not delete '{Path.GetFileName(full)}': {ex.Message}");
            }
        }

        // Step 1: Delete tracked artifact files from InstalledGameMeta
        if (uninstallSpec.DeleteTrackedFiles && existingMeta?.InstalledArtifactFiles != null)
        {
            foreach (string tracked in existingMeta.InstalledArtifactFiles)
            {
                ct.ThrowIfCancellationRequested();
                TryDeleteFileGuarded(tracked);
            }
        }

        // Step 2: Delete explicit deleteFiles rules
        if (rootFull != null)
        {
            foreach (var fileRule in uninstallSpec.DeleteFiles)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string dir = ResolveAnchoredDirectory(rootFull, fileRule.Path);
                    string safeName = GameCatalogEntry.SanitizeSingleFileName(fileRule.FileName, string.Empty);
                    if (string.IsNullOrEmpty(safeName)) continue;

                    string? found = SteamLibraryLocator.FindExistingFileCaseInsensitive(dir, safeName);
                    if (found != null) TryDeleteFileGuarded(found);
                }
                catch
                {
                    skippedProtected++;
                }
            }

            // Step 3: Delete prefix matches from deletePrefixes (and synthesized replacePrefix rules)
            foreach (var prefixRule in uninstallSpec.DeletePrefixes)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(prefixRule.Prefix))
                    continue;

                try
                {
                    string dir = ResolveAnchoredDirectory(rootFull, prefixRule.Path);
                    if (!Directory.Exists(dir)) continue;

                    ModArchiveExtractor.EnsureNoSymlinkEscape(dir, rootFull);
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        string name = Path.GetFileName(file);
                        if (name.StartsWith(prefixRule.Prefix.Trim(), StringComparison.OrdinalIgnoreCase))
                            TryDeleteFileGuarded(file);
                    }
                }
                catch (Exception ex)
                {
                    skippedProtected++;
                    if (warnings.Count < 3) warnings.Add(ex.Message);
                }
            }

            // Step 4: Delete explicit deleteFolders rules (strictly rejecting root/protected/preservePaths)
            foreach (string rawFolder in uninstallSpec.DeleteFolders)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawFolder))
                {
                    skippedProtected++;
                    continue;
                }

                try
                {
                    string candidateFolder = ResolveAnchoredDirectory(rootFull, rawFolder);
                    if (!GameInstallEvaluator.IsSafeDeletionPath(candidateFolder, preservePaths, rootFull))
                    {
                        skippedProtected++;
                        continue;
                    }

                    ModArchiveExtractor.EnsureNoSymlinkEscape(candidateFolder, rootFull);
                    if (Directory.Exists(candidateFolder))
                    {
                        DeleteDirectorySafeRecursive(candidateFolder, rootFull, preservePaths, ref deletedCount, ref skippedProtected, warnings);
                    }
                }
                catch (Exception ex)
                {
                    skippedProtected++;
                    if (warnings.Count < 3) warnings.Add(ex.Message);
                }
            }

            // Step 5: Remove LibreHaptics version marker(s) inside artifact target directories
            string markerName = !string.IsNullOrWhiteSpace(entry.Id)
                ? GameCatalogEntry.GetVersionMarkerFileName(entry.Id)
                : string.Empty;
            if (!string.IsNullOrEmpty(markerName))
            {
                foreach (var artifact in entry.GetEffectiveArtifacts(platform))
                {
                    if (artifact.GetParsedKind() is not (GameArtifactKind.ModFile or GameArtifactKind.ModZip))
                        continue;

                    try
                    {
                        string dir = ResolveAnchoredDirectory(rootFull, artifact.GetEffectiveTargetPath());
                        string? found = SteamLibraryLocator.FindExistingFileCaseInsensitive(dir, markerName);
                        if (found != null) TryDeleteFileGuarded(found);
                    }
                    catch
                    {
                    }
                }
            }
        }

        // Step 6: Safely revert Proton DLL overrides added by LibreHaptics (respecting shared loaders)
        if (isLinux &&
            existingMeta?.AppliedProtonDllOverrides is { Count: > 0 } appliedOverrides &&
            !string.IsNullOrWhiteSpace(protonPrefixPath) &&
            (steamGame == null || steamGame.UsesProton))
        {
            var protonSpec = entry.GetEffectiveProtonSpec(platform);
            bool sharedLoaderStillInUse = false;
            string? pluginsRelPath = protonSpec?.RequiredLoader?.PluginsPath?.Trim();

            if (!string.IsNullOrWhiteSpace(pluginsRelPath) && rootFull != null)
            {
                try
                {
                    string pluginsDir = ResolveAnchoredDirectory(rootFull, pluginsRelPath);
                    if (Directory.Exists(pluginsDir))
                    {
                        ModArchiveExtractor.EnsureNoSymlinkEscape(pluginsDir, rootFull);
                        sharedLoaderStillInUse = Directory
                            .EnumerateFiles(pluginsDir, "*", SearchOption.AllDirectories)
                            .Any(path => !Path.GetFileName(path).Contains(".lh_tmp_", StringComparison.OrdinalIgnoreCase));
                    }
                }
                catch
                {
                    // Err on the side of keeping shared overrides if inspection fails
                    sharedLoaderStillInUse = true;
                }
            }

            if (sharedLoaderStillInUse)
            {
                string keptList = string.Join(", ", ProtonPrefixRegistryService.NormalizeDllNames(appliedOverrides));
                warnings.Add(
                    $"Kept Proton DLL override(s) ({keptList}) because other mods remain in '{pluginsRelPath}'.");
            }
            else
            {
                var removeRes = ProtonPrefixRegistryService.RemoveOverrides(
                    protonPrefixPath,
                    appliedOverrides,
                    isGameRunning);
                if (!string.IsNullOrWhiteSpace(removeRes.WarningMessage))
                {
                    warnings.Add(removeRes.WarningMessage);
                }
            }
        }

        string? warningMsg = warnings.Count > 0 ? string.Join(" ", warnings.Distinct()) : null;
        return Task.FromResult(new ModUninstallResult(deletedCount, skippedProtected, warningMsg));
    }

    private static void DeleteDirectorySafeRecursive(
        string dir,
        string rootFull,
        IEnumerable<string> preservePaths,
        ref int deletedCount,
        ref int skippedProtected,
        List<string> warnings)
    {
        if (!GameInstallEvaluator.IsSafeDeletionPath(dir, preservePaths, rootFull))
        {
            skippedProtected++;
            return;
        }

        ModArchiveExtractor.EnsureNoSymlinkEscape(dir, rootFull);

        foreach (string file in Directory.EnumerateFiles(dir))
        {
            if (!GameInstallEvaluator.IsSafeDeletionPath(file, preservePaths, rootFull))
            {
                skippedProtected++;
                continue;
            }

            ModArchiveExtractor.EnsureNoSymlinkEscape(file, rootFull);
            try
            {
                File.Delete(file);
                deletedCount++;
            }
            catch (IOException ex) when (ModArchiveExtractor.IsFileInUseException(ex))
            {
                warnings.Add($"Could not delete '{Path.GetFileName(file)}' because it is locked by a running game. Close the game and retry.");
            }
            catch (Exception ex)
            {
                warnings.Add($"Could not delete '{Path.GetFileName(file)}': {ex.Message}");
            }
        }

        foreach (string subDir in Directory.EnumerateDirectories(dir))
        {
            DeleteDirectorySafeRecursive(subDir, rootFull, preservePaths, ref deletedCount, ref skippedProtected, warnings);
        }

        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, recursive: false);
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not remove folder '{Path.GetFileName(dir)}': {ex.Message}");
        }
    }

    private static void DeletePrefixedFilesInDirectory(
        string targetDir,
        string gameRoot,
        string? replacePrefix,
        IEnumerable<string> preservePaths,
        string? excludePath = null)
    {
        if (string.IsNullOrWhiteSpace(replacePrefix) || !Directory.Exists(targetDir))
            return;

        string prefix = replacePrefix.Trim();
        ModArchiveExtractor.EnsureNoSymlinkEscape(targetDir, gameRoot);

        foreach (string existing in Directory.EnumerateFiles(targetDir))
        {
            if (!string.IsNullOrEmpty(excludePath) &&
                string.Equals(Path.GetFullPath(existing), Path.GetFullPath(excludePath), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string name = Path.GetFileName(existing);
            if (name.Contains(".lh_tmp_", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!GameInstallEvaluator.IsSafeDeletionPath(existing, preservePaths, gameRoot))
                continue;

            ModArchiveExtractor.EnsureNoSymlinkEscape(existing, gameRoot);
            try
            {
                File.Delete(existing);
            }
            catch (IOException ex) when (ModArchiveExtractor.IsFileInUseException(ex))
            {
                throw new IOException(
                    $"Cannot replace '{name}' because it is locked by a running game. Close the game and try again.",
                    ex);
            }
        }
    }

    private static RuleMatchResult EvaluateFilesystemRule(
        string gameRoot,
        GameDetectionRule rule,
        DetectionRuleType ruleType,
        ref string? detectedModFileName)
    {
        string ruleDir;
        try
        {
            ruleDir = ResolveAnchoredDirectory(gameRoot, rule.Path);
        }
        catch
        {
            return new RuleMatchResult(ruleType, false);
        }

        switch (ruleType)
        {
            case DetectionRuleType.File:
            {
                string safeName = GameCatalogEntry.SanitizeSingleFileName(rule.FileName, string.Empty);
                if (string.IsNullOrEmpty(safeName))
                    return new RuleMatchResult(ruleType, false);

                string? found = SteamLibraryLocator.FindExistingFileCaseInsensitive(ruleDir, safeName);
                if (found == null)
                    return new RuleMatchResult(ruleType, false);

                string actualName = Path.GetFileName(found);
                detectedModFileName ??= actualName;
                string? extracted = TryExtractVersionByRegex(actualName, rule.VersionRegex);
                return new RuleMatchResult(ruleType, true, extracted, actualName);
            }

            case DetectionRuleType.Directory:
            {
                if (!Directory.Exists(ruleDir))
                    return new RuleMatchResult(ruleType, false);

                foreach (string req in rule.RequiredFiles)
                {
                    if (string.IsNullOrWhiteSpace(req)) continue;
                    string? found = SteamLibraryLocator.ResolveRelativeCaseInsensitive(ruleDir, req.Trim());
                    if (found == null || !File.Exists(found))
                        return new RuleMatchResult(ruleType, false);
                }

                return new RuleMatchResult(ruleType, true, MatchedLocation: Path.GetFileName(ruleDir));
            }

            case DetectionRuleType.FilePrefix:
            {
                if (!Directory.Exists(ruleDir))
                    return new RuleMatchResult(ruleType, false);

                string prefix = rule.Prefix?.Trim() ?? string.Empty;
                string ext = rule.Extension?.Trim() ?? string.Empty;
                string? bestFile = null;
                string? bestVersion = null;

                foreach (string file in Directory.EnumerateFiles(ruleDir))
                {
                    string name = Path.GetFileName(file);
                    if (!string.IsNullOrEmpty(prefix) && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrEmpty(ext) && !name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string? candidateVer = TryExtractVersionByRegex(name, rule.VersionRegex);
                    if (bestFile == null ||
                        (!string.IsNullOrWhiteSpace(candidateVer) &&
                         (string.IsNullOrWhiteSpace(bestVersion) || GameVersionComparer.Compare(candidateVer, bestVersion) > 0)))
                    {
                        bestFile = name;
                        bestVersion = candidateVer;
                    }
                }

                if (bestFile == null)
                    return new RuleMatchResult(ruleType, false);

                detectedModFileName ??= bestFile;
                return new RuleMatchResult(ruleType, true, bestVersion, bestFile);
            }

            case DetectionRuleType.VersionFile:
            {
                string safeName = GameCatalogEntry.SanitizeSingleFileName(rule.FileName, string.Empty);
                if (string.IsNullOrEmpty(safeName))
                    return new RuleMatchResult(ruleType, false);

                string? found = SteamLibraryLocator.FindExistingFileCaseInsensitive(ruleDir, safeName);
                if (found == null || !ValveVdfParser.TryReadBoundedText(found, ValveVdfParser.MaxAppManifestBytes, out string content))
                    return new RuleMatchResult(ruleType, false);

                string? extracted = ExtractVersionFromVersionFileContent(content, rule.JsonProperty);
                return new RuleMatchResult(
                    ruleType,
                    Matched: !string.IsNullOrWhiteSpace(extracted),
                    ExtractedVersion: extracted,
                    MatchedLocation: Path.GetFileName(found));
            }

            default:
                return new RuleMatchResult(ruleType, false);
        }
    }

    private static string? ExtractVersionFromVersionFileContent(string content, string? jsonProperty)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        if (!string.IsNullOrWhiteSpace(jsonProperty))
        {
            try
            {
                using var doc = JsonDocument.Parse(content);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, jsonProperty.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            string? raw = prop.Value.ValueKind == JsonValueKind.String
                                ? prop.Value.GetString()
                                : prop.Value.ToString();
                            return string.IsNullOrWhiteSpace(raw) ? null : GameVersionComparer.NormalizeRaw(raw);
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
            return null;
        }

        string trimmed = content.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : GameVersionComparer.NormalizeRaw(trimmed);
    }

    private static string? TryExtractVersionByRegex(string fileName, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;

        try
        {
            var m = Regex.Match(fileName, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            if (m.Success)
            {
                string raw = m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
                return GameVersionComparer.NormalizeRaw(raw);
            }
        }
        catch
        {
        }

        return null;
    }

    private static List<string> AnchorPreservePaths(string gameRoot, IEnumerable<string>? rawPreservePaths)
    {
        var list = new List<string>
        {
            Path.Combine(gameRoot, "saves"),
            Path.Combine(gameRoot, "Saves")
        };

        if (rawPreservePaths != null)
        {
            foreach (string raw in rawPreservePaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string trimmed = raw.Trim();
                if (Path.IsPathRooted(trimmed))
                {
                    list.Add(trimmed);
                    continue;
                }

                try
                {
                    list.Add(ResolveAnchoredDirectory(gameRoot, trimmed, resolveExistingSegments: false));
                }
                catch
                {
                }
            }
        }

        return list;
    }

    private static int FindSuffixPrefixOverlap(string[] rootSegments, string[] subSegments)
    {
        int maxOverlap = Math.Min(rootSegments.Length, subSegments.Length);
        for (int len = maxOverlap; len >= 1; len--)
        {
            bool match = true;
            for (int i = 0; i < len; i++)
            {
                if (!string.Equals(rootSegments[rootSegments.Length - len + i], subSegments[i], StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return len;
        }
        return 0;
    }

    private static bool IsInsideOrSameDir(string path, string rootFull)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string r = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(p, r, cmp) || p.StartsWith(r + Path.DirectorySeparatorChar, cmp);
    }
}
