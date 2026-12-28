using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services.Desktop;

namespace LibreHaptics.Player.Tests;

public sealed class DesktopGameDiscoveryTests : IDisposable
{
    private readonly string _tempRoot;

    public DesktopGameDiscoveryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "lh_wave3a_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void ValveVdfParser_ParsesModernAndLegacyLibraryFolders_AndAppManifest()
    {
        const string modernVdf = """
            // Steam library configuration
            "libraryfolders"
            {
                "0"
                {
                    "path"      "C:\\Program Files (x86)\\Steam"
                    "apps"
                    {
                        "629730"    "123456789"
                        "228980"    "999"
                    }
                }
                "1"
                {
                    "path"      "/mnt/games/SteamLibrary"
                }
            }
            """;

        var modernLibs = ValveVdfParser.ParseLibraryFolders(modernVdf);
        Assert.Equal(2, modernLibs.Count);
        Assert.Equal(@"C:\Program Files (x86)\Steam", modernLibs[0].Path);
        Assert.Contains(629730, modernLibs[0].AppIds);
        Assert.Equal("/mnt/games/SteamLibrary", modernLibs[1].Path);

        const string legacyVdf = """
            "LibraryFolders"
            {
                "TimeNextStatsReport"   "1700000000"
                "1"     "/home/user/Games/Steam"
            }
            """;

        var legacyLibs = ValveVdfParser.ParseLibraryFolders(legacyVdf);
        Assert.Single(legacyLibs);
        Assert.Equal("/home/user/Games/Steam", legacyLibs[0].Path);

        const string acf = """
            "AppState"
            {
                "appid"         "629730"
                "name"          "Blade & Sorcery"
                "installdir"    "Blade & Sorcery"
                "StateFlags"    "4"
                "buildid"       "15400001"
                "SizeOnDisk"    "18454937600"
            }
            """;

        var parsedAcf = ValveVdfParser.ParseAppManifest(acf);
        Assert.NotNull(parsedAcf);
        Assert.Equal(629730, parsedAcf!.AppId);
        Assert.Equal("Blade & Sorcery", parsedAcf.Name);
        Assert.Equal("Blade & Sorcery", parsedAcf.InstallDir);
        Assert.Equal("15400001", parsedAcf.BuildId);

        const string maliciousAcf = """
            "AppState"
            {
                "appid"         "629730"
                "installdir"    "../../etc"
            }
            """;
        Assert.Null(ValveVdfParser.ParseAppManifest(maliciousAcf));
    }

    [Fact]
    public void SteamLibraryLocator_DeduplicatesSymlinkedRoots_AndDetectsFlatpakProton()
    {
        string home = Path.Combine(_tempRoot, "home");
        string nativeRoot = Path.Combine(home, ".local", "share", "Steam");
        string nativeApps = Path.Combine(nativeRoot, "steamapps");
        string nativeCommon = Path.Combine(nativeApps, "common");
        Directory.CreateDirectory(nativeCommon);

        string dotSteam = Path.Combine(home, ".steam");
        Directory.CreateDirectory(dotSteam);
        string symlinkSteam = Path.Combine(dotSteam, "steam");
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateSymbolicLink(symlinkSteam, nativeRoot);
        }
        else
        {
            Directory.CreateDirectory(symlinkSteam);
        }

        string flatpakRoot = Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam");
        string flatpakApps = Path.Combine(flatpakRoot, "steamapps");
        string bsGameDir = Path.Combine(flatpakApps, "common", "Blade & Sorcery");
        string bsPfxDir = Path.Combine(flatpakApps, "compatdata", "629730", "pfx");
        Directory.CreateDirectory(bsGameDir);
        Directory.CreateDirectory(bsPfxDir);

        File.WriteAllText(
            Path.Combine(flatpakApps, "appmanifest_629730.acf"),
            """
            "AppState"
            {
                "appid" "629730"
                "name" "Blade & Sorcery"
                "installdir" "Blade & Sorcery"
            }
            """);

