// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

public sealed record TrueGearBridgeOptions
{
    public double FlowControlMs { get; init; } = TrueGearBlePacketEncoder.MinFlowControlIntervalMs;
    public double RefreshIntervalMs { get; init; } = TrueGearBlePacketEncoder.VibroRefreshIntervalMs;
    public double MinErmHoldMs { get; init; } = BleWriterSchedule.DefaultTrueGearMinErmHoldMs;
    public double ActiveBrakingMinErmHoldMs { get; init; } = BleWriterSchedule.DefaultTrueGearActiveBrakingMinErmHoldMs;
    public double KickstartColdIdleMs { get; init; } = ErmKickstartHelper.DefaultColdIdleMs;
    public float KickstartMaxBoost { get; init; } = ErmKickstartHelper.DefaultMaxBoostFraction;
    public float ActivationFloorRatio { get; init; } = TrueGearBlePacketEncoder.DefaultActivationFloorRatio;
    public int VibroIntensityDeadband { get; init; } = TrueGearBlePacketEncoder.DefaultVibroIntensityDeadband;
    public double EmsColdWakeThresholdMs { get; init; } = 1500.0;
    public double MinEmsRetriggerMs { get; init; } = 95.0;
    public int EmergencyGapMs { get; init; } = 20;
    public int DisposeEmergencyWaitMs { get; init; } = 220;
    public double WriteTimeoutMs { get; init; } = 120.0;
    public int PairedScanFallbackDelayMs { get; init; } = 2_500;
    public int[] ReconnectDelaysMs { get; init; } = [3_000, 6_000, 12_000];
}

/// <summary>
/// Cross-platform BLE GATT bridge for TrueGear (ME02 + Arm EMS L/R) over
/// <see cref="IBleGattTransport"/> and <see cref="IBleScanner"/>.
/// Implements dual-buffered peak/latest 0x01 hardware ramps, ERM static-friction deadzone
/// and cold-start kickstart, ActiveBraking hold shortening, linear EMS scaling with attack
/// peak updates, fair ERM/EMS alternation, 0x81 telemetry, and EMS-first EmergencyStop serialization.
/// </summary>
public sealed class TrueGearBleBridge : IHardwareBridge
{
    public const int DefaultScanTimeoutMs = 15_000;

    private enum TxStage
    {
        Idle = 0,
        Wake = 1,
        Ems = 2
    }

    private enum PreparedFrameKind
    {
        None = 0,
        Wake = 1,
        Ems = 2,
        ZeroShake = 3,
        Vibro = 4
    }

    private readonly IBleGattTransport _transport;
    private readonly IBleScanner _scanner;
    private readonly bool _ownsScanner;
    private readonly bool _ownsTransport;
    private readonly TrueGearBridgeOptions _options;
    private readonly IReadOnlyList<ActuatorDefinition> _topology = DeviceTopologies.CreateTrueGearVest();

    private readonly object _lifecycleLock = new();
    private readonly object _txLock = new();
    private readonly object _diagLock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly ManualResetEventSlim _emergencyCompletedEvent = new(true);

    private readonly float[] _peakMotorGains = new float[40];
    private readonly float[] _latestMotorGains = new float[40];
    private readonly float[] _inflightPeakGains = new float[40];
    private readonly float[] _inflightLatestGains = new float[40];
    private readonly long[] _motorStoppedSinceTicks = new long[40];
    private readonly Queue<byte[]> _pendingTestFrames = new();

    private CancellationTokenSource? _writerCts;
    private Task? _writerTask;
    private CancellationTokenSource? _reconnectCts;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _pairedFallbackCts;
    private long _scanGeneration;
    private bool _autoConnectOnScan;
    private bool _autoConnectAllowAnyAddress;
    private readonly HashSet<string> _scanFailedAddresses = new(StringComparer.OrdinalIgnoreCase);

    private bool _hasNewMotorData;
    private bool _hasActiveLastSentMotors;
    private ulong _lastSentMotorMask;
    private byte _lastSentStartIntensity;
    private byte _lastSentEndIntensity;
    private ushort _lastSentVibroDurationMs;
    private long _lastMotorSubmitTicks;
    private bool _pendingZeroAfterHold;
    private bool _pendingForceZeroShake;
    private long _vibroBurstStartTicks;
    private long _lastSendTicks;
    private long _lastVibroSendTicks;

    private bool _windowHasHints;
    private bool _windowActiveBraking;
    private float _windowPeakSharpness = 0.5f;
    private float _windowDominantFreqHz;
    private float _windowDominantPeakGain;
    private bool _burstActiveBraking;

    private TxStage _txStage = TxStage.Idle;
    private byte[]? _pendingEmsFrame;
    private ushort _pendingEmsCurrent;
    private float _pendingEmsPeakArm;
    private bool _pendingEmsLeftArm;
    private bool _pendingEmsRightArm;
    private double _pendingEmsDtMs;
    private bool _lastTxWasVibro;
    private float _prevLeftArmGain;
    private float _prevRightArmGain;
    private bool _leftArmGateOpen;
    private bool _rightArmGateOpen;
    private long _lastArmLeftTicks;
    private long _lastArmRightTicks;

    private volatile bool _isConnected;
    private volatile bool _isConnecting;
    private volatile bool _pendingEmergencyStop;
    private volatile bool _manualShutdown;
    private volatile bool _lastEmergencyStopDelivered;
    private int _vestIntensityPct = 80;
    private int _emsIntensityPct = 30;
    private long _lastScanRequestTicks;
    private long _totalWrites;
    private long _failedWrites;
    private long _timeoutWrites;
    private int _consecutiveWriteFailures;
    private long _lastWriteErrorReportTickMs;
    private double _avgWriteDurationMs;
    private BleWriteFailureReason _lastFailureReason;
    private string? _lastFailureDetail;
    private bool _disposed;

    public string BridgeId => "lh.bridge.truegear.ble";
    public string DeviceName => "TrueGear ME02 (BLE)";
    public SupportedModalities Modalities => SupportedModalities.Vibration | SupportedModalities.EMS;

    public string? TargetDeviceAddress { get; set; }
    public bool IsConnected => _isConnected && _transport.IsConnected;
    public bool IsScanning => _scanner.IsScanning;
    public byte BatteryLevelPct { get; private set; }
    public bool HasBatteryReading { get; private set; }
    public byte LastSentVibroIntensity { get; private set; }
    public bool LeftArmEmsConnected { get; private set; }
    public byte LeftArmBatteryPct { get; private set; }
    public bool RightArmEmsConnected { get; private set; }
    public byte RightArmBatteryPct { get; private set; }
    public byte EmsBasePower { get; set; } = 2;
    public bool SendWakeBeforeEms { get; set; }
    public string? LastError { get; private set; }
    public bool LastEmergencyStopDelivered => _lastEmergencyStopDelivered;

    public BleTransportDiagnostics GetDiagnostics()
    {
        lock (_diagLock)
        {
            return new BleTransportDiagnostics(
                _totalWrites,
                _failedWrites,
                _timeoutWrites,
                _avgWriteDurationMs,
                _lastFailureReason,
                _lastFailureDetail,
                _lastEmergencyStopDelivered);
        }
    }

    public byte VestIntensityPct
    {
        get => (byte)Math.Clamp(Volatile.Read(ref _vestIntensityPct), 0, 100);
        set
        {
            byte clamped = (byte)Math.Clamp((int)value, 0, 100);
            int prev = Interlocked.Exchange(ref _vestIntensityPct, clamped);
            if (clamped == 0 && prev > 0)
            {
                lock (_txLock)
                {
                    if (_hasActiveLastSentMotors)
                    {
                        Array.Clear(_peakMotorGains);
                        Array.Clear(_latestMotorGains);
                        ResetWindowHintsLocked();
                        _hasNewMotorData = true;
                        _pendingForceZeroShake = true;
                        _pendingZeroAfterHold = false;
                    }
                }
                SignalWriter();
            }
        }
    }

    public byte EmsIntensityPct
    {
        get => (byte)Math.Clamp(Volatile.Read(ref _emsIntensityPct), 0, 100);
        set => Interlocked.Exchange(ref _emsIntensityPct, Math.Clamp((int)value, 0, 100));
    }

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<TrueGearTelemetry>? TelemetryReceived;
    public event Action<bool>? ScanningStateChanged;
    public event Action<string>? BridgeError;

