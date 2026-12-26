// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Numerics;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Net.Wifi;
using Android.OS;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.HAL.Android;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Runtime;

namespace LibreHaptics.Relay.Android;

/// <summary>
/// Android foreground service hosting <see cref="LoomLiteEngine"/>, <see cref="LanRelayReceiver"/>,
/// and native Android BLE drivers (TrueGear &amp; bHaptics) so a phone acts as a low-latency Wi-Fi-to-BLE bridge.
/// </summary>
[Service(
    Name = "org.librehaptics.relay.android.RelayForegroundService",
    Enabled = true,
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeConnectedDevice | ForegroundService.TypeSpecialUse)]
public sealed class RelayForegroundService : Service
{
    public const string ActionStart = "org.librehaptics.relay.android.ACTION_START";
    public const string ActionKillSwitch = "org.librehaptics.relay.android.ACTION_KILL_SWITCH";
    public const string ActionResetKillSwitch = "org.librehaptics.relay.android.ACTION_RESET_KILL_SWITCH";
    public const string ActionShutdownService = "org.librehaptics.relay.android.ACTION_SHUTDOWN";

    private const string NotificationChannelId = "librehaptics_relay_channel";
    private const int NotificationId = 2001;

    private readonly object _sync = new();
    private readonly List<DiscoveredBleDevice> _discoveredBle = new();
    private readonly IBinder _binder;

    private string _configDir = string.Empty;
    private PlayerConfig _config = RelayBridgeHelpers.CreateDefaultAndroidRelayConfig();
    private LoomLiteEngine? _engine;
    private LanRelayReceiver? _relayReceiver;
    private string _relayConfigSig = string.Empty;
    private string _activeGameId = "*";
    private string? _lastError;
    private string _deviceDisplayName = RelayBridgeHelpers.DefaultAndroidDeviceName;
    private volatile string _latestConnectedDevicesSummary = "No devices connected";

    private AndroidTrueGearBleBridge? _trueGearBridge;
    private AndroidBhapticsBleBridge? _bhapticsVestBridge;
    private AndroidBhapticsBleBridge? _tactosyLeftBridge;
    private AndroidBhapticsBleBridge? _tactosyRightBridge;

    private WifiManager.WifiLock? _wifiLock;
    private WifiManager.MulticastLock? _multicastLock;
    private PowerManager.WakeLock? _wakeLock;

    private bool _isForegroundPromoted;
    private ForegroundService? _lastForegroundType;
    private string? _lastNotificationText;
    private bool _lastNotificationKilled;
    private bool _shuttingDown;

    public event Action? StateChanged;
    public event Action? ServiceStopping;

    public sealed class RelayServiceBinder(RelayForegroundService service) : Binder
    {
        public RelayForegroundService Service { get; } = service;
    }

    public RelayForegroundService()
    {
        _binder = new RelayServiceBinder(this);
    }

    public override void OnCreate()
    {
        base.OnCreate();
        _deviceDisplayName = RelayBridgeHelpers.FormatAndroidDeviceName(Build.Manufacturer, Build.Model);
        _configDir = FilesDir?.AbsolutePath ?? CacheDir?.AbsolutePath ?? Path.GetTempPath();
        EnsureNotificationChannel();

        _config = LoadOrCreateConfig();
        PromoteToForeground(BuildNotificationText(), killSwitchActive: false);

        InitializeEngineAndBridges();
    }

