using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Threading.Channels;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media.Projection;
using Android.OS;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.HAL.Android;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Quest;

/// <summary>
/// Usługa pierwszoplanowa działająca w osobnym procesie (:loom_service) bez ładowania Avalonia UI / Skia.
/// Chroniona przed OOM Killerem poprzez ForegroundService.TypeConnectedDevice / TypeSpecialUse (oraz dynamicznie TypeMediaProjection
/// po zatwierdzeniu zgody użytkownika w Android 14), START_STICKY oraz publiczny punkt wiązania <see cref="LoomBindService"/>.
/// </summary>
[Service(
    Name = "org.librehaptics.player.quest.LoomForegroundService",
    Process = ":loom_service",
    Enabled = true,
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice | ForegroundService.TypeMediaProjection | ForegroundService.TypeSpecialUse)]
public sealed class LoomForegroundService : Service
{
    private static readonly object ExternalBindLock = new();
    private static LoomForegroundService? _currentInstance;
    private static bool _pendingExternalBind;
    private static string? _pendingExternalGameId;
    private const string NotificationChannelId = "librehaptics_loom_channel";
    private const int NotificationId = 1001;
    private const long MaxPacketLogBytes = 2L * 1024 * 1024;
    private const long MaxAthTelemetryBytes = 1L * 1024 * 1024;
    private const int UiStatusActiveIntervalMs = 160;
    private const int UiStatusIdleIntervalMs = 1000;
    private const long BleDiscoveryBroadcastMinIntervalMs = 250;
    private static readonly string AllZeroVestPreviewBase64 = Convert.ToBase64String(new byte[42]);

    private readonly object _runtimeLock = new();
    private readonly object _athSync = new();
    private readonly object _athTelemetryFileLock = new();
    private readonly object _statusBroadcastLock = new();
    private readonly byte[] _liveVestPreviewScratch = new byte[42];
    private readonly List<DiscoveredBleDevice> _discoveredBle = new();
    private readonly IBinder _binder = new LoomServiceBinder();
    private readonly Channel<string> _packetLogChannel = Channel.CreateBounded<string>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private LoomLiteEngine? _engine;
    private UdpEventReceiver? _udpReceiver;
    private VirtualBhapticsServer? _bhapticsServer;
    private VirtualOwoServer? _owoServer;
    private VirtualTrueGearServer? _trueGearServer;
    private OwoUdpBridge? _owoBridge;
    private AndroidBhapticsBleBridge? _bleBridge;
    private AndroidBhapticsBleBridge? _tactosyLeftBridge;
    private AndroidBhapticsBleBridge? _tactosyRightBridge;
    private AndroidTrueGearBleBridge? _trueGearBleBridge;
    private Services.AndroidAudioPlaybackCapturer? _athCapturer;
    private MediaProjection? _mediaProjection;
    private MediaProjection.Callback? _projectionCallback;
    private CancellationTokenSource? _packetLogCts;
    private Task? _packetLogWriterTask;
    private System.Threading.Timer? _statusTimer;
    private System.Threading.Timer? _athTelemetryTimer;
    private string? _cachedPacketHistoryFilePath;
    private string? _cachedAthTelemetryFilePath;
    private string? _lastBroadcastJson;
    private volatile int _currentStatusTimerIntervalMs = Timeout.Infinite;
    private long _cachedHistoryGeneration = -1;
    private List<string> _cachedRecentLogLines = new();
    private long _lastDiscoveryBroadcastTickMs;
    private (byte Main, bool LeftConn, byte LeftBatt, bool RightConn, byte RightBatt)? _lastTrueGearTelemetryUiSig;
    private volatile bool _uiAttached;
    private volatile bool _isForegroundPromoted;
    private ForegroundService? _lastForegroundType;
    private string? _lastForegroundText;
    private int _virtualTrueGearPort = -1;
    private volatile int _lastAthPacketsPerSec;
    private volatile string _currentAudioModeName = "BeatPunch360";
    private volatile bool _currentAudioAutoGainControl = true;
    private volatile bool _hasActiveMediaProjection;
    private volatile bool _debugLogPacketsToDisk;
    private volatile string _activeGameId = "*";
    private bool _isGameBound;
    private bool _hadUiDetachedSinceGameSet;
    private long _lastGamePacketTicks;
    private string? _lastError;

    private sealed class LoomServiceBinder : Binder
    {
        // Umożliwia modom VR wywołanie Context.BindService(..., Bind.AutoCreate | Bind.Important)
        // w celu podniesienia priorytetu OOM procesu :loom_service do FOREGROUND_APP_ADJ.
    }

    private sealed class AthProjectionCallback(LoomForegroundService service) : MediaProjection.Callback
    {
        public override void OnStop()
        {
            service.HandleProjectionStoppedBySystem();
        }
    }

    public override void OnCreate()
    {
        base.OnCreate();
        EnsureNotificationChannel();
        _cachedPacketHistoryFilePath = ResolveExternalFilePath("packet_history.jsonl");
        _cachedAthTelemetryFilePath = ResolveExternalFilePath("ath_telemetry.jsonl");
        PromoteToForeground("Initializing Loom.Lite...");
        _packetLogCts = new CancellationTokenSource();
        _packetLogWriterTask = Task.Run(() => PacketLogWriterLoopAsync(_packetLogCts.Token));
        InitializeRuntimeFromConfig();
        _statusTimer = new System.Threading.Timer(_ => BroadcastStatusIfUiAttached(), null, Timeout.Infinite, Timeout.Infinite);
        _athTelemetryTimer = new System.Threading.Timer(_ => RecordAthTelemetrySample(), null, Timeout.Infinite, Timeout.Infinite);

        string? pendingGame = null;
        bool hasPendingBind = false;
        lock (ExternalBindLock)
        {
            _currentInstance = this;
            hasPendingBind = _pendingExternalBind;
            pendingGame = _pendingExternalGameId;
        }
        if (hasPendingBind)
        {
            lock (_runtimeLock)
            {
                _isGameBound = true;
                _hadUiDetachedSinceGameSet = false;
            }
            if (!string.IsNullOrWhiteSpace(pendingGame))
            {
                ApplyActiveGameId(pendingGame);
            }
        }
    }

    internal static void NotifyExternalGameBound(Intent? intent)
    {
        string? resolvedGame = ResolveGameIdFromIntent(intent);
        LoomForegroundService? instance;
        lock (ExternalBindLock)
        {
            _pendingExternalBind = true;
            _pendingExternalGameId = resolvedGame;
            instance = _currentInstance;
        }

        if (instance == null) return;
        lock (instance._runtimeLock)
        {
            instance._isGameBound = true;
            instance._hadUiDetachedSinceGameSet = false;
        }
        if (!string.IsNullOrWhiteSpace(resolvedGame))
        {
            instance.ApplyActiveGameId(resolvedGame);
        }
    }

    internal static void NotifyExternalGameUnbound()
    {
        LoomForegroundService? instance;
        lock (ExternalBindLock)
        {
            _pendingExternalBind = false;
            _pendingExternalGameId = null;
            instance = _currentInstance;
        }

        if (instance == null) return;
        lock (instance._runtimeLock)
        {
            instance._isGameBound = false;
            instance._hadUiDetachedSinceGameSet = false;
        }
        instance.ApplyActiveGameId("*");
    }

    public override IBinder? OnBind(Intent? intent)
    {
        lock (_runtimeLock)
        {
            _isGameBound = true;
            _hadUiDetachedSinceGameSet = false;
        }
        string? resolvedGame = ResolveGameIdFromIntent(intent);
        if (!string.IsNullOrWhiteSpace(resolvedGame))
        {
            ApplyActiveGameId(resolvedGame);
        }
        return _binder;
    }

