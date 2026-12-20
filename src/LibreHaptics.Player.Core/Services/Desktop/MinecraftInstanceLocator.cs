// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text.Json;
using System.Text.RegularExpressions;
using LibreHaptics.Player.Core.Models;

namespace LibreHaptics.Player.Core.Services.Desktop;

public enum MinecraftInstanceKind
{
    Vanilla = 0,
    PrismLauncher = 1,
    ModrinthApp = 2,
    MultiMC = 3,
    CurseForge = 4
}

public sealed record MinecraftInstanceInfo(
    string Name,
    string RootDirectory,
    string ModsDirectory,
    MinecraftInstanceKind Kind,
    string? MinecraftVersion,
    string? ModLoader,
    string? LoaderVersion,
    string RuntimeBadge);

public sealed record MinecraftDiscoveryOptions(
    string? HomeDirectory = null,
    string? AppDataDirectory = null,
    bool? OverrideIsWindows = null,
    bool? OverrideIsLinux = null);

/// <summary>
/// Discovers Minecraft Java installations across Vanilla <c>.minecraft</c>, Prism Launcher
/// (native &amp; Flatpak), Modrinth App (native &amp; Flatpak), MultiMC, and CurseForge, enforcing
/// a strict 64 KB cap on parsed launcher metadata files.
/// </summary>
public static partial class MinecraftInstanceLocator
{
    public const int MaxMetadataFileBytes = 64 * 1024;