        var libs = SteamLibraryLocator.DiscoverLibraries(new SteamDiscoveryOptions(
            HomeDirectory: home,
            OverrideIsLinux: true,
            OverrideIsWindows: false));

        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(2, libs.Count);
        }

        var bsEntry = new GameCatalogEntry
        {
            Id = "mod-BladeAndSorcery",
            Name = "Blade & Sorcery",
            ManifestUrl = "https://raw.githubusercontent.com/LibreHaptics/mod-BladeAndSorcery/main/librehaptics-mod.json",
            Targets = new GamePlatformTargets { Pcvr = new GamePlatformTargetSpec() }
        };

        var found = SteamLibraryLocator.FindGameForEntry(libs, bsEntry, CatalogTargetPlatform.Pcvr, overrideIsLinux: true);
        Assert.NotNull(found);
        Assert.Equal(629730, found!.AppId);
        Assert.Equal(bsGameDir, found.GameDirectory);
        Assert.Equal(SteamInstallKind.Flatpak, found.Kind);
        Assert.True(found.UsesProton);
        Assert.Equal(bsPfxDir, found.ProtonPrefixPath);
        Assert.Equal("FLATPAK STEAM · PROTON", found.RuntimeBadge);
    }

    [Fact]
    public void MinecraftInstanceLocator_DiscoversMultiLaunchers_RespectsSizeCap_AndDetectsMismatch()
    {
        string home = Path.Combine(_tempRoot, "mc_home");
        string vanillaDir = Path.Combine(home, ".minecraft");
        Directory.CreateDirectory(Path.Combine(vanillaDir, "mods"));
        File.WriteAllText(
            Path.Combine(vanillaDir, "launcher_profiles.json"),
            """
            {
              "profiles": {
                "fabric": { "lastVersionId": "fabric-loader-0.16.9-1.21.4" }
              }
            }
            """);

        string prismInst = Path.Combine(home, ".local", "share", "PrismLauncher", "instances", "LH-Fabric");
        Directory.CreateDirectory(Path.Combine(prismInst, "minecraft", "mods"));
        File.WriteAllText(Path.Combine(prismInst, "instance.cfg"), "name=LibreHaptics Fabric\n");
        File.WriteAllText(
            Path.Combine(prismInst, "mmc-pack.json"),
            """
            {
              "components": [
                { "uid": "net.minecraft", "version": "1.21.4" },
                { "uid": "net.fabricmc.fabric-loader", "version": "0.16.9" }
              ]
            }
            """);

        string oversizedModrinth = Path.Combine(home, ".local", "share", "ModrinthApp", "profiles", "HugeJson");
        Directory.CreateDirectory(oversizedModrinth);
        File.WriteAllText(
            Path.Combine(oversizedModrinth, "profile.json"),
            "{ \"metadata\": { \"name\": \"TooLarge\" }, \"pad\": \"" + new string('x', 70 * 1024) + "\" }");

        string cfInst = Path.Combine(home, "curseforge", "minecraft", "Instances", "CF-VR");
        Directory.CreateDirectory(Path.Combine(cfInst, "mods"));
        File.WriteAllText(
            Path.Combine(cfInst, "minecraftinstance.json"),
            """
            {
              "name": "CurseForge Fabric 1.21",
              "gameVersion": "1.21.4",
              "baseModLoader": { "name": "fabric-0.16.9-1.21.4" }
            }
            """);

        var instances = MinecraftInstanceLocator.DiscoverInstances(new MinecraftDiscoveryOptions(
            HomeDirectory: home,
            OverrideIsLinux: true,
            OverrideIsWindows: false));

        Assert.Equal(3, instances.Count);
        Assert.DoesNotContain(instances, i => string.Equals(i.Name, "TooLarge", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(instances, i => i.Kind == MinecraftInstanceKind.CurseForge && i.ModLoader == "fabric");
        var best = MinecraftInstanceLocator.SelectBestInstance(instances, "fabric");
        Assert.NotNull(best);
        Assert.Equal(MinecraftInstanceKind.PrismLauncher, best!.Kind);
        Assert.Equal("fabric", best.ModLoader);
        Assert.Equal("1.21.4", best.MinecraftVersion);
        Assert.Equal("PRISM · FABRIC", best.RuntimeBadge);

        var mcEntry = new GameCatalogEntry
        {
            Id = "mod-Minecraft",
            Name = "Minecraft",
            Targets = new GamePlatformTargets
            {
                Pc = new GamePlatformTargetSpec
                {
                    Note = "Fabric JAR builds for 1.20.1..1.21.11 are published on Releases."
                }
            }
        };

        // Valid range and Fabric loader => no warning
        Assert.Null(MinecraftInstanceLocator.EvaluateVersionCompatibility(mcEntry, CatalogTargetPlatform.Pc, best));

        // JAR for MC 1.20.1 inside 1.21.4 instance => version mismatch warning
        string? mcVerWarn = MinecraftInstanceLocator.EvaluateVersionCompatibility(
            mcEntry,
            CatalogTargetPlatform.Pc,
            best,
            "librehaptics-minecraft-1.0.0+1.20.1.jar");
        Assert.NotNull(mcVerWarn);
        Assert.Contains("1.20.1", mcVerWarn);
        Assert.Contains("1.21.4", mcVerWarn);

        // Forge instance for Fabric mod => loader mismatch warning
        var forgeInst = best with { ModLoader = "forge" };
        string? loaderWarn = MinecraftInstanceLocator.EvaluateVersionCompatibility(mcEntry, CatalogTargetPlatform.Pc, forgeInst);
        Assert.NotNull(loaderWarn);
        Assert.Contains("Fabric", loaderWarn);
        Assert.Contains("Forge", loaderWarn);
    }

    [Fact]
    public void KnownHintsAndCatalogModels_HandlePcFlat_ReleasesDerivation_AndNeverWatchJava()
    {
        var entries = GameCatalogEnvelope.ParseCatalogJson("""
            {
              "schemaVersion": 3,
              "games": [
                {
                  "id": "mod-BladeAndSorcery",
                  "name": "Blade & Sorcery",
                  "manifestUrl": "https://raw.githubusercontent.com/LibreHaptics/mod-BladeAndSorcery/main/librehaptics-mod.json",
                  "categories": ["pcvr"],
                  "targets": { "pcvr": { "install": { "steps": [ { "kind": "mod_zip", "stripTopDirectory": true } ] } } }
                },
                {
                  "id": "mod-Minecraft",
                  "name": "Minecraft",
                  "manifestUrl": "https://raw.githubusercontent.com/LibreHaptics/mod-Minecraft/main/librehaptics-mod.json",
                  "categories": ["pc-flat"],
                  "targets": {
                    "pc": {
                      "executables": ["java.exe", "javaw.exe"],
                      "loader": "fabric"
                    }
                  }
                }
              ]
            }
            """);

        Assert.Equal(2, entries.Count);
        var bs = entries[0];
        var mc = entries[1];

        Assert.True(bs.IsApplicableTo(CatalogTargetPlatform.Pcvr));
        Assert.False(bs.IsApplicableTo(CatalogTargetPlatform.Standalone));
        Assert.True(bs.GetEffectiveArtifacts(CatalogTargetPlatform.Pcvr)[0].StripTopDirectory);
        Assert.Equal("https://github.com/LibreHaptics/mod-BladeAndSorcery/releases", bs.GetEffectiveReleasesUrl(CatalogTargetPlatform.Pcvr));

        Assert.True(mc.IsApplicableTo(CatalogTargetPlatform.Pc));
        Assert.False(mc.IsApplicableTo(CatalogTargetPlatform.Standalone));
        Assert.Equal("fabric", DesktopKnownGameHints.GetEffectiveModLoader(mc, CatalogTargetPlatform.Pc));
        Assert.Equal("https://github.com/LibreHaptics/mod-Minecraft/releases", mc.GetEffectiveReleasesUrl(CatalogTargetPlatform.Pc));

        var watched = DesktopKnownGameHints.BuildWatchedExecutablesMap(entries, CatalogTargetPlatform.DesktopAny);
        Assert.True(watched.TryGetValue("mod-BladeAndSorcery", out var bsExes));
        Assert.Contains("BladeAndSorcery.exe", bsExes!);
        Assert.False(watched.ContainsKey("mod-Minecraft"));

        // Verify ProcessExecutableMatcher handles extensionless .exe stems, 15-char /proc/pid/comm truncation, and Wine cmdlines
        var matcherMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ProcessExecutableMatcher.PopulateWatchedMap(
            new Dictionary<string, IReadOnlyList<string>>
            {
                ["mod-BladeAndSorcery"] = ["BladeAndSorcery.exe", "LongVerySpecificVRGame.exe"],
                ["mod-Minecraft"] = ["java.exe", "javaw.exe"]
            },
            matcherMap);

        Assert.False(matcherMap.ContainsKey("java.exe"));
        Assert.False(matcherMap.ContainsKey("javaw"));
        Assert.True(ProcessExecutableMatcher.TryMatchComm("BladeAndSorcery", matcherMap, out string? g1, out _));
        Assert.Equal("mod-BladeAndSorcery", g1);
        Assert.True(ProcessExecutableMatcher.TryMatchComm("LongVerySpecifi", matcherMap, out string? g2, out _));
        Assert.Equal("mod-BladeAndSorcery", g2);
        byte[] wineCmdline = System.Text.Encoding.UTF8.GetBytes("wine64-preloader\0Z:\\Games\\BladeAndSorcery.exe -vrmode openxr\0");
        Assert.True(ProcessExecutableMatcher.TryMatchCmdlineBytes(wineCmdline, matcherMap, out string? g3, out _));
        Assert.Equal("mod-BladeAndSorcery", g3);
    }

    [Fact]
    public void MinecraftInstanceLocator_Supports26xVersions_VariantSelection_AndMultiRangeNotes()
    {
        // 26.x and 1.x extraction from mod JAR filenames
        Assert.Equal("26.3", MinecraftInstanceLocator.ExtractMinecraftVersionFromModFileName("librehaptics-minecraft-1.1.3+mc26.3.jar"));
        Assert.Equal("26.1.2", MinecraftInstanceLocator.ExtractMinecraftVersionFromModFileName("librehaptics-minecraft-1.1.3+mc26.1.2.jar"));
        Assert.Equal("26.4.1", MinecraftInstanceLocator.ExtractMinecraftVersionFromModFileName("librehaptics-minecraft-1.1.3+mc26.4.1.jar"));
        Assert.Equal("1.21.4", MinecraftInstanceLocator.ExtractMinecraftVersionFromModFileName("librehaptics-minecraft-1.1.3+mc1.21.4.jar"));
        Assert.Equal("1.20.1", MinecraftInstanceLocator.ExtractMinecraftVersionFromModFileName("librehaptics-minecraft-1.0.0+1.20.1.jar"));

        // Vanilla launcher_profiles.json with 0.20.1 loader and 26.3 MC must parse 26.3 (not 20.1)
        string home = Path.Combine(_tempRoot, "mc26_home");
        string vanillaDir = Path.Combine(home, ".minecraft");
        Directory.CreateDirectory(Path.Combine(vanillaDir, "mods"));
        File.WriteAllText(
            Path.Combine(vanillaDir, "launcher_profiles.json"),
            """
            {
              "profiles": {
                "fabric": { "lastVersionId": "fabric-loader-0.20.1-26.3" }
              }
            }
            """);

        // Prism Flatpak 26.3 instance
        string prismFlatpakInst = Path.Combine(home, ".var", "app", "org.prismlauncher.PrismLauncher", "data", "PrismLauncher", "instances", "26.3 Fabric");
        Directory.CreateDirectory(Path.Combine(prismFlatpakInst, "minecraft", "mods"));
        File.WriteAllText(Path.Combine(prismFlatpakInst, "instance.cfg"), "name=26.3 Fabric\n");
        File.WriteAllText(
            Path.Combine(prismFlatpakInst, "mmc-pack.json"),
            """
            {
              "components": [
                { "uid": "net.minecraft", "version": "26.3" },
                { "uid": "net.fabricmc.fabric-loader", "version": "0.20.1" }
              ]
            }
            """);

        var instances = MinecraftInstanceLocator.DiscoverInstances(new MinecraftDiscoveryOptions(
            HomeDirectory: home,
            OverrideIsLinux: true,
            OverrideIsWindows: false));

        var vanilla = Assert.Single(instances, i => i.Kind == MinecraftInstanceKind.Vanilla);
        Assert.Equal("26.3", vanilla.MinecraftVersion);
        Assert.Equal("fabric", vanilla.ModLoader);

        var prism = Assert.Single(instances, i => i.Kind == MinecraftInstanceKind.PrismLauncher);
        Assert.Equal("26.3", prism.MinecraftVersion);
        Assert.Equal("PRISM FLATPAK · FABRIC", prism.RuntimeBadge);

        var customPrism = MinecraftInstanceLocator.InspectCustomFolder(Path.Combine(prismFlatpakInst, "minecraft", "mods"));
        Assert.NotNull(customPrism);
        Assert.Equal("26.3", customPrism!.MinecraftVersion);
        Assert.Equal("PRISM FLATPAK · FABRIC", customPrism.RuntimeBadge);

        // Catalog entry with variants + relative URL resolution
        var entries = GameCatalogEnvelope.ParseCatalogJson("""
            {
              "schemaVersion": 3,
              "games": [
                {
                  "id": "mod-Minecraft",
                  "name": "Minecraft",
                  "categories": ["pc", "pcvr"],
                  "targets": {
                    "pc": {
                      "modLoader": "fabric",
                      "install": {
                        "steps": [
                          {
                            "kind": "mod_file",
                            "fileName": "librehaptics-minecraft-1.1.3+mc1.21.4.jar",
                            "downloadUrl": "releases/download/v1.1.3/librehaptics-minecraft-1.1.3+mc1.21.4.jar",
                            "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                            "targetPath": "mods",
                            "replacePrefix": "librehaptics-minecraft-",
                            "writeVersionMarker": true,
                            "variants": [
                              {
                                "gameVersions": ["1.21.4"],
                                "fileName": "librehaptics-minecraft-1.1.3+mc1.21.4.jar",
                                "downloadUrl": "releases/download/v1.1.3/librehaptics-minecraft-1.1.3+mc1.21.4.jar",
                                "sha256": "1111111111111111111111111111111111111111111111111111111111111111"
                              },
                              {
                                "gameVersions": ["26.1", "26.1.1", "26.1.2"],
                                "fileName": "librehaptics-minecraft-1.1.3+mc26.1.2.jar",
                                "downloadUrl": "releases/download/v1.1.3/librehaptics-minecraft-1.1.3+mc26.1.2.jar",
                                "sha256": "2222222222222222222222222222222222222222222222222222222222222222"
                              },
                              {
                                "gameVersions": ["26.3"],
                                "fileName": "librehaptics-minecraft-1.1.3+mc26.3.jar",
                                "downloadUrl": "releases/download/v1.1.3/librehaptics-minecraft-1.1.3+mc26.3.jar",
                                "sha256": "3333333333333333333333333333333333333333333333333333333333333333"
                              }
                            ]
                          }
                        ]
                      }
                    }
                  }
                }
              ]
            }
            """, sourceUrl: "https://github.com/LibreHaptics/mod-Minecraft/");

        var mcEntry = Assert.Single(entries);
        var baseStep = mcEntry.GetEffectiveArtifacts(CatalogTargetPlatform.Pc)[0];
        Assert.Equal("https://github.com/LibreHaptics/mod-Minecraft/releases/download/v1.1.3/librehaptics-minecraft-1.1.3+mc26.3.jar", baseStep.Variants[2].DownloadUrl);

        // 26.3 picks +mc26.3.jar without mutating parent step
        var resolved263 = MinecraftInstanceLocator.ResolveArtifactsForInstance(mcEntry, CatalogTargetPlatform.Pc, prism, out string? err263);
        Assert.Null(err263);
        Assert.Single(resolved263);
        Assert.Equal("librehaptics-minecraft-1.1.3+mc26.3.jar", resolved263[0].FileName);
        Assert.Equal("3333333333333333333333333333333333333333333333333333333333333333", resolved263[0].Sha256);
        Assert.Equal("mods", resolved263[0].TargetPath);
        Assert.Equal("librehaptics-minecraft-1.1.3+mc1.21.4.jar", baseStep.FileName);

        // 26.1 picks +mc26.1.2.jar via gameVersions and evaluates as compatible
        var inst261 = prism with { Name = "26.1 Fabric", MinecraftVersion = "26.1" };
        var resolved261 = MinecraftInstanceLocator.ResolveArtifactsForInstance(mcEntry, CatalogTargetPlatform.Pc, inst261, out string? err261);
        Assert.Null(err261);
        Assert.Equal("librehaptics-minecraft-1.1.3+mc26.1.2.jar", resolved261[0].FileName);
        Assert.Null(MinecraftInstanceLocator.EvaluateVersionCompatibility(
            mcEntry,
            CatalogTargetPlatform.Pc,
            inst261,
            "librehaptics-minecraft-1.1.3+mc26.1.2.jar"));

        // Mismatch warning on 26.3 with 1.21.4 JAR suggests clicking Reinstall
        string? mismatchWarn = MinecraftInstanceLocator.EvaluateVersionCompatibility(
            mcEntry,
            CatalogTargetPlatform.Pc,
            prism,
            "librehaptics-minecraft-1.1.3+mc1.21.4.jar");
        Assert.NotNull(mismatchWarn);
        Assert.Contains("1.21.4", mismatchWarn);
        Assert.Contains("26.3", mismatchWarn);
        Assert.Contains("Reinstall", mismatchWarn);

        // Unsupported 1.19.2 refuses install with actionable error
        var inst119 = prism with { Name = "Old 1.19.2", MinecraftVersion = "1.19.2" };
        var resolved119 = MinecraftInstanceLocator.ResolveArtifactsForInstance(mcEntry, CatalogTargetPlatform.Pc, inst119, out string? err119);
        Assert.Empty(resolved119);
        Assert.NotNull(err119);
        Assert.Contains("1.19.2", err119);

        // Unknown MC version falls back to parent default step
        var instUnknown = prism with { MinecraftVersion = null };
        var resolvedFallback = MinecraftInstanceLocator.ResolveArtifactsForInstance(mcEntry, CatalogTargetPlatform.Pc, instUnknown, out string? errFallback);
        Assert.Null(errFallback);
        Assert.Equal("librehaptics-minecraft-1.1.3+mc1.21.4.jar", resolvedFallback[0].FileName);

        // Multi-range note without variants accepts 26.3 and warns for 1.19.2
        var noteOnlyEntry = new GameCatalogEntry
        {
            Id = "mod-Minecraft",
            Name = "Minecraft",
            Targets = new GamePlatformTargets
            {
                Pc = new GamePlatformTargetSpec
                {
                    ModLoader = "fabric",
                    Note = "Fabric JARs for 1.20.1-1.21.11 and 26.1-26.4.1 are published on Releases."
                }
            }
        };
        Assert.Null(MinecraftInstanceLocator.EvaluateVersionCompatibility(noteOnlyEntry, CatalogTargetPlatform.Pc, prism));
        string? noteWarn = MinecraftInstanceLocator.EvaluateVersionCompatibility(noteOnlyEntry, CatalogTargetPlatform.Pc, inst119);
        Assert.NotNull(noteWarn);
        Assert.Contains("1.19.2", noteWarn);
    }
}