    public override bool OnUnbind(Intent? intent)
    {
        lock (_runtimeLock)
        {
            _isGameBound = false;
            _hadUiDetachedSinceGameSet = false;
        }
        ApplyActiveGameId("*");
        return true;
    }

    public override void OnRebind(Intent? intent)
    {
        base.OnRebind(intent);
        lock (_runtimeLock)
        {
            _isGameBound = true;
            _hadUiDetachedSinceGameSet = false;
        }
        string? resolvedGame = ResolveGameIdFromIntent(intent);
        if (!string.IsNullOrWhiteSpace(resolvedGame))
        {
            ApplyActiveGameId(resolvedGame);
        }
    }

    private static string? ResolveGameIdFromIntent(Intent? intent)
    {
        if (intent == null) return null;

        string? explicitGame = intent.GetStringExtra(LoomIpcContract.ExtraGameId)?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitGame))
            return explicitGame;

        string? pkg = intent.GetStringExtra(LoomIpcContract.ExtraPackageName)?.Trim();
        if (string.IsNullOrWhiteSpace(pkg))
            return null;

        return pkg.ToLowerInvariant() switch
        {
            "com.lvonasek.csvr" => "standalone-CSVR",
            "com.drbeef.lambda1vr" => "standalone-Lambda1VR",
            "com.drbeef.doom3quest" => "standalone-Doom3Quest",
            "com.drbeef.jkxr" => "standalone-JKXR",
            "com.drbeef.preyvr" => "standalone-PreyVR",
            "com.qcxr.qcxr" or "net.kdt.pojavlaunch.fire" => "standalone-QuestCraft",
            _ => pkg
        };
    }

    private void ApplyActiveGameId(string? gameId)
    {
        string normalized = LhfxAssetRegistry.SanitizeGameId(gameId);
        bool changed = false;

        lock (_runtimeLock)
        {
            if (string.Equals(_activeGameId, normalized, StringComparison.OrdinalIgnoreCase))
                return;

            _activeGameId = normalized;
            changed = true;

            if (_engine != null)
            {
                var cfg = PlayerConfigStore.Load(this);
                _engine.Assets.LoadFromDisk(_activeGameId);
                if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
                {
                    _engine.Assets.LoadPackFile(cfg.ActivePackPath);
                }
            }
        }

        if (changed)
        {
            BroadcastStatusIfUiAttached(force: true);
        }
    }

    private static void ApplyBusGains(LoomLiteEngine engine, PlayerConfig cfg)
    {
        engine.Mixer.SetBusGain(LH_BusID.CriticalImpact, Math.Clamp(cfg.BusGainCriticalPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.WeaponRecoil, Math.Clamp(cfg.BusGainRecoilPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.Environment, Math.Clamp(cfg.BusGainEnvPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.PlayerVitals, Math.Clamp(cfg.BusGainVitalsPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.UiFeedback, Math.Clamp(cfg.BusGainUiPct / 100f, 0f, 2f));
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!_isForegroundPromoted)
        {
            var bootCfg = PlayerConfigStore.Load(this);
            PromoteToForeground(_hasActiveMediaProjection
                ? "Loom.Lite + Audio-to-Haptics active"
                : $"Loom.Lite active ({bootCfg.DspNormalFrequencyHz}/{bootCfg.DspCombatFrequencyHz} Hz)");
        }

        string? action = intent?.Action;
        switch (action)
        {
            case LoomIpcContract.ActionKillSwitch:
                _engine?.Safety.TriggerEmergencyKillSwitch();
                UpdateNotification("Haptics stopped");
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionResetKillSwitch:
                _engine?.Safety.ResetKillSwitch();
                var resetCfg = PlayerConfigStore.Load(this);
                UpdateNotification(_hasActiveMediaProjection
                    ? "Loom.Lite + Audio-to-Haptics active"
                    : $"Loom.Lite active ({resetCfg.DspNormalFrequencyHz}/{resetCfg.DspCombatFrequencyHz} Hz)");
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionReloadConfig:
                ReloadConfigAndBridges();
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionUpdateTrueGearIntensity:
                lock (_runtimeLock)
                {
                    if (_trueGearBleBridge != null)
                    {
                        var cfg = PlayerConfigStore.Load(this);
                        _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                        _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                    }
                }
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionUpdateBhapticsIntensity:
                lock (_runtimeLock)
                {
                    var cfg = PlayerConfigStore.Load(this);
                    if (_bleBridge != null) _bleBridge.IntensityPct = cfg.BhapticsVestIntensityPct;
                    if (_tactosyLeftBridge != null) _tactosyLeftBridge.IntensityPct = cfg.BhapticsTactosyIntensityPct;
                    if (_tactosyRightBridge != null) _tactosyRightBridge.IntensityPct = cfg.BhapticsTactosyIntensityPct;
                }
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionScanBle:
                lock (_runtimeLock)
                {
                    StopAllBhapticsScansLocked();
                    _discoveredBle.Clear();
                    var scannerBridge = _bleBridge ?? _tactosyLeftBridge ?? _tactosyRightBridge;
                    if (scannerBridge == null)
                    {
                        var cfg = PlayerConfigStore.Load(this);
                        if (cfg.BhapticsTactosyEnabled)
                        {
                            _tactosyLeftBridge = CreateBhapticsBridge(string.Empty, BhapticsDeviceModel.TactosyArmLeft, cfg.BhapticsTactosyIntensityPct);
                            _engine?.RegisterBridge(_tactosyLeftBridge);
                            scannerBridge = _tactosyLeftBridge;
                        }
                        else
                        {
                            _bleBridge = CreateBhapticsBridge(string.Empty, cfg.BhapticsModel, cfg.BhapticsVestIntensityPct);
                            _engine?.RegisterBridge(_bleBridge);
                            scannerBridge = _bleBridge;
                        }
                    }
                    scannerBridge.StartScan();
                }
                WakeStatusTimerToActive();
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionConnectBle:
                string? addr = intent?.GetStringExtra(LoomIpcContract.ExtraBleAddress);
                string? discoveredName = null;
                lock (_runtimeLock)
                {
                    StopAllBhapticsScansLocked();
                    if (!string.IsNullOrWhiteSpace(addr))
                    {
                        discoveredName = _discoveredBle.FirstOrDefault(d =>
                            string.Equals(d.Address, addr, StringComparison.OrdinalIgnoreCase))?.Name;
                    }
                }
                if (!string.IsNullOrWhiteSpace(addr))
                {
                    var cfg = PlayerConfigStore.Load(this);
                    cfg.BhapticsBleAddress = addr;
                    cfg.BhapticsBleEnabled = true;

                    var detectedModel = BhapticsBlePacketEncoder.DetectModelFromDeviceName(discoveredName);
                    if (detectedModel is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16)
                    {
                        cfg.BhapticsModel = detectedModel.Value;
                    }
                    else
                    {
                        string? explicitModel = intent?.GetStringExtra(LoomIpcContract.ExtraBhapticsModel);
                        if (Enum.TryParse<BhapticsDeviceModel>(explicitModel, ignoreCase: true, out var parsed) &&
                            parsed is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16)
                        {
                            cfg.BhapticsModel = parsed;
                        }
                    }

                    PlayerConfigStore.Save(this, cfg);
                    ReloadConfigAndBridges();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionConnectTactosyLeft:
                lock (_runtimeLock) { StopAllBhapticsScansLocked(); }
                string? leftAddr = intent?.GetStringExtra(LoomIpcContract.ExtraBleAddress);
                if (!string.IsNullOrWhiteSpace(leftAddr))
                {
                    var cfg = PlayerConfigStore.Load(this);
                    cfg.BhapticsTactosyLeftAddress = leftAddr;
                    cfg.BhapticsTactosyEnabled = true;
                    PlayerConfigStore.Save(this, cfg);
                    ReloadConfigAndBridges();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionConnectTactosyRight:
                lock (_runtimeLock) { StopAllBhapticsScansLocked(); }
                string? rightAddr = intent?.GetStringExtra(LoomIpcContract.ExtraBleAddress);
                if (!string.IsNullOrWhiteSpace(rightAddr))
                {
                    var cfg = PlayerConfigStore.Load(this);
                    cfg.BhapticsTactosyRightAddress = rightAddr;
                    cfg.BhapticsTactosyEnabled = true;
                    PlayerConfigStore.Save(this, cfg);
                    ReloadConfigAndBridges();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionTestTactosyArms:
                TriggerTestTactosyArms();
                break;

            case LoomIpcContract.ActionScanTrueGearBle:
                lock (_runtimeLock)
                {
                    var cfg = PlayerConfigStore.Load(this);
                    if (_trueGearBleBridge == null)
                    {
                        _trueGearBleBridge = CreateTrueGearBleBridge(cfg);
                        _engine?.RegisterBridge(_trueGearBleBridge);
                    }
                    // Auto-łączenie z pierwszą wykrytą kamizelką "Truegear" (z limitem 15 s)
                    _trueGearBleBridge.StartScan(autoConnect: true, forceRestart: true);
                }
                WakeStatusTimerToActive();
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionTestTrueGearVibro:
                lock (_runtimeLock)
                {
                    if (_trueGearBleBridge != null && _engine?.Safety.IsKillSwitchActive != true)
                    {
                        var cfg = PlayerConfigStore.Load(this);
                        _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                        _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                        _trueGearBleBridge.SendTestVibration();
                    }
                }
                break;

            case LoomIpcContract.ActionTestTrueGearEms:
                lock (_runtimeLock)
                {
                    if (_trueGearBleBridge != null && _engine?.Safety.IsKillSwitchActive != true)
                    {
                        var cfg = PlayerConfigStore.Load(this);
                        _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                        _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                        _trueGearBleBridge.SendTestEmsBothArms();
                    }
                }
                break;

            case LoomIpcContract.ActionTestPulse:
                TriggerTestPulse();
                break;

            case LoomIpcContract.ActionClearPacketHistory:
                ClearPacketHistoryOnDisk();
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionStartAudioCapture:
                StartAudioCaptureFromIntent(intent);
                WakeStatusTimerToActive();
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionStopAudioCapture:
                StopAudioCaptureInternal(downgradeForeground: true);
                BroadcastStatusIfUiAttached(force: true);
                break;

            case LoomIpcContract.ActionUpdateAudioSettings:
                ApplyAudioSettingsLive();
                BroadcastStatusIfUiAttached();
                break;

            case LoomIpcContract.ActionUiAttached:
                _uiAttached = true;
                if (_engine != null) _engine.EnableLiveVestPreview = true;
                lock (_statusBroadcastLock)
                {
                    _lastBroadcastJson = null;
                }
                SetStatusTimerInterval(UiStatusActiveIntervalMs, dueTimeMs: UiStatusActiveIntervalMs);
                bool shouldClearStaleUnboundGame = false;
                lock (_runtimeLock)
                {
                    if (_trueGearBleBridge is { IsConnected: false })
                    {
                        _trueGearBleBridge.TryConnectFromSystemBluetooth();
                    }
                    TryConnectDisconnectedBhapticsFromSystemBluetoothLocked();

                    // Jeśli gra uruchomiona bez BindService (np. starszy mod) nie wysyła pakietów po powrocie do UI, wyczyść aktywną grę
                    if (!_isGameBound && _hadUiDetachedSinceGameSet &&
                        !string.Equals(_activeGameId, "*", StringComparison.Ordinal))
                    {
                        long lastTicks = Volatile.Read(ref _lastGamePacketTicks);
                        double elapsedSincePacketMs = lastTicks == 0
                            ? double.MaxValue
                            : (Stopwatch.GetTimestamp() - lastTicks) * 1000.0 / Stopwatch.Frequency;
                        if (elapsedSincePacketMs >= 2500.0)
                        {
                            _hadUiDetachedSinceGameSet = false;
                            shouldClearStaleUnboundGame = true;
                        }
                    }
                }
                if (shouldClearStaleUnboundGame)
                {
                    ApplyActiveGameId("*");
                }
                BroadcastStatus(force: true);
                break;

            case LoomIpcContract.ActionUiDetached:
                _uiAttached = false;
                if (_engine != null) _engine.EnableLiveVestPreview = false;
                SetStatusTimerInterval(Timeout.Infinite, dueTimeMs: Timeout.Infinite);
                lock (_statusBroadcastLock)
                {
                    _lastBroadcastJson = null;
                }
                lock (_runtimeLock)
                {
                    StopAllBhapticsScansLocked();
                    if (!_isGameBound && !string.Equals(_activeGameId, "*", StringComparison.Ordinal))
                    {
                        _hadUiDetachedSinceGameSet = true;
                    }
                }
                break;

            case LoomIpcContract.ActionSetActiveGame:
                lock (_runtimeLock)
                {
                    _hadUiDetachedSinceGameSet = false;
                }
                ApplyActiveGameId(intent?.GetStringExtra(LoomIpcContract.ExtraGameId));
                break;

            case LoomIpcContract.ActionRequestStatus:
            case LoomIpcContract.ActionStartEngine:
            default:
                lock (_runtimeLock)
                {
                    if (_trueGearBleBridge is { IsConnected: false })
                    {
                        _trueGearBleBridge.TryConnectFromSystemBluetooth();
                    }
                    TryConnectDisconnectedBhapticsFromSystemBluetoothLocked();
                }
                BroadcastStatusIfUiAttached(force: true);
                break;
        }

        // START_STICKY — Android natychmiast odtworzy proces usługi w razie zabicia
        return StartCommandResult.Sticky;
    }

    private void InitializeRuntimeFromConfig()
    {
        lock (_runtimeLock)
        {
            var cfg = PlayerConfigStore.Load(this);
            _debugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;

            string fallbackPacksDir = Path.Combine(
                FilesDir?.AbsolutePath ?? CacheDir?.AbsolutePath ?? Path.GetTempPath(),
                "packs");
            var registry = new LhfxAssetRegistry(cfg.PacksDirectory, fallbackPacksDir);
            registry.LoadFromDisk(_activeGameId);
            if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
            {
                registry.LoadPackFile(cfg.ActivePackPath);
            }

            var clock = new AdaptiveLoomClock(
                normalFrequencyHz: cfg.DspNormalFrequencyHz,
                combatFrequencyHz: cfg.DspCombatFrequencyHz);
            _engine = new LoomLiteEngine(clock: clock, assets: registry);
            _engine.Safety.UserMaxCurrentMa = cfg.EmsMaxCurrentMa;
            ApplyBusGains(_engine, cfg);
            _engine.EnableEagerPacketLogging = _debugLogPacketsToDisk;
            _engine.PacketEnqueued += OnPacketEnqueued;
            _engine.PacketLogged += OnPacketLogged;

            ApplyBridgesFromConfig(cfg);
            _engine.Start();

            try
            {
                _udpReceiver = new UdpEventReceiver(_engine, cfg.LocalUdpEventPort);
                _udpReceiver.ActiveGameAnnounced += ApplyActiveGameId;
                _udpReceiver.Start();
            }
            catch (Exception ex)
            {
                _lastError = $"UDP Ingress ({cfg.LocalUdpEventPort}): {ex.Message}";
                _udpReceiver?.Dispose();
                _udpReceiver = null;
            }

            try
            {
                _bhapticsServer = new VirtualBhapticsServer(_engine);
                _bhapticsServer.Start();
            }
            catch (Exception ex)
            {
                _lastError = $"bHaptics Ingress: {ex.Message}";
                _bhapticsServer?.Dispose();
                _bhapticsServer = null;
            }

            try
            {
                _owoServer = new VirtualOwoServer(_engine, cfg.VirtualOwoListenPort, OwoUdpBridge.DefaultDiscoveryPort);
                _owoServer.Start();
            }
            catch (Exception ex)
            {
                _lastError = $"OWO Ingress ({cfg.VirtualOwoListenPort}): {ex.Message}";
                _owoServer?.Dispose();
                _owoServer = null;
            }

            ApplyVirtualTrueGearServer(cfg);
        }
    }

    private void ApplyVirtualTrueGearServer(PlayerConfig cfg)
    {
        if (_engine == null) return;
        if (_trueGearServer != null && _virtualTrueGearPort == cfg.VirtualTrueGearListenPort)
        {
            _trueGearServer.LoadEffAssetsFromDirectory(Path.Combine(cfg.PacksDirectory, "GeneralEffect"));
            return;
        }

        _trueGearServer?.Dispose();
        _trueGearServer = null;
        try
        {
            _trueGearServer = new VirtualTrueGearServer(_engine, cfg.VirtualTrueGearListenPort);
            _trueGearServer.LoadEffAssetsFromDirectory(Path.Combine(cfg.PacksDirectory, "GeneralEffect"));
            _trueGearServer.Start();
            _virtualTrueGearPort = cfg.VirtualTrueGearListenPort;
        }
        catch (Exception ex)
        {
            _lastError = $"TrueGear Ingress ({cfg.VirtualTrueGearListenPort}): {ex.Message}";
            _trueGearServer?.Dispose();
            _trueGearServer = null;
            _virtualTrueGearPort = -1;
        }
    }

    private void ReloadConfigAndBridges()
    {
        PlayerConfig cfg;
        lock (_runtimeLock)
        {
            if (_engine == null)
            {
                InitializeRuntimeFromConfig();
                return;
            }

            cfg = PlayerConfigStore.Load(this);
            _debugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
            _engine.EnableEagerPacketLogging = _debugLogPacketsToDisk;
            _currentAudioModeName = cfg.AudioToHapticsMode;
            _currentAudioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
            _engine.Safety.UserMaxCurrentMa = cfg.EmsMaxCurrentMa;
            ApplyBusGains(_engine, cfg);
            _engine.Clock.SetFrequencies(cfg.DspNormalFrequencyHz, cfg.DspCombatFrequencyHz);
            if (!_engine.Safety.GetStats().KillSwitchActive && !_hasActiveMediaProjection)
            {
                UpdateNotification($"Loom.Lite active ({_engine.Clock.NormalFrequencyHz}/{_engine.Clock.CombatFrequencyHz} Hz)");
            }
            _engine.Assets.LoadFromDisk(_activeGameId);
            if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
            {
                _engine.Assets.LoadPackFile(cfg.ActivePackPath);
            }

            ApplyVirtualTrueGearServer(cfg);
            ApplyBridgesFromConfig(cfg);
        }

        // Aktualizacja ustawień Audio-to-Haptics na żywo bez rozłączania MediaProjection
        lock (_athSync)
        {
            if (_athCapturer != null)
            {
                if (!cfg.AudioToHapticsEnabled)
                {
                    StopAudioCaptureInternal(downgradeForeground: true);
                }
                else
                {
                    _athCapturer.UpdateSettings(BuildAthSettings(cfg));
                }
            }
        }
    }

    private void ApplyBridgesFromConfig(PlayerConfig cfg)
    {
        if (_engine == null) return;
        _lastError = null;

        if (_owoBridge != null)
        {
            _engine.UnregisterBridge(_owoBridge);
            _owoBridge.Dispose();
            _owoBridge = null;
        }

        if (cfg.OwoEnabled && !string.IsNullOrWhiteSpace(cfg.OwoTargetIp))
        {
            try
            {
                _owoBridge = new OwoUdpBridge(
                    cfg.OwoTargetIp,
                    cfg.OwoTargetPort,
                    OwoUdpBridge.DefaultDiscoveryPort,
                    cfg.VirtualOwoListenPort);
                _owoBridge.Initialize();
                _engine.RegisterBridge(_owoBridge);
            }
            catch (Exception ex)
            {
                _lastError = $"OWO Bridge: {ex.Message}";
                _owoBridge?.Dispose();
                _owoBridge = null;
            }
        }

        _configuredBhapticsModel = cfg.BhapticsModel;
        SyncBhapticsBridge(ref _bleBridge, cfg.BhapticsBleEnabled, cfg.BhapticsBleAddress, cfg.BhapticsModel, cfg.BhapticsVestIntensityPct);
        SyncBhapticsBridge(ref _tactosyLeftBridge, cfg.BhapticsTactosyEnabled, cfg.BhapticsTactosyLeftAddress, BhapticsDeviceModel.TactosyArmLeft, cfg.BhapticsTactosyIntensityPct);
        SyncBhapticsBridge(ref _tactosyRightBridge, cfg.BhapticsTactosyEnabled, cfg.BhapticsTactosyRightAddress, BhapticsDeviceModel.TactosyArmRight, cfg.BhapticsTactosyIntensityPct);

        if (cfg.TrueGearBleEnabled)
        {
            if (_trueGearBleBridge == null)
            {
                _trueGearBleBridge = CreateTrueGearBleBridge(cfg);
                _trueGearBleBridge.Initialize();
                _engine.RegisterBridge(_trueGearBleBridge);
            }
            else
            {
                _trueGearBleBridge.VestIntensityPct = cfg.TrueGearVestIntensityPct;
                _trueGearBleBridge.EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
                if (!_trueGearBleBridge.IsConnected)
                {
                    _trueGearBleBridge.TryConnectFromSystemBluetooth();
                }
            }
        }
        else if (_trueGearBleBridge != null)
        {
            _engine.UnregisterBridge(_trueGearBleBridge);
            _trueGearBleBridge.Dispose();
            _trueGearBleBridge = null;
        }
    }

    private BhapticsDeviceModel _configuredBhapticsModel = BhapticsDeviceModel.TactSuitX40;

    private void TryConnectDisconnectedBhapticsFromSystemBluetoothLocked()
    {
        if (_bleBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_bleBridge.TargetDeviceAddress))
            _bleBridge.TryConnectFromSystemBluetooth();
        if (_tactosyLeftBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_tactosyLeftBridge.TargetDeviceAddress))
            _tactosyLeftBridge.TryConnectFromSystemBluetooth();
        if (_tactosyRightBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_tactosyRightBridge.TargetDeviceAddress))
            _tactosyRightBridge.TryConnectFromSystemBluetooth();
    }

    private void SyncBhapticsBridge(
        ref AndroidBhapticsBleBridge? bridge,
        bool enabled,
        string address,
        BhapticsDeviceModel model,
        byte intensityPct)
    {
        if (_engine == null) return;
        string normalizedAddr = address?.Trim() ?? string.Empty;

        if (!enabled)
        {
            if (bridge != null)
            {
                _engine.UnregisterBridge(bridge);
                bridge.Dispose();
                bridge = null;
            }
            return;
        }

        if (bridge != null &&
            bridge.DeviceModel == model &&
            string.Equals(bridge.TargetDeviceAddress, normalizedAddr, StringComparison.OrdinalIgnoreCase))
        {
            bridge.IntensityPct = intensityPct;
            if (!bridge.IsConnected && !string.IsNullOrWhiteSpace(normalizedAddr))
            {
                if (!bridge.TryConnectFromSystemBluetooth())
                    bridge.Initialize();
            }
            return;
        }

        if (bridge != null)
        {
            _engine.UnregisterBridge(bridge);
            bridge.Dispose();
            bridge = null;
        }

        bridge = CreateBhapticsBridge(normalizedAddr, model, intensityPct);
        if (!string.IsNullOrWhiteSpace(normalizedAddr))
        {
            if (!bridge.TryConnectFromSystemBluetooth())
                bridge.Initialize();
        }
        _engine.RegisterBridge(bridge);
    }

    private void StopAllBhapticsScansLocked()
    {
        _bleBridge?.StopScan();
        _tactosyLeftBridge?.StopScan();
        _tactosyRightBridge?.StopScan();
    }

    private AndroidBhapticsBleBridge CreateBhapticsBridge(string address, BhapticsDeviceModel model, byte intensityPct)
    {
        var bridge = new AndroidBhapticsBleBridge(this, address, model)
        {
            IntensityPct = intensityPct
        };
        bridge.DeviceDiscovered += dev =>
        {
            bool shouldBroadcastNow = false;
            lock (_runtimeLock)
            {
                int existingIdx = _discoveredBle.FindIndex(d =>
                    string.Equals(d.Address, dev.Address, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    var prev = _discoveredBle[existingIdx];
                    bool nameChanged = !string.Equals(prev.Name, dev.Name, StringComparison.Ordinal);
                    bool rssiChanged = Math.Abs(prev.Rssi - dev.Rssi) >= 4;
                    if (nameChanged || rssiChanged)
                    {
                        _discoveredBle[existingIdx] = dev;
                        shouldBroadcastNow = nameChanged;
                    }
                }
                else
                {
                    _discoveredBle.Add(dev);
                    shouldBroadcastNow = true;
                }
            }

            if (shouldBroadcastNow && _uiAttached)
            {
                long nowMs = System.Environment.TickCount64;
                if (nowMs - Interlocked.Read(ref _lastDiscoveryBroadcastTickMs) >= BleDiscoveryBroadcastMinIntervalMs)
                {
                    Interlocked.Exchange(ref _lastDiscoveryBroadcastTickMs, nowMs);
                    BroadcastStatusIfUiAttached();
                }
            }
        };
        bridge.ConnectionStateChanged += _ => BroadcastStatusIfUiAttached();
        bridge.BatteryLevelChanged += _ => BroadcastStatusIfUiAttached();
        bridge.ScanStateChanged += _ => BroadcastStatusIfUiAttached();
        return bridge;
    }

    private void TriggerTestTactosyArms()
    {
        if (_engine == null) return;
        var leftPkt = LH_EventPacket.CreateKinetic(
            new Vector3(-1.40f, 0.35f, 0.25f),
            energy: 0.85f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 140f,
            spreadRadius: 0.35f,
            bus: LH_BusID.WeaponRecoil,
            zone: LH_ZoneHint.ArmLeft);
        var rightPkt = LH_EventPacket.CreateKinetic(
            new Vector3(1.40f, 0.35f, 0.25f),
            energy: 0.85f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 140f,
            spreadRadius: 0.35f,
            bus: LH_BusID.WeaponRecoil,
            zone: LH_ZoneHint.ArmRight);
        _engine.EnqueuePacket(in leftPkt);
        _engine.EnqueuePacket(in rightPkt);
    }

    private AndroidTrueGearBleBridge CreateTrueGearBleBridge(PlayerConfig cfg)
    {
        var bridge = new AndroidTrueGearBleBridge(this)
        {
            VestIntensityPct = cfg.TrueGearVestIntensityPct,
            EmsIntensityPct = cfg.TrueGearEmsIntensityPct
        };
        bridge.ConnectionStateChanged += _ =>
        {
            _lastTrueGearTelemetryUiSig = null;
            BroadcastStatusIfUiAttached();
        };
        bridge.ScanStateChanged += _ => BroadcastStatusIfUiAttached();
        bridge.TelemetryReceived += tel =>
        {
            if (!_uiAttached) return;
            var sig = (tel.MainBatteryPct, tel.LeftArmEmsConnected, tel.LeftArmBatteryPct, tel.RightArmEmsConnected, tel.RightArmBatteryPct);
            if (_lastTrueGearTelemetryUiSig == sig) return;
            _lastTrueGearTelemetryUiSig = sig;
            BroadcastStatusIfUiAttached();
        };
        return bridge;
    }

    private void TriggerTestPulse()
    {
        if (_engine == null) return;
        var pkt = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1.0f),
            energy: 0.75f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 120f,
            spreadRadius: 0.30f);
        _engine.EnqueuePacket(in pkt);
    }

    private void StartAudioCaptureFromIntent(Intent? intent)
    {
        if (intent == null) return;

        LoomLiteEngine? engineSnapshot;
        lock (_runtimeLock)
        {
            engineSnapshot = _engine;
        }
        if (engineSnapshot == null) return;

        int resultCode = intent.GetIntExtra(LoomIpcContract.ExtraProjectionResultCode, (int)Result.Canceled);
        Intent? projectionData = OperatingSystem.IsAndroidVersionAtLeast(33)
            ? intent.GetParcelableExtra(LoomIpcContract.ExtraProjectionData, Java.Lang.Class.FromType(typeof(Intent))) as Intent
            : intent.GetParcelableExtra(LoomIpcContract.ExtraProjectionData) as Intent;

        if (resultCode != (int)Result.Ok || projectionData == null)
        {
            _lastError = "Audio-to-Haptics: missing valid MediaProjection consent.";
            return;
        }

        lock (_athSync)
        {
            StopAudioCaptureInternal(downgradeForeground: false);

            try
            {
                // KROK A (Android 14 API 34): najpierw promocja usługi z TypeMediaProjection
                _hasActiveMediaProjection = true;
                PromoteToForeground("Loom.Lite + Audio-to-Haptics active");

                // KROK B: dopiero teraz pobieramy obiekt MediaProjection
                var mpm = GetSystemService(MediaProjectionService) as MediaProjectionManager;
                var projection = mpm?.GetMediaProjection(resultCode, projectionData);
                if (projection == null)
                {
                    throw new InvalidOperationException("Android returned a null MediaProjection instance.");
                }

                // KROK C: rejestracja MediaProjection.Callback (wymagane przez Android 14) PRZED AudioPlaybackCapture
                var callback = new AthProjectionCallback(this);
                projection.RegisterCallback(callback, new Handler(Looper.MainLooper!));

                // Przypisujemy uchwyty PRZED utworzeniem capturera, aby blok catch -> StopAudioCaptureInternal
                // gwarantował zwolnienie projection/callback w razie błędu AudioRecord.
                _mediaProjection = projection;
                _projectionCallback = callback;

                var cfg = PlayerConfigStore.Load(this);
                cfg.AudioToHapticsEnabled = true;
                _currentAudioModeName = cfg.AudioToHapticsMode;
                _currentAudioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
                _lastAthPacketsPerSec = 0;
                var settings = BuildAthSettings(cfg);

                // KROK D: uruchomienie capturera PCM16 Stereo w wątku LH-ATH-Capture
                var capturer = new Services.AndroidAudioPlaybackCapturer(engineSnapshot, projection, in settings);

                _athCapturer = capturer;
                _lastError = null;
                _athTelemetryTimer?.Change(1000, 1000);
            }
            catch (Exception ex)
            {
                _lastError = $"Audio-to-Haptics: {ex.Message}";
                StopAudioCaptureInternal(downgradeForeground: true);
            }
        }
    }

    private void HandleProjectionStoppedBySystem()
    {
        StopAudioCaptureInternal(downgradeForeground: true);
        BroadcastStatusIfUiAttached();
    }

    private void StopAudioCaptureInternal(bool downgradeForeground)
    {
        _athTelemetryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        _lastAthPacketsPerSec = 0;

        Services.AndroidAudioPlaybackCapturer? capturer;
        MediaProjection? projection;
        MediaProjection.Callback? callback;

        lock (_athSync)
        {
            capturer = _athCapturer;
            projection = _mediaProjection;
            callback = _projectionCallback;

            _athCapturer = null;
            _mediaProjection = null;
            _projectionCallback = null;
            _hasActiveMediaProjection = false;
        }

        try { capturer?.Dispose(); } catch { }

        if (projection != null)
        {
            if (callback != null)
            {
                try { projection.UnregisterCallback(callback); } catch { }
                try { callback.Dispose(); } catch { }
            }
            try { projection.Stop(); } catch { }
            try { projection.Dispose(); } catch { }
        }

        if (downgradeForeground)
        {
            try
            {
                int normalHz = _engine?.Clock.NormalFrequencyHz ?? AdaptiveLoomClock.DefaultNormalFrequencyHz;
                int combatHz = _engine?.Clock.CombatFrequencyHz ?? AdaptiveLoomClock.DefaultCombatFrequencyHz;
                PromoteToForeground($"Loom.Lite active ({normalHz}/{combatHz} Hz)");
            }
            catch
            {
            }
        }
    }

    private void ApplyAudioSettingsLive()
    {
        var cfg = PlayerConfigStore.Load(this);
        _currentAudioModeName = cfg.AudioToHapticsMode;
        _currentAudioAutoGainControl = cfg.AudioToHapticsAutoGainControl;
        lock (_athSync)
        {
            if (_athCapturer == null) return;
            if (!cfg.AudioToHapticsEnabled)
            {
                StopAudioCaptureInternal(downgradeForeground: true);
            }
            else
            {
                _athCapturer.UpdateSettings(BuildAthSettings(cfg));
            }
        }
    }

    private static AudioToHapticsSettings BuildAthSettings(PlayerConfig cfg)
    {
        AudioToHapticsMode mode = (cfg.AudioToHapticsMode?.Trim()) switch
        {
            "FrequencyWave" => AudioToHapticsMode.FrequencyWave,
            "Bass" or "SubBassClub" => AudioToHapticsMode.Bass,
            "SurroundMidSide" => AudioToHapticsMode.SurroundMidSide,
            "Impact" => AudioToHapticsMode.Impact,
            "Full" => AudioToHapticsMode.Full,
            _ => AudioToHapticsMode.BeatPunch360
        };

        return new AudioToHapticsSettings(
            Enabled: cfg.AudioToHapticsEnabled,
            Mode: mode,
            Sensitivity: Math.Clamp(cfg.AudioToHapticsSensitivityPct / 100f, 0f, 1f),
            BassGain: Math.Clamp(cfg.AudioToHapticsBassGainPct / 50f, 0f, 2f),
            AllowImpactEms: cfg.AudioToHapticsAllowEms,
            AutoPauseOnMod: cfg.AudioToHapticsAutoPauseOnMod,
            BackIntensity: Math.Clamp(cfg.AudioToHapticsBackPct / 100f, 0f, 1f),
            AutoGainControl: cfg.AudioToHapticsAutoGainControl,
            ManualGain: Math.Clamp(cfg.AudioToHapticsManualGainPct / 100f, 0.5f, 4.0f),
            ManualGate: Math.Clamp(cfg.AudioToHapticsManualGatePct / 100f, 0f, 0.45f),
            PulseHoldScale: Math.Clamp(cfg.AudioToHapticsPulseHoldPct / 100f, 0.5f, 2.0f),
            SubBandGain: Math.Clamp(cfg.AudioToHapticsSubEqPct / 100f, 0f, 2.0f),
            BassBandGain: Math.Clamp(cfg.AudioToHapticsBassEqPct / 100f, 0f, 2.0f),
            MidBandGain: Math.Clamp(cfg.AudioToHapticsMidEqPct / 100f, 0f, 2.0f),
            HiBandGain: Math.Clamp(cfg.AudioToHapticsHiEqPct / 100f, 0f, 2.0f));
    }

    private string ResolveExternalFilePath(string fileName)
    {
        string dir = GetExternalFilesDir(null)?.AbsolutePath
                  ?? FilesDir?.AbsolutePath
                  ?? CacheDir?.AbsolutePath
                  ?? Path.GetTempPath();
        return Path.Combine(dir, fileName);
    }

    private string GetPacketHistoryFilePath()
        => _cachedPacketHistoryFilePath ??= ResolveExternalFilePath("packet_history.jsonl");

    private string GetAthTelemetryFilePath()
        => _cachedAthTelemetryFilePath ??= ResolveExternalFilePath("ath_telemetry.jsonl");

    private void OnPacketEnqueued(string? sourceKey)
    {
        if (!string.Equals(sourceKey, AudioToHapticsProcessor.AudioSourceKey, StringComparison.Ordinal))
        {
            Volatile.Write(ref _lastGamePacketTicks, Stopwatch.GetTimestamp());
            _athCapturer?.NotifyExternalTelemetry();
        }

        if (_uiAttached && _currentStatusTimerIntervalMs != UiStatusActiveIntervalMs)
        {
            WakeStatusTimerToActive();
        }
    }

    private void OnPacketLogged(PacketHistoryEntry entry)
    {
        try
        {
            if (!_debugLogPacketsToDisk)
                return;

            string jsonLine = System.Text.Json.JsonSerializer.Serialize(entry);
            _packetLogChannel.Writer.TryWrite(jsonLine);
        }
        catch
        {
            // Błąd zapisu diagnostycznego nie przerywa pracy silnika
        }
    }

    private async Task PacketLogWriterLoopAsync(CancellationToken ct)
    {
        var reader = _packetLogChannel.Reader;
        var batch = new StringBuilder(4096);

        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Length < 16384 && reader.TryRead(out string? line))
                {
                    batch.AppendLine(line);
                }

                if (batch.Length == 0 || !_debugLogPacketsToDisk)
                    continue;

                string filePath = GetPacketHistoryFilePath();
                string? parent = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                if (File.Exists(filePath))
                {
                    var fi = new FileInfo(filePath);
                    if (fi.Length >= MaxPacketLogBytes)
                    {
                        string oldPath = filePath + ".old";
                        File.Move(filePath, oldPath, overwrite: true);
                    }
                }

                await File.AppendAllTextAsync(filePath, batch.ToString(), ct).ConfigureAwait(false);
            }
        }
        catch (global::System.OperationCanceledException)
        {
        }
        catch
        {
            // Błędy zapisu debug JSONL nie mogą przerwać pracy :loom_service
        }
    }

    private void ClearPacketHistoryOnDisk()
    {
        lock (_runtimeLock)
        {
            _engine?.ClearPacketHistory();
        }

        while (_packetLogChannel.Reader.TryRead(out _)) { }

        try
        {
            string filePath = GetPacketHistoryFilePath();
            if (File.Exists(filePath))
                File.Delete(filePath);

            string oldPath = filePath + ".old";
            if (File.Exists(oldPath))
                File.Delete(oldPath);
        }
        catch
        {
        }
    }

    private void SetStatusTimerInterval(int periodMs, int? dueTimeMs = null)
    {
        lock (_statusBroadcastLock)
        {
            if (_currentStatusTimerIntervalMs == periodMs) return;
            _currentStatusTimerIntervalMs = periodMs;
            int due = dueTimeMs ?? periodMs;
            try { _statusTimer?.Change(due, periodMs); } catch { }
        }
    }

    private void WakeStatusTimerToActive()
    {
        if (!_uiAttached) return;
        SetStatusTimerInterval(UiStatusActiveIntervalMs, dueTimeMs: 40);
    }

    private void BroadcastStatusIfUiAttached(bool force = false)
    {
        if (!_uiAttached) return;
        BroadcastStatus(force);
    }

    private void RecordAthTelemetrySample()
    {
        try
        {
            bool active;
            bool paused;
            int total, front, back;
            float rmsL, rmsR, sub, bass, mid, hi, frontLvl, backLvl, effGain;

            lock (_athSync)
            {
                if (_athCapturer is not { IsCapturing: true } cap)
                    return;

                active = true;
                paused = cap.IsAutoPausedByMod;
                (total, front, back) = cap.ConsumeTelemetryCounters();
                rmsL = cap.LastRmsLeft;
                rmsR = cap.LastRmsRight;
                sub = cap.CurrentSubLevel;
                bass = cap.CurrentBassLevel;
                mid = cap.CurrentMidLevel;
                hi = cap.CurrentHiLevel;
                frontLvl = cap.CurrentFrontLevel;
                backLvl = cap.CurrentBackLevel;
                effGain = cap.CurrentEffectiveGain;
            }

            if (!active) return;

            _lastAthPacketsPerSec = total;

            byte tgPower;
            bool tgConnected;
            lock (_runtimeLock)
            {
                tgConnected = _trueGearBleBridge?.IsConnected ?? false;
                tgPower = _trueGearBleBridge?.LastSentVibroIntensity ?? 0;
            }

            var sample = new
            {
                ts = DateTime.UtcNow.ToString("O"),
                mode = _currentAudioModeName,
                autoAgc = _currentAudioAutoGainControl,
                gain = MathF.Round(effGain, 2),
                paused,
                rmsL = MathF.Round(rmsL, 4),
                rmsR = MathF.Round(rmsR, 4),
                sub = MathF.Round(sub, 3),
                bass = MathF.Round(bass, 3),
                mid = MathF.Round(mid, 3),
                hi = MathF.Round(hi, 3),
                front = MathF.Round(frontLvl, 3),
                back = MathF.Round(backLvl, 3),
                pkts = total,
                pktsF = front,
                pktsB = back,
                tgConn = tgConnected,
                tgPower
            };

            string line = System.Text.Json.JsonSerializer.Serialize(sample) + "\n";
            string filePath = GetAthTelemetryFilePath();

            lock (_athTelemetryFileLock)
            {
                string? parent = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                if (File.Exists(filePath))
                {
                    var fi = new FileInfo(filePath);
                    if (fi.Length >= MaxAthTelemetryBytes)
                    {
                        File.Move(filePath, filePath + ".old", overwrite: true);
                    }
                }

                File.AppendAllText(filePath, line);
            }
        }
        catch
        {
            // Błąd zapisu telemetrii 1 Hz nie może zakłócić pracy :loom_service
        }
    }

    private void BroadcastStatus(bool force = false)
    {
        if (!_uiAttached) return;

        try
        {
            LoomServiceStatusDto dto;
            bool audioActive;
            bool audioPausedByMod;
            float audioPeakLevel;
            float audioFrontLevel;
            float audioBackLevel;
            float audioSubLevel;
            float audioBassLevel;
            float audioMidLevel;
            float audioHiLevel;
            float audioEffectiveGain;

            lock (_athSync)
            {
                audioActive = _athCapturer?.IsCapturing ?? false;
                audioPausedByMod = _athCapturer?.IsAutoPausedByMod ?? false;
                audioPeakLevel = _athCapturer?.CurrentPeakLevel ?? 0f;
                audioFrontLevel = _athCapturer?.CurrentFrontLevel ?? 0f;
                audioBackLevel = _athCapturer?.CurrentBackLevel ?? 0f;
                audioSubLevel = _athCapturer?.CurrentSubLevel ?? 0f;
                audioBassLevel = _athCapturer?.CurrentBassLevel ?? 0f;
                audioMidLevel = _athCapturer?.CurrentMidLevel ?? 0f;
                audioHiLevel = _athCapturer?.CurrentHiLevel ?? 0f;
                audioEffectiveGain = _athCapturer?.CurrentEffectiveGain ?? 1.0f;
            }

            bool isLiveActive;
            lock (_runtimeLock)
            {
                var stats = _engine?.Safety.GetStats() ?? default;
                long historyGen = _engine?.PacketHistoryGeneration ?? 0;
                if (historyGen != _cachedHistoryGeneration)
                {
                    _cachedRecentLogLines = _engine?.GetRecentPacketHistory(25)
                        .Select(e => e.ToSummaryLine())
                        .ToList() ?? new List<string>();
                    _cachedHistoryGeneration = historyGen;
                }

                bool hasNonZeroPreview = false;
                string previewBase64 = string.Empty;
                if (_uiAttached && _engine != null)
                {
                    hasNonZeroPreview = _engine.TryConsumeLiveVestPreview42(_liveVestPreviewScratch);
                    previewBase64 = hasNonZeroPreview
                        ? Convert.ToBase64String(_liveVestPreviewScratch)
                        : AllZeroVestPreviewBase64;
                }

                bool bleScanning = (_bleBridge?.IsScanning ?? false)
                                || (_tactosyLeftBridge?.IsScanning ?? false)
                                || (_tactosyRightBridge?.IsScanning ?? false);
                bool trueGearScanning = _trueGearBleBridge?.IsScanning ?? false;
                int activeVoices = _engine?.ActiveVoiceCount ?? 0;
                isLiveActive = audioActive || activeVoices > 0 || hasNonZeroPreview || bleScanning || trueGearScanning;

                dto = new LoomServiceStatusDto
                {
                    EngineRunning = _engine != null,
                    KillSwitchActive = stats.KillSwitchActive,
                    BleConnected = _bleBridge?.IsConnected ?? false,
                    BleScanning = bleScanning,
                    BleBatteryPct = _bleBridge?.BatteryLevelPct ?? 0,
                    BleHasBattery = _bleBridge?.HasBatteryReading ?? false,
                    BhapticsModel = _bleBridge?.DeviceModel ?? _configuredBhapticsModel,
                    TactosyLeftConnected = _tactosyLeftBridge?.IsConnected ?? false,
                    TactosyLeftBatteryPct = _tactosyLeftBridge?.BatteryLevelPct ?? 0,
                    TactosyLeftHasBattery = _tactosyLeftBridge?.HasBatteryReading ?? false,
                    TactosyRightConnected = _tactosyRightBridge?.IsConnected ?? false,
                    TactosyRightBatteryPct = _tactosyRightBridge?.BatteryLevelPct ?? 0,
                    TactosyRightHasBattery = _tactosyRightBridge?.HasBatteryReading ?? false,
                    OwoConnected = _owoBridge?.IsConnected ?? false,
                    TrueGearConnected = _trueGearBleBridge?.IsConnected ?? false,
                    TrueGearScanning = trueGearScanning,
                    TrueGearBatteryPct = _trueGearBleBridge?.BatteryLevelPct ?? 0,
                    TrueGearLastPower = _trueGearBleBridge?.LastSentVibroIntensity ?? 0,
                    TrueGearLeftArmEmsConnected = _trueGearBleBridge?.LastTelemetry?.LeftArmEmsConnected ?? false,
                    TrueGearLeftArmEmsBatteryPct = _trueGearBleBridge?.LastTelemetry?.LeftArmBatteryPct ?? 0,
                    TrueGearRightArmEmsConnected = _trueGearBleBridge?.LastTelemetry?.RightArmEmsConnected ?? false,
                    TrueGearRightArmEmsBatteryPct = _trueGearBleBridge?.LastTelemetry?.RightArmBatteryPct ?? 0,
                    AudioCaptureActive = audioActive,
                    AudioAutoPausedByMod = audioPausedByMod,
                    AudioPeakLevel = audioPeakLevel,
                    AudioFrontLevel = audioFrontLevel,
                    AudioBackLevel = audioBackLevel,
                    AudioSubLevel = audioSubLevel,
                    AudioBassLevel = audioBassLevel,
                    AudioMidLevel = audioMidLevel,
                    AudioHiLevel = audioHiLevel,
                    AudioEffectiveGain = audioEffectiveGain,
                    AudioAutoGainControl = _currentAudioAutoGainControl,
                    AudioPacketsPerSec = audioActive ? _lastAthPacketsPerSec : 0,
                    ClockMode = _engine?.Clock.CurrentMode.ToString() ?? "Idle",
                    ActiveGameId = _activeGameId,
                    ActiveVoices = activeVoices,
                    ReceivedPackets = (_udpReceiver?.ReceivedPacketCount ?? 0)
                                    + (_bhapticsServer?.ProcessedMessageCount ?? 0)
                                    + (_owoServer?.ReceivedMessageCount ?? 0)
                                    + (_trueGearServer?.ProcessedMessageCount ?? 0),
                    PeakChargeUc = stats.PeakChargeUc,
                    LastError = _lastError,
                    PacketHistoryFilePath = GetPacketHistoryFilePath(),
                    RecentPacketLogs = _cachedRecentLogLines,
                    DiscoveredBleDevices = _discoveredBle.ToList(),
                    LiveVestPreviewBase64 = previewBase64
                };
            }

            // Adaptacyjna kadencja timera UI: 160 ms podczas aktywności / 1000 ms w bezczynności
            if (_uiAttached)
            {
                SetStatusTimerInterval(isLiveActive ? UiStatusActiveIntervalMs : UiStatusIdleIntervalMs);
            }

            string json = dto.ToJson();
            lock (_statusBroadcastLock)
            {
                if (!force && string.Equals(json, _lastBroadcastJson, StringComparison.Ordinal))
                {
                    return;
                }
                _lastBroadcastJson = json;
            }

            var intent = new Intent(LoomIpcContract.ActionStatusBroadcast);
            intent.SetPackage(PackageName);
            intent.PutExtra(LoomIpcContract.ExtraStatusJson, json);
            SendBroadcast(intent);
        }
        catch
        {
            // Ignorujemy błędy broadcastu podczas zamykania
        }
    }

    private void PromoteToForeground(string text)
    {
        bool hasProjection = _hasActiveMediaProjection;
        ForegroundService? desiredFgType = null;

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            bool hasBtConnect = CheckSelfPermission(global::Android.Manifest.Permission.BluetoothConnect) == Permission.Granted;
            desiredFgType = (hasBtConnect, hasProjection) switch
            {
                (true, true) => ForegroundService.TypeConnectedDevice | ForegroundService.TypeMediaProjection,
                (true, false) => ForegroundService.TypeConnectedDevice,
                (false, true) => ForegroundService.TypeMediaProjection,
                // Android 14 (API 34) wymaga jawnego typu FGS — przed przyznaniem BLUETOOTH_CONNECT
                // lub dla użytkowników OWO Wi-Fi-only używamy zadeklarowanego w manifeście TypeSpecialUse.
                (false, false) => ForegroundService.TypeSpecialUse
            };
        }
        else if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            desiredFgType = hasProjection
                ? ForegroundService.TypeConnectedDevice | ForegroundService.TypeMediaProjection
                : ForegroundService.TypeConnectedDevice;
        }

        if (_isForegroundPromoted &&
            _lastForegroundType == desiredFgType &&
            string.Equals(_lastForegroundText, text, StringComparison.Ordinal))
        {
            return;
        }

        var notification = BuildNotification(text);

        if (desiredFgType.HasValue && OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            try
            {
                StartForeground(NotificationId, notification, desiredFgType.Value);
                _isForegroundPromoted = true;
                _lastForegroundType = desiredFgType;
                _lastForegroundText = text;
                return;
            }
            catch
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(34) && desiredFgType.Value != ForegroundService.TypeSpecialUse)
                {
                    try
                    {
                        StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
                        _isForegroundPromoted = true;
                        _lastForegroundType = ForegroundService.TypeSpecialUse;
                        _lastForegroundText = text;
                        return;
                    }
                    catch
                    {
                    }
                }
            }
        }

        try
        {
            StartForeground(NotificationId, notification);
            _isForegroundPromoted = true;
            _lastForegroundType = null;
            _lastForegroundText = text;
        }
        catch
        {
            // Zapobiega crashowi usługi w przypadku ograniczeń systemowych FGS
        }
    }

    private void UpdateNotification(string text)
    {
        _lastForegroundText = text;
        try
        {
            var nm = GetSystemService(NotificationService) as NotificationManager;
            nm?.Notify(NotificationId, BuildNotification(text));
        }
        catch
        {
        }
    }

    private Notification BuildNotification(string text)
    {
        var openUiIntent = new Intent(this, typeof(MainActivity));
        var pendingOpen = PendingIntent.GetActivity(
            this, 0, openUiIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var builder = new Notification.Builder(this, NotificationChannelId)
            .SetContentTitle("LibreHaptics Player Lite")
            .SetContentText(text)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDataBluetooth)
            .SetOngoing(true)
            .SetContentIntent(pendingOpen);

        return builder.Build();
    }

    private void EnsureNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var nm = GetSystemService(NotificationService) as NotificationManager;
        if (nm?.GetNotificationChannel(NotificationChannelId) == null)
        {
            var channel = new NotificationChannel(
                NotificationChannelId,
                "LibreHaptics Loom Engine",
                NotificationImportance.Low);
            nm?.CreateNotificationChannel(channel);
        }
    }

    public override void OnDestroy()
    {
        lock (ExternalBindLock)
        {
            if (ReferenceEquals(_currentInstance, this))
                _currentInstance = null;
        }
        _uiAttached = false;
        _statusTimer?.Dispose();
        _athTelemetryTimer?.Dispose();
        StopAudioCaptureInternal(downgradeForeground: false);
        _isForegroundPromoted = false;
        _virtualTrueGearPort = -1;

        try
        {
            _packetLogChannel.Writer.TryComplete();
            _packetLogCts?.Cancel();
            _packetLogCts?.Dispose();
        }
        catch
        {
        }

        lock (_runtimeLock)
        {
            _udpReceiver?.Dispose();
            _bhapticsServer?.Dispose();
            _owoServer?.Dispose();
            _trueGearServer?.Dispose();
            _owoBridge?.Dispose();
            _bleBridge?.Dispose();
            _tactosyLeftBridge?.Dispose();
            _tactosyRightBridge?.Dispose();
            _trueGearBleBridge?.Dispose();
            _engine?.Dispose();
        }
        base.OnDestroy();
    }
}
