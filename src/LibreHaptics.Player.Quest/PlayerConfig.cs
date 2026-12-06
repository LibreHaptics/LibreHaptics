using System.Text.Json;
using LibreHaptics.HAL;
using LibreHaptics.HAL.Android;
using LibreHaptics.Ingress.Lite;

namespace LibreHaptics.Player.Quest;

/// <summary>
/// Trwała konfiguracja Playera Lite zapisywana na dysku i współdzielona między UI a procesem :loom_service.
/// </summary>
public sealed class PlayerConfig
{
    public bool OwoEnabled { get; set; } = false;
    public string OwoTargetIp { get; set; } = "192.168.1.50";
    public int OwoTargetPort { get; set; } = OwoUdpBridge.DefaultPort;

    public bool BhapticsBleEnabled { get; set; } = false;
    public string BhapticsBleAddress { get; set; } = string.Empty;
    public BhapticsDeviceModel BhapticsModel { get; set; } = BhapticsDeviceModel.TactSuitX40;
    public byte BhapticsVestIntensityPct { get; set; } = 65;

    public bool BhapticsTactosyEnabled { get; set; } = false;
    public string BhapticsTactosyLeftAddress { get; set; } = string.Empty;
    public string BhapticsTactosyRightAddress { get; set; } = string.Empty;
    public byte BhapticsTactosyIntensityPct { get; set; } = 65;

    public int DspNormalFrequencyHz { get; set; } = 250;
    public int DspCombatFrequencyHz { get; set; } = 500;

    public bool TrueGearBleEnabled { get; set; } = true;
    public byte TrueGearVestIntensityPct { get; set; } = 70;
    public byte TrueGearEmsIntensityPct { get; set; } = 30;
    public int VirtualTrueGearListenPort { get; set; } = VirtualTrueGearServer.DefaultPort;

    /// <summary>Lista zainstalowanych kart modułów sprzętowych wyświetlanych w lewym panelu UI.</summary>
    public List<string> InstalledDeviceModules { get; set; } = new() { "TrueGearBle" };

    /// <summary>Adres surowego pliku JSON z listą gier w repozytorium GitHub (LibreHaptics-Catalog).</summary>
    public string GameCatalogUrl { get; set; } = "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/standalone-games.json";

    /// <summary>Ustawienia modułu Audio-to-Haptics (przechwytywanie dźwięku systemowego Android 14).</summary>
    public bool AudioToHapticsEnabled { get; set; } = false;
    public string AudioToHapticsMode { get; set; } = "BeatPunch360";
    public byte AudioToHapticsSensitivityPct { get; set; } = 65;
    public byte AudioToHapticsBassGainPct { get; set; } = 75;
    public byte AudioToHapticsBackPct { get; set; } = 90;
    public bool AudioToHapticsAllowEms { get; set; } = false;
    public bool AudioToHapticsAutoPauseOnMod { get; set; } = true;
    public bool AudioToHapticsAutoGainControl { get; set; } = true;
    public int AudioToHapticsManualGainPct { get; set; } = 150;
    public byte AudioToHapticsManualGatePct { get; set; } = 8;
    public int AudioToHapticsPulseHoldPct { get; set; } = 100;
    public int AudioToHapticsSubEqPct { get; set; } = 100;
    public int AudioToHapticsBassEqPct { get; set; } = 100;
    public int AudioToHapticsMidEqPct { get; set; } = 100;
    public int AudioToHapticsHiEqPct { get; set; } = 100;

    /// <summary>Opcjonalny asynchroniczny zapis pakietów diagnostycznych do pliku JSONL (domyślnie wyłączony).</summary>
    public bool DebugLogPacketsToDisk { get; set; } = false;

    /// <summary>Trwałe mapowanie identyfikatora gry na katalog docelowy modów (/sdcard/... lub content:// SAF tree URI).</summary>
    public Dictionary<string, string> GameTargetFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public float EmsMaxCurrentMa { get; set; } = 45.0f;
    public int BusGainCriticalPct { get; set; } = 100;
    public int BusGainRecoilPct { get; set; } = 100;
    public int BusGainEnvPct { get; set; } = 100;
    public int BusGainVitalsPct { get; set; } = 100;
    public int BusGainUiPct { get; set; } = 100;
    public string PacksDirectory { get; set; } = "/sdcard/LibreHaptics";
    public string ActivePackPath { get; set; } = string.Empty;

    public int LocalUdpEventPort { get; set; } = UdpEventReceiver.DefaultPort;
    public int VirtualOwoListenPort { get; set; } = VirtualOwoServer.DefaultPort;
}

/// <summary>
/// Atomowy magazyn konfiguracji JSON (błyskawiczny odczyt przy starcie :loom_service).
/// </summary>
public static class PlayerConfigStore
{
    private const string LegacyDefaultCatalogUrl =
        "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-GameCatalog/main/quest-games.json";

    public const string DefaultCatalogUrl =
        "https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/standalone-games.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string GetConfigFilePath(global::Android.Content.Context context)
    {
        string dir = context.FilesDir?.AbsolutePath
                  ?? context.CacheDir?.AbsolutePath
                  ?? Path.GetTempPath();
        return Path.Combine(dir, "librehaptics_player_config.json");
    }

    public static PlayerConfig Load(global::Android.Content.Context context)
    {
        string path = GetConfigFilePath(context);
        try
        {
            if (!File.Exists(path)) return new PlayerConfig();
            string json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<PlayerConfig>(json, JsonOptions) ?? new PlayerConfig();
            if (string.Equals(cfg.GameCatalogUrl?.Trim(), LegacyDefaultCatalogUrl, StringComparison.OrdinalIgnoreCase))
            {
                cfg.GameCatalogUrl = DefaultCatalogUrl;
            }
            return cfg;
        }
        catch (JsonException)
        {
            try
            {
                if (File.Exists(path))
                    File.Copy(path, path + ".corrupt", overwrite: true);
            }
            catch
            {
            }
            return new PlayerConfig();
        }
        catch
        {
            return new PlayerConfig();
        }
    }

    public static void Save(global::Android.Content.Context context, PlayerConfig config)
    {
        string path = GetConfigFilePath(context);
        string tmpPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
            }
        }
    }
}
