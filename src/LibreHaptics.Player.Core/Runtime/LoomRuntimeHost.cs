// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.HVBAP;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core.Abstractions;

namespace LibreHaptics.Player.Core.Runtime;

public readonly record struct RuntimeAthSnapshot(
    bool IsCapturing,
    bool IsAutoPausedByMod,
    float PeakLevel,
    float FrontLevel,
    float BackLevel,
    float SubLevel,
    float BassLevel,
    float MidLevel,
    float HiLevel,
    float EffectiveGain,
    float LastRmsLeft,
    float LastRmsRight);

public sealed record RuntimeHardwareStatusSnapshot
{
    public bool BleConnected { get; init; }
    public bool BleScanning { get; init; }
    public byte BleBatteryPct { get; init; }
    public bool BleHasBattery { get; init; }
    public BhapticsDeviceModel BhapticsModel { get; init; } = BhapticsDeviceModel.TactSuitX40;
    public bool TactosyLeftConnected { get; init; }
    public byte TactosyLeftBatteryPct { get; init; }
    public bool TactosyLeftHasBattery { get; init; }
    public BhapticsDeviceModel TactosyLeftModel { get; init; } = BhapticsDeviceModel.TactosyArmLeft;
    public bool TactosyRightConnected { get; init; }
    public byte TactosyRightBatteryPct { get; init; }
    public bool TactosyRightHasBattery { get; init; }
    public BhapticsDeviceModel TactosyRightModel { get; init; } = BhapticsDeviceModel.TactosyArmRight;
    public bool TrueGearConnected { get; init; }
    public bool TrueGearScanning { get; init; }
    public byte TrueGearBatteryPct { get; init; }
    public byte TrueGearLastPower { get; init; }
    public bool TrueGearLeftArmEmsConnected { get; init; }
    public byte TrueGearLeftArmEmsBatteryPct { get; init; }
    public bool TrueGearRightArmEmsConnected { get; init; }
    public byte TrueGearRightArmEmsBatteryPct { get; init; }
    public List<DiscoveredBleDevice> DiscoveredBleDevices { get; init; } = new();
    public List<AudioCaptureDeviceInfo> AvailableAudioDevices { get; init; } = new();
    public bool ShmReady { get; init; }
    public string ShmChannelName { get; init; } = string.Empty;
    public long ShmDroppedPackets { get; init; }
    public long ShmReceivedPackets { get; init; }
    public string TrackedGameProcessName { get; init; } = string.Empty;
    public string GlobalHotkeyStatus { get; init; } = string.Empty;
    public long BleTotalWrites { get; init; }
    public long BleFailedWrites { get; init; }
    public long BleTimeoutWrites { get; init; }
    public double BleAverageWriteMs { get; init; }
    public string BleLastFailureSummary { get; init; } = string.Empty;
}

/// <summary>
/// Platform-neutral core runtime host managing LoomLiteEngine, native UDP/SHM ingress receivers,
/// OWO UDP bridge, LHFX assets, async JSONL packet history, ATH telemetry recording, and status DTO assembly.
/// </summary>
public sealed class LoomRuntimeHost : IDisposable
{
    private const long MaxPacketLogBytes = 2L * 1024 * 1024;
    private const long MaxAthTelemetryBytes = 1L * 1024 * 1024;
    private static readonly string AllZeroVestPreviewBase64 = Convert.ToBase64String(new byte[42]);

    private readonly IAppPaths _paths;
    private readonly PlatformCapabilities _capabilities;
    private readonly object _runtimeLock = new();
    private readonly object _athTelemetryFileLock = new();
    private readonly byte[] _liveVestPreviewScratch = new byte[42];
    private readonly List<string> _ingressWarnings = new();
    private readonly Channel<string> _packetLogChannel = Channel.CreateBounded<string>(
        new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    private LoomLiteEngine? _engine;
    private UdpEventReceiver? _udpReceiver;
    private ShmEventReceiver? _shmReceiver;
    private OwoUdpBridge? _owoBridge;
    private LanRelayReceiver? _relayReceiver;
    private LanRelaySender? _relaySender;
    private string _relayConfigSignature = string.Empty;
    private volatile string _latestConnectedDevicesSummary = "No devices connected";

    private CancellationTokenSource? _packetLogCts;
    private Task? _packetLogWriterTask;
    private long _cachedHistoryGeneration = -1;
    private List<string> _cachedRecentLogLines = new();
    private int _udpPort = -1;
    private volatile int _lastAthPacketsPerSec;
    private volatile bool _debugLogPacketsToDisk;
    private volatile string _activeGameId = "*";
    private string? _lastError;
    private bool _disposed;

    public LoomRuntimeHost(IAppPaths paths, PlatformCapabilities capabilities)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
    }

