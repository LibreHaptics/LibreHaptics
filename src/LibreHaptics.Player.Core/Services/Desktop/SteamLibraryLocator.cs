// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Core.Services.Desktop;

public enum SteamInstallKind
{
    Native = 0,
    Flatpak = 1,
    Snap = 2,
    Windows = 3
}

public sealed record SteamLibraryRoot(
    string SteamRootPath,
    string SteamAppsPath,
    SteamInstallKind Kind,
    IReadOnlyCollection<int> ManifestListedAppIds);

public sealed record SteamGameInstallation(
    int AppId,
    string Name,
    string GameDirectory,
    string SteamAppsPath,
    SteamInstallKind Kind,
    string? ProtonPrefixPath,
    bool UsesProton,
    string RuntimeBadge);

public sealed record SteamDiscoveryOptions(
    string? HomeDirectory = null,
    string? ProgramFilesX86 = null,
    Func<IEnumerable<string>>? ExtraSteamRootsProvider = null,
    IReadOnlyList<(string Path, SteamInstallKind Kind)>? ExplicitCandidateRoots = null,
    bool? OverrideIsWindows = null,
    bool? OverrideIsLinux = null);

/// <summary>
/// Discovers Steam libraries (Windows Registry/standard, Linux native, Flatpak Steam, Snap Steam),
/// canonicalizes symlinked Steam roots (<c>~/.steam/steam</c>), and locates games and Proton prefixes.
/// </summary>
public static class SteamLibraryLocator
{
    public static IReadOnlyList<SteamLibraryRoot> DiscoverLibraries(SteamDiscoveryOptions? options = null)
    {
        options ??= new SteamDiscoveryOptions();
        bool isWindows = options.OverrideIsWindows ?? (!options.OverrideIsLinux.HasValue && OperatingSystem.IsWindows());
        bool isLinux = options.OverrideIsLinux ?? (!options.OverrideIsWindows.HasValue && OperatingSystem.IsLinux());

        var candidates = new List<(string Path, SteamInstallKind Kind)>();

        if (options.ExplicitCandidateRoots != null)
        {
            candidates.AddRange(options.ExplicitCandidateRoots);
        }
        else
        {
            if (options.ExtraSteamRootsProvider != null)
            {
                try
                {
                    foreach (string root in options.ExtraSteamRootsProvider())
                    {
                        if (!string.IsNullOrWhiteSpace(root))
                            candidates.Add((root, isWindows ? SteamInstallKind.Windows : SteamInstallKind.Native));
                    }
                }
                catch
                {
                }
            }

            if (isWindows)
            {
                string pf86 = options.ProgramFilesX86 ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrWhiteSpace(pf86))
                    candidates.Add((Path.Combine(pf86, "Steam"), SteamInstallKind.Windows));

                candidates.Add((@"C:\Program Files (x86)\Steam", SteamInstallKind.Windows));
                candidates.Add((@"C:\Program Files\Steam", SteamInstallKind.Windows));
            }
            else if (isLinux)
            {
                string home = options.HomeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    // Prefer real targets before symlinks so Native canonical root wins cleanly when symlinked
                    candidates.Add((Path.Combine(home, ".local", "share", "Steam"), SteamInstallKind.Native));
                    candidates.Add((Path.Combine(home, ".steam", "debian-installation"), SteamInstallKind.Native));
                    candidates.Add((Path.Combine(home, ".steam", "steam"), SteamInstallKind.Native));
                    candidates.Add((Path.Combine(home, ".steam", "root"), SteamInstallKind.Native));

                    candidates.Add((Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"), SteamInstallKind.Flatpak));
                    candidates.Add((Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", "data", "Steam"), SteamInstallKind.Flatpak));
                    candidates.Add((Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".steam", "steam"), SteamInstallKind.Flatpak));

                    candidates.Add((Path.Combine(home, "snap", "steam", "common", ".local", "share", "Steam"), SteamInstallKind.Snap));
                    candidates.Add((Path.Combine(home, "snap", "steam", "common", ".steam", "steam"), SteamInstallKind.Snap));
                }
            }
        }

        var comparer = StringComparer.OrdinalIgnoreCase;
        var seenSteamApps = new Dictionary<string, SteamLibraryRoot>(comparer);
        var discoveredOrder = new List<string>();

        foreach (var (rawRoot, defaultKind) in candidates)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;

            string? canonicalRoot = TryResolveCanonicalDirectory(rawRoot);
            if (canonicalRoot == null)
                continue;

            SteamInstallKind rootKind = ClassifyInstallKind(canonicalRoot, rawRoot, defaultKind, isWindows);
            string? primarySteamApps = FindSteamAppsDirectory(canonicalRoot);
            if (primarySteamApps == null)
                continue;

            RegisterLibraryRoot(seenSteamApps, discoveredOrder, canonicalRoot, primarySteamApps, rootKind, Array.Empty<int>());

            string? vdfPath = FindExistingFileCaseInsensitive(primarySteamApps, "libraryfolders.vdf");
            if (vdfPath != null)
            {
                foreach (var entry in ValveVdfParser.ParseLibraryFoldersFromFile(vdfPath))
                {
                    string? libRoot = TryResolveCanonicalDirectory(entry.Path);
                    if (libRoot == null)
                        continue;

                    string? libSteamApps = FindSteamAppsDirectory(libRoot);
                    if (libSteamApps == null)
                        continue;

                    RegisterLibraryRoot(seenSteamApps, discoveredOrder, libRoot, libSteamApps, rootKind, entry.AppIds);
                }
            }
        }

        var results = new List<SteamLibraryRoot>(discoveredOrder.Count);
        foreach (string key in discoveredOrder)
        {
            results.Add(seenSteamApps[key]);
        }
        return results;
    }

