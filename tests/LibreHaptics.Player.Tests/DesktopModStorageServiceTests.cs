using System.IO.Compression;
using System.Text;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services;
using LibreHaptics.Player.Core.Services.Desktop;

namespace LibreHaptics.Player.Tests;

public sealed class DesktopModStorageServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public DesktopModStorageServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "lh_wave3b_" + Guid.NewGuid().ToString("N"));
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
    public async Task BladeAndSorcery_ModZipInstall_DetectsManifestVersion_AndUninstallsFolderSafely()
    {
        string gameRoot = Path.Combine(_tempRoot, "Blade & Sorcery");
        string modsDir = Path.Combine(gameRoot, "BladeAndSorcery_Data", "StreamingAssets", "Mods");
        string otherModDir = Path.Combine(modsDir, "OtherMod");
        string savesDir = Path.Combine(gameRoot, "saves");
        Directory.CreateDirectory(otherModDir);
        Directory.CreateDirectory(savesDir);
        File.WriteAllText(Path.Combine(otherModDir, "keep.txt"), "keep");
        File.WriteAllText(Path.Combine(savesDir, "player.sav"), "save-data");

        string zipPath = Path.Combine(_tempRoot, "bs_mod.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var dll = zip.CreateEntry("LibreHaptics/LibreHapticsBladeAndSorcery.dll");
            using (var w = new StreamWriter(dll.Open(), Encoding.UTF8))
                w.Write("dummy-dll");

            var man = zip.CreateEntry("LibreHaptics/manifest.json");
            using (var w = new StreamWriter(man.Open(), Encoding.UTF8))
                w.Write("""{ "Name": "LibreHaptics", "ModVersion": "0.9.1" }""");
        }

        var entry = new GameCatalogEntry
        {
            Id = "mod-BladeAndSorcery",
            Name = "Blade & Sorcery",
            Version = "1.0.0",
            Targets = new GamePlatformTargets
            {
                Pcvr = new GamePlatformTargetSpec
                {
                    Detection = new GameDetectionSpec
                    {
                        MatchMode = "any",
                        VersionSource = "version_file",
                        Rules =
                        [
                            new GameDetectionRule
                            {
                                Type = "file",
                                Path = "BladeAndSorcery_Data/StreamingAssets/Mods/LibreHaptics",
                                FileName = "LibreHapticsBladeAndSorcery.dll"
                            },
                            new GameDetectionRule
                            {
                                Type = "version_file",
                                Path = "BladeAndSorcery_Data/StreamingAssets/Mods/LibreHaptics",
                                FileName = "manifest.json",
                                JsonProperty = "ModVersion"
                            }
                        ]
                    },
                    Install = new GameInstallSpec
                    {
                        Steps =
                        [
                            new GameInstallArtifact
                            {
                                Kind = "mod_zip",
                                FileName = "bs_mod.zip",
                                TargetPath = "BladeAndSorcery_Data/StreamingAssets/Mods"
                            }
                        ]
                    },
                    Uninstall = new GameUninstallSpec
                    {
                        DeleteFolders = ["BladeAndSorcery_Data/StreamingAssets/Mods/LibreHaptics"],
                        PreservePaths = ["saves"]
                    }
                }
            }
        };

        string packsDir = Path.Combine(_tempRoot, "packs");
        Directory.CreateDirectory(packsDir);

        var res = await DesktopModStorageService.InstallModArtifactAsync(
            entry,
            entry.GetEffectiveArtifacts(CatalogTargetPlatform.Pcvr)[0],
            zipPath,
            configuredFolder: null,
            platform: CatalogTargetPlatform.Pcvr,
            steamGame: new SteamGameInstallation(629730, "Blade & Sorcery", gameRoot, Path.Combine(_tempRoot, "steamapps"), SteamInstallKind.Native, null, false, "STEAM"));

        Assert.True(res.Success, res.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(modsDir, "LibreHaptics", "LibreHapticsBladeAndSorcery.dll")));

        var snap = DesktopModStorageService.InspectGameDetection(
            packsDir,
            entry,
            meta: null,
            configuredFolder: null,
            platform: CatalogTargetPlatform.Pcvr,
            steamGame: new SteamGameInstallation(629730, "Blade & Sorcery", gameRoot, Path.Combine(_tempRoot, "steamapps"), SteamInstallKind.Native, null, false, "STEAM"));

        var eval = GameInstallEvaluator.Evaluate(entry, snap, CatalogTargetPlatform.Pcvr);
        Assert.True(eval.IsInstalled);
        Assert.Equal("0.9.1", eval.EffectiveInstalledVersion);
        Assert.Equal(GameDownloadStatus.UpdateAvailable, eval.Status);

        var uninstallRes = await DesktopModStorageService.UninstallModArtifactsAsync(
            entry,
            existingMeta: null,
            configuredFolder: gameRoot,
            platform: CatalogTargetPlatform.Pcvr);

        Assert.True(uninstallRes.DeletedFilesCount >= 2);
        Assert.False(Directory.Exists(Path.Combine(modsDir, "LibreHaptics")));
        Assert.True(File.Exists(Path.Combine(otherModDir, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(savesDir, "player.sav")));
    }

    [Fact]
    public async Task Minecraft_ModFileInstall_DeduplicatesTrailingModsSubpath_AndReplacesPrefix()
    {
        string instanceRoot = Path.Combine(_tempRoot, "McInstance");
        string modsDir = Path.Combine(instanceRoot, "mods");
        string savesDir = Path.Combine(instanceRoot, "saves");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(savesDir);
        File.WriteAllText(Path.Combine(savesDir, "world.dat"), "world");
        File.WriteAllText(Path.Combine(modsDir, "librehaptics-minecraft-0.8.0.jar"), "old-jar");

        string newJarSrc = Path.Combine(_tempRoot, "librehaptics-minecraft-1.2.0.jar");
        File.WriteAllText(newJarSrc, "new-jar-bytes");

        var entry = new GameCatalogEntry
        {
            Id = "mod-Minecraft",
            Name = "Minecraft",
            Version = "1.2.0",
            Targets = new GamePlatformTargets
            {
                Pc = new GamePlatformTargetSpec
                {
                    Detection = new GameDetectionSpec
                    {
                        MatchMode = "any",
                        VersionSource = "file_name",
                        Rules =
                        [
                            new GameDetectionRule
                            {
                                Type = "file_prefix",
                                Path = "mods",
                                Prefix = "librehaptics-minecraft-",
                                Extension = ".jar",
                                VersionRegex = @"librehaptics-minecraft-([0-9]+\.[0-9]+(?:\.[0-9]+)?)"
                            }
                        ]
                    },
                    Install = new GameInstallSpec
                    {
                        Steps =
                        [
                            new GameInstallArtifact
                            {
                                Kind = "mod_file",
                                FileName = "librehaptics-minecraft-1.2.0.jar",
                                TargetPath = "mods",
                                ReplacePrefix = "librehaptics-minecraft-",
                                WriteVersionMarker = true
                            }
                        ]
                    }
                }
            }
        };

        // User explicitly picked ".../mods" instead of instance root — must NOT create ".../mods/mods"
        var installRes = await DesktopModStorageService.InstallModArtifactAsync(
            entry,
            entry.GetEffectiveArtifacts(CatalogTargetPlatform.Pc)[0],
            newJarSrc,
            configuredFolder: modsDir,
            platform: CatalogTargetPlatform.Pc);

        Assert.True(installRes.Success, installRes.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(modsDir, "librehaptics-minecraft-1.2.0.jar")));
        Assert.False(File.Exists(Path.Combine(modsDir, "librehaptics-minecraft-0.8.0.jar")));
        Assert.False(Directory.Exists(Path.Combine(modsDir, "mods")));
        Assert.True(File.Exists(Path.Combine(modsDir, GameCatalogEntry.GetVersionMarkerFileName(entry.Id))));

        var snap = DesktopModStorageService.InspectGameDetection(
            Path.Combine(_tempRoot, "packs"),
            entry,
            meta: null,
            configuredFolder: modsDir,
            platform: CatalogTargetPlatform.Pc);
        var eval = GameInstallEvaluator.Evaluate(entry, snap, CatalogTargetPlatform.Pc);
        Assert.True(eval.IsInstalled);
        Assert.Equal("1.2.0", eval.EffectiveInstalledVersion);
        Assert.Equal(GameDownloadStatus.Downloaded, eval.Status);

        var uninstallRes = await DesktopModStorageService.UninstallModArtifactsAsync(
            entry,
            existingMeta: new InstalledGameMeta
            {
                Id = entry.Id,
                InstalledTargetFolder = modsDir,
                InstalledArtifactFiles = installRes.InstalledFiles.ToList()
            },
            configuredFolder: modsDir,
            platform: CatalogTargetPlatform.Pc);

        Assert.Equal(2, uninstallRes.DeletedFilesCount);
        Assert.True(File.Exists(Path.Combine(savesDir, "world.dat")));
    }

    [Fact]
    public void ModArchiveExtractor_SupportsStripTopDirectory_AndBlocksZipBombsAndSymlinks()
    {
        string extractDir = Path.Combine(_tempRoot, "strip_dest");
        string stripZip = Path.Combine(_tempRoot, "wrapped.zip");
        using (var fs = File.Create(stripZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("OuterWrapper/InnerMod/config.json");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("{}");
        }

        var extracted = ModArchiveExtractor.ExtractSafeToDirectory(stripZip, extractDir, stripTopDirectory: true);
        Assert.Single(extracted);
        Assert.True(File.Exists(Path.Combine(extractDir, "InnerMod", "config.json")));

        // Too many entries limit
        string manyZip = Path.Combine(_tempRoot, "many.zip");
        using (var fs = File.Create(manyZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 6; i++)
                zip.CreateEntry($"f{i}.txt");
        }
        Assert.Throws<InvalidDataException>(() =>
            ModArchiveExtractor.ValidateArchive(manyZip, maxEntries: 5));

        // Streamed uncompressed byte bomb check
        string bigZip = Path.Combine(_tempRoot, "big.zip");
        using (var fs = File.Create(bigZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("payload.bin");
            using var s = e.Open();
            byte[] zeros = new byte[4096];
            for (int i = 0; i < 4; i++) s.Write(zeros, 0, zeros.Length);
        }
        Assert.Throws<InvalidDataException>(() =>
            ModArchiveExtractor.ExtractSafeToDirectory(bigZip, Path.Combine(_tempRoot, "big_dest"), maxTotalUncompressedBytes: 8192));

        // Pre-existing symlink escape inside destination dir is blocked on extract
        if (OperatingSystem.IsLinux())
        {
            string symDest = Path.Combine(_tempRoot, "sym_dest");
            string outsideDir = Path.Combine(_tempRoot, "outside");
            Directory.CreateDirectory(symDest);
            Directory.CreateDirectory(outsideDir);
            Directory.CreateSymbolicLink(Path.Combine(symDest, "InnerMod"), outsideDir);

            Assert.Throws<InvalidDataException>(() =>
                ModArchiveExtractor.ExtractSafeToDirectory(stripZip, symDest, stripTopDirectory: true));
            Assert.False(File.Exists(Path.Combine(outsideDir, "config.json")));
        }
    }

    [Fact]
    public async Task SecurityGuards_RejectCorruptArchiveBeforeDelete_BadSha_UnsafePaths_AndFileUrls()
    {
        // Verify bad Zip-Slip / SHA archive NEVER deletes existing replacePrefix file
        string gameRoot = Path.Combine(_tempRoot, "GameRoot");
        string modsDir = Path.Combine(gameRoot, "mods");
        Directory.CreateDirectory(modsDir);
        string existingMod = Path.Combine(modsDir, "mymod-1.0.jar");
        File.WriteAllText(existingMod, "working-mod");

        string evilZip = Path.Combine(_tempRoot, "evil.zip");
        using (var fs = File.Create(evilZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entryZip = zip.CreateEntry("../escape.txt");
            using var w = new StreamWriter(entryZip.Open(), Encoding.UTF8);
            w.Write("pwned");
        }

        var entry = new GameCatalogEntry
        {
            Id = "mod-Test",
            Name = "Test",
            Version = "2.0.0",
            Targets = new GamePlatformTargets
            {
                Pc = new GamePlatformTargetSpec
                {
                    Install = new GameInstallSpec
                    {
                        Steps =
                        [
                            new GameInstallArtifact
                            {
                                Kind = "mod_zip",
                                FileName = "evil.zip",
                                TargetPath = "mods",
                                ReplacePrefix = "mymod-"
                            }
                        ]
                    }
                }
            }
        };

        var badZipRes = await DesktopModStorageService.InstallModArtifactAsync(
            entry,
            entry.GetEffectiveArtifacts(CatalogTargetPlatform.Pc)[0],
            evilZip,
            gameRoot,
            CatalogTargetPlatform.Pc);

        Assert.False(badZipRes.Success);
        Assert.True(File.Exists(existingMod));

        // SHA-256 mismatch blocked defensively
        string goodJar = Path.Combine(_tempRoot, "mymod-2.0.jar");
        File.WriteAllText(goodJar, "actual-content");
        var shaArtifact = new GameInstallArtifact
        {
            Kind = "mod_file",
            FileName = "mymod-2.0.jar",
            TargetPath = "mods",
            Sha256 = new string('0', 64)
        };
        var shaRes = await DesktopModStorageService.InstallModArtifactAsync(
            entry, shaArtifact, goodJar, gameRoot, CatalogTargetPlatform.Pc);
        Assert.False(shaRes.Success);
        Assert.Contains("SHA-256", shaRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // IsSafeDeletionPath + UNC hardening
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/var/home", null));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("C:/Users", null));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("C:", null));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath(@"\\server\share", null));
        Assert.True(GameInstallEvaluator.IsSafeDeletionPath(@"\\server\share\Games\ModFolder", null));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/games/steam/steamapps/common", null));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath("/home/user/.minecraft", null));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath(gameRoot, null, forbiddenExactRoot: gameRoot));
        Assert.False(GameInstallEvaluator.IsSafeDeletionPath(Path.GetDirectoryName(gameRoot), null, forbiddenExactRoot: gameRoot));

        // file:// download URL rejected
        var catalog = new GitHubGameCatalogService();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            catalog.DownloadFileStreamingAsync("file:///etc/passwd", Path.Combine(_tempRoot, "out.bin"), null));

        // Relative requiredGameDataPaths anchored against baseRoot
        string dataFile = Path.Combine(gameRoot, "Data", "sharedassets0.assets");
        Directory.CreateDirectory(Path.GetDirectoryName(dataFile)!);
        File.WriteAllText(dataFile, "ok");
        var relEntry = new GameCatalogEntry
        {
            Id = "game-rel",
            RequiredGameDataPaths = ["Data/sharedassets0.assets", "Data/missing.assets"]
        };
        var missing = GameInstallEvaluator.FindMissingGameDataPaths(relEntry, platform: CatalogTargetPlatform.Pc, baseRoot: gameRoot);
        Assert.Single(missing);
        Assert.Equal("Data/missing.assets", missing[0]);
    }
}