    public object SyncRoot => _runtimeLock;
    public LoomLiteEngine? Engine => _engine;
    public string ActiveGameId => _activeGameId;
    public string? LastError => _lastError;
    public int LastAthPacketsPerSec => _lastAthPacketsPerSec;
    public bool IsShmReady => _shmReceiver?.IsReady ?? false;
    public string ShmChannelName => _shmReceiver?.ChannelName ?? string.Empty;
    public long ShmDroppedPackets => _shmReceiver?.DroppedPacketCount ?? 0;
    public long ShmReceivedPackets => _shmReceiver?.ReceivedPacketCount ?? 0;
    public string PacketHistoryFilePath => Path.Combine(_paths.LogsDirectory, "packet_history.jsonl");
    public string AthTelemetryFilePath => Path.Combine(_paths.LogsDirectory, "ath_telemetry.jsonl");

    public event Action<string?>? ExternalPacketEnqueued;
    public event Action<string>? ActiveGameChanged;
    public event Action? RelayStatusChanged;
    public event Action<bool>? RemoteKillSwitchStateChanged;

    public void Initialize(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        List<IDisposable>? toDispose = null;
        lock (_runtimeLock)
        {
            if (_engine != null || _disposed) return;

            _debugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
            _packetLogCts = new CancellationTokenSource();
            _packetLogWriterTask = Task.Run(() => PacketLogWriterLoopAsync(_packetLogCts.Token));

            var registry = new LhfxAssetRegistry(cfg.PacksDirectory, _paths.DefaultPacksDirectory, _paths.UserOverridesDirectory);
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
            ApplyRoutingPolicy(_engine, cfg);
            _engine.EnableEagerPacketLogging = _debugLogPacketsToDisk;
            _engine.PacketEnqueued += OnPacketEnqueuedInternal;
            _engine.PacketLogged += OnPacketLoggedInternal;

            toDispose = new List<IDisposable>();
            ApplyOwoBridgeLocked(cfg, toDispose);
            _engine.Start();

            ApplyIngressServersLocked(cfg, toDispose);
            ApplyLanRelayLocked(cfg, toDispose);
        }

        DisposeDetached(toDispose);
    }

    public void ReloadConfig(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        List<IDisposable>? toDispose = null;
        lock (_runtimeLock)
        {
            if (_engine == null)
            {
                // Initialize acquires _runtimeLock itself, so release before calling or do inline
            }
            else
            {
                _lastError = null;
                _debugLogPacketsToDisk = cfg.DebugLogPacketsToDisk;
                _engine.EnableEagerPacketLogging = _debugLogPacketsToDisk;
                _engine.Safety.UserMaxCurrentMa = cfg.EmsMaxCurrentMa;
                ApplyBusGains(_engine, cfg);
                ApplyRoutingPolicy(_engine, cfg);
                _engine.Clock.SetFrequencies(cfg.DspNormalFrequencyHz, cfg.DspCombatFrequencyHz);
                _engine.Assets.UpdateDirectories(cfg.PacksDirectory, _paths.DefaultPacksDirectory, _paths.UserOverridesDirectory);
                _engine.Assets.LoadFromDisk(_activeGameId);
                if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
                {
                    _engine.Assets.LoadPackFile(cfg.ActivePackPath);
                }

                toDispose = new List<IDisposable>();
                ApplyOwoBridgeLocked(cfg, toDispose);
                ApplyIngressServersLocked(cfg, toDispose);
                ApplyLanRelayLocked(cfg, toDispose);
            }
        }

        if (toDispose == null)
        {
            Initialize(cfg);
            return;
        }

        DisposeDetached(toDispose);
    }

    public void RegisterBridge(IHardwareBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        lock (_runtimeLock)
        {
            _engine?.RegisterBridge(bridge);
        }
    }

    public void UnregisterBridge(IHardwareBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        lock (_runtimeLock)
        {
            _engine?.UnregisterBridge(bridge);
        }
    }

    public void SetLiveVestPreviewEnabled(bool enabled)
    {
        var engine = _engine;
        if (engine != null)
        {
            engine.EnableLiveVestPreview = enabled;
        }
    }

    public void TriggerEmergencyKillSwitch()
    {
        _engine?.Safety.TriggerEmergencyKillSwitch();
        _relaySender?.SendKillSwitch();
    }

    public void ResetKillSwitch()
    {
        _engine?.Safety.ResetKillSwitch();
        _relaySender?.SendResetKillSwitch();
    }

    public void ClearExternalError()
    {
        lock (_runtimeLock)
        {
            _lastError = null;
        }
    }

    public void SetExternalError(string? message)
    {
        lock (_runtimeLock)
        {
            _lastError = message;
        }
    }

    public bool ApplyActiveGameId(string? gameId, PlayerConfig? cfg = null)
    {
        string normalized = LhfxAssetRegistry.SanitizeGameId(gameId);
        bool changed = false;

        lock (_runtimeLock)
        {
            if (string.Equals(_activeGameId, normalized, StringComparison.OrdinalIgnoreCase))
                return false;

            _activeGameId = normalized;
            changed = true;

            if (_engine != null)
            {
                cfg ??= PlayerConfigStore.Load(_paths.ConfigDirectory, _capabilities, _paths.DefaultPacksDirectory);
                _engine.Assets.UpdateDirectories(cfg.PacksDirectory, _paths.DefaultPacksDirectory, _paths.UserOverridesDirectory);
                _engine.Assets.LoadFromDisk(_activeGameId);
                if (!string.IsNullOrWhiteSpace(cfg.ActivePackPath) && File.Exists(cfg.ActivePackPath))
                {
                    _engine.Assets.LoadPackFile(cfg.ActivePackPath);
                }
            }
        }

        if (changed)
        {
            _relaySender?.SendSetActiveGame(normalized);
            ActiveGameChanged?.Invoke(normalized);
        }
        return changed;
    }