    public static SteamGameInstallation? FindGameForEntry(
        IReadOnlyList<SteamLibraryRoot> libraries,
        GameCatalogEntry entry,
        CatalogTargetPlatform platform,
        bool? overrideIsLinux = null)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        ArgumentNullException.ThrowIfNull(entry);

        int? appId = DesktopKnownGameHints.GetEffectiveSteamAppId(entry, platform);
        string folderName = DesktopKnownGameHints.GetEffectiveSteamFolderName(entry, platform);
        var pathHints = DesktopKnownGameHints.GetEffectiveInstallPathHints(entry, platform);
        string protonSupport = DesktopKnownGameHints.GetEffectiveProtonSupport(entry, platform);
        if (string.IsNullOrWhiteSpace(protonSupport) && entry.GetEffectiveProtonSpec(platform) != null)
        {
            protonSupport = "proton";
        }
        var executableNames = DesktopKnownGameHints.GetEffectiveExecutableNames(entry, platform);

        return FindGame(libraries, appId, folderName, pathHints, protonSupport, executableNames, overrideIsLinux);
    }

    public static SteamGameInstallation? FindGame(
        IReadOnlyList<SteamLibraryRoot> libraries,
        int? steamAppId,
        string? folderName = null,
        IReadOnlyList<string>? installPathHints = null,
        string? protonSupport = null,
        IReadOnlyList<string>? executableNames = null,
        bool? overrideIsLinux = null)
    {
        ArgumentNullException.ThrowIfNull(libraries);
        bool isLinux = overrideIsLinux ?? OperatingSystem.IsLinux();

        if (steamAppId is int id && id > 0)
        {
            string acfName = $"appmanifest_{id}.acf";
            foreach (var lib in libraries)
            {
                string? acfPath = FindExistingFileCaseInsensitive(lib.SteamAppsPath, acfName);
                if (acfPath == null)
                    continue;

                var acf = ValveVdfParser.ParseAppManifestFromFile(acfPath);
                if (acf == null || string.IsNullOrWhiteSpace(acf.InstallDir))
                    continue;

                string? commonDir = FindExistingSubDirectoryCaseInsensitive(lib.SteamAppsPath, "common");
                if (commonDir == null)
                    continue;

                string? gameDir = FindExistingSubDirectoryCaseInsensitive(commonDir, acf.InstallDir);
                if (gameDir == null)
                    continue;

                return BuildGameInstallation(libraries, lib, id, acf.Name, gameDir, protonSupport, executableNames, isLinux);
            }
        }

        // Fallback via folderName or installPathHints when .acf wasn't found or appId is absent
        foreach (var lib in libraries)
        {
            if (!string.IsNullOrWhiteSpace(folderName))
            {
                string? commonDir = FindExistingSubDirectoryCaseInsensitive(lib.SteamAppsPath, "common");
                if (commonDir != null)
                {
                    string? candidateDir = FindExistingSubDirectoryCaseInsensitive(commonDir, folderName);
                    if (candidateDir != null)
                    {
                        return BuildGameInstallation(
                            libraries,
                            lib,
                            steamAppId ?? 0,
                            folderName,
                            candidateDir,
                            protonSupport,
                            executableNames,
                            isLinux);
                    }
                }
            }

            if (installPathHints != null)
            {
                foreach (string hint in installPathHints)
                {
                    if (string.IsNullOrWhiteSpace(hint) || Path.IsPathRooted(hint))
                        continue;

                    string? resolved = ResolveRelativeCaseInsensitive(lib.SteamRootPath, hint);
                    if (resolved != null && Directory.Exists(resolved))
                    {
                        return BuildGameInstallation(
                            libraries,
                            lib,
                            steamAppId ?? 0,
                            Path.GetFileName(resolved),
                            resolved,
                            protonSupport,
                            executableNames,
                            isLinux);
                    }
                }
            }
        }

        return null;
    }

    public static string? FindProtonPrefixForGame(
        IReadOnlyList<SteamLibraryRoot> libraries,
        int appId)
    {
        if (appId <= 0 || libraries == null)
            return null;

        foreach (var lib in libraries)
        {
            string? compatDir = FindExistingSubDirectoryCaseInsensitive(lib.SteamAppsPath, "compatdata");
            if (compatDir == null)
                continue;

            string? appCompat = FindExistingSubDirectoryCaseInsensitive(compatDir, appId.ToString());
            if (appCompat == null)
                continue;

            string? pfx = FindExistingSubDirectoryCaseInsensitive(appCompat, "pfx");
            if (pfx != null)
                return pfx;
        }

        return null;
    }

    public static string BuildRuntimeBadge(SteamInstallKind kind, bool usesProton)
    {
        return kind switch
        {
            SteamInstallKind.Flatpak => usesProton ? "FLATPAK STEAM · PROTON" : "FLATPAK STEAM",
            SteamInstallKind.Snap => usesProton ? "SNAP STEAM · PROTON" : "SNAP STEAM",
            _ => usesProton ? "STEAM · PROTON" : "STEAM"
        };
    }

    private static SteamGameInstallation BuildGameInstallation(
        IReadOnlyList<SteamLibraryRoot> libraries,
        SteamLibraryRoot lib,
        int appId,
        string name,
        string gameDir,
        string? protonSupport,
        IReadOnlyList<string>? executableNames,
        bool isLinux)
    {
        string? pfx = null;
        if (isLinux && appId > 0)
        {
            string? compatDir = FindExistingSubDirectoryCaseInsensitive(lib.SteamAppsPath, "compatdata");
            if (compatDir != null)
            {
                string? appCompat = FindExistingSubDirectoryCaseInsensitive(compatDir, appId.ToString());
                if (appCompat != null)
                    pfx = FindExistingSubDirectoryCaseInsensitive(appCompat, "pfx");
            }

            if (pfx == null)
            {
                pfx = FindProtonPrefixForGame(libraries, appId);
            }
        }

        bool exeLooksWindows = executableNames != null &&
                               executableNames.Any(e => e.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        bool protonHint = !string.IsNullOrWhiteSpace(protonSupport) &&
                          !string.Equals(protonSupport.Trim(), "native", StringComparison.OrdinalIgnoreCase) &&
                          !string.Equals(protonSupport.Trim(), "none", StringComparison.OrdinalIgnoreCase);

        bool usesProton = isLinux && (pfx != null || protonHint || exeLooksWindows);
        string badge = BuildRuntimeBadge(lib.Kind, usesProton);

        return new SteamGameInstallation(
            AppId: appId,
            Name: string.IsNullOrWhiteSpace(name) ? Path.GetFileName(gameDir) : name,
            GameDirectory: gameDir,
            SteamAppsPath: lib.SteamAppsPath,
            Kind: lib.Kind,
            ProtonPrefixPath: pfx,
            UsesProton: usesProton,
            RuntimeBadge: badge);
    }

    private static void RegisterLibraryRoot(
        Dictionary<string, SteamLibraryRoot> seenSteamApps,
        List<string> discoveredOrder,
        string steamRoot,
        string steamAppsPath,
        SteamInstallKind kind,
        IReadOnlyCollection<int> appIds)
    {
        string canonicalApps = TryResolveCanonicalDirectory(steamAppsPath) ?? Path.GetFullPath(steamAppsPath);
        if (seenSteamApps.TryGetValue(canonicalApps, out var existing))
        {
            if (appIds.Count > 0)
            {
                var merged = new HashSet<int>(existing.ManifestListedAppIds);
                foreach (int id in appIds) merged.Add(id);
                seenSteamApps[canonicalApps] = existing with { ManifestListedAppIds = merged };
            }
            return;
        }

        seenSteamApps[canonicalApps] = new SteamLibraryRoot(
            SteamRootPath: steamRoot,
            SteamAppsPath: canonicalApps,
            Kind: kind,
            ManifestListedAppIds: new HashSet<int>(appIds));
        discoveredOrder.Add(canonicalApps);
    }

    private static SteamInstallKind ClassifyInstallKind(
        string canonicalPath,
        string rawPath,
        SteamInstallKind fallback,
        bool isWindows)
    {
        if (isWindows)
            return SteamInstallKind.Windows;

        if (canonicalPath.Contains("com.valvesoftware.Steam", StringComparison.OrdinalIgnoreCase) ||
            rawPath.Contains("com.valvesoftware.Steam", StringComparison.OrdinalIgnoreCase))
        {
            return SteamInstallKind.Flatpak;
        }

        if (canonicalPath.Contains("/snap/steam/", StringComparison.OrdinalIgnoreCase) ||
            rawPath.Contains("/snap/steam/", StringComparison.OrdinalIgnoreCase))
        {
            return SteamInstallKind.Snap;
        }

        return fallback;
    }

    private static string? TryResolveCanonicalDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        try
        {
            if (!Directory.Exists(path))
                return null;

            var dirInfo = new DirectoryInfo(path);
            FileSystemInfo? resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
            string full = resolved != null ? Path.GetFullPath(resolved.FullName) : Path.GetFullPath(dirInfo.FullName);
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            try
            {
                return Directory.Exists(path)
                    ? Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    : null;
            }
            catch
            {
                return null;
            }
        }
    }

    private static string? FindSteamAppsDirectory(string steamRoot)
    {
        if (string.Equals(Path.GetFileName(steamRoot), "steamapps", StringComparison.OrdinalIgnoreCase))
            return steamRoot;

        return FindExistingSubDirectoryCaseInsensitive(steamRoot, "steamapps");
    }

    public static string? FindExistingSubDirectoryCaseInsensitive(string parentDir, string expectedName)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || string.IsNullOrWhiteSpace(expectedName) || !Directory.Exists(parentDir))
            return null;

        string direct = Path.Combine(parentDir, expectedName);
        if (Directory.Exists(direct))
            return direct;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(parentDir))
            {
                if (string.Equals(Path.GetFileName(dir), expectedName, StringComparison.OrdinalIgnoreCase))
                    return dir;
            }
        }
        catch
        {
        }

        return null;
    }

    public static string? FindExistingFileCaseInsensitive(string parentDir, string expectedName)
    {
        if (string.IsNullOrWhiteSpace(parentDir) || string.IsNullOrWhiteSpace(expectedName) || !Directory.Exists(parentDir))
            return null;

        string direct = Path.Combine(parentDir, expectedName);
        if (File.Exists(direct))
            return direct;

        try
        {
            foreach (string file in Directory.EnumerateFiles(parentDir))
            {
                if (string.Equals(Path.GetFileName(file), expectedName, StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }
        catch
        {
        }

        return null;
    }

    public static string? ResolveRelativeCaseInsensitive(string baseDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return null;

        string[] segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string current = baseDir;
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg == ".") continue;
            if (seg == "..") return null;

            bool isLast = i == segments.Length - 1;
            string? nextDir = FindExistingSubDirectoryCaseInsensitive(current, seg);
            if (nextDir != null)
            {
                current = nextDir;
                continue;
            }

            if (isLast)
            {
                string? nextFile = FindExistingFileCaseInsensitive(current, seg);
                if (nextFile != null)
                    return nextFile;
            }

            return null;
        }

        return current;
    }
}