    [GeneratedRegex(@"(?<![0-9])(1\.\d+(?:\.\d+)?)(?![0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex McVersionTokenRegex();

    [GeneratedRegex(@"1\.\d+(?:\.\d+)?\s*(?:\.\.|-|to)\s*1\.\d+(?:\.\d+)?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex McVersionRangeRegex();

    public static IReadOnlyList<MinecraftInstanceInfo> DiscoverInstances(MinecraftDiscoveryOptions? options = null)
    {
        options ??= new MinecraftDiscoveryOptions();
        bool isWindows = options.OverrideIsWindows ?? (!options.OverrideIsLinux.HasValue && OperatingSystem.IsWindows());
        bool isLinux = options.OverrideIsLinux ?? (!options.OverrideIsWindows.HasValue && OperatingSystem.IsLinux());

        string home = options.HomeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string appData = options.AppDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        var instances = new List<MinecraftInstanceInfo>();
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfUnique(MinecraftInstanceInfo? info)
        {
            if (info == null) return;
            string canonical = CanonicalizeDir(info.RootDirectory);
            if (seenRoots.Add(canonical))
                instances.Add(info with { RootDirectory = canonical });
        }

        if (isWindows)
        {
            if (!string.IsNullOrWhiteSpace(appData))
            {
                AddIfUnique(InspectVanillaDirectory(Path.Combine(appData, ".minecraft")));
                ScanPrismOrMultiMcRoot(Path.Combine(appData, "PrismLauncher", "instances"), MinecraftInstanceKind.PrismLauncher, isFlatpak: false, AddIfUnique);
                ScanPrismOrMultiMcRoot(Path.Combine(appData, "MultiMC", "instances"), MinecraftInstanceKind.MultiMC, isFlatpak: false, AddIfUnique);
                ScanModrinthRoot(Path.Combine(appData, "ModrinthApp", "profiles"), isFlatpak: false, AddIfUnique);
                ScanModrinthRoot(Path.Combine(appData, "com.modrinth.theseus", "profiles"), isFlatpak: false, AddIfUnique);
            }

            if (!string.IsNullOrWhiteSpace(home))
            {
                ScanCurseForgeRoot(Path.Combine(home, "curseforge", "minecraft", "Instances"), AddIfUnique);
            }
        }
        else if (isLinux && !string.IsNullOrWhiteSpace(home))
        {
            AddIfUnique(InspectVanillaDirectory(Path.Combine(home, ".minecraft")));
            AddIfUnique(InspectVanillaDirectory(Path.Combine(home, ".var", "app", "com.mojang.Minecraft", ".minecraft")));

            ScanPrismOrMultiMcRoot(Path.Combine(home, ".local", "share", "PrismLauncher", "instances"), MinecraftInstanceKind.PrismLauncher, isFlatpak: false, AddIfUnique);
            ScanPrismOrMultiMcRoot(Path.Combine(home, ".var", "app", "org.prismlauncher.PrismLauncher", "data", "PrismLauncher", "instances"), MinecraftInstanceKind.PrismLauncher, isFlatpak: true, AddIfUnique);
            ScanPrismOrMultiMcRoot(Path.Combine(home, ".local", "share", "multimc", "instances"), MinecraftInstanceKind.MultiMC, isFlatpak: false, AddIfUnique);

            ScanModrinthRoot(Path.Combine(home, ".local", "share", "ModrinthApp", "profiles"), isFlatpak: false, AddIfUnique);
            ScanModrinthRoot(Path.Combine(home, ".config", "ModrinthApp", "profiles"), isFlatpak: false, AddIfUnique);
            ScanModrinthRoot(Path.Combine(home, ".var", "app", "com.modrinth.ModrinthApp", "data", "ModrinthApp", "profiles"), isFlatpak: true, AddIfUnique);
            ScanModrinthRoot(Path.Combine(home, ".var", "app", "com.modrinth.ModrinthApp", "config", "ModrinthApp", "profiles"), isFlatpak: true, AddIfUnique);

            ScanCurseForgeRoot(Path.Combine(home, "curseforge", "minecraft", "Instances"), AddIfUnique);
        }

        return instances;
    }

    public static MinecraftInstanceInfo? InspectCustomFolder(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return null;

        string full = CanonicalizeDir(folderPath);
        string dirName = Path.GetFileName(full);

        // If user selected the inner 'mods' directory, also check its parent for instance metadata
        string probeRoot = string.Equals(dirName, "mods", StringComparison.OrdinalIgnoreCase)
            ? (Path.GetDirectoryName(full) ?? full)
            : full;

        // If user picked Prism/MultiMC parent folder or its inner minecraft folder
        string? prismRoot = File.Exists(Path.Combine(probeRoot, "mmc-pack.json"))
            ? probeRoot
            : (Directory.GetParent(probeRoot) is { } p && File.Exists(Path.Combine(p.FullName, "mmc-pack.json"))
                ? p.FullName
                : null);
        if (prismRoot != null)
            return InspectPrismOrMultiMcInstance(prismRoot, MinecraftInstanceKind.PrismLauncher, isFlatpak: false);

        if (File.Exists(Path.Combine(probeRoot, "profile.json")))
            return InspectModrinthProfile(probeRoot, isFlatpak: false);

        if (File.Exists(Path.Combine(probeRoot, "minecraftinstance.json")))
            return InspectCurseForgeInstance(probeRoot);

        return InspectVanillaDirectory(probeRoot);
    }

    public static MinecraftInstanceInfo? SelectBestInstance(
        IReadOnlyList<MinecraftInstanceInfo> instances,
        string? preferredLoader = "fabric")
    {
        if (instances == null || instances.Count == 0)
            return null;

        return instances
            .OrderByDescending(i =>
                !string.IsNullOrWhiteSpace(preferredLoader) &&
                string.Equals(i.ModLoader, preferredLoader, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(i => Directory.Exists(i.ModsDirectory) ? 1 : 0)
            .ThenBy(i => i.Kind switch
            {
                MinecraftInstanceKind.PrismLauncher => 0,
                MinecraftInstanceKind.ModrinthApp => 1,
                MinecraftInstanceKind.Vanilla => 2,
                MinecraftInstanceKind.MultiMC => 3,
                _ => 4
            })
            .FirstOrDefault();
    }

    public static string? EvaluateVersionCompatibility(
        GameCatalogEntry entry,
        CatalogTargetPlatform platform,
        MinecraftInstanceInfo? instance,
        string? installedModFileName = null)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (instance == null)
            return null;

        string expectedLoader = DesktopKnownGameHints.GetEffectiveModLoader(entry, platform);
        if (!string.IsNullOrWhiteSpace(expectedLoader) &&
            !string.IsNullOrWhiteSpace(instance.ModLoader) &&
            !string.Equals(instance.ModLoader, expectedLoader, StringComparison.OrdinalIgnoreCase))
        {
            return $"Loader mismatch: this mod requires {ToDisplayLoader(expectedLoader)}, but '{instance.Name}' uses {ToDisplayLoader(instance.ModLoader)}.";
        }

        if (string.IsNullOrWhiteSpace(instance.MinecraftVersion))
            return null;

        string instanceMc = NormalizeMajorMinorPatch(instance.MinecraftVersion);

        // If an installed JAR embeds an explicit MC version token (e.g. mc1.20.1 or +1.20.1), compare against instance
        if (!string.IsNullOrWhiteSpace(installedModFileName))
        {
            string? jarMc = ExtractMinecraftVersionFromModFileName(installedModFileName);
            if (!string.IsNullOrWhiteSpace(jarMc) &&
                !VersionsCompatible(jarMc, instanceMc))
            {
                return $"Minecraft version mismatch: installed JAR targets MC {jarMc}, while instance '{instance.Name}' runs MC {instanceMc}. Check Releases for a matching build.";
            }
        }

        string note = entry.GetEffectiveNote(platform);
        if (!string.IsNullOrWhiteSpace(note))
        {
            var rangeMatch = McVersionRangeRegex().Match(note);
            if (rangeMatch.Success)
            {
                var tokens = McVersionTokenRegex().Matches(rangeMatch.Value);
                if (tokens.Count >= 2 &&
                    IsVersionOutsideRange(instanceMc, tokens[0].Groups[1].Value, tokens[1].Groups[1].Value))
                {
                    return $"Instance '{instance.Name}' runs MC {instanceMc}; check Releases for a compatible {ToDisplayLoader(expectedLoader)} JAR ({rangeMatch.Value}).";
                }
            }
        }

        return null;
    }

    private static MinecraftInstanceInfo? InspectVanillaDirectory(string path)
    {
        if (!Directory.Exists(path))
            return null;

        bool looksLikeMc = Directory.Exists(Path.Combine(path, "mods")) ||
                           Directory.Exists(Path.Combine(path, "versions")) ||
                           File.Exists(Path.Combine(path, "launcher_profiles.json")) ||
                           File.Exists(Path.Combine(path, "options.txt"));
        if (!looksLikeMc)
            return null;

        string? loader = null;
        string? mcVersion = null;
        string profilesPath = Path.Combine(path, "launcher_profiles.json");
        if (ValveVdfParser.TryReadBoundedText(profilesPath, MaxMetadataFileBytes, out string json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("profiles", out var profiles) &&
                    profiles.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in profiles.EnumerateObject())
                    {
                        if (prop.Value.TryGetProperty("lastVersionId", out var verEl))
                        {
                            string? verId = verEl.GetString();
                            if (string.IsNullOrWhiteSpace(verId)) continue;
                            if (verId.Contains("fabric", StringComparison.OrdinalIgnoreCase))
                            {
                                loader = "fabric";
                                var m = McVersionTokenRegex().Match(verId);
                                if (m.Success) mcVersion = m.Groups[1].Value;
                                break;
                            }
                            if (verId.Contains("neoforge", StringComparison.OrdinalIgnoreCase))
                            {
                                loader ??= "neoforge";
                            }
                            else if (verId.Contains("forge", StringComparison.OrdinalIgnoreCase))
                            {
                                loader ??= "forge";
                            }
                            else if (verId.Contains("quilt", StringComparison.OrdinalIgnoreCase))
                            {
                                loader ??= "quilt";
                            }
                            if (mcVersion == null)
                            {
                                var m = McVersionTokenRegex().Match(verId);
                                if (m.Success) mcVersion = m.Groups[1].Value;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        string modsDir = Path.Combine(path, "mods");
        string badge = BuildMinecraftBadge("VANILLA", loader);
        return new MinecraftInstanceInfo(
            Name: ".minecraft",
            RootDirectory: path,
            ModsDirectory: modsDir,
            Kind: MinecraftInstanceKind.Vanilla,
            MinecraftVersion: mcVersion,
            ModLoader: loader,
            LoaderVersion: null,
            RuntimeBadge: badge);
    }

    private static void ScanPrismOrMultiMcRoot(
        string instancesRoot,
        MinecraftInstanceKind kind,
        bool isFlatpak,
        Action<MinecraftInstanceInfo?> add)
    {
        if (!Directory.Exists(instancesRoot))
            return;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(instancesRoot))
            {
                string folderName = Path.GetFileName(dir);
                if (folderName.StartsWith('_') || folderName.StartsWith('.'))
                    continue;

                add(InspectPrismOrMultiMcInstance(dir, kind, isFlatpak));
            }
        }
        catch
        {
        }
    }

    private static MinecraftInstanceInfo? InspectPrismOrMultiMcInstance(
        string instanceDir,
        MinecraftInstanceKind kind,
        bool isFlatpak)
    {
        if (!Directory.Exists(instanceDir))
            return null;

        string? dotMc = SteamLibraryLocator.FindExistingSubDirectoryCaseInsensitive(instanceDir, ".minecraft");
        string? mcDir = dotMc ?? SteamLibraryLocator.FindExistingSubDirectoryCaseInsensitive(instanceDir, "minecraft");
        string gameRoot = mcDir ?? instanceDir;
        string modsDir = Path.Combine(gameRoot, "mods");

        string name = Path.GetFileName(instanceDir);
        string cfgPath = Path.Combine(instanceDir, "instance.cfg");
        if (ValveVdfParser.TryReadBoundedText(cfgPath, MaxMetadataFileBytes, out string cfgText))
        {
            foreach (string rawLine in cfgText.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
                {
                    string parsedName = line["name=".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(parsedName))
                        name = parsedName;
                    break;
                }
            }
        }

        string? mcVersion = null;
        string? loader = null;
        string? loaderVersion = null;
        string mmcPackPath = Path.Combine(instanceDir, "mmc-pack.json");
        if (ValveVdfParser.TryReadBoundedText(mmcPackPath, MaxMetadataFileBytes, out string mmcJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(mmcJson);
                if (doc.RootElement.TryGetProperty("components", out var comps) &&
                    comps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var comp in comps.EnumerateArray())
                    {
                        string uid = comp.TryGetProperty("uid", out var uidEl) ? (uidEl.GetString() ?? string.Empty) : string.Empty;
                        string ver = comp.TryGetProperty("version", out var verEl) ? (verEl.GetString() ?? string.Empty) : string.Empty;
                        if (string.Equals(uid, "net.minecraft", StringComparison.OrdinalIgnoreCase))
                        {
                            mcVersion = ver;
                        }
                        else if (uid.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase))
                        {
                            loader = "fabric";
                            loaderVersion = ver;
                        }
                        else if (uid.Contains("quilt-loader", StringComparison.OrdinalIgnoreCase))
                        {
                            loader = "quilt";
                            loaderVersion = ver;
                        }
                        else if (uid.Contains("neoforge", StringComparison.OrdinalIgnoreCase))
                        {
                            loader = "neoforge";
                            loaderVersion = ver;
                        }
                        else if (uid.Contains("minecraftforge", StringComparison.OrdinalIgnoreCase))
                        {
                            loader = "forge";
                            loaderVersion = ver;
                        }
                    }
                }
            }
            catch
            {
            }
        }
        else if (mcDir == null)
        {
            return null;
        }

        string prefix = kind == MinecraftInstanceKind.PrismLauncher
            ? (isFlatpak ? "PRISM FLATPAK" : "PRISM")
            : "MULTIMC";
        return new MinecraftInstanceInfo(
            Name: name,
            RootDirectory: gameRoot,
            ModsDirectory: modsDir,
            Kind: kind,
            MinecraftVersion: mcVersion,
            ModLoader: loader,
            LoaderVersion: loaderVersion,
            RuntimeBadge: BuildMinecraftBadge(prefix, loader));
    }

    private static void ScanModrinthRoot(string profilesRoot, bool isFlatpak, Action<MinecraftInstanceInfo?> add)
    {
        if (!Directory.Exists(profilesRoot))
            return;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(profilesRoot))
            {
                add(InspectModrinthProfile(dir, isFlatpak));
            }
        }
        catch
        {
        }
    }

    private static MinecraftInstanceInfo? InspectModrinthProfile(string profileDir, bool isFlatpak)
    {
        if (!Directory.Exists(profileDir))
            return null;

        string name = Path.GetFileName(profileDir);
        string? mcVersion = null;
        string? loader = null;
        string? loaderVersion = null;

        string profileJson = Path.Combine(profileDir, "profile.json");
        bool parsedJson = false;
        if (ValveVdfParser.TryReadBoundedText(profileJson, MaxMetadataFileBytes, out string json))
        {
            parsedJson = true;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var metaObj = root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object
                    ? meta
                    : root;

                if (metaObj.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString()))
                    name = nEl.GetString()!.Trim();
                if (metaObj.TryGetProperty("game_version", out var gvEl) && !string.IsNullOrWhiteSpace(gvEl.GetString()))
                    mcVersion = gvEl.GetString()!.Trim();
                if (metaObj.TryGetProperty("loader", out var lEl) && !string.IsNullOrWhiteSpace(lEl.GetString()))
                    loader = lEl.GetString()!.Trim().ToLowerInvariant();
                if (metaObj.TryGetProperty("loader_version", out var lvEl))
                {
                    if (lvEl.ValueKind == JsonValueKind.String)
                        loaderVersion = lvEl.GetString();
                    else if (lvEl.ValueKind == JsonValueKind.Object && lvEl.TryGetProperty("id", out var idEl))
                        loaderVersion = idEl.GetString();
                }
            }
            catch
            {
            }
        }

        if (!parsedJson && !Directory.Exists(Path.Combine(profileDir, "mods")))
        {
            return null;
        }

        string modsDir = Path.Combine(profileDir, "mods");
        string prefix = isFlatpak ? "MODRINTH FLATPAK" : "MODRINTH";
        return new MinecraftInstanceInfo(
            Name: name,
            RootDirectory: profileDir,
            ModsDirectory: modsDir,
            Kind: MinecraftInstanceKind.ModrinthApp,
            MinecraftVersion: mcVersion,
            ModLoader: loader,
            LoaderVersion: loaderVersion,
            RuntimeBadge: BuildMinecraftBadge(prefix, loader));
    }

    private static void ScanCurseForgeRoot(string instancesRoot, Action<MinecraftInstanceInfo?> add)
    {
        if (!Directory.Exists(instancesRoot))
            return;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(instancesRoot))
            {
                add(InspectCurseForgeInstance(dir));
            }
        }
        catch
        {
        }
    }

    private static MinecraftInstanceInfo? InspectCurseForgeInstance(string instanceDir)
    {
        if (!Directory.Exists(instanceDir))
            return null;

        string jsonPath = Path.Combine(instanceDir, "minecraftinstance.json");
        string name = Path.GetFileName(instanceDir);
        string? mcVersion = null;
        string? loader = null;
        bool parsedJson = false;

        if (ValveVdfParser.TryReadBoundedText(jsonPath, MaxMetadataFileBytes, out string json))
        {
            parsedJson = true;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("name", out var nEl) && !string.IsNullOrWhiteSpace(nEl.GetString()))
                    name = nEl.GetString()!.Trim();
                if (root.TryGetProperty("gameVersion", out var gvEl) && !string.IsNullOrWhiteSpace(gvEl.GetString()))
                    mcVersion = gvEl.GetString()!.Trim();
                if (root.TryGetProperty("baseModLoader", out var bml) && bml.ValueKind == JsonValueKind.Object)
                {
                    if (bml.TryGetProperty("name", out var mlName))
                    {
                        string raw = mlName.GetString() ?? string.Empty;
                        if (raw.Contains("fabric", StringComparison.OrdinalIgnoreCase)) loader = "fabric";
                        else if (raw.Contains("neoforge", StringComparison.OrdinalIgnoreCase)) loader = "neoforge";
                        else if (raw.Contains("forge", StringComparison.OrdinalIgnoreCase)) loader = "forge";
                        else if (raw.Contains("quilt", StringComparison.OrdinalIgnoreCase)) loader = "quilt";
                    }
                    if (string.IsNullOrWhiteSpace(mcVersion) && bml.TryGetProperty("minecraftVersion", out var mvEl))
                        mcVersion = mvEl.GetString();
                }
            }
            catch
            {
            }
        }

        if (!parsedJson && !Directory.Exists(Path.Combine(instanceDir, "mods")))
        {
            return null;
        }

        return new MinecraftInstanceInfo(
            Name: name,
            RootDirectory: instanceDir,
            ModsDirectory: Path.Combine(instanceDir, "mods"),
            Kind: MinecraftInstanceKind.CurseForge,
            MinecraftVersion: mcVersion,
            ModLoader: loader,
            LoaderVersion: null,
            RuntimeBadge: BuildMinecraftBadge("CURSEFORGE", loader));
    }

    private static string BuildMinecraftBadge(string launcherBadge, string? loader)
    {
        if (string.IsNullOrWhiteSpace(loader))
            return launcherBadge;

        return $"{launcherBadge} · {loader.Trim().ToUpperInvariant()}";
    }

    private static string ToDisplayLoader(string loader)
    {
        return loader.Trim().ToLowerInvariant() switch
        {
            "fabric" => "Fabric",
            "neoforge" => "NeoForge",
            "forge" => "Forge",
            "quilt" => "Quilt",
            _ => loader
        };
    }

    internal static string? ExtractMinecraftVersionFromModFileName(string fileName)
    {
        string baseName = Path.GetFileNameWithoutExtension(fileName);
        int mcIdx = baseName.IndexOf("mc", StringComparison.OrdinalIgnoreCase);
        if (mcIdx >= 0)
        {
            var m = McVersionTokenRegex().Match(baseName[mcIdx..]);
            if (m.Success) return m.Groups[1].Value;
        }

        int plusIdx = baseName.IndexOf('+');
        if (plusIdx >= 0)
        {
            var m = McVersionTokenRegex().Match(baseName[plusIdx..]);
            if (m.Success) return m.Groups[1].Value;
        }

        return null;
    }

    private static string NormalizeMajorMinorPatch(string version)
    {
        var m = McVersionTokenRegex().Match(version);
        return m.Success ? m.Groups[1].Value : version.Trim();
    }

    private static bool VersionsCompatible(string expectedMc, string actualMc)
        => string.Equals(expectedMc, actualMc, StringComparison.OrdinalIgnoreCase);

    private static bool IsVersionOutsideRange(string actualMc, string minVer, string maxVer)
    {
        if (!TryParseNumericVersion(actualMc, out var vActual) ||
            !TryParseNumericVersion(minVer, out var vMin) ||
            !TryParseNumericVersion(maxVer, out var vMax))
        {
            return false;
        }

        return vActual < vMin || vActual > vMax;
    }

    private static bool TryParseNumericVersion(string raw, out Version parsed)
    {
        var parts = raw.Trim().Split('.');
        if (parts.Length == 2 && Version.TryParse(raw.Trim() + ".0", out var v2) && v2 != null)
        {
            parsed = v2;
            return true;
        }
        if (Version.TryParse(raw.Trim(), out var v) && v != null)
        {
            parsed = v;
            return true;
        }
        parsed = new Version(0, 0);
        return false;
    }

    private static string CanonicalizeDir(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