    public override IBinder OnBind(Intent? intent) => _binder;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!_isForegroundPromoted)
        {
            bool killed = _engine?.Safety.IsKillSwitchActive == true;
            PromoteToForeground(BuildNotificationText(), killed);
        }

        string? action = intent?.Action;
        switch (action)
        {
            case ActionKillSwitch:
                SetKillSwitch(true);
                break;

            case ActionResetKillSwitch:
                SetKillSwitch(false);
                break;

            case ActionShutdownService:
                ShutdownAndStop();
                return StartCommandResult.NotSticky;

            case ActionStart:
            default:
                lock (_sync)
                {
                    if (_engine == null && !_shuttingDown)
                    {
                        InitializeEngineAndBridges();
                    }
                    else
                    {
                        TryReconnectDisconnectedBridgesLocked();
                    }
                }
                PromoteToForeground(BuildNotificationText(), _engine?.Safety.IsKillSwitchActive == true);
                RaiseStateChanged();
                break;
        }

        return StartCommandResult.Sticky;
    }

    public RelayBridgeSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            UpdateDevicesSummaryLocked();

            LanRelayStatusSnapshot relaySnap = _relayReceiver?.GetSnapshot()
                ?? new LanRelayStatusSnapshot(
                    Mode: _config.LanRelayMode,
                    IsRunning: false,
                    IsPeerConnected: false,
                    LocalAddressDisplay: LanNetworkHelper.GetPrimaryLocalLanIpv4(),
                    BoundPort: 0,
                    PeerAddress: string.Empty,
                    PeerName: string.Empty,
                    RemoteDevicesSummary: _latestConnectedDevicesSummary,
                    RttMs: 0.0,
                    SentPackets: 0,
                    ReceivedPackets: 0,
                    AuthRejectedCount: 0,
                    AuthRejectedByRemote: false,
                    StatusText: _config.LanRelayMode == LanRelayMode.Disabled
                        ? "Relay disabled"
                        : "Relay receiver stopped");

            bool bhapticsScanning = (_bhapticsVestBridge?.IsScanning ?? false)
                                 || (_tactosyLeftBridge?.IsScanning ?? false)
                                 || (_tactosyRightBridge?.IsScanning ?? false);

            var tel = _trueGearBridge?.LastTelemetry;

            return new RelayBridgeSnapshot
            {
                RelayEnabled = _config.LanRelayMode == LanRelayMode.Receiver,
                RelayPin = _config.LanRelayPin,
                RelayListenPort = _config.LanRelayListenPort,
                KillSwitchActive = _engine?.Safety.IsKillSwitchActive ?? false,
                ActiveVoices = _engine?.ActiveVoiceCount ?? 0,
                ActiveGameId = _activeGameId,
                LastError = _lastError,
                Relay = relaySnap,

                TrueGearEnabled = _config.TrueGearBleEnabled,
                TrueGearConnected = _trueGearBridge?.IsConnected ?? false,
                TrueGearScanning = _trueGearBridge?.IsScanning ?? false,
                TrueGearBatteryPct = _trueGearBridge?.BatteryLevelPct ?? 0,
                TrueGearVestIntensityPct = _config.TrueGearVestIntensityPct,
                TrueGearEmsIntensityPct = _config.TrueGearEmsIntensityPct,
                EmsMaxCurrentMa = _config.EmsMaxCurrentMa,
                TrueGearLeftArmConnected = tel?.LeftArmEmsConnected ?? false,
                TrueGearLeftArmBatteryPct = tel?.LeftArmBatteryPct ?? 0,
                TrueGearRightArmConnected = tel?.RightArmEmsConnected ?? false,
                TrueGearRightArmBatteryPct = tel?.RightArmBatteryPct ?? 0,

                BhapticsVestEnabled = _config.BhapticsBleEnabled,
                BhapticsVestAddress = _config.BhapticsBleAddress,
                BhapticsVestConnected = _bhapticsVestBridge?.IsConnected ?? false,
                BhapticsScanning = bhapticsScanning,
                BhapticsVestBatteryPct = _bhapticsVestBridge?.BatteryLevelPct ?? 0,
                BhapticsVestHasBattery = _bhapticsVestBridge?.HasBatteryReading ?? false,
                BhapticsModel = _bhapticsVestBridge?.DeviceModel ?? _config.BhapticsModel,
                BhapticsVestIntensityPct = _config.BhapticsVestIntensityPct,

                BhapticsTactosyEnabled = _config.BhapticsTactosyEnabled,
                BhapticsTactosyLeftAddress = _config.BhapticsTactosyLeftAddress,
                BhapticsTactosyRightAddress = _config.BhapticsTactosyRightAddress,
                BhapticsLeftConnected = _tactosyLeftBridge?.IsConnected ?? false,
                BhapticsLeftBatteryPct = _tactosyLeftBridge?.BatteryLevelPct ?? 0,
                BhapticsLeftHasBattery = _tactosyLeftBridge?.HasBatteryReading ?? false,
                BhapticsRightConnected = _tactosyRightBridge?.IsConnected ?? false,
                BhapticsRightBatteryPct = _tactosyRightBridge?.BatteryLevelPct ?? 0,
                BhapticsRightHasBattery = _tactosyRightBridge?.HasBatteryReading ?? false,
                BhapticsTactosyIntensityPct = _config.BhapticsTactosyIntensityPct,

                DiscoveredDevices = _discoveredBle.ToList()
            };
        }
    }

    public void UpdateRelaySettings(bool enabled, string pin, int listenPort)
    {
        bool relayRunning;
        LanRelayReceiver? toDispose = null;

        lock (_sync)
        {
            _lastError = null;
            _config.LanRelayMode = enabled ? LanRelayMode.Receiver : LanRelayMode.Disabled;
            string normalizedPin = LanNetworkHelper.NormalizePin(pin);
            _config.LanRelayPin = string.IsNullOrEmpty(normalizedPin)
                ? LanNetworkHelper.GenerateRandomPin()
                : normalizedPin;
            _config.LanRelayListenPort = listenPort is >= 1 and <= 65535
                ? listenPort
                : LanRelayProtocol.DefaultRelayPort;

            SaveConfigLocked();
            toDispose = ApplyLanRelayReceiverLocked();
            relayRunning = _relayReceiver?.IsRunning ?? false;
        }

        SafeDispose(toDispose);
        SyncPowerAndWifiLocks(relayRunning);
        RefreshNotification();
        RaiseStateChanged();
    }

    public void SetKillSwitch(bool active)
    {
        lock (_sync)
        {
            if (_engine == null) return;
            if (active)
                _engine.Safety.TriggerEmergencyKillSwitch();
            else
                _engine.Safety.ResetKillSwitch();
        }

        RefreshNotification();
        RaiseStateChanged();
    }

    public void TriggerTestPulse()
    {
        LoomLiteEngine? engine;
        lock (_sync)
        {
            engine = _engine;
        }
        if (engine == null || engine.Safety.IsKillSwitchActive) return;

        var pkt = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1.0f),
            energy: 0.75f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 120f,
            spreadRadius: 0.30f);
        engine.EnqueuePacket(in pkt, sourceKey: "RelayTest");
        RaiseStateChanged();
    }

    public void TriggerTestTactosyArms()
    {
        LoomLiteEngine? engine;
        lock (_sync)
        {
            engine = _engine;
        }
        if (engine == null || engine.Safety.IsKillSwitchActive) return;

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
        engine.EnqueuePacket(in leftPkt, sourceKey: "RelayTest:ArmLeft");
        engine.EnqueuePacket(in rightPkt, sourceKey: "RelayTest:ArmRight");
        RaiseStateChanged();
    }

    public void TriggerTestTrueGearVibro()
    {
        lock (_sync)
        {
            if (_trueGearBridge == null || _engine?.Safety.IsKillSwitchActive == true)
                return;

            _trueGearBridge.VestIntensityPct = _config.TrueGearVestIntensityPct;
            _trueGearBridge.EmsIntensityPct = _config.TrueGearEmsIntensityPct;
            _trueGearBridge.SendTestVibration();
        }
    }

    public void TriggerTestTrueGearEms()
    {
        lock (_sync)
        {
            if (_trueGearBridge == null || _engine == null || _engine.Safety.IsKillSwitchActive)
                return;

            _trueGearBridge.VestIntensityPct = _config.TrueGearVestIntensityPct;
            _trueGearBridge.EmsIntensityPct = _config.TrueGearEmsIntensityPct;
            ushort endMs = (ushort)Math.Clamp(120 + (_config.TrueGearEmsIntensityPct * 130) / 100, 120, 250);
            var requested = new EmsFrameParameters(_config.EmsMaxCurrentMa, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true);
            if (_engine.Safety.TryValidateManualEmsTest(ref requested, endMs))
            {
                _trueGearBridge.SendTestEmsBothArms(requested);
            }
        }
        RaiseStateChanged();
    }

    public void SetTrueGearEnabled(bool enabled)
    {
        IDisposable? toDispose = null;
        lock (_sync)
        {
            _lastError = null;
            _config.TrueGearBleEnabled = enabled;
            SaveConfigLocked();
            toDispose = SyncTrueGearBridgeLocked();
        }
        SafeDispose(toDispose);
        RefreshNotification();
        RaiseStateChanged();
    }

    public void ScanTrueGear()
    {
        lock (_sync)
        {
            _lastError = null;
            if (!_config.TrueGearBleEnabled)
            {
                _config.TrueGearBleEnabled = true;
                SaveConfigLocked();
            }

            if (_trueGearBridge == null)
            {
                _trueGearBridge = CreateTrueGearBridgeLocked();
                _trueGearBridge.Initialize();
                _engine?.RegisterBridge(_trueGearBridge);
            }

            _trueGearBridge.StartScan(autoConnect: true, forceRestart: true);
        }
        RaiseStateChanged();
    }

    public void UpdateTrueGearIntensities(byte vestPct, byte emsPct, float maxCurrentMa, bool persist)
    {
        lock (_sync)
        {
            _config.TrueGearVestIntensityPct = Math.Clamp(vestPct, (byte)0, (byte)100);
            _config.TrueGearEmsIntensityPct = Math.Clamp(emsPct, (byte)0, (byte)100);
            _config.EmsMaxCurrentMa = Math.Clamp(maxCurrentMa, 5.0f, 100.0f);

            if (_trueGearBridge != null)
            {
                _trueGearBridge.VestIntensityPct = _config.TrueGearVestIntensityPct;
                _trueGearBridge.EmsIntensityPct = _config.TrueGearEmsIntensityPct;
            }
            if (_engine != null)
            {
                _engine.Safety.UserMaxCurrentMa = _config.EmsMaxCurrentMa;
            }

            if (persist)
            {
                SaveConfigLocked();
            }
        }
        RaiseStateChanged();
    }

    public void SetBhapticsVestEnabled(bool enabled)
    {
        List<IDisposable> toDispose = new();
        lock (_sync)
        {
            _lastError = null;
            _config.BhapticsBleEnabled = enabled;
            SaveConfigLocked();
            SyncBhapticsBridgesLocked(toDispose);
        }
        DisposeAll(toDispose);
        RefreshNotification();
        RaiseStateChanged();
    }

    public void SetBhapticsTactosyEnabled(bool enabled)
    {
        List<IDisposable> toDispose = new();
        lock (_sync)
        {
            _lastError = null;
            _config.BhapticsTactosyEnabled = enabled;
            SaveConfigLocked();
            SyncBhapticsBridgesLocked(toDispose);
        }
        DisposeAll(toDispose);
        RefreshNotification();
        RaiseStateChanged();
    }

    public void SetBhapticsModel(BhapticsDeviceModel model)
    {
        if (model is not (BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16))
            return;

        List<IDisposable> toDispose = new();
        lock (_sync)
        {
            if (_config.BhapticsModel == model) return;
            _config.BhapticsModel = model;
            SaveConfigLocked();
            SyncBhapticsBridgesLocked(toDispose);
        }
        DisposeAll(toDispose);
        RaiseStateChanged();
    }

    public void ScanBhaptics()
    {
        lock (_sync)
        {
            _lastError = null;
            StopAllBhapticsScansLocked();
            _discoveredBle.Clear();

            var scannerBridge = _bhapticsVestBridge ?? _tactosyLeftBridge ?? _tactosyRightBridge;
            if (scannerBridge == null)
            {
                if (_config.BhapticsTactosyEnabled)
                {
                    _tactosyLeftBridge = CreateBhapticsBridge(string.Empty, BhapticsDeviceModel.TactosyArmLeft, _config.BhapticsTactosyIntensityPct);
                    _engine?.RegisterBridge(_tactosyLeftBridge);
                    scannerBridge = _tactosyLeftBridge;
                }
                else
                {
                    _bhapticsVestBridge = CreateBhapticsBridge(string.Empty, _config.BhapticsModel, _config.BhapticsVestIntensityPct);
                    _engine?.RegisterBridge(_bhapticsVestBridge);
                    scannerBridge = _bhapticsVestBridge;
                }
            }

            scannerBridge.StartScan();
        }
        RaiseStateChanged();
    }

    public void ConnectBhapticsVest(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;

        List<IDisposable> toDispose = new();
        lock (_sync)
        {
            _lastError = null;
            StopAllBhapticsScansLocked();
            string cleanAddr = address.Trim();
            string? discoveredName = _discoveredBle.FirstOrDefault(d =>
                string.Equals(d.Address, cleanAddr, StringComparison.OrdinalIgnoreCase))?.Name;

            var detectedModel = BhapticsBlePacketEncoder.DetectModelFromDeviceName(discoveredName);
            if (detectedModel is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16)
            {
                _config.BhapticsModel = detectedModel.Value;
            }

            _config.BhapticsBleAddress = cleanAddr;
            _config.BhapticsBleEnabled = true;
            SaveConfigLocked();
            SyncBhapticsBridgesLocked(toDispose);
        }
        DisposeAll(toDispose);
        RefreshNotification();
        RaiseStateChanged();
    }

    public void ConnectTactosyLeft(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;

        List<IDisposable> toDispose = new();
        lock (_sync)
        {
            _lastError = null;
            StopAllBhapticsScansLocked();
            _config.BhapticsTactosyLeftAddress = address.Trim();
            _config.BhapticsTactosyEnabled = true;
            SaveConfigLocked();
            SyncBhapticsBridgesLocked(toDispose);
        }
        DisposeAll(toDispose);
        RefreshNotification();
        RaiseStateChanged();
    }

    public void ConnectTactosyRight(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;

        List<IDisposable> toDispose = new();
        lock (_sync)
        {
            _lastError = null;
            StopAllBhapticsScansLocked();
            _config.BhapticsTactosyRightAddress = address.Trim();
            _config.BhapticsTactosyEnabled = true;
            SaveConfigLocked();
            SyncBhapticsBridgesLocked(toDispose);
        }
        DisposeAll(toDispose);
        RefreshNotification();
        RaiseStateChanged();
    }

    public void UpdateBhapticsIntensities(byte vestPct, byte tactosyPct, bool persist)
    {
        lock (_sync)
        {
            _config.BhapticsVestIntensityPct = Math.Clamp(vestPct, (byte)0, (byte)100);
            _config.BhapticsTactosyIntensityPct = Math.Clamp(tactosyPct, (byte)0, (byte)100);

            if (_bhapticsVestBridge != null)
                _bhapticsVestBridge.IntensityPct = _config.BhapticsVestIntensityPct;
            if (_tactosyLeftBridge != null)
                _tactosyLeftBridge.IntensityPct = _config.BhapticsTactosyIntensityPct;
            if (_tactosyRightBridge != null)
                _tactosyRightBridge.IntensityPct = _config.BhapticsTactosyIntensityPct;

            if (persist)
            {
                SaveConfigLocked();
            }
        }
        RaiseStateChanged();
    }

    public void OnPermissionsUpdated()
    {
        PromoteToForeground(BuildNotificationText(), _engine?.Safety.IsKillSwitchActive == true);
        lock (_sync)
        {
            TryReconnectDisconnectedBridgesLocked();
        }
        RaiseStateChanged();
    }

    public void RefreshNetworkInfo()
    {
        RaiseStateChanged();
    }

    public void ShutdownAndStop()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;

        try { ServiceStopping?.Invoke(); } catch { }
        CleanupRuntime();

        try
        {
            StopForeground(StopForegroundFlags.Remove);
        }
        catch
        {
        }

        _isForegroundPromoted = false;
        StopSelf();
    }

    private PlayerConfig LoadOrCreateConfig()
    {
        string path = PlayerConfigStore.GetConfigFilePath(_configDir);
        PlayerConfig cfg;
        bool shouldSave = false;

        if (!File.Exists(path))
        {
            cfg = RelayBridgeHelpers.CreateDefaultAndroidRelayConfig();
            shouldSave = true;
        }
        else
        {
            cfg = PlayerConfigStore.Load(_configDir, PlatformCapabilities.QuestStandalone);
            shouldSave = RelayBridgeHelpers.EnsureRelayReceiverConfig(cfg);
        }

        if (shouldSave)
        {
            PlayerConfigStore.Save(_configDir, cfg);
        }

        return cfg;
    }

    private void SaveConfigLocked()
    {
        PlayerConfigStore.Save(_configDir, _config);
    }

    private void InitializeEngineAndBridges()
    {
        LanRelayReceiver? oldRelay = null;
        List<IDisposable> oldBridges = new();
        bool relayRunning;

        lock (_sync)
        {
            if (_engine != null) return;

            var clock = new AdaptiveLoomClock(
                normalFrequencyHz: _config.DspNormalFrequencyHz,
                combatFrequencyHz: _config.DspCombatFrequencyHz);
            _engine = new LoomLiteEngine(clock: clock, assets: null);
            _engine.Safety.UserMaxCurrentMa = _config.EmsMaxCurrentMa;
            LoomRuntimeHost.ApplyBusGains(_engine, _config);
            LoomRuntimeHost.ApplyRoutingPolicy(_engine, _config);
            _engine.Start();

            var tgOld = SyncTrueGearBridgeLocked();
            if (tgOld != null) oldBridges.Add(tgOld);
            SyncBhapticsBridgesLocked(oldBridges);

            oldRelay = ApplyLanRelayReceiverLocked();
            relayRunning = _relayReceiver?.IsRunning ?? false;
        }

        SafeDispose(oldRelay);
        DisposeAll(oldBridges);
        SyncPowerAndWifiLocks(relayRunning);
        RefreshNotification();
    }

    private LanRelayReceiver? ApplyLanRelayReceiverLocked()
    {
        if (_engine == null) return null;

        bool enabled = _config.LanRelayMode == LanRelayMode.Receiver;
        int listenPort = _config.LanRelayListenPort is >= 1 and <= 65535
            ? _config.LanRelayListenPort
            : LanRelayProtocol.DefaultRelayPort;
        string pin = LanNetworkHelper.NormalizePin(_config.LanRelayPin);
        string sig = $"{enabled}|{listenPort}|{pin}";

        if (string.Equals(_relayConfigSig, sig, StringComparison.Ordinal))
        {
            return null;
        }

        LanRelayReceiver? previous = _relayReceiver;
        if (previous != null)
        {
            previous.StatusChanged -= HandleRelayStatusChanged;
            _relayReceiver = null;
        }

        _relayConfigSig = sig;
        if (!enabled || string.IsNullOrEmpty(pin))
        {
            return previous;
        }

        try
        {
            var receiver = new LanRelayReceiver(
                engine: _engine,
                pin: pin,
                deviceDisplayName: _deviceDisplayName,
                isQuestDevice: false,
                connectedDevicesSummaryProvider: () => _latestConnectedDevicesSummary,
                onActiveGameAnnounced: HandleActiveGameAnnounced,
                onRemoteKillSwitch: HandleRemoteKillSwitch,
                onRemoteResetKillSwitch: HandleRemoteResetKillSwitch,
                listenPort: listenPort);
            receiver.StatusChanged += HandleRelayStatusChanged;
            receiver.Start();
            _relayReceiver = receiver;
        }
        catch (Exception ex)
        {
            _lastError = $"LAN Relay Receiver ({listenPort}): {ex.Message}";
            _relayConfigSig = string.Empty;
        }

        return previous;
    }

    private IDisposable? SyncTrueGearBridgeLocked()
    {
        if (_engine == null) return null;

        if (!_config.TrueGearBleEnabled)
        {
            var old = _trueGearBridge;
            if (old != null)
            {
                _engine.UnregisterBridge(old);
                _trueGearBridge = null;
            }
            UpdateDevicesSummaryLocked();
            return old;
        }

        if (_trueGearBridge == null)
        {
            _trueGearBridge = CreateTrueGearBridgeLocked();
            _trueGearBridge.Initialize();
            _engine.RegisterBridge(_trueGearBridge);
        }
        else
        {
            _trueGearBridge.VestIntensityPct = _config.TrueGearVestIntensityPct;
            _trueGearBridge.EmsIntensityPct = _config.TrueGearEmsIntensityPct;
            if (!_trueGearBridge.IsConnected && !_trueGearBridge.TryConnectFromSystemBluetooth() && !_trueGearBridge.IsScanning)
            {
                _trueGearBridge.StartScan(autoConnect: true);
            }
        }

        UpdateDevicesSummaryLocked();
        return null;
    }

    private AndroidTrueGearBleBridge CreateTrueGearBridgeLocked()
    {
        var bridge = new AndroidTrueGearBleBridge(this)
        {
            VestIntensityPct = _config.TrueGearVestIntensityPct,
            EmsIntensityPct = _config.TrueGearEmsIntensityPct
        };
        bridge.ConnectionStateChanged += _ =>
        {
            RefreshDevicesAndNotify();
        };
        bridge.ScanStateChanged += _ => RaiseStateChanged();
        bridge.TelemetryReceived += _ => RefreshDevicesAndNotify();
        bridge.BridgeError += msg =>
        {
            lock (_sync) { _lastError = msg; }
            RaiseStateChanged();
        };
        return bridge;
    }

    private void SyncBhapticsBridgesLocked(List<IDisposable> toDispose)
    {
        if (_engine == null) return;

        SyncBhapticsBridge(ref _bhapticsVestBridge, _config.BhapticsBleEnabled, _config.BhapticsBleAddress, _config.BhapticsModel, _config.BhapticsVestIntensityPct, toDispose);
        SyncBhapticsBridge(ref _tactosyLeftBridge, _config.BhapticsTactosyEnabled, _config.BhapticsTactosyLeftAddress, BhapticsDeviceModel.TactosyArmLeft, _config.BhapticsTactosyIntensityPct, toDispose);
        SyncBhapticsBridge(ref _tactosyRightBridge, _config.BhapticsTactosyEnabled, _config.BhapticsTactosyRightAddress, BhapticsDeviceModel.TactosyArmRight, _config.BhapticsTactosyIntensityPct, toDispose);
        UpdateDevicesSummaryLocked();
    }

    private void SyncBhapticsBridge(
        ref AndroidBhapticsBleBridge? bridge,
        bool enabled,
        string address,
        BhapticsDeviceModel model,
        byte intensityPct,
        List<IDisposable> toDispose)
    {
        if (_engine == null) return;
        string normalizedAddr = address?.Trim() ?? string.Empty;

        if (!enabled)
        {
            if (bridge != null)
            {
                _engine.UnregisterBridge(bridge);
                toDispose.Add(bridge);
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
            toDispose.Add(bridge);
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

    private AndroidBhapticsBleBridge CreateBhapticsBridge(string address, BhapticsDeviceModel model, byte intensityPct)
    {
        var bridge = new AndroidBhapticsBleBridge(this, address, model)
        {
            IntensityPct = intensityPct
        };
        bridge.DeviceDiscovered += dev =>
        {
            lock (_sync)
            {
                int idx = _discoveredBle.FindIndex(d =>
                    string.Equals(d.Address, dev.Address, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    _discoveredBle[idx] = dev;
                }
                else
                {
                    _discoveredBle.Add(dev);
                }
            }
            RaiseStateChanged();
        };
        bridge.ConnectionStateChanged += _ => RefreshDevicesAndNotify();
        bridge.BatteryLevelChanged += _ => RaiseStateChanged();
        bridge.ScanStateChanged += _ => RaiseStateChanged();
        bridge.BridgeError += msg =>
        {
            lock (_sync) { _lastError = msg; }
            RaiseStateChanged();
        };
        return bridge;
    }

    private void StopAllBhapticsScansLocked()
    {
        _bhapticsVestBridge?.StopScan();
        _tactosyLeftBridge?.StopScan();
        _tactosyRightBridge?.StopScan();
    }

    private void TryReconnectDisconnectedBridgesLocked()
    {
        if (_trueGearBridge is { IsConnected: false })
            _trueGearBridge.TryConnectFromSystemBluetooth();
        if (_bhapticsVestBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_bhapticsVestBridge.TargetDeviceAddress))
            _bhapticsVestBridge.TryConnectFromSystemBluetooth();
        if (_tactosyLeftBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_tactosyLeftBridge.TargetDeviceAddress))
            _tactosyLeftBridge.TryConnectFromSystemBluetooth();
        if (_tactosyRightBridge is { IsConnected: false } && !string.IsNullOrWhiteSpace(_tactosyRightBridge.TargetDeviceAddress))
            _tactosyRightBridge.TryConnectFromSystemBluetooth();
    }

    private void UpdateDevicesSummaryLocked()
    {
        var tel = _trueGearBridge?.LastTelemetry;
        _latestConnectedDevicesSummary = RelayBridgeHelpers.FormatConnectedDevicesSummary(
            trueGearConnected: _trueGearBridge?.IsConnected ?? false,
            tgLeftArm: tel?.LeftArmEmsConnected ?? false,
            tgRightArm: tel?.RightArmEmsConnected ?? false,
            bhapticsVestConnected: _bhapticsVestBridge?.IsConnected ?? false,
            bhapticsModel: _bhapticsVestBridge?.DeviceModel ?? _config.BhapticsModel,
            tactosyLeftConnected: _tactosyLeftBridge?.IsConnected ?? false,
            tactosyRightConnected: _tactosyRightBridge?.IsConnected ?? false);
    }

    private void RefreshDevicesAndNotify()
    {
        lock (_sync)
        {
            UpdateDevicesSummaryLocked();
        }
        RefreshNotification();
        RaiseStateChanged();
    }

    private void HandleActiveGameAnnounced(string gameId)
    {
        lock (_sync)
        {
            _activeGameId = string.IsNullOrWhiteSpace(gameId) ? "*" : gameId.Trim();
        }
        RaiseStateChanged();
    }

    private void HandleRemoteKillSwitch()
    {
        lock (_sync)
        {
            _engine?.Safety.TriggerEmergencyKillSwitch();
        }
        RefreshNotification();
        RaiseStateChanged();
    }

    private void HandleRemoteResetKillSwitch()
    {
        lock (_sync)
        {
            _engine?.Safety.ResetKillSwitch();
        }
        RefreshNotification();
        RaiseStateChanged();
    }

    private void HandleRelayStatusChanged()
    {
        RefreshNotification();
        RaiseStateChanged();
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    private void SyncPowerAndWifiLocks(bool relayRunning)
    {
        if (relayRunning)
        {
            try
            {
                if (_wifiLock == null)
                {
                    var wm = GetSystemService(WifiService) as WifiManager;
                    if (wm != null)
                    {
                        var mode = OperatingSystem.IsAndroidVersionAtLeast(29)
                            ? WifiMode.FullLowLatency
                            : WifiMode.FullHighPerf;
                        _wifiLock = wm.CreateWifiLock(mode, "LibreHapticsRelayWifi");
                        _wifiLock?.SetReferenceCounted(false);
                    }
                }
                if (_wifiLock is { IsHeld: false })
                    _wifiLock.Acquire();
            }
            catch
            {
            }

            try
            {
                if (_multicastLock == null)
                {
                    var wm = GetSystemService(WifiService) as WifiManager;
                    if (wm != null)
                    {
                        _multicastLock = wm.CreateMulticastLock("LibreHapticsRelayDiscovery");
                        _multicastLock?.SetReferenceCounted(false);
                    }
                }
                if (_multicastLock is { IsHeld: false })
                    _multicastLock.Acquire();
            }
            catch
            {
            }

            try
            {
                if (_wakeLock == null)
                {
                    var pm = GetSystemService(PowerService) as PowerManager;
                    if (pm != null)
                    {
                        _wakeLock = pm.NewWakeLock(WakeLockFlags.Partial, "LibreHapticsRelay:Bridge");
                        _wakeLock?.SetReferenceCounted(false);
                    }
                }
                if (_wakeLock is { IsHeld: false })
                    _wakeLock.Acquire();
            }
            catch
            {
            }
        }
        else
        {
            ReleasePowerAndWifiLocks();
        }
    }

    private void ReleasePowerAndWifiLocks()
    {
        try
        {
            if (_wifiLock is { IsHeld: true }) _wifiLock.Release();
            _wifiLock?.Dispose();
        }
        catch { }
        finally { _wifiLock = null; }

        try
        {
            if (_multicastLock is { IsHeld: true }) _multicastLock.Release();
            _multicastLock?.Dispose();
        }
        catch { }
        finally { _multicastLock = null; }

        try
        {
            if (_wakeLock is { IsHeld: true }) _wakeLock.Release();
            _wakeLock?.Dispose();
        }
        catch { }
        finally { _wakeLock = null; }
    }

    private string BuildNotificationText()
    {
        lock (_sync)
        {
            if (_engine?.Safety.IsKillSwitchActive == true)
                return "Haptics stopped (Emergency Stop)";

            if (_relayReceiver is { IsRunning: true })
            {
                var snap = _relayReceiver.GetSnapshot();
                if (snap.IsPeerConnected)
                {
                    string peer = string.IsNullOrWhiteSpace(snap.PeerName) ? snap.PeerAddress : snap.PeerName;
                    return $"Connected to {peer} · {_latestConnectedDevicesSummary}";
                }
                return $"Waiting on {snap.LocalAddressDisplay} · PIN {_config.LanRelayPin}";
            }

            return "Relay paused";
        }
    }

    private void RefreshNotification()
    {
        if (_shuttingDown) return;
        bool killed = _engine?.Safety.IsKillSwitchActive == true;
        string text = BuildNotificationText();
        PromoteToForeground(text, killed);
    }

    private void PromoteToForeground(string text, bool killSwitchActive)
    {
        ForegroundService? desiredFgType = null;
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            bool hasBtConnect = CheckSelfPermission(global::Android.Manifest.Permission.BluetoothConnect) == Permission.Granted;
            desiredFgType = hasBtConnect
                ? ForegroundService.TypeConnectedDevice
                : ForegroundService.TypeSpecialUse;
        }
        else if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            desiredFgType = ForegroundService.TypeConnectedDevice;
        }

        if (_isForegroundPromoted &&
            _lastForegroundType == desiredFgType &&
            _lastNotificationKilled == killSwitchActive &&
            string.Equals(_lastNotificationText, text, StringComparison.Ordinal))
        {
            return;
        }

        var notification = BuildNotification(text, killSwitchActive);

        if (_isForegroundPromoted && _lastForegroundType == desiredFgType)
        {
            try
            {
                var nm = GetSystemService(NotificationService) as NotificationManager;
                nm?.Notify(NotificationId, notification);
                _lastNotificationText = text;
                _lastNotificationKilled = killSwitchActive;
                return;
            }
            catch
            {
            }
        }

        if (desiredFgType.HasValue && OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            try
            {
                StartForeground(NotificationId, notification, desiredFgType.Value);
                _isForegroundPromoted = true;
                _lastForegroundType = desiredFgType;
                _lastNotificationText = text;
                _lastNotificationKilled = killSwitchActive;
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
                        _lastNotificationText = text;
                        _lastNotificationKilled = killSwitchActive;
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
            _lastNotificationText = text;
            _lastNotificationKilled = killSwitchActive;
        }
        catch
        {
        }
    }

    private Notification BuildNotification(string text, bool killSwitchActive)
    {
        var openIntent = new Intent(this, typeof(MainActivity));
        openIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var pendingOpen = PendingIntent.GetActivity(
            this, 0, openIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var toggleIntent = new Intent(this, typeof(RelayForegroundService));
        toggleIntent.SetAction(killSwitchActive ? ActionResetKillSwitch : ActionKillSwitch);
        var pendingToggle = PendingIntent.GetService(
            this, 1, toggleIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var exitIntent = new Intent(this, typeof(RelayForegroundService));
        exitIntent.SetAction(ActionShutdownService);
        var pendingExit = PendingIntent.GetService(
            this, 2, exitIntent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);

        var toggleIcon = global::Android.Graphics.Drawables.Icon.CreateWithResource(
            this,
            killSwitchActive
                ? global::Android.Resource.Drawable.IcMediaPlay
                : global::Android.Resource.Drawable.IcMenuCloseClearCancel);
        var toggleAction = new Notification.Action.Builder(
            toggleIcon,
            killSwitchActive ? "RESUME" : "STOP",
            pendingToggle).Build();

        var exitIcon = global::Android.Graphics.Drawables.Icon.CreateWithResource(
            this,
            global::Android.Resource.Drawable.IcLockPowerOff);
        var exitAction = new Notification.Action.Builder(
            exitIcon,
            "Exit",
            pendingExit).Build();

        return new Notification.Builder(this, NotificationChannelId)
            .SetContentTitle("LibreHaptics Relay")
            .SetContentText(text)
            .SetSmallIcon(global::Android.Resource.Drawable.StatSysDataBluetooth)
            .SetOngoing(true)
            .SetContentIntent(pendingOpen)
            .AddAction(toggleAction)
            .AddAction(exitAction)
            .Build();
    }

    private void EnsureNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var nm = GetSystemService(NotificationService) as NotificationManager;
        if (nm?.GetNotificationChannel(NotificationChannelId) == null)
        {
            var channel = new NotificationChannel(
                NotificationChannelId,
                "LibreHaptics LAN Relay",
                NotificationImportance.Low);
            nm?.CreateNotificationChannel(channel);
        }
    }

    private void CleanupRuntime()
    {
        LanRelayReceiver? relay;
        LoomLiteEngine? engine;
        List<IDisposable> bridges = new(4);

        lock (_sync)
        {
            relay = _relayReceiver;
            _relayReceiver = null;
            _relayConfigSig = string.Empty;
            if (relay != null)
            {
                relay.StatusChanged -= HandleRelayStatusChanged;
            }

            if (_trueGearBridge != null) { bridges.Add(_trueGearBridge); _trueGearBridge = null; }
            if (_bhapticsVestBridge != null) { bridges.Add(_bhapticsVestBridge); _bhapticsVestBridge = null; }
            if (_tactosyLeftBridge != null) { bridges.Add(_tactosyLeftBridge); _tactosyLeftBridge = null; }
            if (_tactosyRightBridge != null) { bridges.Add(_tactosyRightBridge); _tactosyRightBridge = null; }

            engine = _engine;
            _engine = null;
        }

        SafeDispose(relay);
        ReleasePowerAndWifiLocks();
        DisposeAll(bridges);
        SafeDispose(engine);
    }

    public override void OnDestroy()
    {
        _shuttingDown = true;
        CleanupRuntime();
        _isForegroundPromoted = false;
        base.OnDestroy();
    }

    private static void SafeDispose(IDisposable? disposable)
    {
        if (disposable == null) return;
        try { disposable.Dispose(); } catch { }
    }

    private static void DisposeAll(List<IDisposable> disposables)
    {
        foreach (var item in disposables)
        {
            SafeDispose(item);
        }
    }
}