    public TrueGearBleBridge(
        IBleGattTransport transport,
        IBleScanner scanner,
        string? targetDeviceAddress = null,
        bool ownsScanner = false,
        bool ownsTransport = true,
        TrueGearBridgeOptions? options = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _ownsScanner = ownsScanner;
        _ownsTransport = ownsTransport;
        _options = options ?? new TrueGearBridgeOptions();
        TargetDeviceAddress = string.IsNullOrWhiteSpace(targetDeviceAddress) ? null : targetDeviceAddress.Trim();

        _transport.ConnectionStateChanged += OnTransportConnectionStateChanged;
        _transport.CharacteristicNotificationReceived += OnCharacteristicNotification;
        _transport.TransportError += OnTransportError;

        _scanner.DeviceDiscovered += OnScannerDeviceDiscovered;
        _scanner.ScanningStateChanged += OnScannerStateChanged;
        _scanner.ScannerError += OnScannerError;
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Erm;
    public float MaxTextureModulationHz => 0f;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    public BridgeZoneCoverage? GetLiveZoneCoverage()
    {
        var vibro = VestIntensityPct > 0 ? HapticZoneMask.Torso : HapticZoneMask.None;
        var ems = HapticZoneMask.None;
        if (EmsIntensityPct > 0)
        {
            if (HasBatteryReading)
            {
                if (LeftArmEmsConnected) ems |= HapticZoneMask.ArmLeft;
                if (RightArmEmsConnected) ems |= HapticZoneMask.ArmRight;
            }
            else
            {
                // Optimistically report arm EMS before the first 0x81 telemetry packet arrives.
                ems = HapticZoneMask.ArmLeft | HapticZoneMask.ArmRight;
            }
        }

        return new BridgeZoneCoverage(vibro, ems, IsDedicatedAccessory: false);
    }

    public bool Initialize()
    {
        if (_disposed)
            return false;

        _manualShutdown = false;
        EnsureWriterLoopStarted();

        if (!IsConnected && !_isConnecting)
        {
            if (!TryConnectFromSystemBluetooth() && !string.IsNullOrWhiteSpace(TargetDeviceAddress))
            {
                _ = ConnectAsync(TargetDeviceAddress);
            }
        }

        return true;
    }

    public bool TryConnectFromSystemBluetooth()
    {
        if (_disposed || IsConnected || _isConnecting)
            return IsConnected;

        IReadOnlyList<DiscoveredBleDevice> connected = _scanner.GetConnectedSystemDevices(BleDeviceNameFilters.IsTrueGearName);
        DiscoveredBleDevice? match = PickSystemCandidate(connected);

        if (match == null)
        {
            IReadOnlyList<DiscoveredBleDevice> known = _scanner.GetKnownSystemDevices(BleDeviceNameFilters.IsTrueGearName);
            match = PickSystemCandidate(known);
        }

        if (match == null)
            return false;

        _ = ConnectAsync(match.Address);
        return true;
    }

    private DiscoveredBleDevice? PickSystemCandidate(IReadOnlyList<DiscoveredBleDevice> candidates)
    {
        if (candidates.Count == 0)
            return null;

        return !string.IsNullOrWhiteSpace(TargetDeviceAddress)
            ? candidates.FirstOrDefault(d => string.Equals(d.Address.Trim(), TargetDeviceAddress, StringComparison.OrdinalIgnoreCase))
            : candidates[0];
    }

    public async Task<bool> StartScanAsync(
        bool autoConnect = true,
        bool forceRestart = false,
        int timeoutMs = DefaultScanTimeoutMs,
        CancellationToken ct = default)
    {
        if (_disposed)
            return false;

        long now = Stopwatch.GetTimestamp();
        double minCooldownMs = forceRestart ? 1200.0 : 4500.0;
        double sinceScanMs = _lastScanRequestTicks == 0
            ? minCooldownMs + 1.0
            : (now - _lastScanRequestTicks) * 1000.0 / Stopwatch.Frequency;
        if (sinceScanMs < minCooldownMs && _scanner.IsScanning)
        {
            if (autoConnect)
            {
                lock (_lifecycleLock)
                {
                    if (!_disposed && !_manualShutdown)
                    {
                        _autoConnectOnScan = true;
                        _autoConnectAllowAnyAddress |= forceRestart || string.IsNullOrWhiteSpace(TargetDeviceAddress);
                    }
                }
            }
            return true;
        }

        _lastScanRequestTicks = now;

        bool allowAnyAddress = forceRestart || string.IsNullOrWhiteSpace(TargetDeviceAddress);
        long scanGeneration;
        lock (_lifecycleLock)
        {
            scanGeneration = ++_scanGeneration;
            CancelPairedFallbackLocked();
            _scanFailedAddresses.Clear();
        }

        if (autoConnect && !IsConnected && !_isConnecting)
        {
            IReadOnlyList<DiscoveredBleDevice> connected = _scanner.GetConnectedSystemDevices(BleDeviceNameFilters.IsTrueGearName);
            DiscoveredBleDevice? match = connected.Count == 0
                ? null
                : (!forceRestart && !string.IsNullOrWhiteSpace(TargetDeviceAddress)
                    ? connected.FirstOrDefault(d => string.Equals(d.Address.Trim(), TargetDeviceAddress, StringComparison.OrdinalIgnoreCase))
                    : connected[0]);

            if (match != null)
            {
                bool connectedOk = await ConnectInternalAsync(
                    match.Address,
                    isReconnectAttempt: false,
                    ct,
                    commitTargetOnlyOnSuccess: true).ConfigureAwait(false);
                if (connectedOk)
                    return true;

                lock (_lifecycleLock)
                {
                    _scanFailedAddresses.Add(match.Address.Trim());
                }
            }
        }

        int clampedTimeout = Math.Clamp(timeoutMs, 2_000, 25_000);
        long scanDeadlineTicks = Stopwatch.GetTimestamp() + (long)(clampedTimeout * (double)Stopwatch.Frequency / 1000.0);
        lock (_lifecycleLock)
        {
            if (_disposed || _scanGeneration != scanGeneration)
                return false;

            _manualShutdown = false;
            _autoConnectOnScan = autoConnect;
            _autoConnectAllowAnyAddress = allowAnyAddress;
        }

        try
        {
            await _scanner.StartScanAsync(BleDeviceNameFilters.IsTrueGearName, clampedTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_lifecycleLock)
            {
                if (_scanGeneration == scanGeneration)
                {
                    _autoConnectOnScan = false;
                    CancelPairedFallbackLocked();
                }
            }
            ReportError($"TrueGear BLE scan failed: {ex.Message}");
            return false;
        }

        if (autoConnect && _options.PairedScanFallbackDelayMs > 0 && !IsConnected && !_isConnecting)
        {
            SchedulePairedFallbackIfAvailable(forceRestart, scanGeneration, scanDeadlineTicks);
        }

        return true;
    }

    private void SchedulePairedFallbackIfAvailable(bool forceRestart, long scanGeneration, long scanDeadlineTicks)
    {
        DiscoveredBleDevice? candidate;
        CancellationTokenSource cts;
        CancellationToken token;
        lock (_lifecycleLock)
        {
            if (_disposed || _manualShutdown || !_autoConnectOnScan || IsConnected || _isConnecting || _scanGeneration != scanGeneration)
                return;

            IReadOnlyList<DiscoveredBleDevice> known = _scanner.GetKnownSystemDevices(BleDeviceNameFilters.IsTrueGearName);
            candidate = known.FirstOrDefault(d =>
            {
                string addr = d.Address.Trim();
                if (string.IsNullOrWhiteSpace(addr) || _scanFailedAddresses.Contains(addr))
                    return false;

                return forceRestart ||
                       _autoConnectAllowAnyAddress ||
                       string.IsNullOrWhiteSpace(TargetDeviceAddress) ||
                       string.Equals(addr, TargetDeviceAddress, StringComparison.OrdinalIgnoreCase);
            });
            if (candidate == null)
                return;

            CancelPairedFallbackLocked();
            cts = new CancellationTokenSource();
            _pairedFallbackCts = cts;
            token = cts.Token;
        }

        string candidateAddress = candidate.Address.Trim();
        int delayMs = _options.PairedScanFallbackDelayMs;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);

                bool claimed = false;
                lock (_lifecycleLock)
                {
                    if (!_disposed && !_manualShutdown && !IsConnected && !_isConnecting &&
                        _autoConnectOnScan && _scanGeneration == scanGeneration && !token.IsCancellationRequested)
                    {
                        _autoConnectOnScan = false;
                        claimed = true;
                    }
                }

                if (!claimed)
                    return;

                // Pass CancellationToken.None so ConnectInternalAsync cancelling _pairedFallbackCts does not cancel itself.
                bool ok = await ConnectInternalAsync(
                    candidateAddress,
                    isReconnectAttempt: false,
                    CancellationToken.None,
                    commitTargetOnlyOnSuccess: true).ConfigureAwait(false);
                if (!ok)
                {
                    int remainingMs = (int)Math.Ceiling((scanDeadlineTicks - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency);
                    bool shouldResumeScan;
                    lock (_lifecycleLock)
                    {
                        if (_disposed || _manualShutdown || IsConnected || _isConnecting || _scanGeneration != scanGeneration)
                            return;

                        _scanFailedAddresses.Add(candidateAddress);
                        shouldResumeScan = remainingMs >= 2_000;
                        if (shouldResumeScan)
                        {
                            _autoConnectOnScan = true;
                        }
                    }

                    if (shouldResumeScan)
                    {
                        try
                        {
                            await _scanner.StartScanAsync(
                                BleDeviceNameFilters.IsTrueGearName,
                                Math.Clamp(remainingMs, 2_000, 25_000),
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            lock (_lifecycleLock)
                            {
                                if (_scanGeneration == scanGeneration)
                                    _autoConnectOnScan = false;
                            }
                            ReportError($"TrueGear BLE scan failed: {ex.Message}");
                            return;
                        }

                        if (!_disposed && !_manualShutdown && !IsConnected && !_isConnecting)
                        {
                            SchedulePairedFallbackIfAvailable(forceRestart, scanGeneration, scanDeadlineTicks);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_pairedFallbackCts, cts))
                        _pairedFallbackCts = null;
                }
                try { cts.Dispose(); } catch { }
            }
        });
    }

    private void CancelPairedFallbackLocked()
    {
        CancellationTokenSource? cts = _pairedFallbackCts;
        _pairedFallbackCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    public Task StopScanAsync() => _scanner.StopScanAsync();

    public Task<bool> ConnectAsync(string address, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(address))
            return Task.FromResult(false);

        CancelReconnectLoop();
        return ConnectInternalAsync(address, isReconnectAttempt: false, ct);
    }

    private async Task<bool> ConnectInternalAsync(
        string address,
        bool isReconnectAttempt,
        CancellationToken ct,
        bool commitTargetOnlyOnSuccess = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(address))
            return false;

        string normalized = address.Trim();
        if (!commitTargetOnlyOnSuccess)
        {
            TargetDeviceAddress = normalized;
        }
        if (!isReconnectAttempt)
        {
            _manualShutdown = false;
        }
        else if (_manualShutdown)
        {
            return false;
        }

        EnsureWriterLoopStarted();

        CancellationTokenSource linkedCts;
        lock (_lifecycleLock)
        {
            if (_disposed || (isReconnectAttempt && _manualShutdown))
                return false;

            if (!isReconnectAttempt)
            {
                _autoConnectOnScan = false;
                CancelPairedFallbackLocked();
            }

            try { _connectCts?.Cancel(); } catch { }
            _connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts = _connectCts;
            _isConnecting = true;
        }

        try
        {
            await _scanner.StopScanAsync().ConfigureAwait(false);
            bool ok = await _transport.ConnectAsync(normalized, linkedCts.Token).ConfigureAwait(false);
            if (!ok || linkedCts.Token.IsCancellationRequested || _disposed || (isReconnectAttempt && _manualShutdown))
                return false;

            if (!_transport.HasCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid))
            {
                ReportError($"Connected to {normalized}, but TrueGear RX characteristic was not found.");
                await _transport.DisconnectAsync().ConfigureAwait(false);
                return false;
            }

            // Wait for TX notify (0x81 telemetry) CCCD enablement before announcing connected.
            if (_transport.HasCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid))
            {
                bool notifyOk = await _transport
                    .EnableNotificationsAsync(
                        TrueGearBlePacketEncoder.ServiceUuid,
                        TrueGearBlePacketEncoder.TxCharacteristicUuid,
                        linkedCts.Token)
                    .ConfigureAwait(false);

                if (!notifyOk && _transport.IsConnected && !linkedCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(150, linkedCts.Token).ConfigureAwait(false);
                    notifyOk = await _transport
                        .EnableNotificationsAsync(
                            TrueGearBlePacketEncoder.ServiceUuid,
                            TrueGearBlePacketEncoder.TxCharacteristicUuid,
                            linkedCts.Token)
                        .ConfigureAwait(false);
                }

                if (!notifyOk && _transport.IsConnected)
                {
                    ReportError($"Connected to {normalized}, but TrueGear telemetry notifications could not be enabled.");
                }
            }

            bool announceConnected = false;
            lock (_lifecycleLock)
            {
                if (!ReferenceEquals(_connectCts, linkedCts) ||
                    !_transport.IsConnected ||
                    linkedCts.Token.IsCancellationRequested ||
                    _disposed ||
                    (isReconnectAttempt && _manualShutdown))
                {
                    return false;
                }

                TargetDeviceAddress = normalized;
                _isConnecting = false;
                _isConnected = true;
                announceConnected = true;
            }

            if (announceConnected)
            {
                ConnectionStateChanged?.Invoke(true);
                SignalWriter();
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            ReportError($"TrueGear BLE connection to {normalized} failed: {ex.Message}");
            return false;
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_connectCts, linkedCts))
                {
                    _isConnecting = false;
                    _connectCts = null;
                }
            }
            linkedCts.Dispose();
        }
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
        => SubmitFrame(actuatorGains, ems, VibroFrameHints.Default);

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems, in VibroFrameHints hints)
    {
        if (_disposed || !IsConnected || _pendingEmergencyStop)
            return;

        bool shouldWake = false;
        lock (_txLock)
        {
            if (!_hasNewMotorData)
            {
                Array.Clear(_peakMotorGains);
                Array.Clear(_latestMotorGains);
                ResetWindowHintsLocked();
            }

            int torsoCount = Math.Min(40, actuatorGains.Length);
            bool incomingNonZero = false;
            float frameMaxGain = 0f;
            for (int i = 0; i < torsoCount; i++)
            {
                float gain = float.IsFinite(actuatorGains[i]) ? Math.Clamp(actuatorGains[i], 0f, 1f) : 0f;
                if (gain > 0.01f) incomingNonZero = true;
                if (gain > frameMaxGain) frameMaxGain = gain;
                if (gain > _peakMotorGains[i])
                    _peakMotorGains[i] = gain;
                _latestMotorGains[i] = gain;
            }
            if (torsoCount < 40)
            {
                Array.Clear(_latestMotorGains, torsoCount, 40 - torsoCount);
            }

            if (frameMaxGain > 0.004f)
            {
                LatchWindowHintsLocked(in hints, frameMaxGain);
            }

            if (frameMaxGain > TrueGearBlePacketEncoder.MinActiveGainThreshold)
            {
                _lastMotorSubmitTicks = Stopwatch.GetTimestamp();
            }

            if (incomingNonZero || (_hasActiveLastSentMotors && !_pendingZeroAfterHold))
            {
                _hasNewMotorData = true;
                shouldWake = true;
            }

            float leftGain = actuatorGains.Length > 40 && float.IsFinite(actuatorGains[40])
                ? Math.Clamp(actuatorGains[40], 0f, 1f)
                : 0f;
            float rightGain = actuatorGains.Length > 41 && float.IsFinite(actuatorGains[41])
                ? Math.Clamp(actuatorGains[41], 0f, 1f)
                : 0f;

            if (leftGain <= 0.03f) _leftArmGateOpen = false;
            if (rightGain <= 0.03f) _rightArmGateOpen = false;

            byte emsSlider = EmsIntensityPct;
            if (ems is { Enabled: true } validEms && emsSlider > 0)
            {
                long now = Stopwatch.GetTimestamp();
                double dtLeftMs = _lastArmLeftTicks == 0
                    ? 1000.0
                    : (now - _lastArmLeftTicks) * 1000.0 / Stopwatch.Frequency;
                double dtRightMs = _lastArmRightTicks == 0
                    ? 1000.0
                    : (now - _lastArmRightTicks) * 1000.0 / Stopwatch.Frequency;

                bool leftEdge = leftGain > 0.05f && (!_leftArmGateOpen || leftGain > _prevLeftArmGain + 0.18f);
                bool rightEdge = rightGain > 0.05f && (!_rightArmGateOpen || rightGain > _prevRightArmGain + 0.18f);

                bool triggerLeft = leftEdge && dtLeftMs >= _options.MinEmsRetriggerMs;
                bool triggerRight = rightEdge && dtRightMs >= _options.MinEmsRetriggerMs;

                float maxMa = float.IsFinite(validEms.MaxCurrentMa) ? validEms.MaxCurrentMa : 0f;
                // Linear EMS strength from SafetyGuard-validated current (avoids quadratic gain*energy scaling)
                float safetyScale = Math.Clamp(maxMa / 80.0f, 0f, 1f);
                byte strength = (byte)Math.Clamp((int)MathF.Round(safetyScale * 100f), 0, 100);
                ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength, emsSlider, EmsBasePower);
                float activePeakArm = MathF.Max(leftGain > 0.05f ? leftGain : 0f, rightGain > 0.05f ? rightGain : 0f);

                bool hasPendingEms = _pendingEmsFrame != null;
                bool updatePendingAttackPeak = hasPendingEms && current > 0 && activePeakArm > 0.05f &&
                    (current > _pendingEmsCurrent ||
                     activePeakArm > _pendingEmsPeakArm + 0.02f ||
                     (leftGain > 0.05f && !_pendingEmsLeftArm) ||
                     (rightGain > 0.05f && !_pendingEmsRightArm));

                if ((triggerLeft || triggerRight || updatePendingAttackPeak) && current > 0)
                {
                    bool sendLeft = triggerLeft || (hasPendingEms && _pendingEmsLeftArm) || (updatePendingAttackPeak && leftGain > 0.05f);
                    bool sendRight = triggerRight || (hasPendingEms && _pendingEmsRightArm) || (updatePendingAttackPeak && rightGain > 0.05f);

                    double dtMs = (triggerLeft || triggerRight)
                        ? Math.Min(triggerLeft ? dtLeftMs : 1000.0, triggerRight ? dtRightMs : 1000.0)
                        : _pendingEmsDtMs;

                    if (triggerLeft)
                    {
                        _lastArmLeftTicks = now;
                        _leftArmGateOpen = true;
                    }
                    if (triggerRight)
                    {
                        _lastArmRightTicks = now;
                        _rightArmGateOpen = true;
                    }

                    ushort effectiveCurrent = (hasPendingEms && !triggerLeft && !triggerRight)
                        ? Math.Max(current, _pendingEmsCurrent)
                        : current;
                    ushort endMs = dtMs < 150.0 ? (ushort)110 : (ushort)(140 + (strength * 80) / 100);
                    byte startPct = dtMs < 150.0 ? (byte)45 : (byte)35;

                    _pendingEmsFrame = TrueGearBlePacketEncoder.EncodeArmEmsFrame(
                        effectiveCurrent,
                        sendLeft,
                        sendRight,
                        TrueGearBleEmsType.FadeIn,
                        startMs: 0,
                        endMs: endMs,
                        interval: 2,
                        startPercent: startPct);
                    _pendingEmsCurrent = effectiveCurrent;
                    _pendingEmsPeakArm = MathF.Max(_pendingEmsPeakArm, activePeakArm);
                    _pendingEmsLeftArm = sendLeft;
                    _pendingEmsRightArm = sendRight;
                    _pendingEmsDtMs = dtMs;

                    if (!hasPendingEms || _txStage == TxStage.Idle)
                    {
                        bool isColdChannel = SendWakeBeforeEms &&
                            !_hasActiveLastSentMotors &&
                            (_lastVibroSendTicks == 0 ||
                             (now - _lastVibroSendTicks) * 1000.0 / Stopwatch.Frequency >= _options.EmsColdWakeThresholdMs);
                        _txStage = isColdChannel ? TxStage.Wake : TxStage.Ems;
                    }
                    shouldWake = true;
                }
            }
            else
            {
                ClearPendingEmsLocked();
            }

            _prevLeftArmGain = leftGain;
            _prevRightArmGain = rightGain;
        }

        if (shouldWake)
            SignalWriter();
    }

    public void SendTestVibration()
    {
        if (!IsConnected || _disposed)
            return;

        byte vestPct = VestIntensityPct;
        byte[] frame = vestPct == 0
            ? TrueGearBlePacketEncoder.EncodeZeroShakeFrame()
            : TrueGearBlePacketEncoder.EncodeTestVibrationFrame(vestPct);

        lock (_txLock)
        {
            _pendingTestFrames.Enqueue(frame);
        }
        SignalWriter();
    }

    public void SendTestEmsBothArms()
        => SendTestEmsBothArms(new EmsFrameParameters(MaxCurrentMa: 50f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));

    /// <summary>
    /// Enqueues a SafetyGuard-validated manual arm EMS test pulse over the serialized BLE writer.
    /// </summary>
    public void SendTestEmsBothArms(EmsFrameParameters validatedEms)
    {
        if (!IsConnected || _disposed)
            return;

        byte emsPct = EmsIntensityPct;
        byte[] frame;
        if (!validatedEms.Enabled || validatedEms.MaxCurrentMa <= 0.1f || emsPct == 0)
        {
            frame = TrueGearBlePacketEncoder.EncodeZeroEmsFrame();
        }
        else
        {
            float safetyScale = Math.Clamp(validatedEms.MaxCurrentMa / 80.0f, 0f, 1f);
            byte strength = (byte)Math.Clamp((int)MathF.Round(safetyScale * 100f), 0, 100);
            ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength, emsPct, EmsBasePower);
            ushort endMs = (ushort)Math.Clamp(120 + (emsPct * 130) / 100, 120, 250);
            frame = current == 0
                ? TrueGearBlePacketEncoder.EncodeZeroEmsFrame()
                : TrueGearBlePacketEncoder.EncodeArmEmsFrame(
                    current,
                    leftArm: true,
                    rightArm: true,
                    TrueGearBleEmsType.FadeIn,
                    startMs: 0,
                    endMs: endMs,
                    interval: 2,
                    startPercent: 35);
        }

        lock (_txLock)
        {
            _pendingTestFrames.Enqueue(frame);
        }
        SignalWriter();
    }

    public void EmergencyStop()
    {
        lock (_txLock)
        {
            Array.Clear(_peakMotorGains);
            Array.Clear(_latestMotorGains);
            Array.Clear(_inflightPeakGains);
            Array.Clear(_inflightLatestGains);
            Array.Clear(_motorStoppedSinceTicks);
            _pendingTestFrames.Clear();
            _hasNewMotorData = false;
            _hasActiveLastSentMotors = false;
            _lastSentMotorMask = 0;
            _lastSentStartIntensity = 0;
            _lastSentEndIntensity = 0;
            _lastSentVibroDurationMs = 0;
            _lastMotorSubmitTicks = 0;
            _vibroBurstStartTicks = 0;
            _lastVibroSendTicks = 0;
            _burstActiveBraking = false;
            _pendingZeroAfterHold = false;
            _pendingForceZeroShake = false;
            ResetWindowHintsLocked();
            ClearPendingEmsLocked();
            _prevLeftArmGain = 0f;
            _prevRightArmGain = 0f;
            _leftArmGateOpen = false;
            _rightArmGateOpen = false;
            LastSentVibroIntensity = 0;
        }

        if (_transport.IsConnected)
        {
            _lastEmergencyStopDelivered = false;
            try { _emergencyCompletedEvent.Reset(); } catch (ObjectDisposedException) { }
            _pendingEmergencyStop = true;
            SignalWriter();
        }
        else
        {
            _lastEmergencyStopDelivered = false;
            try { _emergencyCompletedEvent.Set(); } catch (ObjectDisposedException) { }
        }
    }

    public void Shutdown()
    {
        _ = ShutdownAndReturnPendingWriter();
    }

    private Task? ShutdownAndReturnPendingWriter()
    {
        _manualShutdown = true;
        lock (_lifecycleLock)
        {
            _scanGeneration++;
            _autoConnectOnScan = false;
            CancelPairedFallbackLocked();
        }
        CancelReconnectLoop();
        CancelConnectAttempt();

        if (_isConnected || _transport.IsConnected)
        {
            EmergencyStop();
            try
            {
                _emergencyCompletedEvent.Wait(Math.Max(0, _options.DisposeEmergencyWaitMs));
            }
            catch
            {
            }
        }

        _isConnected = false;
        _isConnecting = false;
        Task? pendingWriter = StopWriterLoop();

        try
        {
            _transport.DisconnectAsync().Wait(400);
        }
        catch
        {
        }

        BatteryLevelPct = 0;
        HasBatteryReading = false;
        LastSentVibroIntensity = 0;
        LeftArmEmsConnected = false;
        LeftArmBatteryPct = 0;
        RightArmEmsConnected = false;
        RightArmBatteryPct = 0;
        return pendingWriter;
    }

    private void EnsureWriterLoopStarted()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _writerTask != null)
                return;

            _writerCts = new CancellationTokenSource();
            CancellationToken ct = _writerCts.Token;
            _writerTask = Task.Run(() => WriterLoopAsync(ct), ct);
        }
    }

    private Task? StopWriterLoop()
    {
        CancellationTokenSource? cts;
        Task? writerTask;

        lock (_lifecycleLock)
        {
            cts = _writerCts;
            writerTask = _writerTask;
            _writerCts = null;
            _writerTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            SignalWriter();
        }

        bool exited = true;
        if (writerTask != null)
        {
            try
            {
                exited = writerTask.Wait(500);
            }
            catch
            {
                exited = writerTask.IsCompleted;
            }
        }

        if (exited || writerTask == null)
        {
            try { cts?.Dispose(); } catch { }
            return null;
        }

        if (cts != null)
        {
            _ = writerTask.ContinueWith(
                static (_, state) =>
                {
                    try { ((CancellationTokenSource)state!).Dispose(); } catch { }
                },
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return writerTask;
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool readyToTx = _isConnected && _transport.IsConnected;

                // 1. Highest priority: EMS zero MUST precede Shake zero sequentially
                if (_pendingEmergencyStop)
                {
                    if (!readyToTx)
                    {
                        _lastEmergencyStopDelivered = false;
                        _pendingEmergencyStop = false;
                        try { _emergencyCompletedEvent.Set(); } catch (ObjectDisposedException) { }
                    }
                    else
                    {
                        byte[] zeroEms = TrueGearBlePacketEncoder.EncodeZeroEmsFrame();
                        byte[] zeroVibro = TrueGearBlePacketEncoder.EncodeZeroShakeFrame();

                        bool emsSent = await WritePayloadWithTimeoutAsync(zeroEms, CancellationToken.None).ConfigureAwait(false);
                        _lastSendTicks = Stopwatch.GetTimestamp();

                        if (!emsSent && _transport.IsConnected)
                        {
                            try { await Task.Delay(Math.Max(1, _options.EmergencyGapMs), ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (_disposed) { }

                            if (_transport.IsConnected)
                            {
                                emsSent = await WritePayloadWithTimeoutAsync(zeroEms, CancellationToken.None).ConfigureAwait(false);
                                _lastSendTicks = Stopwatch.GetTimestamp();
                            }
                        }

                        bool vibroSent = false;
                        if (_transport.IsConnected)
                        {
                            try { await Task.Delay(Math.Max(1, _options.EmergencyGapMs), ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (_disposed) { }

                            if (_transport.IsConnected)
                            {
                                vibroSent = await WritePayloadWithTimeoutAsync(zeroVibro, CancellationToken.None).ConfigureAwait(false);
                                _lastSendTicks = Stopwatch.GetTimestamp();
                            }
                        }

                        LastSentVibroIntensity = 0;
                        _lastEmergencyStopDelivered = emsSent && vibroSent;
                        _pendingEmergencyStop = false;
                        try { _emergencyCompletedEvent.Set(); } catch (ObjectDisposedException) { }
                        continue;
                    }
                }

                // 2. Serialized queued manual test frames (vibro / EMS)
                byte[]? testFrame = null;
                if (readyToTx)
                {
                    lock (_txLock)
                    {
                        if (_pendingTestFrames.Count > 0)
                            testFrame = _pendingTestFrames.Dequeue();
                    }
                }

                if (testFrame != null)
                {
                    await SendFrameAsync(testFrame, ct).ConfigureAwait(false);
                    continue;
                }

                // 3. Flow-control (35 ms) / packet-duration refresh (1000 ms steady) / ERM hold / fair ERM-EMS alternation
                long now = Stopwatch.GetTimestamp();
                double elapsedMs = _lastSendTicks == 0
                    ? _options.FlowControlMs
                    : (now - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;

                if (readyToTx && elapsedMs >= _options.FlowControlMs)
                {
                    byte[]? frameToSend = null;
                    PreparedFrameKind frameKind = PreparedFrameKind.None;
                    bool inflightActiveBraking = false;
                    float inflightPeakSharpness = 0.5f;
                    bool inflightForceZero = false;
                    ulong inflightMotorMask = 0;
                    byte inflightStartIntensity = 0;
                    byte inflightEndIntensity = 0;
                    ushort inflightVibroDurationMs = 0;
                    byte[]? inflightEmsFrame = null;
                    ushort inflightEmsCurrent = 0;
                    float inflightEmsPeakArm = 0f;
                    bool inflightEmsLeft = false;
                    bool inflightEmsRight = false;
                    double inflightEmsDtMs = 0.0;

                    lock (_txLock)
                    {
                        bool vibroChanged = false;
                        byte[]? candidateVibroFrame = null;
                        double effectiveRefreshMs = BleWriterSchedule.ComputeTrueGearEffectiveRefreshMs(
                            _lastSentVibroDurationMs,
                            _options.RefreshIntervalMs,
                            _options.FlowControlMs);
                        double elapsedSinceVibroMs = _lastVibroSendTicks == 0
                            ? effectiveRefreshMs
                            : (now - _lastVibroSendTicks) * 1000.0 / Stopwatch.Frequency;
                        bool refreshDue = _hasActiveLastSentMotors && elapsedSinceVibroMs >= effectiveRefreshMs;

                        // Guard against stale buffered gains when a caller stops submitting without sending a zero frame.
                        if (!_hasNewMotorData && refreshDue && _lastMotorSubmitTicks != 0)
                        {
                            double sinceSubmitMs = (now - _lastMotorSubmitTicks) * 1000.0 / Stopwatch.Frequency;
                            if (sinceSubmitMs > Math.Max(_options.FlowControlMs * 4.0, 250.0))
                            {
                                Array.Clear(_peakMotorGains);
                                Array.Clear(_latestMotorGains);
                                ResetWindowHintsLocked();
                            }
                        }

                        int peakIdx = -1;
                        float peakMax = 0f;
                        for (int i = 0; i < 40; i++)
                        {
                            float peak = _peakMotorGains[i];
                            if (peak > peakMax)
                            {
                                peakMax = peak;
                                peakIdx = i;
                            }
                        }

                        bool vibroAllZero = peakMax <= TrueGearBlePacketEncoder.MinActiveGainThreshold || VestIntensityPct == 0;
                        double effectiveMinErmHoldMs = GetEffectiveMinErmHoldMsLocked();
                        double burstElapsedMs = _vibroBurstStartTicks == 0
                            ? effectiveMinErmHoldMs
                            : (now - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                        bool ermHoldExpired = burstElapsedMs >= effectiveMinErmHoldMs;
                        bool dueToZeroAfterHold = _pendingZeroAfterHold && _hasActiveLastSentMotors && ermHoldExpired;
                        bool forceZeroNow = _pendingForceZeroShake && _hasActiveLastSentMotors;

                        bool deferZeroForErmHold = !forceZeroNow && vibroAllZero && _hasActiveLastSentMotors && !ermHoldExpired;
                        if (deferZeroForErmHold)
                            _pendingZeroAfterHold = true;

                        if (_hasNewMotorData || refreshDue || dueToZeroAfterHold || forceZeroNow)
                        {
                            if (forceZeroNow || dueToZeroAfterHold)
                            {
                                vibroChanged = true;
                            }
                            else if (vibroAllZero)
                            {
                                vibroChanged = _hasActiveLastSentMotors;
                            }
                            else
                            {
                                inflightActiveBraking = _windowHasHints && _windowActiveBraking;
                                inflightPeakSharpness = _windowHasHints ? _windowPeakSharpness : 0.5f;
                                bool isColdStart = peakIdx >= 0 && IsMotorColdLocked(peakIdx, now);
                                float startGainOverride = -1f;
                                if (isColdStart && peakMax >= ErmKickstartHelper.DefaultMinGainForKickstart)
                                {
                                    float boosted = ErmKickstartHelper.ApplyColdStartBoost(
                                        peakMax,
                                        isColdStart: true,
                                        inflightPeakSharpness,
                                        _options.KickstartMaxBoost);
                                    if (boosted > peakMax + 0.001f)
                                        startGainOverride = boosted;
                                }

                                candidateVibroFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(
                                    _peakMotorGains,
                                    _latestMotorGains,
                                    VestIntensityPct,
                                    activationFloorRatio: _options.ActivationFloorRatio,
                                    activeBraking: inflightActiveBraking,
                                    startGainOverride: startGainOverride);
                                vibroChanged = TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(
                                    _hasActiveLastSentMotors,
                                    _lastSentMotorMask,
                                    _lastSentEndIntensity,
                                    candidateVibroFrame,
                                    _options.VibroIntensityDeadband);
                            }
                        }

                        bool vibroReady = !deferZeroForErmHold &&
                            (forceZeroNow ||
                             ((_hasNewMotorData || refreshDue || dueToZeroAfterHold) &&
                              (vibroChanged || dueToZeroAfterHold || (!vibroAllZero && refreshDue))));
                        bool emsReady = _txStage == TxStage.Ems && _pendingEmsFrame != null;

                        if (_txStage == TxStage.Wake)
                        {
                            frameToSend = TrueGearBlePacketEncoder.EncodeWakeFrame();
                            frameKind = PreparedFrameKind.Wake;
                            _txStage = TxStage.Ems;
                        }
                        else if (emsReady && (!vibroReady || vibroAllZero || _lastTxWasVibro))
                        {
                            frameToSend = _pendingEmsFrame;
                            frameKind = PreparedFrameKind.Ems;
                            inflightEmsFrame = _pendingEmsFrame;
                            inflightEmsCurrent = _pendingEmsCurrent;
                            inflightEmsPeakArm = _pendingEmsPeakArm;
                            inflightEmsLeft = _pendingEmsLeftArm;
                            inflightEmsRight = _pendingEmsRightArm;
                            inflightEmsDtMs = _pendingEmsDtMs;
                            ClearPendingEmsLocked();
                        }
                        else if (_hasNewMotorData || refreshDue || dueToZeroAfterHold || forceZeroNow)
                        {
                            if (vibroReady)
                            {
                                if (vibroAllZero || forceZeroNow || VestIntensityPct == 0)
                                {
                                    frameToSend = TrueGearBlePacketEncoder.EncodeZeroShakeFrame();
                                    frameKind = PreparedFrameKind.ZeroShake;
                                    inflightForceZero = forceZeroNow;
                                    Array.Copy(_peakMotorGains, _inflightPeakGains, 40);
                                    Array.Copy(_latestMotorGains, _inflightLatestGains, 40);
                                    Array.Clear(_peakMotorGains);
                                    Array.Clear(_latestMotorGains);
                                    ResetWindowHintsLocked();
                                    _pendingZeroAfterHold = false;
                                    _pendingForceZeroShake = false;
                                }
                                else
                                {
                                    Array.Copy(_peakMotorGains, _inflightPeakGains, 40);
                                    Array.Copy(_latestMotorGains, _inflightLatestGains, 40);
                                    frameToSend = candidateVibroFrame!;
                                    frameKind = PreparedFrameKind.Vibro;
                                    inflightMotorMask = TrueGearBlePacketEncoder.ExtractMotorMask(frameToSend);
                                    inflightStartIntensity = frameToSend[9];
                                    inflightEndIntensity = frameToSend[10];
                                    inflightVibroDurationMs = TrueGearBlePacketEncoder.ExtractDurationMs(frameToSend);

                                    Array.Clear(_peakMotorGains);
                                    Array.Clear(_latestMotorGains);
                                    ResetWindowHintsLocked();
                                    _pendingZeroAfterHold = false;
                                }
                            }

                            _hasNewMotorData = false;
                        }
                    }

                    if (frameToSend != null)
                    {
                        bool written = await SendFrameAsync(frameToSend, ct).ConfigureAwait(false);
                        long sentAt = Stopwatch.GetTimestamp();

                        lock (_txLock)
                        {
                            if (written)
                            {
                                switch (frameKind)
                                {
                                    case PreparedFrameKind.Wake:
                                        _lastTxWasVibro = false;
                                        break;
                                    case PreparedFrameKind.Ems:
                                        _lastTxWasVibro = false;
                                        break;
                                    case PreparedFrameKind.ZeroShake:
                                        _hasActiveLastSentMotors = false;
                                        _lastSentMotorMask = 0;
                                        _lastSentStartIntensity = 0;
                                        _lastSentEndIntensity = 0;
                                        _lastSentVibroDurationMs = 0;
                                        _lastMotorSubmitTicks = 0;
                                        _vibroBurstStartTicks = 0;
                                        _burstActiveBraking = false;
                                        _lastTxWasVibro = false;
                                        for (int i = 0; i < 40; i++)
                                        {
                                            if (_motorStoppedSinceTicks[i] == -1)
                                                _motorStoppedSinceTicks[i] = sentAt;
                                        }
                                        break;
                                    case PreparedFrameKind.Vibro:
                                        if (!_hasActiveLastSentMotors)
                                        {
                                            _vibroBurstStartTicks = sentAt;
                                            _burstActiveBraking = inflightActiveBraking;
                                        }
                                        else
                                        {
                                            _burstActiveBraking |= inflightActiveBraking;
                                        }
                                        _hasActiveLastSentMotors = true;
                                        _lastSentMotorMask = inflightMotorMask;
                                        _lastSentStartIntensity = inflightStartIntensity;
                                        _lastSentEndIntensity = inflightEndIntensity;
                                        _lastSentVibroDurationMs = inflightVibroDurationMs;
                                        _lastTxWasVibro = true;
                                        _lastVibroSendTicks = sentAt;
                                        for (int i = 0; i < 40; i++)
                                        {
                                            if (_inflightLatestGains[i] > 0.02f)
                                                _motorStoppedSinceTicks[i] = -1;
                                            else if (_inflightPeakGains[i] > 0.02f || _motorStoppedSinceTicks[i] == -1)
                                                _motorStoppedSinceTicks[i] = sentAt;
                                        }
                                        break;
                                }
                            }
                            else
                            {
                                switch (frameKind)
                                {
                                    case PreparedFrameKind.Wake:
                                        if (_txStage == TxStage.Ems && _pendingEmsFrame != null)
                                            _txStage = TxStage.Wake;
                                        break;
                                    case PreparedFrameKind.Ems:
                                        if (_pendingEmsFrame == null && inflightEmsFrame != null)
                                        {
                                            _pendingEmsFrame = inflightEmsFrame;
                                            _pendingEmsCurrent = inflightEmsCurrent;
                                            _pendingEmsPeakArm = inflightEmsPeakArm;
                                            _pendingEmsLeftArm = inflightEmsLeft;
                                            _pendingEmsRightArm = inflightEmsRight;
                                            _pendingEmsDtMs = inflightEmsDtMs;
                                            _txStage = TxStage.Ems;
                                        }
                                        break;
                                    case PreparedFrameKind.ZeroShake:
                                        if (_hasActiveLastSentMotors)
                                        {
                                            if (inflightForceZero || VestIntensityPct == 0)
                                                _pendingForceZeroShake = true;
                                            else
                                                _pendingZeroAfterHold = true;
                                            _hasNewMotorData = true;
                                        }
                                        break;
                                    case PreparedFrameKind.Vibro:
                                        for (int i = 0; i < 40; i++)
                                        {
                                            if (_inflightPeakGains[i] > _peakMotorGains[i])
                                                _peakMotorGains[i] = _inflightPeakGains[i];
                                        }
                                        if (!_hasNewMotorData)
                                        {
                                            Array.Copy(_inflightLatestGains, _latestMotorGains, 40);
                                            _windowHasHints = true;
                                            _windowActiveBraking |= inflightActiveBraking;
                                            if (inflightPeakSharpness > _windowPeakSharpness)
                                                _windowPeakSharpness = inflightPeakSharpness;
                                        }
                                        _hasNewMotorData = true;
                                        break;
                                }
                            }
                        }

                        if (!written && _isConnected && _transport.IsConnected)
                        {
                            await Task.Delay(10, ct).ConfigureAwait(false);
                        }
                    }
                }

                // 4. Compute exact wait duration (Timeout.Infinite when fully idle)
                bool hasPending;
                bool hasActive;
                ushort lastSentDurationMs;
                long lastVibroSendTicks;
                double remainingErmHoldMs = 0.0;
                long afterNow = Stopwatch.GetTimestamp();

                lock (_txLock)
                {
                    hasPending = _hasNewMotorData || _txStage != TxStage.Idle || _pendingTestFrames.Count > 0 || _pendingForceZeroShake;
                    hasActive = _hasActiveLastSentMotors;
                    lastSentDurationMs = _lastSentVibroDurationMs;
                    lastVibroSendTicks = _lastVibroSendTicks;
                    if (hasActive && _pendingZeroAfterHold && _vibroBurstStartTicks != 0)
                    {
                        double effectiveMinErmHoldMs = GetEffectiveMinErmHoldMsLocked();
                        double elapsedHold = (afterNow - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                        remainingErmHoldMs = Math.Max(0.0, effectiveMinErmHoldMs - elapsedHold);
                        if (remainingErmHoldMs <= 0.0)
                            hasPending = true;
                    }
                }

                double effectiveRefreshAfterMs = BleWriterSchedule.ComputeTrueGearEffectiveRefreshMs(
                    lastSentDurationMs,
                    _options.RefreshIntervalMs,
                    _options.FlowControlMs);
                double elapsedAfterMs = _lastSendTicks == 0
                    ? _options.FlowControlMs
                    : (afterNow - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                double elapsedAfterVibroMs = lastVibroSendTicks == 0
                    ? effectiveRefreshAfterMs
                    : (afterNow - lastVibroSendTicks) * 1000.0 / Stopwatch.Frequency;

                int waitMs = BleWriterSchedule.ComputeTrueGearWaitMs(
                    isConnected: _isConnected && _transport.IsConnected,
                    hasPendingDataOrEms: hasPending,
                    hasActiveLastSentMotors: hasActive,
                    elapsedSinceSendMs: elapsedAfterMs,
                    minFlowControlMs: _options.FlowControlMs,
                    refreshIntervalMs: effectiveRefreshAfterMs,
                    remainingErmHoldMs: remainingErmHoldMs,
                    elapsedSinceVibroMs: elapsedAfterVibroMs);

                if (waitMs == 0)
                {
                    bool immediateTestOrEmergency;
                    lock (_txLock)
                    {
                        immediateTestOrEmergency = _pendingEmergencyStop || _pendingTestFrames.Count > 0;
                    }
                    if (!immediateTestOrEmergency && elapsedAfterMs < _options.FlowControlMs)
                        waitMs = 1;
                }

                await _wakeSignal.WaitAsync(waitMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> SendFrameAsync(byte[] frame, CancellationToken ct)
    {
        bool written = await WritePayloadWithTimeoutAsync(frame, ct).ConfigureAwait(false);
        if (written)
        {
            _lastSendTicks = Stopwatch.GetTimestamp();
            if (frame.Length >= 10 && frame[3] == TrueGearBlePacketEncoder.ActionTypeShake)
            {
                LastSentVibroIntensity = frame[9];
            }
        }
        return written;
    }

    private double GetEffectiveMinErmHoldMsLocked()
        => _burstActiveBraking
            ? Math.Min(_options.MinErmHoldMs, _options.ActiveBrakingMinErmHoldMs)
            : _options.MinErmHoldMs;

    private bool IsMotorColdLocked(int motorIndex, long nowTicks)
    {
        long stoppedTicks = _motorStoppedSinceTicks[motorIndex];
        if (stoppedTicks == 0)
            return true;
        if (stoppedTicks < 0)
            return false;

        double idleMs = (nowTicks - stoppedTicks) * 1000.0 / Stopwatch.Frequency;
        return idleMs >= _options.KickstartColdIdleMs;
    }

    private void LatchWindowHintsLocked(in VibroFrameHints hints, float frameMaxGain)
    {
        float safeSharpness = float.IsFinite(hints.PeakSharpness) ? Math.Clamp(hints.PeakSharpness, 0f, 1f) : 0.5f;
        float safeFreq = float.IsFinite(hints.DominantFreqHz) ? Math.Max(0f, hints.DominantFreqHz) : 0f;

        if (!_windowHasHints)
        {
            _windowHasHints = true;
            _windowActiveBraking = hints.ActiveBraking;
            _windowPeakSharpness = safeSharpness;
            _windowDominantFreqHz = safeFreq;
            _windowDominantPeakGain = frameMaxGain;
        }
        else
        {
            _windowActiveBraking |= hints.ActiveBraking;
            if (safeSharpness > _windowPeakSharpness)
                _windowPeakSharpness = safeSharpness;
            if (frameMaxGain >= _windowDominantPeakGain)
            {
                _windowDominantPeakGain = frameMaxGain;
                _windowDominantFreqHz = safeFreq;
            }
        }
    }

    private void ResetWindowHintsLocked()
    {
        _windowHasHints = false;
        _windowActiveBraking = false;
        _windowPeakSharpness = 0.5f;
        _windowDominantFreqHz = 0f;
        _windowDominantPeakGain = 0f;
    }

    private void ClearPendingEmsLocked()
    {
        _pendingEmsFrame = null;
        _pendingEmsCurrent = 0;
        _pendingEmsPeakArm = 0f;
        _pendingEmsLeftArm = false;
        _pendingEmsRightArm = false;
        _pendingEmsDtMs = 0.0;
        _txStage = TxStage.Idle;
    }

    private async Task<bool> WritePayloadWithTimeoutAsync(byte[] payload, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter((int)Math.Ceiling(Math.Max(20.0, _options.WriteTimeoutMs)));
        long startTicks = Stopwatch.GetTimestamp();

        try
        {
            BleWriteResult result = await _transport
                .WriteWithoutResponseDetailedAsync(
                    TrueGearBlePacketEncoder.ServiceUuid,
                    TrueGearBlePacketEncoder.RxCharacteristicUuid,
                    payload.AsMemory(),
                    timeoutCts.Token)
                .ConfigureAwait(false);
            double elapsedMs = Math.Max(0.0, (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);

            if (!result.Success &&
                result.FailureReason == BleWriteFailureReason.Cancelled &&
                !ct.IsCancellationRequested &&
                timeoutCts.IsCancellationRequested)
            {
                result = BleWriteResult.Fail(
                    BleWriteFailureReason.Timeout,
                    $"BLE write timed out after {_options.WriteTimeoutMs:F0} ms.");
            }

            RecordWriteDiagnostics(in result, elapsedMs);
            return result.Success;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            double elapsedMs = Math.Max(0.0, (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);
            RecordWriteDiagnostics(
                BleWriteResult.Fail(BleWriteFailureReason.Timeout, $"BLE write timed out after {_options.WriteTimeoutMs:F0} ms."),
                elapsedMs);
            return false;
        }
        catch (OperationCanceledException)
        {
            double elapsedMs = Math.Max(0.0, (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);
            RecordWriteDiagnostics(BleWriteResult.Fail(BleWriteFailureReason.Cancelled), elapsedMs);
            return false;
        }
        catch (Exception ex)
        {
            double elapsedMs = Math.Max(0.0, (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);
            RecordWriteDiagnostics(
                BleWriteResult.Fail(BleWriteFailureReason.TransportException, $"{ex.GetType().Name}: {ex.Message}"),
                elapsedMs);
            return false;
        }
    }

    private void RecordWriteDiagnostics(in BleWriteResult result, double elapsedMs)
    {
        string? rateLimitedError = null;
        lock (_diagLock)
        {
            _totalWrites++;
            _avgWriteDurationMs = _totalWrites == 1
                ? elapsedMs
                : (_avgWriteDurationMs * 0.8) + (elapsedMs * 0.2);

            if (result.Success)
            {
                _consecutiveWriteFailures = 0;
            }
            else
            {
                _failedWrites++;
                if (result.FailureReason == BleWriteFailureReason.Timeout)
                    _timeoutWrites++;

                _lastFailureReason = result.FailureReason;
                _lastFailureDetail = result.ErrorDetail;

                if (result.FailureReason != BleWriteFailureReason.Cancelled)
                {
                    _consecutiveWriteFailures++;
                    long nowMs = Environment.TickCount64;
                    if (_consecutiveWriteFailures >= 5 && nowMs - _lastWriteErrorReportTickMs >= 5000)
                    {
                        _lastWriteErrorReportTickMs = nowMs;
                        rateLimitedError = string.IsNullOrWhiteSpace(result.ErrorDetail)
                            ? $"TrueGear BLE write failing ({result.FailureReason})."
                            : $"TrueGear BLE write failing ({result.FailureReason}): {result.ErrorDetail}";
                    }
                }
            }
        }

        if (rateLimitedError != null)
        {
            ReportError(rateLimitedError);
        }
    }

    private void OnTransportConnectionStateChanged(bool connected)
    {
        if (connected)
            return;

        bool wasConnected = _isConnected;
        _isConnected = false;
        _isConnecting = false;
        _pendingEmergencyStop = false;
        try { _emergencyCompletedEvent.Set(); } catch (ObjectDisposedException) { }
        HasBatteryReading = false;
        BatteryLevelPct = 0;
        LastSentVibroIntensity = 0;
        LeftArmEmsConnected = false;
        LeftArmBatteryPct = 0;
        RightArmEmsConnected = false;
        RightArmBatteryPct = 0;

        lock (_txLock)
        {
            Array.Clear(_peakMotorGains);
            Array.Clear(_latestMotorGains);
            Array.Clear(_inflightPeakGains);
            Array.Clear(_inflightLatestGains);
            Array.Clear(_motorStoppedSinceTicks);
            _pendingTestFrames.Clear();
            _hasNewMotorData = false;
            _hasActiveLastSentMotors = false;
            _lastSentMotorMask = 0;
            _lastSentStartIntensity = 0;
            _lastSentEndIntensity = 0;
            _lastSentVibroDurationMs = 0;
            _lastMotorSubmitTicks = 0;
            _vibroBurstStartTicks = 0;
            _lastVibroSendTicks = 0;
            _burstActiveBraking = false;
            _pendingZeroAfterHold = false;
            _pendingForceZeroShake = false;
            ResetWindowHintsLocked();
            ClearPendingEmsLocked();
        }

        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }

        if (!_manualShutdown && !_disposed && !string.IsNullOrWhiteSpace(TargetDeviceAddress))
        {
            ScheduleReconnect();
        }
    }

    private void ScheduleReconnect()
    {
        int[] delays = _options.ReconnectDelaysMs;
        if (delays == null || delays.Length == 0 || _manualShutdown || _disposed)
            return;

        string? initialTarget = TargetDeviceAddress;
        if (string.IsNullOrWhiteSpace(initialTarget))
            return;

        CancelReconnectLoop();
        var cts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref _reconnectCts, cts);
        try { oldCts?.Cancel(); } catch { }

        CancellationToken token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < delays.Length; i++)
                {
                    await Task.Delay(Math.Max(1, delays[i]), token).ConfigureAwait(false);
                    if (_manualShutdown || _disposed || IsConnected || token.IsCancellationRequested)
                        return;

                    string? target = TargetDeviceAddress;
                    if (string.IsNullOrWhiteSpace(target))
                        return;

                    bool ok = await ConnectInternalAsync(target, isReconnectAttempt: true, token).ConfigureAwait(false);
                    if (ok)
                        return;
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref _reconnectCts, null, cts);
                try { cts.Dispose(); } catch { }
            }
        });
    }

    private void CancelReconnectLoop()
    {
        var cts = Interlocked.Exchange(ref _reconnectCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private void CancelConnectAttempt()
    {
        CancellationTokenSource? cts;
        lock (_lifecycleLock)
        {
            cts = _connectCts;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private void OnCharacteristicNotification(Guid charUuid, byte[] payload)
    {
        if (charUuid != TrueGearBlePacketEncoder.TxCharacteristicUuid)
            return;

        if (!TrueGearBlePacketEncoder.TryParseTelemetry(payload, out TrueGearTelemetry telemetry))
            return;

        HasBatteryReading = true;
        BatteryLevelPct = telemetry.MainBatteryPct;
        LeftArmEmsConnected = telemetry.LeftArmEmsConnected;
        LeftArmBatteryPct = telemetry.LeftArmBatteryPct;
        RightArmEmsConnected = telemetry.RightArmEmsConnected;
        RightArmBatteryPct = telemetry.RightArmBatteryPct;

        TelemetryReceived?.Invoke(telemetry);
    }

    private void OnScannerDeviceDiscovered(DiscoveredBleDevice device)
    {
        if (!BleDeviceNameFilters.IsTrueGearName(device.Name))
            return;

        DeviceDiscovered?.Invoke(device);

        string? autoConnectAddress = null;
        lock (_lifecycleLock)
        {
            string addr = device.Address.Trim();
            if (_autoConnectOnScan &&
                !_disposed &&
                !IsConnected &&
                !_isConnecting &&
                !_manualShutdown &&
                !string.IsNullOrWhiteSpace(addr) &&
                !_scanFailedAddresses.Contains(addr) &&
                (_autoConnectAllowAnyAddress ||
                 string.IsNullOrWhiteSpace(TargetDeviceAddress) ||
                 string.Equals(addr, TargetDeviceAddress, StringComparison.OrdinalIgnoreCase)))
            {
                _autoConnectOnScan = false;
                CancelPairedFallbackLocked();
                autoConnectAddress = addr;
            }
        }

        if (autoConnectAddress != null)
        {
            _ = Task.Run(async () =>
            {
                bool ok = await ConnectAsync(autoConnectAddress).ConfigureAwait(false);
                if (!ok && !_disposed && !_manualShutdown)
                {
                    lock (_lifecycleLock)
                    {
                        _scanFailedAddresses.Add(autoConnectAddress);
                    }
                }
            });
        }
    }

    private void OnScannerStateChanged(bool scanning)
    {
        if (!scanning)
        {
            lock (_lifecycleLock)
            {
                _autoConnectOnScan = false;
                CancelPairedFallbackLocked();
            }
        }
        ScanningStateChanged?.Invoke(scanning);
    }

    private void OnScannerError(string error) => ReportError(error);

    private void OnTransportError(string error) => ReportError(error);

    private void ReportError(string message)
    {
        LastError = message;
        BridgeError?.Invoke(message);
    }

    private void SignalWriter()
    {
        try
        {
            if (_wakeSignal.CurrentCount == 0)
                _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Task? pendingWriter = ShutdownAndReturnPendingWriter();

        _transport.ConnectionStateChanged -= OnTransportConnectionStateChanged;
        _transport.CharacteristicNotificationReceived -= OnCharacteristicNotification;
        _transport.TransportError -= OnTransportError;
        _scanner.DeviceDiscovered -= OnScannerDeviceDiscovered;
        _scanner.ScanningStateChanged -= OnScannerStateChanged;
        _scanner.ScannerError -= OnScannerError;

        lock (_lifecycleLock)
        {
            CancelPairedFallbackLocked();
        }

        if (_ownsTransport)
            _transport.Dispose();
        if (_ownsScanner)
            _scanner.Dispose();

        if (pendingWriter == null || pendingWriter.IsCompleted)
        {
            _wakeSignal.Dispose();
            _emergencyCompletedEvent.Dispose();
        }
        else
        {
            _ = pendingWriter.ContinueWith(
                static (_, state) =>
                {
                    var (wake, completed) = ((SemaphoreSlim, ManualResetEventSlim))state!;
                    try { wake.Dispose(); } catch { }
                    try { completed.Dispose(); } catch { }
                },
                (_wakeSignal, _emergencyCompletedEvent),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