    public void TriggerTestPulse()
    {
        var engine = _engine;
        if (engine == null) return;
        var pkt = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1.0f),
            energy: 0.75f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 120f,
            spreadRadius: 0.30f);
        engine.EnqueuePacket(in pkt);
    }

    public static bool TryCreateTestActuatorChannelPacket(
        int channelIndex,
        out LH_EventPacket packet,
        out string sourceKey)
    {
        if (channelIndex is >= 0 and <= 39)
        {
            bool isFront = channelIndex < 20;
            int local = isFront ? channelIndex : channelIndex - 20;
            int row = local / 4;
            int col = local % 4;
            float x = HardwareTopologyPresets.Torso4x5ColsX[col];
            float y = HardwareTopologyPresets.Torso4x5RowsY[row];
            float z = isFront ? 1.0f : -1.0f;

            packet = LH_EventPacket.CreateKinetic(
                new Vector3(x, y, z),
                energy: 0.85f,
                sharpness: 0.90f,
                baseFreqHz: 120f,
                decayMs: 140f,
                spreadRadius: 0.12f,
                bus: LH_BusID.UiFeedback,
                zone: LH_ZoneHint.Torso,
                flags: LH_Flags.ActiveBraking | LH_Flags.SuppressEms);
            sourceKey = $"Test:{(isFront ? "Front" : "Back")}_R{row}C{col}";
            return true;
        }

        if (channelIndex is 40 or 41)
        {
            bool isLeft = channelIndex == 40;
            float x = isLeft ? -HardwareTopologyPresets.TrueGearArmEmsX : HardwareTopologyPresets.TrueGearArmEmsX;
            float y = HardwareTopologyPresets.TrueGearArmEmsY;
            float z = HardwareTopologyPresets.TrueGearArmEmsZ;

            packet = LH_EventPacket.CreateKinetic(
                new Vector3(x, y, z),
                energy: 0.75f,
                sharpness: 0.85f,
                baseFreqHz: 110f,
                decayMs: 150f,
                spreadRadius: 0.25f,
                bus: LH_BusID.WeaponRecoil,
                zone: isLeft ? LH_ZoneHint.ArmLeft : LH_ZoneHint.ArmRight,
                flags: LH_Flags.ActiveBraking | LH_Flags.PreferEms | LH_Flags.SuppressVibro);
            sourceKey = isLeft ? "Test:ArmLeft" : "Test:ArmRight";
            return true;
        }

        packet = default;
        sourceKey = string.Empty;
        return false;
    }

    public bool TriggerTestActuatorChannel(int channelIndex)
    {
        var engine = _engine;
        if (engine == null || engine.Safety.IsKillSwitchActive)
            return false;

        if (!TryCreateTestActuatorChannelPacket(channelIndex, out var pkt, out string sourceKey))
            return false;

        engine.EnqueuePacket(in pkt, sourceKey: sourceKey);
        return true;
    }

    public void TriggerTestTactosyArms()
    {
        var engine = _engine;
        if (engine == null) return;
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
        engine.EnqueuePacket(in leftPkt);
        engine.EnqueuePacket(in rightPkt);
    }

    public void ClearPacketHistoryOnDisk()
    {
        lock (_runtimeLock)
        {
            _engine?.ClearPacketHistory();
            _cachedHistoryGeneration = -1;
            _cachedRecentLogLines = new List<string>();
        }

        while (_packetLogChannel.Reader.TryRead(out _)) { }

        try
        {
            string filePath = PacketHistoryFilePath;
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

    public void RecordAthTelemetrySample(
        in RuntimeAthSnapshot ath,
        int packetCount,
        int frontPackets,
        int backPackets,
        string modeName,
        bool autoGainControl,
        bool trueGearConnected,
        byte trueGearPower)
    {
        try
        {
            if (!ath.IsCapturing) return;
            _lastAthPacketsPerSec = packetCount;

            var sample = new
            {
                ts = DateTime.UtcNow.ToString("O"),
                mode = modeName,
                autoAgc = autoGainControl,
                gain = MathF.Round(ath.EffectiveGain, 2),
                paused = ath.IsAutoPausedByMod,
                rmsL = MathF.Round(ath.LastRmsLeft, 4),
                rmsR = MathF.Round(ath.LastRmsRight, 4),
                sub = MathF.Round(ath.SubLevel, 3),
                bass = MathF.Round(ath.BassLevel, 3),
                mid = MathF.Round(ath.MidLevel, 3),
                hi = MathF.Round(ath.HiLevel, 3),
                front = MathF.Round(ath.FrontLevel, 3),
                back = MathF.Round(ath.BackLevel, 3),
                pkts = packetCount,
                pktsF = frontPackets,
                pktsB = backPackets,
                tgConn = trueGearConnected,
                tgPower = trueGearPower
            };

            string line = JsonSerializer.Serialize(sample) + "\n";
            string filePath = AthTelemetryFilePath;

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
        }
    }

    public void ResetAthPacketsPerSec() => _lastAthPacketsPerSec = 0;

    public LoomServiceStatusDto BuildStatusDto(
        bool includeLivePreview,
        in RuntimeAthSnapshot ath,
        bool audioAutoGainControl,
        RuntimeHardwareStatusSnapshot hardware,
        out bool isLiveActive)
    {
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
            if (includeLivePreview && _engine != null)
            {
                hasNonZeroPreview = _engine.TryConsumeLiveVestPreview42(_liveVestPreviewScratch);
                previewBase64 = hasNonZeroPreview
                    ? Convert.ToBase64String(_liveVestPreviewScratch)
                    : AllZeroVestPreviewBase64;
            }

            int activeVoices = _engine?.ActiveVoiceCount ?? 0;
            bool owoConnected = _owoBridge?.IsConnected ?? false;
            _latestConnectedDevicesSummary = FormatConnectedDevicesSummary(in hardware, owoConnected);

            LanRelayStatusSnapshot relaySnap = _relayReceiver?.GetSnapshot()
                ?? _relaySender?.GetSnapshot()
                ?? new LanRelayStatusSnapshot(
                    Mode: LanRelayMode.Disabled,
                    IsRunning: false,
                    IsPeerConnected: false,
                    LocalAddressDisplay: LanNetworkHelper.GetPrimaryLocalLanIpv4(),
                    BoundPort: 0,
                    PeerAddress: string.Empty,
                    PeerName: string.Empty,
                    RemoteDevicesSummary: string.Empty,
                    RttMs: 0.0,
                    SentPackets: 0,
                    ReceivedPackets: 0,
                    AuthRejectedCount: 0,
                    AuthRejectedByRemote: false,
                    StatusText: "Relay off");

            isLiveActive = ath.IsCapturing ||
                           activeVoices > 0 ||
                           hasNonZeroPreview ||
                           hardware.BleScanning ||
                           hardware.TrueGearScanning ||
                           relaySnap.IsPeerConnected;

            bool shmReady = _shmReceiver?.IsReady ?? hardware.ShmReady;
            string shmChannel = _shmReceiver != null ? _shmReceiver.ChannelName : hardware.ShmChannelName;
            long shmDropped = _shmReceiver?.DroppedPacketCount ?? hardware.ShmDroppedPackets;
            long shmReceived = _shmReceiver?.ReceivedPacketCount ?? hardware.ShmReceivedPackets;

            return new LoomServiceStatusDto
            {
                EngineRunning = _engine != null,
                KillSwitchActive = stats.KillSwitchActive,
                BleConnected = hardware.BleConnected,
                BleScanning = hardware.BleScanning,
                BleBatteryPct = hardware.BleBatteryPct,
                BleHasBattery = hardware.BleHasBattery,
                BhapticsModel = hardware.BhapticsModel,
                TactosyLeftConnected = hardware.TactosyLeftConnected,
                TactosyLeftBatteryPct = hardware.TactosyLeftBatteryPct,
                TactosyLeftHasBattery = hardware.TactosyLeftHasBattery,
                TactosyRightConnected = hardware.TactosyRightConnected,
                TactosyRightBatteryPct = hardware.TactosyRightBatteryPct,
                TactosyRightHasBattery = hardware.TactosyRightHasBattery,
                OwoConnected = owoConnected,
                TrueGearConnected = hardware.TrueGearConnected,
                TrueGearScanning = hardware.TrueGearScanning,
                TrueGearBatteryPct = hardware.TrueGearBatteryPct,
                TrueGearLastPower = hardware.TrueGearLastPower,
                TrueGearLeftArmEmsConnected = hardware.TrueGearLeftArmEmsConnected,
                TrueGearLeftArmEmsBatteryPct = hardware.TrueGearLeftArmEmsBatteryPct,
                TrueGearRightArmEmsConnected = hardware.TrueGearRightArmEmsConnected,
                TrueGearRightArmEmsBatteryPct = hardware.TrueGearRightArmEmsBatteryPct,
                AudioCaptureActive = ath.IsCapturing,
                AudioAutoPausedByMod = ath.IsAutoPausedByMod,
                AudioPeakLevel = ath.PeakLevel,
                AudioFrontLevel = ath.FrontLevel,
                AudioBackLevel = ath.BackLevel,
                AudioSubLevel = ath.SubLevel,
                AudioBassLevel = ath.BassLevel,
                AudioMidLevel = ath.MidLevel,
                AudioHiLevel = ath.HiLevel,
                AudioEffectiveGain = ath.EffectiveGain,
                AudioAutoGainControl = audioAutoGainControl,
                AudioPacketsPerSec = ath.IsCapturing ? _lastAthPacketsPerSec : 0,
                AvailableAudioDevices = hardware.AvailableAudioDevices,
                ClockMode = _engine?.Clock.CurrentMode.ToString() ?? "Idle",
                ClockFrequencyHz = _engine?.Clock.CurrentFrequencyHz ?? 0,
                ActiveGameId = _activeGameId,
                ActiveVoices = activeVoices,
                ReceivedPackets = (_udpReceiver?.ReceivedPacketCount ?? 0) + shmReceived + relaySnap.ReceivedPackets,
                PeakChargeUc = stats.PeakChargeUc,
                LastError = _lastError,
                PacketHistoryFilePath = PacketHistoryFilePath,
                RecentPacketLogs = _cachedRecentLogLines,
                DiscoveredBleDevices = hardware.DiscoveredBleDevices,
                LiveVestPreviewBase64 = previewBase64,
                ShmReady = shmReady,
                ShmChannelName = shmChannel,
                ShmDroppedPackets = shmDropped,
                UdpBoundPort = _udpReceiver?.BoundPort ?? 0,
                IngressPortWarnings = _ingressWarnings.ToList(),
                SafetyClampedCount = stats.ClampedPulseCount,
                SafetyAntiTetanusCount = stats.AntiTetanusCutoffs,
                SafetyWatchdogCount = stats.WatchdogTimeouts,
                SafetyAntiTetanusResting = stats.AntiTetanusResting,
                TrackedGameProcessName = hardware.TrackedGameProcessName,
                GlobalHotkeyStatus = hardware.GlobalHotkeyStatus,
                BleTotalWrites = hardware.BleTotalWrites,
                BleFailedWrites = hardware.BleFailedWrites,
                BleTimeoutWrites = hardware.BleTimeoutWrites,
                BleAverageWriteMs = hardware.BleAverageWriteMs,
                BleLastFailureSummary = hardware.BleLastFailureSummary,
                LoomQueueDroppedEvents = _engine?.DroppedPendingEventCount ?? 0,
                RoutingSummary = _engine?.GetRoutingSummary() ?? string.Empty,
                RelayMode = (int)relaySnap.Mode,
                RelayRunning = relaySnap.IsRunning,
                RelayPeerConnected = relaySnap.IsPeerConnected,
                RelayLocalAddress = relaySnap.LocalAddressDisplay,
                RelayPeerAddress = relaySnap.PeerAddress,
                RelayPeerName = relaySnap.PeerName,
                RelayRemoteDevicesSummary = relaySnap.RemoteDevicesSummary,
                RelayRttMs = relaySnap.RttMs,
                RelaySentPackets = relaySnap.SentPackets,
                RelayReceivedPackets = relaySnap.ReceivedPackets,
                RelayAuthRejectedCount = relaySnap.AuthRejectedCount,
                RelayAuthRejectedByRemote = relaySnap.AuthRejectedByRemote,
                RelayStatusText = relaySnap.StatusText
            };
        }
    }

    /// <summary>
    /// Publishes back-channel compositor telemetry into the 128 KB Shared Memory segment (offset 0x1FF00).
    /// </summary>
    public void WriteShmTelemetry(in RuntimeHardwareStatusSnapshot hardware, float measuredIpcLatencyUs = 0f)
    {
        lock (_runtimeLock)
        {
            if (_shmReceiver == null || !_shmReceiver.IsReady || _engine == null)
                return;

            uint hwMask = 0;
            int activeActuators = 0;
            byte minBattery = byte.MaxValue;

            if (hardware.BleConnected)
            {
                hwMask |= 0x01;
                activeActuators += BhapticsBlePacketEncoder.GetMotorCount(hardware.BhapticsModel);
                if (hardware.BleHasBattery && hardware.BleBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.BleBatteryPct);
            }

            if (hardware.TactosyLeftConnected)
            {
                hwMask |= 0x01;
                activeActuators += BhapticsBlePacketEncoder.GetMotorCount(hardware.TactosyLeftModel);
                if (hardware.TactosyLeftHasBattery && hardware.TactosyLeftBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TactosyLeftBatteryPct);
            }

            if (hardware.TactosyRightConnected)
            {
                hwMask |= 0x01;
                activeActuators += BhapticsBlePacketEncoder.GetMotorCount(hardware.TactosyRightModel);
                if (hardware.TactosyRightHasBattery && hardware.TactosyRightBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TactosyRightBatteryPct);
            }

            if (_owoBridge?.IsConnected == true)
            {
                hwMask |= 0x02;
                activeActuators += 10;
            }

            if (hardware.TrueGearConnected)
            {
                hwMask |= 0x04;
                activeActuators += 40;
                if (hardware.TrueGearBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TrueGearBatteryPct);
            }

            if (hardware.TrueGearLeftArmEmsConnected)
            {
                hwMask |= 0x04;
                activeActuators += 1;
                if (hardware.TrueGearLeftArmEmsBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TrueGearLeftArmEmsBatteryPct);
            }

            if (hardware.TrueGearRightArmEmsConnected)
            {
                hwMask |= 0x04;
                activeActuators += 1;
                if (hardware.TrueGearRightArmEmsBatteryPct > 0)
                    minBattery = Math.Min(minBattery, hardware.TrueGearRightArmEmsBatteryPct);
            }

            var stats = _engine.Safety.GetStats();
            byte saturationPct = (byte)Math.Clamp(
                Math.Max(
                    _engine.ActiveVoiceCount * 12,
                    (int)Math.Round((stats.PeakChargeUc / SafetyGuard.MaxChargeUc) * 100.0)),
                0,
                100);

            bool anyBle = hardware.BleConnected || hardware.TactosyLeftConnected || hardware.TactosyRightConnected || hardware.TrueGearConnected;
            float estLatencyMs = anyBle
                ? (hardware.BleTotalWrites > 0 && hardware.BleAverageWriteMs > 0.0
                    ? (float)Math.Clamp(hardware.BleAverageWriteMs, 0.5, 250.0)
                    : 18.0f)
                : (_owoBridge?.IsConnected == true ? 6.0f : 0f);

            var telemetry = new LH_DeviceTelemetry
            {
                compositor_version = LH_IpcConstants.ProtocolVersion,
                active_hardware_mask = hwMask,
                mixer_saturation_pct = saturationPct,
                thermal_throttle_pct = 0,
                battery_charge_pct = minBattery == byte.MaxValue ? (byte)0 : minBattery,
                active_actuator_count = (byte)Math.Clamp(activeActuators, 0, byte.MaxValue),
                measured_ipc_latency_us = measuredIpcLatencyUs,
                estimated_output_latency_ms = estLatencyMs
            };

            _shmReceiver.WriteTelemetry(in telemetry);
        }
    }

    public static void ApplyRoutingPolicy(LoomLiteEngine engine, PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(cfg);

        float ducking = Math.Clamp(cfg.VibroDuckingUnderEmsPct, (byte)0, (byte)100) / 100f;
        engine.RoutingPolicy = new MultiDeviceRoutingPolicy(
            ZoneFallback: Enum.IsDefined(cfg.ZoneFallbackMode) ? cfg.ZoneFallbackMode : ZoneFallbackMode.SmartOffload,
            HybridModality: Enum.IsDefined(cfg.HybridModalityMode) ? cfg.HybridModalityMode : HybridModalityMode.SmartCrossover,
            VibroDuckingUnderEms: ducking,
            AntiTetanusVibroFallback: cfg.AntiTetanusVibroFallback,
            StrategyId: string.IsNullOrWhiteSpace(cfg.RoutingStrategyId)
                ? MultiDeviceRoutingPolicy.DefaultStrategyId
                : cfg.RoutingStrategyId.Trim());
    }

    public static void ApplyBusGains(LoomLiteEngine engine, PlayerConfig cfg)
    {
        engine.Mixer.SetBusGain(LH_BusID.CriticalImpact, Math.Clamp(cfg.BusGainCriticalPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.WeaponRecoil, Math.Clamp(cfg.BusGainRecoilPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.Environment, Math.Clamp(cfg.BusGainEnvPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.PlayerVitals, Math.Clamp(cfg.BusGainVitalsPct / 100f, 0f, 2f));
        engine.Mixer.SetBusGain(LH_BusID.UiFeedback, Math.Clamp(cfg.BusGainUiPct / 100f, 0f, 2f));
    }

    public static AudioToHapticsSettings BuildAthSettings(PlayerConfig cfg)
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
            HiBandGain: Math.Clamp(cfg.AudioToHapticsHiEqPct / 100f, 0f, 2.0f),
            OutputDelayMs: Math.Clamp(cfg.AudioToHapticsDelayMs, 0, AudioToHapticsProcessor.MaxOutputDelayMs));
    }

    private void QueueActiveGameIdChange(string gameId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(gameId))
            return;

        ThreadPool.QueueUserWorkItem(static state =>
        {
            var (host, id) = ((LoomRuntimeHost Host, string GameId))state!;
            if (host._disposed)
                return;

            try
            {
                host.ApplyActiveGameId(id);
            }
            catch
            {
            }
        }, (this, gameId));
    }

    private static void DisposeDetached(List<IDisposable>? items)
    {
        if (items == null || items.Count == 0)
            return;

        foreach (var item in items)
        {
            try { item.Dispose(); } catch { }
        }
    }

    private void ApplyOwoBridgeLocked(PlayerConfig cfg, List<IDisposable> toDispose)
    {
        if (_engine == null) return;

        if (_owoBridge != null)
        {
            _engine.UnregisterBridge(_owoBridge);
            toDispose.Add(_owoBridge);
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
                    virtualOwoServerPort: null);
                _owoBridge.Initialize();
                _engine.RegisterBridge(_owoBridge);
            }
            catch (Exception ex)
            {
                _lastError = $"OWO Bridge: {ex.Message}";
                if (_owoBridge != null)
                {
                    toDispose.Add(_owoBridge);
                    _owoBridge = null;
                }
            }
        }
    }

    private void ApplyIngressServersLocked(PlayerConfig cfg, List<IDisposable> toDispose)
    {
        if (_engine == null) return;
        _ingressWarnings.Clear();

        // 1. UDP ABI ingress
        if (_udpReceiver == null || _udpPort != cfg.LocalUdpEventPort)
        {
            if (_udpReceiver != null)
            {
                toDispose.Add(_udpReceiver);
                _udpReceiver = null;
            }
            _udpPort = -1;
            try
            {
                _udpReceiver = new UdpEventReceiver(_engine, cfg.LocalUdpEventPort);
                _udpReceiver.ActiveGameAnnounced += QueueActiveGameIdChange;
                _udpReceiver.Start();
                _udpPort = cfg.LocalUdpEventPort;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                _ingressWarnings.Add($"UDP ingress port {cfg.LocalUdpEventPort} is already in use.");
                if (_udpReceiver != null)
                {
                    toDispose.Add(_udpReceiver);
                    _udpReceiver = null;
                }
            }
            catch (Exception ex)
            {
                _lastError = $"UDP Ingress ({cfg.LocalUdpEventPort}): {ex.Message}";
                if (_udpReceiver != null)
                {
                    toDispose.Add(_udpReceiver);
                    _udpReceiver = null;
                }
            }
        }

        // 1b. 128 KB Shared Memory ABI ingress (PC Desktop)
        if (!_capabilities.SupportsSharedMemoryIpc || !cfg.EnableSharedMemoryIpc)
        {
            if (_shmReceiver != null)
            {
                toDispose.Add(_shmReceiver);
                _shmReceiver = null;
            }
        }
        else if (_shmReceiver == null)
        {
            try
            {
                _shmReceiver = new ShmEventReceiver(_engine);
                _shmReceiver.ActiveGameAnnounced += QueueActiveGameIdChange;
                _shmReceiver.Start();
            }
            catch (Exception ex)
            {
                _ingressWarnings.Add($"Shared Memory IPC unavailable: {ex.Message}");
                if (_shmReceiver != null)
                {
                    toDispose.Add(_shmReceiver);
                    _shmReceiver = null;
                }
            }
        }
    }

    private void ApplyLanRelayLocked(PlayerConfig cfg, List<IDisposable> toDispose)
    {
        if (_engine == null) return;

        LanRelayMode mode = Enum.IsDefined(cfg.LanRelayMode) ? cfg.LanRelayMode : LanRelayMode.Disabled;
        int listenPort = cfg.LanRelayListenPort is > 0 and <= 65535 ? cfg.LanRelayListenPort : LanRelayProtocol.DefaultRelayPort;
        int targetPort = cfg.LanRelayTargetPort is > 0 and <= 65535 ? cfg.LanRelayTargetPort : LanRelayProtocol.DefaultRelayPort;
        string targetIp = cfg.LanRelayTargetIp?.Trim() ?? string.Empty;
        string pin = LanNetworkHelper.NormalizePin(cfg.LanRelayPin);
        bool mirrorLocal = cfg.LanRelayMirrorLocalHardware;

        string sig = $"{(int)mode}|{listenPort}|{targetIp}|{targetPort}|{pin}|{mirrorLocal}";
        if (string.Equals(_relayConfigSignature, sig, StringComparison.Ordinal))
        {
            if (_relaySender != null)
            {
                _engine.SuppressLocalHardwareOutput = !mirrorLocal;
            }
            return;
        }

        // Detach existing sender hooks and retire previous relay instances before starting the new mode
        _engine.RawPacketEnqueued -= OnEngineRawPacketForRelay;
        _engine.EffectStoppedByHash -= OnEngineEffectStoppedForRelay;

        if (_relayReceiver != null)
        {
            _relayReceiver.StatusChanged -= RaiseRelayStatusChanged;
            toDispose.Add(_relayReceiver);
            _relayReceiver = null;
        }

        if (_relaySender != null)
        {
            _relaySender.StatusChanged -= RaiseRelayStatusChanged;
            toDispose.Add(_relaySender);
            _relaySender = null;
        }

        _engine.SuppressLocalHardwareOutput = false;
        _relayConfigSignature = sig;

        if (mode == LanRelayMode.Disabled)
            return;

        if (string.IsNullOrEmpty(pin))
        {
            _ingressWarnings.Add("LAN Relay requires a pairing PIN.");
            return;
        }

        if (mode == LanRelayMode.Receiver)
        {
            try
            {
                bool isQuest = !_capabilities.IsDesktop;
                string deviceName = isQuest ? "Meta Quest" : Environment.MachineName;
                var receiver = new LanRelayReceiver(
                    engine: _engine,
                    pin: pin,
                    deviceDisplayName: deviceName,
                    isQuestDevice: isQuest,
                    connectedDevicesSummaryProvider: () => _latestConnectedDevicesSummary,
                    onActiveGameAnnounced: QueueActiveGameIdChange,
                    onRemoteKillSwitch: HandleRemoteKillSwitch,
                    onRemoteResetKillSwitch: HandleRemoteResetKillSwitch,
                    listenPort: listenPort);
                receiver.StatusChanged += RaiseRelayStatusChanged;
                receiver.Start();
                _relayReceiver = receiver;
            }
            catch (Exception ex)
            {
                _lastError = $"LAN Relay Receiver ({listenPort}): {ex.Message}";
                _relayConfigSignature = string.Empty;
            }
        }
        else if (mode == LanRelayMode.Sender)
        {
            if (string.IsNullOrWhiteSpace(targetIp))
            {
                _ingressWarnings.Add("LAN Relay Sender requires a target IP address.");
                return;
            }

            try
            {
                string senderName = _capabilities.IsDesktop ? Environment.MachineName : "Meta Quest";
                var sender = new LanRelaySender(targetIp, targetPort, pin, senderName);
                sender.StatusChanged += RaiseRelayStatusChanged;
                sender.Start();
                _relaySender = sender;
                _engine.RawPacketEnqueued += OnEngineRawPacketForRelay;
                _engine.EffectStoppedByHash += OnEngineEffectStoppedForRelay;
                _engine.SuppressLocalHardwareOutput = !mirrorLocal;
            }
            catch (Exception ex)
            {
                _lastError = $"LAN Relay Sender ({targetIp}:{targetPort}): {ex.Message}";
                _relayConfigSignature = string.Empty;
            }
        }
    }

    private void OnEngineRawPacketForRelay(
        in LH_EventPacket packet,
        EmsFrameParameters? emsOverride,
        double startDelayMs,
        string? sourceKey,
        VoiceEnvelopeOverride? envelopeOverride)
    {
        _relaySender?.SendHapticEvent(in packet, emsOverride, startDelayMs, sourceKey, envelopeOverride);
    }

    private void OnEngineEffectStoppedForRelay(uint effectHash)
    {
        _relaySender?.SendStopByHash(effectHash);
    }

    private void HandleRemoteKillSwitch()
    {
        _engine?.Safety.TriggerEmergencyKillSwitch();
        try { RemoteKillSwitchStateChanged?.Invoke(true); } catch { }
    }

    private void HandleRemoteResetKillSwitch()
    {
        _engine?.Safety.ResetKillSwitch();
        try { RemoteKillSwitchStateChanged?.Invoke(false); } catch { }
    }

    private void RaiseRelayStatusChanged()
    {
        try { RelayStatusChanged?.Invoke(); } catch { }
    }

    private static string FormatConnectedDevicesSummary(in RuntimeHardwareStatusSnapshot hardware, bool owoConnected)
    {
        var parts = new List<string>(4);
        if (hardware.TrueGearConnected)
        {
            bool leftArm = hardware.TrueGearLeftArmEmsConnected;
            bool rightArm = hardware.TrueGearRightArmEmsConnected;
            string suffix = (leftArm, rightArm) switch
            {
                (true, true) => " + Arms EMS",
                (true, false) => " + L Arm EMS",
                (false, true) => " + R Arm EMS",
                _ => string.Empty
            };
            parts.Add($"TrueGear{suffix}");
        }

        if (hardware.BleConnected)
        {
            parts.Add(hardware.BhapticsModel == BhapticsDeviceModel.TactSuitX16 ? "TactSuit X16" : "TactSuit X40");
        }

        if (hardware.TactosyLeftConnected || hardware.TactosyRightConnected)
        {
            parts.Add((hardware.TactosyLeftConnected, hardware.TactosyRightConnected) switch
            {
                (true, true) => "Tactosy L/R",
                (true, false) => "Tactosy L",
                _ => "Tactosy R"
            });
        }

        if (owoConnected)
            parts.Add("OWO Skin");

        return parts.Count > 0 ? string.Join(", ", parts) : "No devices connected";
    }

    private void OnPacketEnqueuedInternal(string? sourceKey)
    {
        ExternalPacketEnqueued?.Invoke(sourceKey);
    }

    private void OnPacketLoggedInternal(PacketHistoryEntry entry)
    {
        try
        {
            if (!_debugLogPacketsToDisk)
                return;

            string jsonLine = JsonSerializer.Serialize(entry);
            _packetLogChannel.Writer.TryWrite(jsonLine);
        }
        catch
        {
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

                string filePath = PacketHistoryFilePath;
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
                        File.Move(filePath, filePath + ".old", overwrite: true);
                    }
                }

                await File.AppendAllTextAsync(filePath, batch.ToString(), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _packetLogChannel.Writer.TryComplete();
            _packetLogCts?.Cancel();
            _packetLogCts?.Dispose();
        }
        catch
        {
        }

        var toDispose = new List<IDisposable>(6);
        lock (_runtimeLock)
        {
            if (_engine != null)
            {
                _engine.RawPacketEnqueued -= OnEngineRawPacketForRelay;
                _engine.EffectStoppedByHash -= OnEngineEffectStoppedForRelay;
            }
            if (_relayReceiver != null)
            {
                _relayReceiver.StatusChanged -= RaiseRelayStatusChanged;
                toDispose.Add(_relayReceiver);
                _relayReceiver = null;
            }
            if (_relaySender != null)
            {
                _relaySender.StatusChanged -= RaiseRelayStatusChanged;
                toDispose.Add(_relaySender);
                _relaySender = null;
            }
            if (_shmReceiver != null) { toDispose.Add(_shmReceiver); _shmReceiver = null; }
            if (_udpReceiver != null) { toDispose.Add(_udpReceiver); _udpReceiver = null; }
            if (_owoBridge != null) { toDispose.Add(_owoBridge); _owoBridge = null; }
            if (_engine != null) { toDispose.Add(_engine); _engine = null; }
        }

        DisposeDetached(toDispose);
    }
}
