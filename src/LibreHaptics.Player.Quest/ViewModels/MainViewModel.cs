using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.Player.Quest.Models;
using LibreHaptics.Player.Quest.Services;

namespace LibreHaptics.Player.Quest.ViewModels;

/// <summary>
/// Element listy wyboru aktywnej paczki .lhfxpack w Settings (Auto lub konkretny plik na dysku).
/// </summary>
public sealed record PackSelectionOption(string DisplayName, string FilePath)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Root ViewModel connecting the top bar (Settings, :loom_service status, EMS STOP),
/// left hardware sidebar, right panel (Audio to Haptics + Live Vest Grid 2D, Packet Diagnostics, GitHub Game Library),
/// and modal overlays (Settings, Add Hardware).
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly GitHubGameCatalogService _catalogService = new();
    private readonly List<GameItemViewModel> _allGames = new();
    private readonly HashSet<string> _pendingApkGames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InstalledGameMeta> _pendingApkMeta = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (GameCatalogEntry Entry, bool RemoveLocalPack, string LocalPackBefore, string? ConfiguredFolder, InstalledGameMeta? ExistingMeta)> _pendingApkUninstalls = new(StringComparer.OrdinalIgnoreCase);
    private bool _isLoadingConfig;
    private bool _isRefreshingInstallStates;
    private bool _pendingRefreshInstallStates;
    private bool _pendingCatalogRefresh;
    private long _lastResumeRefreshTickMs;
    private string _lastSavedCatalogUrl = string.Empty;
    private string? _lastServiceError;

    // --- :loom_service status, safety & Live Vest Grid 2D ---
    [ObservableProperty] private string _serviceBadgeText = "STARTING...";
    [ObservableProperty] private IBrush _serviceStatusBrush = UiPalette.StatusDisconnected;
    [ObservableProperty] private bool _killSwitchActive;
    [ObservableProperty] private string _clockMode = "Idle";
    [ObservableProperty] private string _activeGameId = "*";
    [ObservableProperty] private int _activeVoices;
    [ObservableProperty] private long _receivedPackets;
    [ObservableProperty] private double _peakChargeUc;
    [ObservableProperty] private string _errorBanner = string.Empty;
    [ObservableProperty] private string _packetHistoryFilePath = "/sdcard/Android/data/org.librehaptics.player.quest/files/packet_history.jsonl";
    [ObservableProperty] private byte[] _liveVestLevels = new byte[42];
    [ObservableProperty] private string _activeVestChannelsText = "ACTIVE: 0/40";
    [ObservableProperty] private string _appVersionText = "v0.5.1";

    // --- Overlays ---
    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private bool _isAddDeviceOpen;

    // --- Global settings ---
    [ObservableProperty] private float _emsMaxCurrentMa = 45.0f;
    [ObservableProperty] private int _busGainCriticalPct = 100;
    [ObservableProperty] private int _busGainRecoilPct = 100;
    [ObservableProperty] private int _busGainEnvPct = 100;
    [ObservableProperty] private int _busGainVitalsPct = 100;
    [ObservableProperty] private int _busGainUiPct = 100;
    [ObservableProperty] private string _gameCatalogUrl = PlayerConfigStore.DefaultCatalogUrl;
    [ObservableProperty] private string _packsDirectory = "/sdcard/LibreHaptics";
    [ObservableProperty] private string _activePackPath = string.Empty;
    [ObservableProperty] private PackSelectionOption? _selectedPackOption;
    [ObservableProperty] private bool _debugLogPacketsToDisk;
    [ObservableProperty] private int _selectedNormalClockIndex = 3; // 250 Hz
    [ObservableProperty] private int _selectedCombatClockIndex = 4; // 500 Hz

    private static readonly int[] NormalClockHzValues = [100, 125, 200, 250, 350, 500];
    private static readonly int[] CombatClockHzValues = [125, 200, 250, 350, 500, 750, 1000];

    public IReadOnlyList<string> NormalClockOptions { get; } =
    [
        "100 Hz", "125 Hz", "200 Hz", "250 Hz (default)", "350 Hz", "500 Hz"
    ];

    public IReadOnlyList<string> CombatClockOptions { get; } =
    [
        "125 Hz", "200 Hz", "250 Hz", "350 Hz", "500 Hz (default)", "750 Hz", "1000 Hz"
    ];

    // --- Right panel: filter, sort & GitHub catalog ---
    [ObservableProperty] private int _selectedFilterIndex;
    [ObservableProperty] private int _selectedSortIndex;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private bool _isCatalogLoading;
    [ObservableProperty] private string _catalogSourceText = "Syncing catalog...";
    [ObservableProperty] private string _catalogErrorDetail = string.Empty;

    public IReadOnlyList<string> FilterOptions { get; } =
    [
        "All",
        "Installed",
        "Not Installed",
        "Update Available"
    ];

    public IReadOnlyList<string> SortOptions { get; } =
    [
        "Sort: A - Z",
        "Sort: Z - A",
        "Sort: Status"
    ];

    public AudioToHapticsViewModel AudioToHaptics { get; }

    public ObservableCollection<DeviceModuleViewModel> InstalledDevices { get; } = new();
    public ObservableCollection<AvailableDeviceOption> AvailableDevicesToAdd { get; } = new();
    public ObservableCollection<GameItemViewModel> FilteredGames { get; } = new();
    public ObservableCollection<string> RecentPacketLogs { get; } = new();
    public ObservableCollection<PackSelectionOption> AvailablePackOptions { get; } = new();

    public bool HasNoAvailableDevicesToAdd => AvailableDevicesToAdd.Count == 0;
    public bool IsCatalogUnavailable => _allGames.Count == 0 && !IsCatalogLoading;
    public bool HasNoMatchingFilteredGames => _allGames.Count > 0 && FilteredGames.Count == 0 && !IsCatalogLoading;
    public bool HasNoPacketLogs => RecentPacketLogs.Count == 0;

    public bool HasActiveGame => !string.IsNullOrWhiteSpace(ActiveGameId) && !string.Equals(ActiveGameId, "*", StringComparison.Ordinal);

    public string ActiveGameBadgeText
    {
        get
        {
            if (!HasActiveGame) return string.Empty;
            string clean = ActiveGameId.StartsWith("standalone-", StringComparison.OrdinalIgnoreCase)
                ? ActiveGameId["standalone-".Length..]
                : ActiveGameId;
            return $"GAME: {clean.ToUpperInvariant()}";
        }
    }

    public string ActiveGameSettingsLabel => HasActiveGame
        ? $"Detected game: {ActiveGameId}"
        : "Detected game: none (waiting for game launch / BindService)";

    public bool HasEmsCapableDevice =>
        KillSwitchActive ||
        InstalledDevices.Any(d => d.Kind is DeviceModuleKind.TrueGearBle or DeviceModuleKind.OwoUdp);

    public string KillSwitchButtonText => KillSwitchActive ? "START" : "STOP";

    private static readonly IReadOnlyList<(DeviceModuleKind Kind, string Name, string Subtitle, string Badge, bool IsComingSoon)> AllDeviceCatalog =
    [
        (DeviceModuleKind.TrueGearBle, "TrueGear Vest", "40 motors + 2 arm EMS", "BLE", false),
        (DeviceModuleKind.BhapticsBle, "bHaptics TactSuit", "TactSuit X40 / X16", "BLE", false),
        (DeviceModuleKind.BhapticsTactosyBle, "bHaptics Tactosy", "Arms L / R (Tactosy / TactSleeve)", "BLE", false),
        (DeviceModuleKind.OwoUdp, "OWO Skin", "EMS support requires real hardware testing before release. Support on BMAC helps fund a vest.", "UNVERIFIED · SOON", true)
    ];

    public MainViewModel()
    {
        AudioToHaptics = new AudioToHapticsViewModel(
            SaveAudioSettingsLive,
            err => ErrorBanner = err);
        RebuildAvailableDevices();
    }

    partial void OnSelectedFilterIndexChanged(int value) => RebuildFilteredGames();
    partial void OnSelectedSortIndexChanged(int value) => RebuildFilteredGames();
    partial void OnSearchQueryChanged(string value) => RebuildFilteredGames();

    partial void OnKillSwitchActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(KillSwitchButtonText));
        OnPropertyChanged(nameof(HasEmsCapableDevice));
    }

    partial void OnActiveGameIdChanged(string value)
    {
        OnPropertyChanged(nameof(HasActiveGame));
        OnPropertyChanged(nameof(ActiveGameBadgeText));
        OnPropertyChanged(nameof(ActiveGameSettingsLabel));
    }

    partial void OnSelectedPackOptionChanged(PackSelectionOption? value)
    {
        if (_isLoadingConfig || value == null) return;
        ActivePackPath = value.FilePath;
    }

    partial void OnSelectedNormalClockIndexChanged(int value)
    {
        if (_isLoadingConfig) return;
        int normalHz = NormalClockHzValues[Math.Clamp(value, 0, NormalClockHzValues.Length - 1)];
        int combatIdx = Math.Clamp(SelectedCombatClockIndex, 0, CombatClockHzValues.Length - 1);
        if (CombatClockHzValues[combatIdx] < normalHz)
        {
            int match = Array.FindIndex(CombatClockHzValues, hz => hz >= normalHz);
            if (match >= 0) SelectedCombatClockIndex = match;
        }
    }

    partial void OnSelectedCombatClockIndexChanged(int value)
    {
        if (_isLoadingConfig) return;
        int combatHz = CombatClockHzValues[Math.Clamp(value, 0, CombatClockHzValues.Length - 1)];
        int normalIdx = Math.Clamp(SelectedNormalClockIndex, 0, NormalClockHzValues.Length - 1);
        if (NormalClockHzValues[normalIdx] > combatHz)
        {
            int match = Array.FindLastIndex(NormalClockHzValues, hz => hz <= combatHz);
            if (match >= 0) SelectedNormalClockIndex = match;
        }
    }

    private static int FindClosestIndex(int[] options, int targetHz)
    {
        int bestIdx = 0;
        int bestDiff = int.MaxValue;
        for (int i = 0; i < options.Length; i++)
        {
            int diff = Math.Abs(options[i] - targetHz);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    public void LoadFromDisk()
    {
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        AppVersionText = activity.GetAppVersionDisplay();
        _isLoadingConfig = true;
        try
        {
            var cfg = PlayerConfigStore.Load(activity);
            EmsMaxCurrentMa = cfg.EmsMaxCurrentMa;
            BusGainCriticalPct = Math.Clamp(cfg.BusGainCriticalPct, 0, 150);
            BusGainRecoilPct = Math.Clamp(cfg.BusGainRecoilPct, 0, 150);
            BusGainEnvPct = Math.Clamp(cfg.BusGainEnvPct, 0, 150);
            BusGainVitalsPct = Math.Clamp(cfg.BusGainVitalsPct, 0, 150);
            BusGainUiPct = Math.Clamp(cfg.BusGainUiPct, 0, 150);
            GameCatalogUrl = cfg.GameCatalogUrl;
            _lastSavedCatalogUrl = cfg.GameCatalogUrl;
            PacksDirectory = cfg.PacksDirectory;
            ActivePackPath = cfg.ActivePackPath;
            _ = RefreshAvailablePacksAsync();
            DebugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
            SelectedNormalClockIndex = FindClosestIndex(NormalClockHzValues, cfg.DspNormalFrequencyHz);
            SelectedCombatClockIndex = FindClosestIndex(CombatClockHzValues, cfg.DspCombatFrequencyHz);
            AudioToHaptics.LoadFromConfig(cfg);

            InstalledDevices.Clear();
            var moduleNames = cfg.InstalledDeviceModules is { Count: > 0 }
                ? cfg.InstalledDeviceModules
                : InferLegacyModules(cfg);

            foreach (string rawKind in moduleNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Enum.TryParse<DeviceModuleKind>(rawKind, ignoreCase: true, out var kind) &&
                    kind != DeviceModuleKind.OwoUdp)
                {
                    var vm = CreateModuleViewModel(kind);
                    vm.LoadFromConfig(cfg);
                    InstalledDevices.Add(vm);
                }
            }

            if (InstalledDevices.Count == 0)
            {
                var fallback = CreateModuleViewModel(DeviceModuleKind.TrueGearBle);
                fallback.LoadFromConfig(cfg);
                InstalledDevices.Add(fallback);
            }

            RebuildAvailableDevices();
            OnPropertyChanged(nameof(HasEmsCapableDevice));
        }
        finally
        {
            _isLoadingConfig = false;
        }

        _ = RefreshCatalogAsync();
    }

    private static List<string> InferLegacyModules(PlayerConfig cfg)
    {
        var list = new List<string>();
        if (cfg.TrueGearBleEnabled) list.Add(nameof(DeviceModuleKind.TrueGearBle));
        if (cfg.BhapticsBleEnabled) list.Add(nameof(DeviceModuleKind.BhapticsBle));
        if (cfg.BhapticsTactosyEnabled) list.Add(nameof(DeviceModuleKind.BhapticsTactosyBle));
        if (list.Count == 0) list.Add(nameof(DeviceModuleKind.TrueGearBle));
        return list;
    }

    private DeviceModuleViewModel CreateModuleViewModel(DeviceModuleKind kind) => kind switch
    {
        DeviceModuleKind.TrueGearBle => new TrueGearDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload, SaveTrueGearIntensityLive),
        DeviceModuleKind.BhapticsBle => new BhapticsDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload, SaveBhapticsIntensityLive),
        DeviceModuleKind.BhapticsTactosyBle => new BhapticsTactosyDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload, SaveBhapticsIntensityLive),
        DeviceModuleKind.OwoUdp => new OwoDeviceViewModel(RemoveDeviceModule, SaveConfigAndReload),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        ClockMode = dto.ClockMode;
        ActiveGameId = string.IsNullOrWhiteSpace(dto.ActiveGameId) ? "*" : dto.ActiveGameId;
        ActiveVoices = dto.ActiveVoices;
        ReceivedPackets = dto.ReceivedPackets;
        PeakChargeUc = dto.PeakChargeUc;
        KillSwitchActive = dto.KillSwitchActive;
        if (!string.Equals(_lastServiceError, dto.LastError, StringComparison.Ordinal))
        {
            _lastServiceError = dto.LastError;
            if (!string.IsNullOrWhiteSpace(dto.LastError))
            {
                ErrorBanner = dto.LastError;
            }
        }

        if (dto.KillSwitchActive)
        {
            ServiceBadgeText = "STOPPED";
            ServiceStatusBrush = UiPalette.StatusDanger;
        }
        else if (dto.EngineRunning)
        {
            ServiceBadgeText = $"ONLINE · {dto.ClockMode}";
            ServiceStatusBrush = UiPalette.StatusConnected;
        }
        else
        {
            ServiceBadgeText = "OFFLINE";
            ServiceStatusBrush = UiPalette.StatusDisconnected;
        }

        if (!string.IsNullOrWhiteSpace(dto.LiveVestPreviewBase64))
        {
            try
            {
                byte[] decoded = Convert.FromBase64String(dto.LiveVestPreviewBase64);
                if (decoded.Length == 42 && !decoded.AsSpan().SequenceEqual(LiveVestLevels))
                {
                    LiveVestLevels = decoded;
                    int activeMotors = 0;
                    for (int i = 0; i < 40; i++)
                    {
                        if (decoded[i] > 8) activeMotors++;
                    }
                    ActiveVestChannelsText = $"ACTIVE: {activeMotors}/40";
                }
            }
            catch
            {
            }
        }

        foreach (var device in InstalledDevices)
        {
            device.ApplyServiceStatus(dto);
        }

        AudioToHaptics.ApplyServiceStatus(dto);

        if (!string.IsNullOrWhiteSpace(dto.PacketHistoryFilePath))
        {
            PacketHistoryFilePath = dto.PacketHistoryFilePath;
        }

        SyncPacketLogs(dto.RecentPacketLogs);
    }

    private void SyncPacketLogs(List<string>? incoming)
    {
        int incomingCount = incoming?.Count ?? 0;
        if (incomingCount == RecentPacketLogs.Count)
        {
            bool identical = true;
            for (int i = 0; i < incomingCount; i++)
            {
                if (!string.Equals(RecentPacketLogs[i], incoming![i], StringComparison.Ordinal))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return;
        }

        bool hadNoLogs = RecentPacketLogs.Count == 0;
        RecentPacketLogs.Clear();
        if (incoming != null)
        {
            foreach (string line in incoming)
            {
                RecentPacketLogs.Add(line);
            }
        }

        if (hadNoLogs != (RecentPacketLogs.Count == 0))
        {
            OnPropertyChanged(nameof(HasNoPacketLogs));
        }
    }

    [RelayCommand]
    private void ToggleKillSwitch()
    {
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        if (KillSwitchActive)
        {
            activity.SendCommandToService(LoomIpcContract.ActionResetKillSwitch);
        }
        else
        {
            activity.SendCommandToService(LoomIpcContract.ActionKillSwitch);
        }
    }

    [RelayCommand]
    private void ClearPacketHistory()
    {
        RecentPacketLogs.Clear();
        OnPropertyChanged(nameof(HasNoPacketLogs));
        MainActivity.CurrentInstance?.SendCommandToService(LoomIpcContract.ActionClearPacketHistory);
    }

    [RelayCommand]
    private void DismissErrorBanner()
    {
        ErrorBanner = string.Empty;
    }

    // --- Overlays ---

    [RelayCommand]
    private void OpenSettings()
    {
        _ = RefreshAvailablePacksAsync();
        IsAddDeviceOpen = false;
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void ResetMixerBuses()
    {
        BusGainCriticalPct = 100;
        BusGainRecoilPct = 100;
        BusGainEnvPct = 100;
        BusGainVitalsPct = 100;
        BusGainUiPct = 100;
    }

    private async Task RefreshAvailablePacksAsync()
    {
        string packsDir = PacksDirectory;
        string currentPath = ActivePackPath?.Trim() ?? string.Empty;
        var activity = MainActivity.CurrentInstance;

        var foundPaths = await Task.Run(() =>
        {
            var paths = new List<string>();
            var candidateRoots = new List<string>();
            if (!string.IsNullOrWhiteSpace(packsDir))
            {
                candidateRoots.Add(packsDir.Trim());
                candidateRoots.Add(Path.Combine(packsDir.Trim(), "packs"));
            }

            if (activity != null)
            {
                string storageDir = GitHubGameCatalogService.GetPacksStorageDir(activity, packsDir);
                if (!string.IsNullOrWhiteSpace(storageDir))
                {
                    candidateRoots.Add(storageDir);
                }
            }

            var enumOpts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in candidateRoots.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string file in Directory.EnumerateFiles(root, "*.lhfxpack", enumOpts))
                    {
                        if (seen.Add(file))
                        {
                            paths.Add(file);
                        }
                    }
                }
                catch
                {
                    // Brak uprawnień lub nieistniejący katalog — kontynuuj z pozostałymi
                }
            }

            paths.Sort(StringComparer.OrdinalIgnoreCase);
            return paths;
        }).ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var prevLoading = _isLoadingConfig;
            _isLoadingConfig = true;
            try
            {
                AvailablePackOptions.Clear();
                var autoOption = new PackSelectionOption("Auto (follow active game)", string.Empty);
                AvailablePackOptions.Add(autoOption);

                PackSelectionOption? matched = string.IsNullOrEmpty(currentPath) ? autoOption : null;
                foreach (string path in foundPaths)
                {
                    string fileName = Path.GetFileName(path);
                    string? parentName = Path.GetFileName(Path.GetDirectoryName(path));
                    string label = !string.IsNullOrWhiteSpace(parentName) && !string.Equals(parentName, "packs", StringComparison.OrdinalIgnoreCase)
                        ? $"{fileName} ({parentName})"
                        : fileName;
                    var opt = new PackSelectionOption(label, path);
                    AvailablePackOptions.Add(opt);
                    if (matched == null && string.Equals(path, currentPath, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = opt;
                    }
                }

                if (matched == null && !string.IsNullOrEmpty(currentPath))
                {
                    var customOpt = new PackSelectionOption($"{Path.GetFileName(currentPath)} (custom)", currentPath);
                    AvailablePackOptions.Add(customOpt);
                    matched = customOpt;
                }

                SelectedPackOption = matched ?? autoOption;
            }
            finally
            {
                _isLoadingConfig = prevLoading;
            }
        });
    }

    [RelayCommand]
    private void OpenAddDevice()
    {
        RebuildAvailableDevices();
        IsSettingsOpen = false;
        IsAddDeviceOpen = true;
    }

    [RelayCommand]
    private void CloseOverlays()
    {
        bool wasSettingsOpen = IsSettingsOpen;
        IsSettingsOpen = false;
        IsAddDeviceOpen = false;

        if (wasSettingsOpen)
        {
            RevertUnsavedSettingsFromDisk();
        }
    }

    private void RevertUnsavedSettingsFromDisk()
    {
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        bool prev = _isLoadingConfig;
        _isLoadingConfig = true;
        try
        {
            var cfg = PlayerConfigStore.Load(activity);
            EmsMaxCurrentMa = cfg.EmsMaxCurrentMa;
            BusGainCriticalPct = Math.Clamp(cfg.BusGainCriticalPct, 0, 150);
            BusGainRecoilPct = Math.Clamp(cfg.BusGainRecoilPct, 0, 150);
            BusGainEnvPct = Math.Clamp(cfg.BusGainEnvPct, 0, 150);
            BusGainVitalsPct = Math.Clamp(cfg.BusGainVitalsPct, 0, 150);
            BusGainUiPct = Math.Clamp(cfg.BusGainUiPct, 0, 150);
            GameCatalogUrl = cfg.GameCatalogUrl;
            PacksDirectory = cfg.PacksDirectory;
            ActivePackPath = cfg.ActivePackPath;
            DebugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
            SelectedNormalClockIndex = FindClosestIndex(NormalClockHzValues, cfg.DspNormalFrequencyHz);
            SelectedCombatClockIndex = FindClosestIndex(CombatClockHzValues, cfg.DspCombatFrequencyHz);
        }
        finally
        {
            _isLoadingConfig = prev;
        }
    }

    // --- Hardware modules ---

    [RelayCommand]
    private void AddDeviceModule(DeviceModuleKind kind)
    {
        if (kind == DeviceModuleKind.OwoUdp || InstalledDevices.Any(d => d.Kind == kind))
        {
            IsAddDeviceOpen = false;
            return;
        }

        var activity = MainActivity.CurrentInstance;
        var vm = CreateModuleViewModel(kind);
        if (activity != null)
        {
            vm.LoadFromConfig(PlayerConfigStore.Load(activity));
        }

        InstalledDevices.Add(vm);
        RebuildAvailableDevices();
        OnPropertyChanged(nameof(HasEmsCapableDevice));
        IsAddDeviceOpen = false;
        SaveConfigAndReload();
    }

    private void RemoveDeviceModule(DeviceModuleViewModel module)
    {
        if (InstalledDevices.Remove(module))
        {
            RebuildAvailableDevices();
            OnPropertyChanged(nameof(HasEmsCapableDevice));
            SaveConfigAndReload();
        }
    }

    private void RebuildAvailableDevices()
    {
        AvailableDevicesToAdd.Clear();
        foreach (var opt in AllDeviceCatalog)
        {
            if (InstalledDevices.All(d => d.Kind != opt.Kind))
            {
                AvailableDevicesToAdd.Add(new AvailableDeviceOption(
                    opt.Kind,
                    opt.Name,
                    opt.Subtitle,
                    opt.Badge,
                    AddDeviceModule,
                    opt.IsComingSoon));
            }
        }
        OnPropertyChanged(nameof(HasNoAvailableDevicesToAdd));
    }

    // --- Settings persistence & Catalog tools ---

    [RelayCommand]
    private void SaveSettings()
    {
        bool urlChanged = !string.Equals(_lastSavedCatalogUrl, GameCatalogUrl?.Trim(), StringComparison.OrdinalIgnoreCase);
        SaveConfigAndReload();
        IsSettingsOpen = false;
        if (urlChanged)
        {
            _ = RefreshCatalogAsync();
        }
    }

    [RelayCommand]
    private void ResetDefaultCatalogUrl()
    {
        GameCatalogUrl = PlayerConfigStore.DefaultCatalogUrl;
        SaveConfigAndReload();
        _ = RefreshCatalogAsync();
    }

    [RelayCommand]
    private void ClearCatalogCache()
    {
        var activity = MainActivity.CurrentInstance;
        GitHubGameCatalogService.ClearCache(activity);
        _ = RefreshCatalogAsync();
    }

    private void SaveConfigAndReload()
    {
        if (_isLoadingConfig) return;
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        var cfg = PlayerConfigStore.Load(activity);

        cfg.TrueGearBleEnabled = false;
        cfg.BhapticsBleEnabled = false;
        cfg.BhapticsTactosyEnabled = false;
        cfg.OwoEnabled = false;
        cfg.InstalledDeviceModules = InstalledDevices.Select(d => d.ConfigKey).ToList();

        foreach (var device in InstalledDevices)
        {
            device.WriteToConfig(cfg);
        }

        cfg.EmsMaxCurrentMa = Math.Clamp(EmsMaxCurrentMa, 0f, 80f);
        cfg.BusGainCriticalPct = Math.Clamp(BusGainCriticalPct, 0, 150);
        cfg.BusGainRecoilPct = Math.Clamp(BusGainRecoilPct, 0, 150);
        cfg.BusGainEnvPct = Math.Clamp(BusGainEnvPct, 0, 150);
        cfg.BusGainVitalsPct = Math.Clamp(BusGainVitalsPct, 0, 150);
        cfg.BusGainUiPct = Math.Clamp(BusGainUiPct, 0, 150);
        cfg.DspNormalFrequencyHz = NormalClockHzValues[Math.Clamp(SelectedNormalClockIndex, 0, NormalClockHzValues.Length - 1)];
        cfg.DspCombatFrequencyHz = Math.Max(
            cfg.DspNormalFrequencyHz,
            CombatClockHzValues[Math.Clamp(SelectedCombatClockIndex, 0, CombatClockHzValues.Length - 1)]);
        cfg.GameCatalogUrl = GameCatalogUrl?.Trim() ?? string.Empty;
        _lastSavedCatalogUrl = cfg.GameCatalogUrl;
        cfg.PacksDirectory = string.IsNullOrWhiteSpace(PacksDirectory) ? "/sdcard/LibreHaptics" : PacksDirectory.Trim();
        cfg.ActivePackPath = ActivePackPath?.Trim() ?? string.Empty;
        cfg.DebugLogPacketsToDisk = DebugLogPacketsToDisk;
        AudioToHaptics.WriteToConfig(cfg);

        PlayerConfigStore.Save(activity, cfg);
        activity.SendCommandToService(LoomIpcContract.ActionReloadConfig);
    }

    private void SaveAudioSettingsLive()
    {
        if (_isLoadingConfig) return;
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        var cfg = PlayerConfigStore.Load(activity);
        AudioToHaptics.WriteToConfig(cfg);
        PlayerConfigStore.Save(activity, cfg);
        activity.SendCommandToService(LoomIpcContract.ActionUpdateAudioSettings);
    }

    private void SaveTrueGearIntensityLive()
    {
        if (_isLoadingConfig) return;
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        var cfg = PlayerConfigStore.Load(activity);
        foreach (var tg in InstalledDevices.OfType<TrueGearDeviceViewModel>())
        {
            tg.WriteToConfig(cfg);
        }
        PlayerConfigStore.Save(activity, cfg);
        activity.SendCommandToService(LoomIpcContract.ActionUpdateTrueGearIntensity);
    }

    private void SaveBhapticsIntensityLive()
    {
        if (_isLoadingConfig) return;
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        var cfg = PlayerConfigStore.Load(activity);
        foreach (var bh in InstalledDevices.OfType<BhapticsDeviceViewModel>())
        {
            cfg.BhapticsVestIntensityPct = (byte)Math.Clamp((int)Math.Round(bh.VestIntensityPct), 0, 100);
        }
        foreach (var tac in InstalledDevices.OfType<BhapticsTactosyDeviceViewModel>())
        {
            cfg.BhapticsTactosyIntensityPct = (byte)Math.Clamp((int)Math.Round(tac.ArmsIntensityPct), 0, 100);
        }
        PlayerConfigStore.Save(activity, cfg);
        activity.SendCommandToService(LoomIpcContract.ActionUpdateBhapticsIntensity);
    }

    [RelayCommand]
    private void RequestBatteryExemption()
    {
        MainActivity.CurrentInstance?.OpenBatteryOptimizationSettings();
    }

    [RelayCommand]
    private void OpenSupportLink()
    {
        MainActivity.CurrentInstance?.OpenExternalUrl("https://buymeacoffee.com/WeaVR");
    }

    // --- GitHub Game Catalog & Declarative Schema v3 Installer/Uninstaller ---

    internal void OnActivityResumed()
    {
        if (IsCatalogLoading || _isRefreshingInstallStates || _allGames.Count == 0)
            return;

        long nowMs = Environment.TickCount64;
        if (nowMs - _lastResumeRefreshTickMs < 1500)
            return;

        _lastResumeRefreshTickMs = nowMs;
        _ = RefreshAllGameInstallStatesAsync();
    }

    [RelayCommand]
    private async Task RefreshCatalogAsync()
    {
        if (IsCatalogLoading)
        {
            _pendingCatalogRefresh = true;
            return;
        }

        if (_allGames.Any(g => g.IsBusy) || _pendingApkGames.Count > 0)
        {
            ErrorBanner = "Wait for the active game install/uninstall to finish before syncing catalog.";
            return;
        }

        IsCatalogLoading = true;
        _pendingCatalogRefresh = false;
        string requestedUrl = GameCatalogUrl?.Trim() ?? string.Empty;
        CatalogSourceText = "Syncing with GitHub...";
        CatalogErrorDetail = string.Empty;
        NotifyCatalogEmptyStates();

        try
        {
            var activity = MainActivity.CurrentInstance;
            string packsDir = PacksDirectory;
            string activePack = ActivePackPath;
            var result = await _catalogService.LoadCatalogAsync(activity, requestedUrl).ConfigureAwait(false);
            var cfg = activity != null ? PlayerConfigStore.Load(activity) : new PlayerConfig();

            var evaluatedItems = await Task.Run(() =>
            {
                var list = new List<(
                    GameCatalogEntry Entry,
                    InstalledGameMeta? Meta,
                    string? ApkVersion,
                    string? TargetFolder,
                    GameInstallEvaluation Evaluation)>(result.Entries.Count);

                foreach (var entry in result.Entries)
                {
                    cfg.GameTargetFolders.TryGetValue(entry.Id, out string? targetFolder);
                    var (meta, apkVer, evaluation) = GitHubGameCatalogService.InspectAndEvaluateGame(
                        activity,
                        packsDir,
                        entry,
                        targetFolder);
                    list.Add((entry, meta, apkVer, targetFolder, evaluation));
                }
                return list;
            }).ConfigureAwait(false);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_allGames.Any(g => g.IsBusy) || _pendingApkGames.Count > 0)
                    return;

                _allGames.Clear();
                foreach (var (entry, meta, apkVer, targetFolder, evaluation) in evaluatedItems)
                {
                    _allGames.Add(new GameItemViewModel(
                        entry,
                        meta,
                        evaluation,
                        activePack,
                        apkVer,
                        targetFolder,
                        DownloadOrUpdateGameAsync,
                        ActivateGamePack,
                        UninstallGameAsync,
                        PickGameTargetFolderAsync,
                        LaunchGame));
                }

                _lastResumeRefreshTickMs = Environment.TickCount64;
                CatalogSourceText = result.SourceInfo;
                CatalogErrorDetail = result.Entries.Count == 0
                    ? (result.ErrorDetail ?? "Repository returned no games for Meta Quest Standalone.")
                    : string.Empty;
                RebuildFilteredGames();
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _allGames.Clear();
                FilteredGames.Clear();
                CatalogSourceText = $"Catalog error: {ex.Message}";
                CatalogErrorDetail = ex.Message;
            });
        }
        finally
        {
            bool shouldResync = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                IsCatalogLoading = false;
                NotifyCatalogEmptyStates();
                string currentUrl = GameCatalogUrl?.Trim() ?? string.Empty;
                shouldResync = _pendingCatalogRefresh || !string.Equals(requestedUrl, currentUrl, StringComparison.OrdinalIgnoreCase);
                _pendingCatalogRefresh = false;
            });

            if (shouldResync)
            {
                _ = RefreshCatalogAsync();
            }
        }
    }

    private async Task DownloadOrUpdateGameAsync(GameItemViewModel item)
    {
        if (item.IsExternalInstall) return;
        if (_pendingApkGames.Contains(item.Id))
        {
            item.ProgressStepText = "Waiting for Android APK install confirmation...";
            return;
        }
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        try
        {
            ErrorBanner = string.Empty;
            var cfg = PlayerConfigStore.Load(activity);
            var artifacts = item.Entry.GetEffectiveArtifacts();
            string packsStorage = GitHubGameCatalogService.GetPacksStorageDir(activity, PacksDirectory);
            string tempDir = GitHubGameCatalogService.GetTempDownloadDir(activity);
            string effectivePkg = item.Entry.GetEffectiveAndroidPackageName();

            var existingMeta = GitHubGameCatalogService.ReadInstalledMeta(activity, PacksDirectory, item.Entry);
            string installedPackPath = existingMeta?.LocalPackPath ?? string.Empty;
            string installedTargetFolder = existingMeta?.InstalledTargetFolder ?? string.Empty;
            var installedFiles = new List<string>();
            bool triggeredApkInstaller = false;
            bool installedNonApkSteps = false;
            bool shouldAutoActivatePack = false;
            int executedRemoteSteps = 0;

            int totalArtifacts = Math.Max(1, artifacts.Count);
            for (int idx = 0; idx < artifacts.Count; idx++)
            {
                var artifact = artifacts[idx];
                var kind = artifact.GetParsedKind();
                string artifactFile = GameCatalogEntry.SanitizeSingleFileName(
                    artifact.FileName,
                    $"{GameCatalogEntry.SanitizeFileName(item.Id)}_{idx}");

                bool hasRemoteUrl = !string.IsNullOrWhiteSpace(artifact.DownloadUrl) &&
                                    Uri.TryCreate(artifact.DownloadUrl, UriKind.Absolute, out _);

                if (!hasRemoteUrl)
                {
                    throw new InvalidOperationException(
                        $"Missing GitHub Releases downloadUrl for artifact '{artifactFile}'.");
                }

                IProgress<double> progress = new Progress<double>(pct =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        double overall = ((idx + pct / 100.0) / totalArtifacts) * 100.0;
                        item.DownloadProgressPct = overall;
                        item.ProgressStepText = pct >= 99.9 && !string.IsNullOrWhiteSpace(artifact.Sha256)
                            ? $"Verifying SHA-256: {artifactFile}..."
                            : $"Downloading {artifactFile} ({pct:F0}%)...";
                    });
                });

                if (kind == GameArtifactKind.LhfxPack)
                {
                    string targetPack = Path.Combine(packsStorage, artifactFile);
                    await _catalogService.DownloadFileStreamingAsync(artifact.DownloadUrl, targetPack, artifact.Sha256, progress);
                    installedPackPath = targetPack;
                    installedNonApkSteps = true;
                    executedRemoteSteps++;
                    if (artifact.AutoActivate)
                    {
                        shouldAutoActivatePack = true;
                    }
                }
                else if (kind is GameArtifactKind.ModFile or GameArtifactKind.ModZip)
                {
                    string tempModPath = Path.Combine(tempDir, $"{GameCatalogEntry.SanitizeFileName(item.Id)}_{artifactFile}");
                    await _catalogService.DownloadFileStreamingAsync(artifact.DownloadUrl, tempModPath, artifact.Sha256, progress);

                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            item.ProgressStepText = $"Installing mod {artifactFile}...";
                        });

                        cfg.GameTargetFolders.TryGetValue(item.Id, out string? configuredFolder);
                        var modResult = await Task.Run(() => AndroidModStorageService.InstallModArtifact(
                            activity,
                            item.Entry,
                            artifact,
                            tempModPath,
                            configuredFolder));

                        if (!modResult.Success && modResult.NeedsSafFolderSelection)
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                item.ProgressStepText = "Select the target game/mods folder (SAF)...";
                            });

                            string? pickedUri = await activity.RequestSafFolderForGameAsync(item.Id, effectivePkg);
                            if (string.IsNullOrWhiteSpace(pickedUri))
                            {
                                throw new OperationCanceledException("Target folder selection (SAF) was canceled.");
                            }

                            cfg = PlayerConfigStore.Load(activity);
                            cfg.GameTargetFolders[item.Id] = pickedUri;
                            PlayerConfigStore.Save(activity, cfg);

                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                item.ProgressStepText = "Writing mod files to selected SAF folder...";
                            });

                            modResult = await Task.Run(() => AndroidModStorageService.InstallModArtifact(
                                activity,
                                item.Entry,
                                artifact,
                                tempModPath,
                                pickedUri));
                        }
                        else if (!modResult.Success && modResult.NeedsAllFilesPermission)
                        {
                            AndroidModStorageService.OpenAllFilesAccessSettings(activity);
                            throw new InvalidOperationException("Grant All Files Access permission or pick the folder via SAF.");
                        }

                        if (!modResult.Success)
                        {
                            throw new InvalidOperationException(modResult.ErrorMessage ?? "Failed to copy mod files.");
                        }

                        installedTargetFolder = modResult.TargetFolderDisplay;
                        installedFiles.AddRange(modResult.InstalledFiles);
                        installedNonApkSteps = true;
                        executedRemoteSteps++;
                    }
                    finally
                    {
                        try { if (File.Exists(tempModPath)) File.Delete(tempModPath); } catch { }
                    }
                }
                else if (kind == GameArtifactKind.Apk)
                {
                    string tempApkPath = Path.Combine(tempDir, $"{GameCatalogEntry.SanitizeFileName(item.Id)}_{artifactFile}");
                    await _catalogService.DownloadFileStreamingAsync(artifact.DownloadUrl, tempApkPath, artifact.Sha256, progress);

                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        item.ProgressStepText = $"Installing APK ({artifactFile})...";
                    });

                    _pendingApkGames.Add(item.Id);
                    triggeredApkInstaller = true;
                    executedRemoteSteps++;
                    activity.InstallApkWithConsent(item.Id, tempApkPath);
                }
            }

            if (executedRemoteSteps == 0)
            {
                throw new InvalidOperationException($"No install steps defined in catalog for {item.Name}.");
            }

            string? detectedApkVer = AndroidApkInstallerService.TryGetInstalledVersion(activity, effectivePkg);
            string persistedVersion = triggeredApkInstaller
                ? (!string.IsNullOrWhiteSpace(existingMeta?.Version) ? existingMeta.Version : (detectedApkVer ?? string.Empty))
                : item.Entry.Version;

            var meta = new InstalledGameMeta
            {
                Id = item.Id,
                Version = persistedVersion,
                LocalPackPath = installedPackPath,
                InstalledTargetFolder = installedTargetFolder,
                InstalledArtifactFiles = installedFiles,
                InstalledApkVersion = detectedApkVer ?? string.Empty,
                InstalledUtc = DateTime.UtcNow
            };

            if (triggeredApkInstaller)
            {
                // Odroczamy zapis finalnej wersji .meta.json do czasu potwierdzenia instalacji APK przez użytkownika
                _pendingApkMeta[item.Id] = meta;
                if (installedNonApkSteps)
                {
                    await _catalogService.SaveInstalledMetaAsync(activity, PacksDirectory, meta);
                }
            }
            else
            {
                await _catalogService.SaveInstalledMetaAsync(activity, PacksDirectory, meta);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (shouldAutoActivatePack && !string.IsNullOrWhiteSpace(meta.LocalPackPath))
                {
                    ActivePackPath = meta.LocalPackPath;
                }
                item.DownloadProgressPct = 100.0;
                item.ProgressStepText = triggeredApkInstaller
                    ? "Waiting for Android APK install confirmation..."
                    : "Installed successfully.";
                SaveConfigAndReload();
            });

            await RefreshAllGameInstallStatesAsync();
        }
        catch (OperationCanceledException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = string.Empty;
                ErrorBanner = $"Installation of {item.Name} was canceled.";
            });
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = string.Empty;
                ErrorBanner = $"Install {item.Name}: {ex.Message}";
            });
        }
    }

    private async Task UninstallGameAsync(GameItemViewModel item)
    {
        if (item.IsExternalInstall) return;
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        try
        {
            ErrorBanner = string.Empty;
            var cfg = PlayerConfigStore.Load(activity);
            cfg.GameTargetFolders.TryGetValue(item.Id, out string? configuredFolder);

            var existingMeta = GitHubGameCatalogService.ReadInstalledMeta(activity, PacksDirectory, item.Entry);
            var uninstallSpec = item.Entry.GetEffectiveUninstallSpec();
            string effectivePkg = item.Entry.GetEffectiveAndroidPackageName();
            string localPackBefore = item.LocalPackPath;

            bool shouldUninstallApk = (uninstallSpec.UninstallApk ?? false) &&
                                      !string.IsNullOrWhiteSpace(effectivePkg) &&
                                      !string.IsNullOrWhiteSpace(AndroidApkInstallerService.TryGetInstalledVersion(activity, effectivePkg));

            if (shouldUninstallApk)
            {
                // Odroczamy usuwanie lokalnej paczki / meta do potwierdzenia systemowego odinstalowania APK
                _pendingApkUninstalls[item.Id] = (item.Entry, uninstallSpec.RemoveLocalPack, localPackBefore, configuredFolder, existingMeta);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    item.ProgressStepText = "Waiting for Android APK uninstall confirmation...";
                    if (!activity.UninstallApkWithConsent(item.Id, effectivePkg))
                    {
                        _pendingApkUninstalls.Remove(item.Id);
                        item.ProgressStepText = string.Empty;
                        ErrorBanner = $"Failed to launch system uninstall for package {effectivePkg}.";
                    }
                });
                return;
            }

            var modUninstall = await Task.Run(() =>
            {
                var res = AndroidModStorageService.UninstallModArtifacts(activity, item.Entry, existingMeta, configuredFolder);
                GitHubGameCatalogService.RemoveLocalPackAndMeta(activity, PacksDirectory, item.Entry, uninstallSpec.RemoveLocalPack);
                return res;
            });

            bool activePackCleared = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (uninstallSpec.RemoveLocalPack &&
                    !string.IsNullOrWhiteSpace(localPackBefore) &&
                    string.Equals(ActivePackPath, localPackBefore, StringComparison.OrdinalIgnoreCase))
                {
                    ActivePackPath = string.Empty;
                    activePackCleared = true;
                }

                item.ProgressStepText = modUninstall.DeletedFilesCount > 0
                    ? $"Uninstalled ({modUninstall.DeletedFilesCount} files removed)."
                    : "Uninstalled.";

                if (activePackCleared)
                {
                    SaveConfigAndReload();
                }
            });

            await RefreshAllGameInstallStatesAsync();
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = string.Empty;
                ErrorBanner = $"Uninstall {item.Name}: {ex.Message}";
            });
        }
    }

    internal void NotifyUnknownSourcesRequired(string gameId)
    {
        var item = _allGames.FirstOrDefault(g => string.Equals(g.Id, gameId, StringComparison.OrdinalIgnoreCase));
        if (item != null)
        {
            item.ProgressStepText = "Enable 'Allow from this source' in Quest settings...";
        }
        ErrorBanner = "Enable 'Allow from this source' for LibreHaptics Player Lite; APK installation will resume automatically.";
    }

    internal void OnApkInstallCompleted(ApkOperationResult result)
    {
        _ = HandleApkInstallCompletedAsync(result);
    }

    private async Task HandleApkInstallCompletedAsync(ApkOperationResult result)
    {
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        string? gameId = result.GameId;
        bool wasPending = !string.IsNullOrWhiteSpace(gameId) && _pendingApkGames.Remove(gameId);
        InstalledGameMeta? pendingMeta = null;
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            _pendingApkMeta.Remove(gameId, out pendingMeta);
        }

        var item = !string.IsNullOrWhiteSpace(gameId)
            ? _allGames.FirstOrDefault(g => string.Equals(g.Id, gameId, StringComparison.OrdinalIgnoreCase))
            : null;

        if (result.Success && item != null)
        {
            string effectivePkg = item.Entry.GetEffectiveAndroidPackageName();
            string? ver = AndroidApkInstallerService.TryGetInstalledVersion(activity, effectivePkg);
            var existingMeta = pendingMeta
                ?? GitHubGameCatalogService.ReadInstalledMeta(activity, PacksDirectory, item.Entry)
                ?? new InstalledGameMeta { Id = item.Id, Version = item.Entry.Version };
            existingMeta.Version = item.Entry.Version;
            existingMeta.InstalledApkVersion = ver ?? item.Entry.Version;
            await _catalogService.SaveInstalledMetaAsync(activity, PacksDirectory, existingMeta);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.ProgressStepText = "APK installed successfully.";
                ErrorBanner = string.Empty;
            });

            await RefreshAllGameInstallStatesAsync();

            if (wasPending && item.Entry.GetEffectiveLaunchAfterInstall() &&
                !string.IsNullOrWhiteSpace(effectivePkg))
            {
                AndroidApkInstallerService.TryLaunchPackage(activity, effectivePkg);
            }
        }
        else if (!result.Success)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                string displayError = result.ErrorMessage ?? "APK installation failed.";
                if (result.IsSignatureMismatch && item != null)
                {
                    displayError = GameInstallEvaluator.BuildSignatureMismatchMessage(item.Entry);
                    item.ProgressStepText = "APK signature mismatch — click Uninstall, then Install.";
                }
                else if (item != null)
                {
                    item.ProgressStepText = string.Empty;
                }

                if (!string.IsNullOrWhiteSpace(displayError))
                {
                    ErrorBanner = displayError;
                }
            });
            await RefreshAllGameInstallStatesAsync();
        }
    }

    internal void OnApkUninstallCompleted(ApkOperationResult result)
    {
        _ = HandleApkUninstallCompletedAsync(result);
    }

    private async Task HandleApkUninstallCompletedAsync(ApkOperationResult result)
    {
        var activity = MainActivity.CurrentInstance;
        var item = !string.IsNullOrWhiteSpace(result.GameId)
            ? _allGames.FirstOrDefault(g => string.Equals(g.Id, result.GameId, StringComparison.OrdinalIgnoreCase))
            : null;

        (GameCatalogEntry Entry, bool RemoveLocalPack, string LocalPackBefore, string? ConfiguredFolder, InstalledGameMeta? ExistingMeta) cleanup = default;
        bool hasPendingCleanup = !string.IsNullOrWhiteSpace(result.GameId) &&
                                 _pendingApkUninstalls.Remove(result.GameId, out cleanup);

        if (result.Success)
        {
            if (hasPendingCleanup && activity != null && cleanup.Entry != null)
            {
                var cleanupEntry = cleanup.Entry;
                string packsDir = PacksDirectory;
                await Task.Run(() =>
                {
                    AndroidModStorageService.UninstallModArtifacts(activity, cleanupEntry, cleanup.ExistingMeta, cleanup.ConfiguredFolder);
                    GitHubGameCatalogService.RemoveLocalPackAndMeta(activity, packsDir, cleanupEntry, cleanup.RemoveLocalPack);
                });

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (cleanup.RemoveLocalPack &&
                        !string.IsNullOrWhiteSpace(cleanup.LocalPackBefore) &&
                        string.Equals(ActivePackPath, cleanup.LocalPackBefore, StringComparison.OrdinalIgnoreCase))
                    {
                        ActivePackPath = string.Empty;
                        SaveConfigAndReload();
                    }
                });
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (item != null)
                {
                    item.ProgressStepText = "Uninstalled successfully.";
                }
                ErrorBanner = string.Empty;
            });
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (item != null)
                {
                    item.ProgressStepText = string.Empty;
                }
                if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                {
                    ErrorBanner = result.ErrorMessage;
                }
            });
        }

        await RefreshAllGameInstallStatesAsync();
    }

    private async Task PickGameTargetFolderAsync(GameItemViewModel item)
    {
        var activity = MainActivity.CurrentInstance;
        if (activity == null) return;

        string? pickedUri = await activity.RequestSafFolderForGameAsync(item.Id, item.Entry.GetEffectiveAndroidPackageName());
        if (string.IsNullOrWhiteSpace(pickedUri)) return;

        var cfg = PlayerConfigStore.Load(activity);
        cfg.GameTargetFolders[item.Id] = pickedUri;
        PlayerConfigStore.Save(activity, cfg);

        var meta = GitHubGameCatalogService.ReadInstalledMeta(activity, PacksDirectory, item.Entry);
        if (meta != null)
        {
            meta.InstalledTargetFolder = pickedUri;
            await _catalogService.SaveInstalledMetaAsync(activity, PacksDirectory, meta);
        }

        await RefreshAllGameInstallStatesAsync();
    }

    private void LaunchGame(GameItemViewModel item)
    {
        var activity = MainActivity.CurrentInstance;
        string pkg = item.Entry.GetEffectiveAndroidPackageName();
        if (activity == null || string.IsNullOrWhiteSpace(pkg)) return;

        // Automatyczne przełączenie paczki packs/{gameId} w :loom_service przed uruchomieniem gry
        activity.SendCommandToService(LoomIpcContract.ActionSetActiveGame, gameId: item.Id);

        if (!AndroidApkInstallerService.TryLaunchPackage(activity, pkg))
        {
            ErrorBanner = $"Failed to launch {pkg}. Verify that the app is installed.";
        }
    }

    private void ActivateGamePack(GameItemViewModel item)
    {
        if (string.IsNullOrWhiteSpace(item.LocalPackPath)) return;
        ActivePackPath = item.LocalPackPath;
        _ = RefreshAvailablePacksAsync();
        SaveConfigAndReload();
        _ = RefreshAllGameInstallStatesAsync();
    }

    private async Task RefreshAllGameInstallStatesAsync()
    {
        if (_isRefreshingInstallStates)
        {
            _pendingRefreshInstallStates = true;
            return;
        }

        var activity = MainActivity.CurrentInstance;
        if (activity == null || _allGames.Count == 0) return;

        _isRefreshingInstallStates = true;
        try
        {
            do
            {
                _pendingRefreshInstallStates = false;
                activity = MainActivity.CurrentInstance;
                if (activity == null || _allGames.Count == 0) break;

                string packsDir = PacksDirectory;
                string activePack = ActivePackPath;
                var gamesSnapshot = _allGames.ToList();

                var updates = await Task.Run(() =>
                {
                    var cfg = PlayerConfigStore.Load(activity);
                    var results = new List<(
                        GameItemViewModel Item,
                        InstalledGameMeta? Meta,
                        string? ApkVer,
                        string? TargetFolder,
                        GameInstallEvaluation Evaluation)>(gamesSnapshot.Count);

                    foreach (var game in gamesSnapshot)
                    {
                        cfg.GameTargetFolders.TryGetValue(game.Id, out string? targetFolder);
                        var (meta, apkVer, evaluation) = GitHubGameCatalogService.InspectAndEvaluateGame(
                            activity,
                            packsDir,
                            game.Entry,
                            targetFolder);
                        results.Add((game, meta, apkVer, targetFolder, evaluation));
                    }
                    return results;
                }).ConfigureAwait(false);

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var (game, meta, apkVer, targetFolder, evaluation) in updates)
                    {
                        game.ApplyInstallState(meta, evaluation, activePack, apkVer, targetFolder);
                    }
                    RebuildFilteredGames();
                });
            }
            while (_pendingRefreshInstallStates);
        }
        finally
        {
            _isRefreshingInstallStates = false;
        }
    }

    private void RebuildFilteredGames()
    {
        var filter = (GameCatalogFilter)Math.Clamp(SelectedFilterIndex, 0, 3);
        var sort = (GameCatalogSort)Math.Clamp(SelectedSortIndex, 0, 2);
        string query = SearchQuery?.Trim() ?? string.Empty;

        IEnumerable<GameItemViewModel> seq = _allGames;

        if (filter != GameCatalogFilter.All)
        {
            seq = filter switch
            {
                GameCatalogFilter.Downloaded => seq.Where(g =>
                    g.Status == GameDownloadStatus.Downloaded ||
                    (g.IsExternalInstall && g.CanLaunchGame)),
                GameCatalogFilter.NotDownloaded => seq.Where(g =>
                    g.Status == GameDownloadStatus.NotDownloaded &&
                    !(g.IsExternalInstall && g.CanLaunchGame)),
                GameCatalogFilter.UpdateAvailable => seq.Where(g => g.Status == GameDownloadStatus.UpdateAvailable),
                _ => seq
            };
        }

        if (!string.IsNullOrEmpty(query))
        {
            seq = seq.Where(g =>
                g.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                g.ProtocolsLabel.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        seq = sort switch
        {
            GameCatalogSort.NameDesc => seq.OrderByDescending(g => g.Name, StringComparer.OrdinalIgnoreCase),
            GameCatalogSort.StatusPriority => seq
                .OrderByDescending(g => (g.IsExternalInstall && g.CanLaunchGame) ? (int)GameDownloadStatus.Downloaded : (int)g.Status)
                .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase),
            _ => seq.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
        };

        FilteredGames.Clear();
        foreach (var g in seq)
        {
            FilteredGames.Add(g);
        }

        NotifyCatalogEmptyStates();
    }

    private void NotifyCatalogEmptyStates()
    {
        OnPropertyChanged(nameof(IsCatalogUnavailable));
        OnPropertyChanged(nameof(HasNoMatchingFilteredGames));
    }
}
