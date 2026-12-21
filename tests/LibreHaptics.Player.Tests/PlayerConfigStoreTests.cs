using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Tests;

public sealed class PlayerConfigStoreTests : IDisposable
{
    private readonly string _tempDir;

    public PlayerConfigStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lh_cfg_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void CreateDefault_ResolvesStandaloneVsDesktopCapabilitiesCorrectly()
    {
        PlayerConfig standalone = PlayerConfigStore.CreateDefault(PlatformCapabilities.QuestStandalone);
        Assert.Equal(PlayerConfigStore.DefaultStandaloneCatalogUrl, standalone.GameCatalogUrl);
        Assert.Equal("/sdcard/LibreHaptics", standalone.PacksDirectory);
        Assert.Equal(250, standalone.DspNormalFrequencyHz);
        Assert.Equal(500, standalone.DspCombatFrequencyHz);

        string desktopPacks = Path.Combine(_tempDir, "desktop_packs");
        var desktopCaps = PlatformCapabilities.CreateDesktop(isWindows: false, defaultPacksDir: desktopPacks);
        PlayerConfig desktop = PlayerConfigStore.CreateDefault(desktopCaps, desktopPacks);

        Assert.Equal(PlayerConfigStore.DefaultPcCatalogUrl, desktop.GameCatalogUrl);
        Assert.Equal(desktopPacks, desktop.PacksDirectory);
        Assert.True(desktop.MinimizeToTrayOnClose);
        Assert.False(desktop.AutostartWithOs);
        Assert.False(desktop.StartMinimized);
        Assert.True(desktop.EnableSharedMemoryIpc);
        Assert.Equal(250, desktop.DspNormalFrequencyHz);
        Assert.Equal(500, desktop.DspCombatFrequencyHz);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsDesktopFieldsAtomicallyWithoutTmpLeftovers()
    {
        string cfgDir = Path.Combine(_tempDir, "atomic");
        string desktopPacks = Path.Combine(_tempDir, "packs");
        var caps = PlatformCapabilities.CreateDesktop(isWindows: true, defaultPacksDir: desktopPacks);

        var original = PlayerConfigStore.CreateDefault(caps, desktopPacks);
        original.MinimizeToTrayOnClose = false;
        original.StartMinimized = true;
        original.AutostartWithOs = true;
        original.EnableSharedMemoryIpc = false;
        original.WindowWidth = 1440;
        original.WindowHeight = 900;

        PlayerConfigStore.Save(cfgDir, original);

        Assert.Empty(Directory.GetFiles(cfgDir, "*.tmp"));

        PlayerConfig reloaded = PlayerConfigStore.Load(cfgDir, caps, desktopPacks);
        Assert.False(reloaded.MinimizeToTrayOnClose);
        Assert.True(reloaded.StartMinimized);
        Assert.True(reloaded.AutostartWithOs);
        Assert.False(reloaded.EnableSharedMemoryIpc);
        Assert.Equal(1440, reloaded.WindowWidth);
        Assert.Equal(900, reloaded.WindowHeight);
    }

    [Fact]
    public void Load_IgnoresRemovedLegacyEmulatorFieldsWithoutError()
    {
        string cfgDir = Path.Combine(_tempDir, "legacy_emulators");
        Directory.CreateDirectory(cfgDir);
        string cfgPath = PlayerConfigStore.GetConfigFilePath(cfgDir);

        File.WriteAllText(
            cfgPath,
            """
            {
              "EnableBhapticsEmulator": true,
              "EnableTrueGearEmulator": true,
              "EnableOwoEmulator": true,
              "VirtualTrueGearListenPort": 18233,
              "VirtualOwoListenPort": 54020,
              "EmsMaxCurrentMa": 32.0
            }
            """);

        PlayerConfig loaded = PlayerConfigStore.Load(cfgDir);
        Assert.Equal(32.0f, loaded.EmsMaxCurrentMa, 2);
        Assert.False(File.Exists(cfgPath + ".corrupt"));
    }

    [Fact]
    public void Load_MigratesLegacyCatalogUrlAndSdcardPacksPathOnDesktop()
    {
        string cfgDir = Path.Combine(_tempDir, "migrate");
        Directory.CreateDirectory(cfgDir);
        string cfgPath = PlayerConfigStore.GetConfigFilePath(cfgDir);

        File.WriteAllText(
            cfgPath,
            """
            {
              "GameCatalogUrl": "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-GameCatalog/main/quest-games.json",
              "PacksDirectory": "/sdcard/LibreHaptics"
            }
            """);

        string desktopPacks = Path.Combine(_tempDir, "linux_packs");
        var caps = PlatformCapabilities.CreateDesktop(isWindows: false, defaultPacksDir: desktopPacks);
        PlayerConfig migrated = PlayerConfigStore.Load(cfgDir, caps, desktopPacks);

        Assert.Equal(PlayerConfigStore.DefaultPcCatalogUrl, migrated.GameCatalogUrl);
        Assert.Equal(desktopPacks, migrated.PacksDirectory);
    }

    [Fact]
    public void Load_BacksUpCorruptJsonAndFallsBackToDefaults()
    {
        string cfgDir = Path.Combine(_tempDir, "corrupt");
        Directory.CreateDirectory(cfgDir);
        string cfgPath = PlayerConfigStore.GetConfigFilePath(cfgDir);
        File.WriteAllText(cfgPath, "{ broken-json ::: [");

        string desktopPacks = Path.Combine(_tempDir, "fallback_packs");
        var caps = PlatformCapabilities.CreateDesktop(isWindows: false, defaultPacksDir: desktopPacks);
        PlayerConfig recovered = PlayerConfigStore.Load(cfgDir, caps, desktopPacks);

        Assert.True(File.Exists(cfgPath + ".corrupt"));
        Assert.Equal(PlayerConfigStore.DefaultPcCatalogUrl, recovered.GameCatalogUrl);
        Assert.Equal(desktopPacks, recovered.PacksDirectory);
        Assert.True(recovered.MinimizeToTrayOnClose);
    }
}
