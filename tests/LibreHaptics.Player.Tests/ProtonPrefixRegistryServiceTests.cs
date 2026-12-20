using System.Text;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services;
using LibreHaptics.Player.Core.Services.Desktop;

namespace LibreHaptics.Player.Tests;

public sealed class ProtonPrefixRegistryServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public ProtonPrefixRegistryServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "lh_proton_reg_" + Guid.NewGuid().ToString("N"));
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

    [Theory]
    [InlineData("winhttp", "winhttp")]
    [InlineData("WINHTTP.DLL", "winhttp")]
    [InlineData(" version.dll ", "version")]
    [InlineData("dinput8", "dinput8")]
    [InlineData("my_proxy-1.0.dll", "my_proxy-1.0")]
    public void TryNormalizeDllName_AcceptsAndNormalizesValidNames(string raw, string expected)
    {
        Assert.True(ProtonPrefixRegistryService.TryNormalizeDllName(raw, out string actual));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".dll")]
    [InlineData("../winhttp")]
    [InlineData("foo/winhttp")]
    [InlineData(@"foo\winhttp")]
    [InlineData("win\"http")]
    [InlineData("win'http")]
    [InlineData("win\nhttp")]
    [InlineData("win\0http")]
    [InlineData(".winhttp")]
    [InlineData("winhttp.")]
    [InlineData("win..http")]
    public void TryNormalizeDllName_RejectsUnsafeNames(string raw)
    {
        Assert.False(ProtonPrefixRegistryService.TryNormalizeDllName(raw, out _));
    }

    [Fact]
    public void BuildLaunchOptionFallback_FormatsSingleAndMultipleDlls()
    {
        Assert.Equal(
            "WINEDLLOVERRIDES=\"winhttp=n,b\" %command%",
            ProtonPrefixRegistryService.BuildLaunchOptionFallback(["WINHTTP.DLL"]));

        Assert.Equal(
            "WINEDLLOVERRIDES=\"winhttp=n,b;version=n,b\" %command%",
            ProtonPrefixRegistryService.BuildLaunchOptionFallback(["winhttp", "version.dll", "WINHTTP"]));

        Assert.Equal(
            string.Empty,
            ProtonPrefixRegistryService.BuildLaunchOptionFallback(["../bad", ""]));
    }

    [Fact]
    public void InspectAndApply_WhenPrefixOrUserRegMissing_ReturnsPrefixMissingWithoutCreatingFile()
    {
        string missingPrefix = Path.Combine(_tempRoot, "no_prefix");
        var inspect = ProtonPrefixRegistryService.InspectOverrides(missingPrefix, ["winhttp"]);
        Assert.Equal(ProtonOverrideStatus.PrefixMissing, inspect.Status);
        Assert.Equal("WINEDLLOVERRIDES=\"winhttp=n,b\" %command%", inspect.LaunchOptionFallback);

        var apply = ProtonPrefixRegistryService.ApplyOverrides(missingPrefix, ["winhttp"]);
        Assert.False(apply.Success);
        Assert.Equal(ProtonOverrideStatus.PrefixMissing, apply.Status);
        Assert.False(Directory.Exists(missingPrefix));
    }

    [Fact]
    public void ApplyOverrides_ExistingSectionWithTimestamp_PreservesCustomValuesCommentsCrlfAndNoBom()
    {
        string pfx = Path.Combine(_tempRoot, "pfx_existing");
        Directory.CreateDirectory(pfx);
        string userReg = Path.Combine(pfx, "user.reg");
        string original =
            "WINE REGISTRY Version 2\r\n" +
            "; User registry header\r\n" +
            "\r\n" +
            "[Software\\\\Wine\\\\DllOverrides] 1734000000\r\n" +
            "#time=1db500000000000\r\n" +
            "\"winhttp\"=\"builtin\"\r\n" +
            "\"*d3d11\"=\"native\"\r\n" +
            "\"custom\"=\"native,builtin\"\r\n" +
            "\r\n" +
            "[Software\\\\Valve\\\\Steam]\r\n" +
            "\"Language\"=\"english\"\r\n";

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(userReg, original, utf8NoBom);

        var apply = ProtonPrefixRegistryService.ApplyOverrides(pfx, ["winhttp", "d3d11", "version.dll"]);
        Assert.True(apply.Success, apply.Message);
        Assert.Equal(ProtonOverrideStatus.Configured, apply.Status);
        Assert.Equal(["version"], apply.NewlyAdded);
        Assert.Equal(["winhttp", "d3d11"], apply.AlreadyPresent);

        string backupPath = Path.Combine(pfx, ProtonPrefixRegistryService.BackupFileName);
        Assert.True(File.Exists(backupPath));
        Assert.Equal(original, File.ReadAllText(backupPath, utf8NoBom));

        byte[] rawBytes = File.ReadAllBytes(userReg);
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);

        string updated = utf8NoBom.GetString(rawBytes);
        Assert.Contains("\r\n", updated);
        Assert.Contains("\"winhttp\"=\"builtin\"\r\n", updated);
        Assert.Contains("\"*d3d11\"=\"native\"\r\n", updated);
        Assert.Contains("\"custom\"=\"native,builtin\"\r\n", updated);
        Assert.Contains("\"version\"=\"native,builtin\"\r\n", updated);
        Assert.Contains("; User registry header\r\n", updated);
        Assert.Contains("[Software\\\\Valve\\\\Steam]\r\n\"Language\"=\"english\"\r\n", updated);

        // Second apply should be a no-op and must not overwrite original backup
        var apply2 = ProtonPrefixRegistryService.ApplyOverrides(pfx, ["winhttp", "version"]);
        Assert.True(apply2.Success);
        Assert.Empty(apply2.NewlyAdded);
        Assert.Equal(original, File.ReadAllText(backupPath, utf8NoBom));
    }

    [Fact]
    public void ApplyOverrides_WhenSectionMissing_AppendsSectionCleanly()
    {
        string pfx = Path.Combine(_tempRoot, "pfx_new_section");
        Directory.CreateDirectory(pfx);
        string userReg = Path.Combine(pfx, "user.reg");
        File.WriteAllText(userReg, "WINE REGISTRY Version 2\n[Software\\\\Wine]\n\"Version\"=\"win10\"\n");

        var apply = ProtonPrefixRegistryService.ApplyOverrides(pfx, ["winhttp"]);
        Assert.True(apply.Success, apply.Message);
        Assert.Equal(["winhttp"], apply.NewlyAdded);

        string updated = File.ReadAllText(userReg);
        Assert.Contains("[Software\\\\Wine\\\\DllOverrides] ", updated);
        Assert.Contains("\"winhttp\"=\"native,builtin\"\n", updated);
        Assert.Equal(ProtonOverrideStatus.Configured, ProtonPrefixRegistryService.InspectOverrides(pfx, ["winhttp"]).Status);
    }

    [Fact]
    public void ApplyAndRemove_WhenGameRunning_RefusesWriteAndLeavesUserRegUntouched()
    {
        string pfx = Path.Combine(_tempRoot, "pfx_running");
        Directory.CreateDirectory(pfx);
        string userReg = Path.Combine(pfx, "user.reg");
        const string original = "WINE REGISTRY Version 2\n[Software\\\\Wine\\\\DllOverrides] 1734000000\n\"winhttp\"=\"native,builtin\"\n";
        File.WriteAllText(userReg, original);

        var inspect = ProtonPrefixRegistryService.InspectOverrides(pfx, ["version"], isGameRunning: () => true);
        Assert.Equal(ProtonOverrideStatus.GameRunning, inspect.Status);

        var apply = ProtonPrefixRegistryService.ApplyOverrides(pfx, ["version"], isGameRunning: () => true);
        Assert.False(apply.Success);
        Assert.Equal(ProtonOverrideStatus.GameRunning, apply.Status);
        Assert.Equal(original, File.ReadAllText(userReg));

        var remove = ProtonPrefixRegistryService.RemoveOverrides(pfx, ["winhttp"], isGameRunning: () => true);
        Assert.False(remove.Success);
        Assert.Equal(ProtonOverrideStatus.GameRunning, remove.Status);
        Assert.Equal(original, File.ReadAllText(userReg));
    }

    [Fact]
    public void ApplyOverrides_WhenUserRegIsSymlink_RejectsEscape()
    {
        if (!OperatingSystem.IsLinux())
            return;

        string pfx = Path.Combine(_tempRoot, "pfx_symlink");
        Directory.CreateDirectory(pfx);
        string outsideFile = Path.Combine(_tempRoot, "outside.reg");
        File.WriteAllText(outsideFile, "WINE REGISTRY Version 2\n");
        string symlinkReg = Path.Combine(pfx, "user.reg");
        File.CreateSymbolicLink(symlinkReg, outsideFile);

        var apply = ProtonPrefixRegistryService.ApplyOverrides(pfx, ["winhttp"]);
        Assert.False(apply.Success);
        Assert.DoesNotContain("winhttp", File.ReadAllText(outsideFile));
    }

    [Fact]
    public void RemoveOverrides_RemovesOnlyTrackedKeys_PreservingPreExistingUserEntries()
    {
        string pfx = Path.Combine(_tempRoot, "pfx_remove");
        Directory.CreateDirectory(pfx);
        string userReg = Path.Combine(pfx, "user.reg");
        File.WriteAllText(
            userReg,
            "WINE REGISTRY Version 2\n[Software\\\\Wine\\\\DllOverrides] 1734000000\n\"winhttp\"=\"native,builtin\"\n\"version\"=\"native,builtin\"\n");

        var remove = ProtonPrefixRegistryService.RemoveOverrides(pfx, ["version"]);
        Assert.True(remove.Success, remove.WarningMessage);
        Assert.Equal(["version"], remove.Removed);

        string after = File.ReadAllText(userReg);
        Assert.Contains("\"winhttp\"=\"native,builtin\"", after);
        Assert.DoesNotContain("\"version\"=\"native,builtin\"", after);
    }

    [Fact]
    public async Task DesktopModStorageService_ProtonLifecycle_DetectsLoader_AppliesOverrides_ProtectsSharedLoader_AndIgnoresQuest()
    {
        string gameRoot = Path.Combine(_tempRoot, "GameDir");
        string pfx = Path.Combine(_tempRoot, "compatdata", "999999", "pfx");
        string pluginsDir = Path.Combine(gameRoot, "BepInEx", "plugins");
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(pfx);

        string userReg = Path.Combine(pfx, "user.reg");
        File.WriteAllText(userReg, "WINE REGISTRY Version 2\n[Software\\\\Wine]\n\"Version\"=\"win10\"\n");

        string modSrc = Path.Combine(_tempRoot, "MyNativeMod.dll");
        File.WriteAllText(modSrc, "dummy-mod-dll");

        string packsDir = Path.Combine(_tempRoot, "packs");
        Directory.CreateDirectory(packsDir);

        var entry = new GameCatalogEntry
        {
            Id = "pc-ProtonTest",
            Name = "Proton Test Game",
            Version = "1.0.0",
            Targets = new GamePlatformTargets
            {
                Pc = new GamePlatformTargetSpec
                {
                    SteamAppId = 999999,
                    Proton = new GameProtonSpec
                    {
                        DllOverrides = ["winhttp"],
                        RequiredLoader = new GameProtonRequiredLoaderSpec
                        {
                            Name = "BepInEx 5",
                            DetectPath = "BepInEx/core/BepInEx.Core.dll",
                            PluginsPath = "BepInEx/plugins"
                        }
                    },
                    Install = new GameInstallSpec
                    {
                        Steps =
                        [
                            new GameInstallArtifact
                            {
                                Kind = "mod_file",
                                FileName = "MyNativeMod.dll",
                                TargetPath = "BepInEx/plugins"
                            }
                        ]
                    }
                }
            }
        };

        // Standalone/Quest must completely ignore targets.pc*.proton
        Assert.Null(entry.GetEffectiveProtonSpec(CatalogTargetPlatform.Standalone));
        Assert.NotNull(entry.GetEffectiveProtonSpec(CatalogTargetPlatform.Pc));

        var steamProton = new SteamGameInstallation(
            999999, "Proton Test Game", gameRoot, Path.Combine(_tempRoot, "steamapps"),
            SteamInstallKind.Native, pfx, UsesProton: true, "STEAM · PROTON");

        // Before installing loader or applying override
        var snapMissing = DesktopModStorageService.InspectGameDetection(
            packsDir, entry, null, null, CatalogTargetPlatform.Pc, steamProton, overrideIsLinux: true);
        Assert.Equal(ProtonOverrideStatus.NeedsApply, snapMissing.ProtonOverrideStatus);
        Assert.Contains("BepInEx 5", snapMissing.MissingModLoaderWarning);
        Assert.Equal("WINEDLLOVERRIDES=\"winhttp=n,b\" %command%", snapMissing.ProtonLaunchOptionFallback);

        // Install mod -> succeeds and applies winhttp override
        var installRes = await DesktopModStorageService.InstallModArtifactAsync(
            entry,
            entry.GetEffectiveArtifacts(CatalogTargetPlatform.Pc)[0],
            modSrc,
            configuredFolder: null,
            platform: CatalogTargetPlatform.Pc,
            steamGame: steamProton,
            overrideIsLinux: true);
        Assert.True(installRes.Success, installRes.ErrorMessage);
        Assert.Equal(ProtonOverrideStatus.Configured, installRes.ProtonOverrideStatus);
        Assert.Equal(["winhttp"], installRes.AppliedProtonDllOverrides);
        Assert.Contains("\"winhttp\"=\"native,builtin\"", File.ReadAllText(userReg));

        // Add loader file (different casing) -> warning clears on Linux case-insensitive check
        string loaderCoreDir = Path.Combine(gameRoot, "BepInEx", "core");
        Directory.CreateDirectory(loaderCoreDir);
        File.WriteAllText(Path.Combine(loaderCoreDir, "bepinex.core.dll"), "loader");

        var meta = new InstalledGameMeta
        {
            Id = entry.Id,
            Version = "1.0.0",
            InstalledTargetFolder = gameRoot,
            InstalledArtifactFiles = installRes.InstalledFiles.ToList(),
            AppliedProtonDllOverrides = installRes.AppliedProtonDllOverrides!.ToList()
        };

        var snapReady = DesktopModStorageService.InspectGameDetection(
            packsDir, entry, meta, null, CatalogTargetPlatform.Pc, steamProton, overrideIsLinux: true);
        Assert.Equal(ProtonOverrideStatus.Configured, snapReady.ProtonOverrideStatus);
        Assert.Null(snapReady.MissingModLoaderWarning);

        // Add another user mod in plugins/ -> uninstall must KEEP winhttp override and emit warning
        string otherMod = Path.Combine(pluginsDir, "AnotherUserMod.dll");
        File.WriteAllText(otherMod, "other-mod");

        var uninstallShared = await DesktopModStorageService.UninstallModArtifactsAsync(
            entry, meta, null, CatalogTargetPlatform.Pc, steamProton, overrideIsLinux: true);
        Assert.Equal(1, uninstallShared.DeletedFilesCount);
        Assert.Contains("other mods remain", uninstallShared.WarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"winhttp\"=\"native,builtin\"", File.ReadAllText(userReg));

        // Remove other user mod -> uninstall now safely reverts winhttp override
        File.Delete(otherMod);
        var uninstallClean = await DesktopModStorageService.UninstallModArtifactsAsync(
            entry, meta, null, CatalogTargetPlatform.Pc, steamProton, overrideIsLinux: true);
        Assert.Null(uninstallClean.WarningMessage);
        Assert.DoesNotContain("\"winhttp\"=\"native,builtin\"", File.ReadAllText(userReg));

        // Non-Proton Linux game must ignore proton overrides completely
        var steamNative = steamProton with { UsesProton = false };
        var snapNative = DesktopModStorageService.InspectGameDetection(
            packsDir, entry, null, null, CatalogTargetPlatform.Pc, steamNative, overrideIsLinux: true);
        Assert.Equal(ProtonOverrideStatus.NotRequired, snapNative.ProtonOverrideStatus);
        Assert.Null(snapNative.MissingModLoaderWarning);
    }

    [Fact]
    public async Task DesktopModStorageService_InstallSucceedsWhenPrefixMissingOrGameRunning()
    {
        string gameRoot = Path.Combine(_tempRoot, "GameMissingPfx");
        Directory.CreateDirectory(gameRoot);
        string modSrc = Path.Combine(_tempRoot, "Mod.dll");
        File.WriteAllText(modSrc, "dll");

        var entry = new GameCatalogEntry
        {
            Id = "pc-PrefixMissing",
            Name = "Prefix Missing Game",
            Version = "1.0.0",
            Targets = new GamePlatformTargets
            {
                Pc = new GamePlatformTargetSpec
                {
                    SteamAppId = 888888,
                    Proton = new GameProtonSpec { DllOverrides = ["version"] },
                    Install = new GameInstallSpec
                    {
                        Steps = [new GameInstallArtifact { Kind = "mod_file", FileName = "Mod.dll", TargetPath = "Mods" }]
                    }
                }
            }
        };

        var steamNoPrefix = new SteamGameInstallation(
            888888, "No Prefix", gameRoot, Path.Combine(_tempRoot, "steamapps"),
            SteamInstallKind.Native, ProtonPrefixPath: null, UsesProton: true, "STEAM · PROTON");

        var resMissing = await DesktopModStorageService.InstallModArtifactAsync(
            entry, entry.GetEffectiveArtifacts(CatalogTargetPlatform.Pc)[0], modSrc, null,
            CatalogTargetPlatform.Pc, steamNoPrefix, overrideIsLinux: true);
        Assert.True(resMissing.Success);
        Assert.Equal(ProtonOverrideStatus.PrefixMissing, resMissing.ProtonOverrideStatus);
        Assert.Contains("WINEDLLOVERRIDES=\"version=n,b\" %command%", resMissing.ProtonNoticeMessage);

        string pfx = Path.Combine(_tempRoot, "running_pfx");
        Directory.CreateDirectory(pfx);
        File.WriteAllText(Path.Combine(pfx, "user.reg"), "WINE REGISTRY Version 2\n");
        var steamWithPfx = steamNoPrefix with { ProtonPrefixPath = pfx };

        var resRunning = await DesktopModStorageService.InstallModArtifactAsync(
            entry, entry.GetEffectiveArtifacts(CatalogTargetPlatform.Pc)[0], modSrc, null,
            CatalogTargetPlatform.Pc, steamWithPfx, isGameRunning: () => true, overrideIsLinux: true);
        Assert.True(resRunning.Success);
        Assert.Equal(ProtonOverrideStatus.GameRunning, resRunning.ProtonOverrideStatus);
    }

    [Fact]
    public void IsGameRunning_DetectsMatchingFakeProcWineserverPrefix()
    {
        string fakeProc = Path.Combine(_tempRoot, "proc");
        string pidDir = Path.Combine(fakeProc, "12345");
        string pfx = Path.Combine(_tempRoot, "pfx_proc");
        Directory.CreateDirectory(pidDir);
        Directory.CreateDirectory(pfx);

        File.WriteAllText(Path.Combine(pidDir, "comm"), "wineserver\n");
        File.WriteAllBytes(
            Path.Combine(pidDir, "environ"),
            Encoding.UTF8.GetBytes($"HOME=/home/test\0WINEPREFIX={pfx}\0"));

        var entry = new GameCatalogEntry { Id = "pc-ProcTest", Name = "Proc Test" };
        Assert.True(ProtonPrefixRegistryService.IsGameRunning(entry, CatalogTargetPlatform.Pc, pfx, procRoot: fakeProc));
        Assert.False(ProtonPrefixRegistryService.IsGameRunning(entry, CatalogTargetPlatform.Pc, Path.Combine(_tempRoot, "other"), procRoot: fakeProc));
    }
}
