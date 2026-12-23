// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Diagnostics;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Java.Util;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL.Android;

/// <summary>
/// Native Bluetooth LE driver for TrueGear (ME02 / Nordic UART Service) on Meta Horizon OS (Android 12-14).
/// Implements verified TrueGear BLE protocol v2.1:
/// - "Truegear" case-insensitive scan filter and system bonded/connected GATT fast-path,
/// - TX (...0003) Notify + CCCD (0x01, 0x00) enablement prior to announcing connected (with 600 ms fallback),
/// - Dual-buffered 0x01 hardware ramps, ERM static-friction deadzone + cold-start kickstart, ActiveBraking hold,
/// - Linear arm EMS scaling with attack-peak updates and fair ERM/EMS alternation,
/// - WriteWithoutResponse status checking with rollback on mDeviceBusy and 0x81 telemetry parsing.
/// </summary>
public sealed class AndroidTrueGearBleBridge : IHardwareBridge
{
    public const int DefaultScanTimeoutMs = 15_000;
    private const long MinFlowControlTicks = TimeSpan.TicksPerMillisecond * TrueGearBlePacketEncoder.MinFlowControlIntervalMs; // 35 ms
    private const int DescriptorHandshakeFallbackMs = 600;
    private const double ConnectAttemptStaleMs = 30_000.0;
    private static readonly int[] ReconnectBackoffMs = [3_000, 6_000, 12_000];

    private enum TxStage { Idle, Wake, Ems }

    private enum PreparedFrameKind { None, Wake, Ems, ZeroShake, Vibro }

    private readonly Context _context;
    private readonly IReadOnlyList<ActuatorDefinition> _topology = DeviceTopologies.CreateTrueGearVest();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _gattLock = new();
    private readonly object _txLock = new();
    private readonly object _scanLock = new();
    private readonly object _writerLifecycleLock = new();
    private readonly object _reconnectLock = new();

    private readonly float[] _peakMotorGains = new float[40];
    private readonly float[] _latestMotorGains = new float[40];
    private readonly float[] _inflightPeakGains = new float[40];
    private readonly float[] _inflightLatestGains = new float[40];
    private readonly long[] _motorStoppedSinceTicks = new long[40];

    private bool _hasNewMotorData;
    private bool _hasActiveLastSentMotors;
    private ulong _lastSentMotorMask;
    private byte _lastSentStartIntensity;
    private byte _lastSentEndIntensity;
    private ushort _lastSentVibroDurationMs;
    private long _lastMotorSubmitTicks;
    private bool _pendingZeroAfterHold;
    private bool _pendingForceZeroShake;
    private bool _lastTxWasVibro;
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

    private BluetoothManager? _bluetoothManager;
    private BluetoothAdapter? _adapter;
    private BluetoothLeScanner? _scanner;
    private BluetoothGatt? _gatt;
    private BluetoothGattCharacteristic? _rxCharacteristic;
    private BluetoothGattCharacteristic? _txCharacteristic;
    private TrueGearGattCallback? _gattCallback;
    private TrueGearScanCallback? _scanCallback;
    private CancellationTokenSource? _scanTimeoutCts;
    private CancellationTokenSource? _descriptorFallbackCts;
    private CancellationTokenSource? _writerCts;
    private Task? _writerTask;
    private CancellationTokenSource? _reconnectCts;
    private int _connectHandshakeDone;
    private long _connectStartTicks;
    private volatile bool _isConnecting;
    private volatile bool _manualShutdown;

    private long _lastSendTicks;
    private long _lastVibroSendTicks;
    private long _vibroBurstStartTicks;
    private long _lastArmLeftTicks;
    private long _lastArmRightTicks;
    private float _prevLeftArmGain;
    private float _prevRightArmGain;
    private bool _leftArmGateOpen;
    private bool _rightArmGateOpen;
    private long _lastScanStartTicks;
    private bool _autoConnectOnScan;
    private int _vestIntensityPct = 80;
    private int _emsIntensityPct = 30;
    private volatile bool _isScanning;
    private bool _disposed;

    public double MinErmHoldMs { get; set; } = BleWriterSchedule.DefaultTrueGearMinErmHoldMs;
    public double ActiveBrakingMinErmHoldMs { get; set; } = BleWriterSchedule.DefaultTrueGearActiveBrakingMinErmHoldMs;
    public double KickstartColdIdleMs { get; set; } = ErmKickstartHelper.DefaultColdIdleMs;
    public float KickstartMaxBoost { get; set; } = ErmKickstartHelper.DefaultMaxBoostFraction;
    public float ActivationFloorRatio { get; set; } = TrueGearBlePacketEncoder.DefaultActivationFloorRatio;
    public int VibroIntensityDeadband { get; set; } = TrueGearBlePacketEncoder.DefaultVibroIntensityDeadband;
    public double EmsColdWakeThresholdMs { get; set; } = 1500.0;
    public double MinEmsRetriggerMs { get; set; } = 95.0;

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

    public byte EmsBasePower { get; set; } = 2;
    public bool SendWakeBeforeEms { get; set; } = false;
    public TrueGearTelemetry? LastTelemetry { get; private set; }

    public string? TargetDeviceAddress { get; set; }
    public string BridgeId => "lh.bridge.truegear.ble.android";
    public string DeviceName => "TrueGear Vest (BLE Native)";
    public SupportedModalities Modalities => SupportedModalities.Vibration | SupportedModalities.EMS;
    public bool IsConnected { get; private set; }
    public bool IsScanning => _isScanning;
    public byte BatteryLevelPct { get; private set; }
    public byte LastSentVibroIntensity { get; private set; }

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<TrueGearTelemetry>? TelemetryReceived;
    public event Action<bool>? ScanStateChanged;
    public event Action<string>? BridgeError;

    public AndroidTrueGearBleBridge(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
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
            var telemetry = LastTelemetry;
            if (telemetry.HasValue)
            {
                if (telemetry.Value.LeftArmEmsConnected) ems |= HapticZoneMask.ArmLeft;
                if (telemetry.Value.RightArmEmsConnected) ems |= HapticZoneMask.ArmRight;
            }
            else
            {
                // Optimistically report arm EMS before the first 0x81 telemetry packet arrives.
                ems = HapticZoneMask.ArmLeft | HapticZoneMask.ArmRight;
            }
        }

        return new BridgeZoneCoverage(vibro, ems, IsDedicatedAccessory: false);
    }

    public bool TryConnectFromSystemBluetooth()
        => TryConnectFromSystemBluetooth(isReconnectAttempt: false, includeBonded: true);

    private bool TryConnectFromSystemBluetooth(bool isReconnectAttempt, bool includeBonded = true)
    {
        if (_disposed) return false;
        if (IsConnected) return true;
        if (IsConnectAttemptActive()) return false;

        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return false;

            string? targetAddr = TargetDeviceAddress?.Trim();

            // 1. Check devices currently connected at the GATT profile level on Android.
            var gattDevices = _bluetoothManager?.GetConnectedDevices(ProfileType.Gatt);
            if (gattDevices != null)
            {
                BluetoothDevice? firstMatch = null;
                foreach (var dev in gattDevices)
                {
                    string name = dev?.Name ?? string.Empty;
                    if (dev != null && name.Contains(TrueGearBlePacketEncoder.DeviceNamePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(targetAddr) &&
                            string.Equals(dev.Address, targetAddr, StringComparison.OrdinalIgnoreCase))
                        {
                            StopScan();
                            return ConnectToDevice(dev, isReconnectAttempt);
                        }
                        firstMatch ??= dev;
                    }
                }
                if (firstMatch != null && !isReconnectAttempt)
                {
                    StopScan();
                    return ConnectToDevice(firstMatch, isReconnectAttempt);
                }
            }

            if (!includeBonded)
                return false;

            // 2. Check devices paired in Android system Bluetooth settings (BondedDevices).
            var bonded = _adapter.BondedDevices;
            if (bonded != null)
            {
                BluetoothDevice? firstMatch = null;
                foreach (var dev in bonded)
                {
                    string name = dev?.Name ?? string.Empty;
                    if (dev != null && name.Contains(TrueGearBlePacketEncoder.DeviceNamePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(targetAddr) &&
                            string.Equals(dev.Address, targetAddr, StringComparison.OrdinalIgnoreCase))
                        {
                            StopScan();
                            return ConnectToDevice(dev, isReconnectAttempt);
                        }
                        firstMatch ??= dev;
                    }
                }
                if (firstMatch != null && !isReconnectAttempt)
                {
                    StopScan();
                    return ConnectToDevice(firstMatch, isReconnectAttempt);
                }
            }
        }
        catch (Exception ex)
        {
            ReportError($"TrueGear Bluetooth lookup failed: {ex.Message}");
        }

        return false;
    }

    public void StartScan(bool autoConnect = true, bool forceRestart = false, int timeoutMs = DefaultScanTimeoutMs)
    {
        if (_disposed) return;
        try
        {
            if (autoConnect && TryConnectFromSystemBluetooth(isReconnectAttempt: false, includeBonded: false))
            {
                return;
            }

            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled)
            {
                ReportError("Bluetooth adapter is disabled or unavailable on this device.");
                return;
            }

            // Protect against Android "scanning too frequently" throttle (max 5 scans / 30 s).
            long now = Stopwatch.GetTimestamp();
            double sinceLastScanSec = _lastScanStartTicks == 0
                ? 999.0
                : (now - _lastScanStartTicks) / (double)Stopwatch.Frequency;
            double minIntervalSec = forceRestart ? 1.2 : 4.5;
            if (sinceLastScanSec < minIntervalSec && _isScanning)
            {
                _autoConnectOnScan = autoConnect;
                return;
            }

            _scanner = _adapter.BluetoothLeScanner;
            if (_scanner == null)
            {
                ReportError("Android Bluetooth LE scanner is unavailable.");
                return;
            }

            int clampedTimeoutMs = Math.Clamp(timeoutMs, 2_000, 25_000);
            CancellationToken timeoutToken;
            bool stateChanged;

            lock (_scanLock)
            {
                _scanTimeoutCts?.Cancel();
                _scanTimeoutCts?.Dispose();
                _scanTimeoutCts = new CancellationTokenSource();
                timeoutToken = _scanTimeoutCts.Token;

                _scanCallback ??= new TrueGearScanCallback(this);
                if (forceRestart || _isScanning)
                {
                    try { _scanner.StopScan(_scanCallback); } catch { }
                }

                _manualShutdown = false;
                _autoConnectOnScan = autoConnect;
                _lastScanStartTicks = now;

                var settings = new ScanSettings.Builder()
                    .SetScanMode(global::Android.Bluetooth.LE.ScanMode.LowLatency)!
                    .Build();
                _scanner.StartScan(null, settings, _scanCallback);
                stateChanged = !_isScanning;
                _isScanning = true;
            }

            if (stateChanged)
            {
                ScanStateChanged?.Invoke(true);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(clampedTimeoutMs, timeoutToken).ConfigureAwait(false);
                    if (!timeoutToken.IsCancellationRequested)
                    {
                        StopScan();
                    }
                }
                catch (global::System.OperationCanceledException)
                {
                }
            });
        }
        catch (Exception ex)
        {
            _isScanning = false;
            ReportError($"TrueGear BLE scan failed: {ex.Message}");
        }
    }

    public void StopScan()
    {
        bool wasScanning;
        lock (_scanLock)
        {
            wasScanning = _isScanning;
            _isScanning = false;
            try { _scanTimeoutCts?.Cancel(); } catch { }
            try { _scanTimeoutCts?.Dispose(); } catch { }
            _scanTimeoutCts = null;

            if (_scanner != null && _scanCallback != null)
            {
                try { _scanner.StopScan(_scanCallback); } catch { }
            }
        }

        if (wasScanning)
        {
            ScanStateChanged?.Invoke(false);
        }
    }

    public bool Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (TryConnectFromSystemBluetooth())
        {
            return true;
        }
        StartScan(autoConnect: true);
        return true;
    }

    private bool ConnectByAddressInternal(bool isReconnectAttempt)
    {
        if (_disposed || string.IsNullOrWhiteSpace(TargetDeviceAddress))
            return false;

        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled)
                return false;

            var device = _adapter.GetRemoteDevice(TargetDeviceAddress.Trim().ToUpperInvariant());
            if (device == null)
                return false;

            return ConnectToDevice(device, isReconnectAttempt);
        }
        catch (Exception ex)
        {
            ReportError($"TrueGear BLE reconnect failed: {ex.Message}");
            return false;
        }
    }

    private bool ConnectToDevice(BluetoothDevice device, bool isReconnectAttempt = false)
    {
        if (_disposed)
            return false;

        if (!isReconnectAttempt)
        {
            _manualShutdown = false;
            CancelAutoReconnect();
        }
        else if (_manualShutdown)
        {
            return false;
        }

        StopScan();
        try
        {
            BluetoothGatt? gatt;
            lock (_gattLock)
            {
                CancelDescriptorFallbackLocked();
                Interlocked.Exchange(ref _connectHandshakeDone, 0);
                IsConnected = false;
                _isConnecting = true;
                Volatile.Write(ref _connectStartTicks, Stopwatch.GetTimestamp());
                if (!string.IsNullOrWhiteSpace(device.Address))
                {
                    TargetDeviceAddress = device.Address.Trim();
                }

                try { _gatt?.Disconnect(); } catch { }
                try { _gatt?.Close(); } catch { }
                _gattCallback = new TrueGearGattCallback(this);
                _gatt = device.ConnectGatt(_context, autoConnect: false, _gattCallback, BluetoothTransports.Le);
                gatt = _gatt;
                if (gatt == null)
                {
                    _isConnecting = false;
                }
            }

            if (gatt != null)
            {
                StartWriterLoop();
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            _isConnecting = false;
            ReportError($"TrueGear BLE connect failed: {ex.Message}");
            return false;
        }
    }

    private bool IsConnectAttemptActive()
    {
        if (!_isConnecting)
            return false;

        long started = Volatile.Read(ref _connectStartTicks);
        if (started == 0)
            return false;

        double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs >= ConnectAttemptStaleMs)
        {
            _isConnecting = false;
            return false;
        }
        return true;
    }

    private void CancelAutoReconnect()
    {
        CancellationTokenSource? cts;
        lock (_reconnectLock)
        {
            cts = _reconnectCts;
            _reconnectCts = null;
        }
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private void ScheduleAutoReconnect()
    {
        if (_manualShutdown || _disposed || IsConnected || string.IsNullOrWhiteSpace(TargetDeviceAddress))
            return;

        CancellationTokenSource cts;
        lock (_reconnectLock)
        {
            if (_manualShutdown || _disposed || IsConnected || _reconnectCts != null)
                return;

            cts = new CancellationTokenSource();
            _reconnectCts = cts;
        }

        CancellationToken ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < ReconnectBackoffMs.Length; i++)
                {
                    await Task.Delay(ReconnectBackoffMs[i], ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || _manualShutdown || _disposed || IsConnected)
                        return;

                    bool started = TryConnectFromSystemBluetooth(isReconnectAttempt: true)
                        || ConnectByAddressInternal(isReconnectAttempt: true);

                    if (started)
                    {
                        while (!ct.IsCancellationRequested && !_manualShutdown && !_disposed && !IsConnected && IsConnectAttemptActive())
                        {
                            await Task.Delay(250, ct).ConfigureAwait(false);
                        }

                        if (IsConnected)
                            return;
                    }
                }
            }
            catch (global::System.OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                lock (_reconnectLock)
                {
                    if (ReferenceEquals(_reconnectCts, cts))
                        _reconnectCts = null;
                }
                try { cts.Dispose(); } catch { }
            }
        });
    }

    private void ReportError(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            BridgeError?.Invoke(message);
        }
    }

    public void Shutdown()
    {
        _ = ShutdownAndReturnPendingWriter();
    }

    private Task? ShutdownAndReturnPendingWriter()
    {
        _manualShutdown = true;
        CancelAutoReconnect();
        StopScan();
        Task? pendingWriter = StopWriterLoop();

        lock (_gattLock)
        {
            CancelDescriptorFallbackLocked();
            Interlocked.Exchange(ref _connectHandshakeDone, 0);
            IsConnected = false;
            _isConnecting = false;
            LastSentVibroIntensity = 0;
            BatteryLevelPct = 0;
            LastTelemetry = null;
            _rxCharacteristic = null;
            _txCharacteristic = null;
            try
            {
                _gatt?.Disconnect();
                _gatt?.Close();
            }
            catch { }
            _gatt = null;
        }
        ConnectionStateChanged?.Invoke(false);
        return pendingWriter;
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
        => SubmitFrame(actuatorGains, ems, VibroFrameHints.Default);

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems, in VibroFrameHints hints)
    {
        if (!IsConnected || _disposed || _rxCharacteristic == null) return;

        bool shouldWake = false;
        lock (_txLock)
        {
            if (!_hasNewMotorData)
            {
                Array.Clear(_peakMotorGains);
                Array.Clear(_latestMotorGains);
                ResetWindowHintsLocked();
            }

            // Dual-buffered Peak-Hold + end-of-window Latest capture within each BLE Flow Control window
            int motorCount = Math.Min(40, actuatorGains.Length);
            bool incomingNonZero = false;
            float frameMaxGain = 0f;
            for (int i = 0; i < motorCount; i++)
            {
                float g = float.IsFinite(actuatorGains[i]) ? Math.Clamp(actuatorGains[i], 0f, 1f) : 0f;
                if (g > 0.01f) incomingNonZero = true;
                if (g > frameMaxGain) frameMaxGain = g;
                if (g > _peakMotorGains[i])
                    _peakMotorGains[i] = g;
                _latestMotorGains[i] = g;
            }
            if (motorCount < 40)
            {
                Array.Clear(_latestMotorGains, motorCount, 40 - motorCount);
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
                double dtLeftMs = _lastArmLeftTicks == 0 ? 1000.0 : (now - _lastArmLeftTicks) * 1000.0 / Stopwatch.Frequency;
                double dtRightMs = _lastArmRightTicks == 0 ? 1000.0 : (now - _lastArmRightTicks) * 1000.0 / Stopwatch.Frequency;

                bool leftEdge = leftGain > 0.05f && (!_leftArmGateOpen || leftGain > _prevLeftArmGain + 0.18f);
                bool rightEdge = rightGain > 0.05f && (!_rightArmGateOpen || rightGain > _prevRightArmGain + 0.18f);

                bool triggerLeft = leftEdge && dtLeftMs >= MinEmsRetriggerMs;
                bool triggerRight = rightEdge && dtRightMs >= MinEmsRetriggerMs;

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
                             (now - _lastVibroSendTicks) * 1000.0 / Stopwatch.Frequency >= EmsColdWakeThresholdMs);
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
        {
            SignalWriter();
        }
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

    public void SendTestVibration()
    {
        if (!IsConnected || _rxCharacteristic == null) return;
        byte[] frame = VestIntensityPct == 0
            ? TrueGearBlePacketEncoder.EncodeZeroShakeFrame()
            : TrueGearBlePacketEncoder.EncodeTestVibrationFrame(VestIntensityPct);

        lock (_gattLock)
        {
            if (_gatt != null && _rxCharacteristic != null)
            {
                if (WriteWithoutResponse(_gatt, _rxCharacteristic, frame))
                {
                    _lastSendTicks = Stopwatch.GetTimestamp();
                    if (frame.Length >= 10 && frame[3] == TrueGearBlePacketEncoder.ActionTypeShake)
                    {
                        LastSentVibroIntensity = frame[9];
                    }
                }
            }
        }
    }

    public void SendTestEmsBothArms()
        => SendTestEmsBothArms(new EmsFrameParameters(MaxCurrentMa: 50f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));

    /// <summary>
    /// Transmits a SafetyGuard-validated manual arm EMS test pulse over BLE.
    /// </summary>
    public void SendTestEmsBothArms(EmsFrameParameters validatedEms)
    {
        if (!IsConnected || _rxCharacteristic == null) return;
        if (!validatedEms.Enabled || validatedEms.MaxCurrentMa <= 0.1f || EmsIntensityPct == 0)
        {
            lock (_gattLock)
            {
                if (_gatt != null && _rxCharacteristic != null &&
                    WriteWithoutResponse(_gatt, _rxCharacteristic, TrueGearBlePacketEncoder.EncodeZeroEmsFrame()))
                {
                    _lastSendTicks = Stopwatch.GetTimestamp();
                }
            }
            return;
        }

        float safetyScale = Math.Clamp(validatedEms.MaxCurrentMa / 80.0f, 0f, 1f);
        byte strength = (byte)Math.Clamp((int)MathF.Round(safetyScale * 100f), 0, 100);
        ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength, EmsIntensityPct, EmsBasePower);
        ushort endMs = (ushort)Math.Clamp(120 + (EmsIntensityPct * 130) / 100, 120, 250);
        byte[] frame = current == 0
            ? TrueGearBlePacketEncoder.EncodeZeroEmsFrame()
            : TrueGearBlePacketEncoder.EncodeArmEmsFrame(
                current, leftArm: true, rightArm: true, TrueGearBleEmsType.FadeIn, 0, endMs, interval: 2, startPercent: 35);

        lock (_gattLock)
        {
            if (_gatt != null && _rxCharacteristic != null)
            {
                if (WriteWithoutResponse(_gatt, _rxCharacteristic, frame))
                {
                    _lastSendTicks = Stopwatch.GetTimestamp();
                    if (frame.Length >= 10 && frame[3] == TrueGearBlePacketEncoder.ActionTypeShake)
                    {
                        LastSentVibroIntensity = frame[9];
                    }
                }
            }
        }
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
        }

        byte[] zeroEms = TrueGearBlePacketEncoder.EncodeZeroEmsFrame();
        byte[] zeroVibro = TrueGearBlePacketEncoder.EncodeZeroShakeFrame();

        bool emsSent;
        lock (_gattLock)
        {
            LastSentVibroIntensity = 0;
            if (_gatt == null || _rxCharacteristic == null) return;
            // Priorytet bezpieczeństwa EMS: najpierw natychmiast zerujemy EMS!
            emsSent = WriteWithoutResponse(_gatt, _rxCharacteristic, zeroEms);
            _lastSendTicks = Stopwatch.GetTimestamp();
        }

        // Android BluetoothGatt odrzuca drugi równoczesny zapis (mDeviceBusy), więc ramkę zerującą wibracje
        // (oraz ewentualny retry EMS) wysyłamy po krótkim odstępie 20 ms na osobnym zadaniu.
        _ = Task.Run(async () =>
        {
            try
            {
                if (!emsSent)
                {
                    await Task.Delay(20).ConfigureAwait(false);
                    lock (_gattLock)
                    {
                        if (_gatt != null && _rxCharacteristic != null)
                        {
                            WriteWithoutResponse(_gatt, _rxCharacteristic, zeroEms);
                            _lastSendTicks = Stopwatch.GetTimestamp();
                        }
                    }
                }

                await Task.Delay(20).ConfigureAwait(false);
                lock (_gattLock)
                {
                    if (_gatt != null && _rxCharacteristic != null)
                    {
                        WriteWithoutResponse(_gatt, _rxCharacteristic, zeroVibro);
                        _lastSendTicks = Stopwatch.GetTimestamp();
                    }
                }
            }
            catch
            {
                // Kill-switch nie może rzucić nieobsłużonego wyjątku
            }
        });
    }

    private void StartWriterLoop()
    {
        StopWriterLoop();

        CancellationTokenSource cts;
        lock (_writerLifecycleLock)
        {
            cts = new CancellationTokenSource();
            _writerCts = cts;
            var ct = cts.Token;

            _writerTask = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                        bool readyToTx = IsConnected && _rxCharacteristic != null;
                        long now = Stopwatch.GetTimestamp();
                        long elapsedTicks = _lastSendTicks == 0
                            ? MinFlowControlTicks
                            : (now - _lastSendTicks) * TimeSpan.TicksPerSecond / Stopwatch.Frequency;

                        if (readyToTx && elapsedTicks >= MinFlowControlTicks)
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
                                    TrueGearBlePacketEncoder.VibroRefreshIntervalMs,
                                    TrueGearBlePacketEncoder.MinFlowControlIntervalMs);
                                double elapsedSinceVibroMs = _lastVibroSendTicks == 0
                                    ? effectiveRefreshMs
                                    : (now - _lastVibroSendTicks) * 1000.0 / Stopwatch.Frequency;
                                bool refreshDue = _hasActiveLastSentMotors && elapsedSinceVibroMs >= effectiveRefreshMs;

                                // Guard against stale buffered gains when a caller stops submitting without sending a zero frame.
                                if (!_hasNewMotorData && refreshDue && _lastMotorSubmitTicks != 0)
                                {
                                    double sinceSubmitMs = (now - _lastMotorSubmitTicks) * 1000.0 / Stopwatch.Frequency;
                                    if (sinceSubmitMs > Math.Max(TrueGearBlePacketEncoder.MinFlowControlIntervalMs * 4.0, 250.0))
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
                                {
                                    _pendingZeroAfterHold = true;
                                }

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
                                                KickstartMaxBoost);
                                            if (boosted > peakMax + 0.001f)
                                                startGainOverride = boosted;
                                        }

                                        candidateVibroFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(
                                            _peakMotorGains,
                                            _latestMotorGains,
                                            VestIntensityPct,
                                            activationFloorRatio: ActivationFloorRatio,
                                            activeBraking: inflightActiveBraking,
                                            startGainOverride: startGainOverride);
                                        vibroChanged = TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(
                                            _hasActiveLastSentMotors,
                                            _lastSentMotorMask,
                                            _lastSentEndIntensity,
                                            candidateVibroFrame,
                                            VibroIntensityDeadband);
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
                                bool written = false;
                                bool stillConnected = false;
                                lock (_gattLock)
                                {
                                    if (_gatt != null && _rxCharacteristic != null && IsConnected)
                                    {
                                        stillConnected = true;
                                        written = WriteWithoutResponse(_gatt, _rxCharacteristic, frameToSend);
                                        if (written)
                                        {
                                            _lastSendTicks = Stopwatch.GetTimestamp();
                                            if (frameToSend.Length >= 10 && frameToSend[3] == TrueGearBlePacketEncoder.ActionTypeShake)
                                            {
                                                LastSentVibroIntensity = frameToSend[9];
                                            }
                                        }
                                    }
                                }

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

                                if (!written && stillConnected)
                                {
                                    await Task.Delay(10, ct).ConfigureAwait(false);
                                }
                            }
                        }

                        bool hasPending;
                        bool hasActive;
                        ushort lastSentDurationMs;
                        long lastVibroSendTicks;
                        double remainingErmHoldMs = 0.0;
                        long afterNow = Stopwatch.GetTimestamp();
                        lock (_txLock)
                        {
                            hasPending = _hasNewMotorData || _txStage != TxStage.Idle || _pendingForceZeroShake;
                            hasActive = _hasActiveLastSentMotors;
                            lastSentDurationMs = _lastSentVibroDurationMs;
                            lastVibroSendTicks = _lastVibroSendTicks;
                            if (hasActive && _pendingZeroAfterHold && _vibroBurstStartTicks != 0)
                            {
                                double effectiveMinErmHoldMs = GetEffectiveMinErmHoldMsLocked();
                                double elapsedHold = (afterNow - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                                remainingErmHoldMs = Math.Max(0.0, effectiveMinErmHoldMs - elapsedHold);
                                if (remainingErmHoldMs <= 0.0)
                                {
                                    hasPending = true;
                                }
                            }
                        }

                        double effectiveRefreshAfterMs = BleWriterSchedule.ComputeTrueGearEffectiveRefreshMs(
                            lastSentDurationMs,
                            TrueGearBlePacketEncoder.VibroRefreshIntervalMs,
                            TrueGearBlePacketEncoder.MinFlowControlIntervalMs);
                        double elapsedAfterMs = _lastSendTicks == 0
                            ? TrueGearBlePacketEncoder.MinFlowControlIntervalMs
                            : (afterNow - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                        double elapsedAfterVibroMs = lastVibroSendTicks == 0
                            ? effectiveRefreshAfterMs
                            : (afterNow - lastVibroSendTicks) * 1000.0 / Stopwatch.Frequency;

                        int waitMs = BleWriterSchedule.ComputeTrueGearWaitMs(
                            isConnected: IsConnected && _rxCharacteristic != null,
                            hasPendingDataOrEms: hasPending,
                            hasActiveLastSentMotors: hasActive,
                            elapsedSinceSendMs: elapsedAfterMs,
                            minFlowControlMs: TrueGearBlePacketEncoder.MinFlowControlIntervalMs,
                            refreshIntervalMs: effectiveRefreshAfterMs,
                            remainingErmHoldMs: remainingErmHoldMs,
                            elapsedSinceVibroMs: elapsedAfterVibroMs);

                        if (waitMs == 0)
                        {
                            // Ochrona przed ciasną pętlą gdyby stan wyścigu nie zdążył skonsumować ramki
                            waitMs = 1;
                        }

                        await _wakeSignal.WaitAsync(waitMs, ct).ConfigureAwait(false);
                        }
                        catch (global::System.OperationCanceledException)
                        {
                            break;
                        }
                        catch
                        {
                            // Izolacja chwilowych błędów Android GATT / SecurityException w pętli nadawczej
                            await Task.Delay(50, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch (global::System.OperationCanceledException)
                {
                }
            }, ct);
        }
    }

    private Task? StopWriterLoop()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_writerLifecycleLock)
        {
            cts = _writerCts;
            task = _writerTask;
            _writerCts = null;
            _writerTask = null;
        }

        try { cts?.Cancel(); } catch { }
        SignalWriter();

        bool exited = true;
        if (task != null)
        {
            try { exited = task.Wait(400); }
            catch { exited = task.IsCompleted; }
        }

        if (exited || task == null)
        {
            try { cts?.Dispose(); } catch { }
            return null;
        }

        if (cts != null)
        {
            _ = task.ContinueWith(
                static (_, state) =>
                {
                    try { ((CancellationTokenSource)state!).Dispose(); } catch { }
                },
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return task;
    }

    private void HandleGattDisconnected(BluetoothGatt? gatt, bool allowReconnect = true, string? errorMessage = null)
    {
        bool wasConnected = false;
        bool shouldReconnect = false;
        lock (_gattLock)
        {
            if (gatt != null && !ReferenceEquals(_gatt, gatt))
            {
                // Stale callback from previous GATT handle: close without disturbing active session.
                try { gatt.Close(); } catch { }
                return;
            }

            CancelDescriptorFallbackLocked();
            Interlocked.Exchange(ref _connectHandshakeDone, 0);
            wasConnected = IsConnected;
            IsConnected = false;
            _isConnecting = false;
            LastSentVibroIntensity = 0;
            BatteryLevelPct = 0;
            LastTelemetry = null;
            _rxCharacteristic = null;
            _txCharacteristic = null;
            if (gatt != null)
            {
                try { gatt.Close(); } catch { }
                _gatt = null;
            }

            shouldReconnect = allowReconnect &&
                              !_manualShutdown &&
                              !_disposed &&
                              !string.IsNullOrWhiteSpace(TargetDeviceAddress);
        }

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            ReportError(errorMessage);
        }

        lock (_txLock)
        {
            Array.Clear(_peakMotorGains);
            Array.Clear(_latestMotorGains);
            Array.Clear(_inflightPeakGains);
            Array.Clear(_inflightLatestGains);
            Array.Clear(_motorStoppedSinceTicks);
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
        }

        StopWriterLoop();
        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }

        if (shouldReconnect)
        {
            ScheduleAutoReconnect();
        }
    }

    private double GetEffectiveMinErmHoldMsLocked()
        => _burstActiveBraking
            ? Math.Min(MinErmHoldMs, ActiveBrakingMinErmHoldMs)
            : MinErmHoldMs;

    private bool IsMotorColdLocked(int motorIndex, long nowTicks)
    {
        long stoppedTicks = _motorStoppedSinceTicks[motorIndex];
        if (stoppedTicks == 0)
            return true;
        if (stoppedTicks < 0)
            return false;

        double idleMs = (nowTicks - stoppedTicks) * 1000.0 / Stopwatch.Frequency;
        return idleMs >= KickstartColdIdleMs;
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

    private void CancelDescriptorFallbackLocked()
    {
        try { _descriptorFallbackCts?.Cancel(); } catch { }
        try { _descriptorFallbackCts?.Dispose(); } catch { }
        _descriptorFallbackCts = null;
    }

    private void ScheduleDescriptorHandshakeFallback(BluetoothGatt gatt)
    {
        CancellationToken token;
        lock (_gattLock)
        {
            CancelDescriptorFallbackLocked();
            _descriptorFallbackCts = new CancellationTokenSource();
            token = _descriptorFallbackCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DescriptorHandshakeFallbackMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                    CompleteConnectedHandshake(gatt);
            }
            catch (global::System.OperationCanceledException)
            {
            }
        }, token);
    }

    private void CompleteConnectedHandshake(BluetoothGatt? gatt)
    {
        bool notifyConnected = false;
        lock (_gattLock)
        {
            if (_disposed || gatt == null || !ReferenceEquals(_gatt, gatt) || _rxCharacteristic == null)
                return;

            CancelDescriptorFallbackLocked();
            if (Interlocked.Exchange(ref _connectHandshakeDone, 1) == 0)
            {
                _isConnecting = false;
                IsConnected = true;
                notifyConnected = true;
            }
        }

        if (notifyConnected)
        {
            CancelAutoReconnect();
            SignalWriter();
            ConnectionStateChanged?.Invoke(true);
        }
    }

    private static bool WriteWithoutResponse(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] payload)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                int status = gatt.WriteCharacteristic(characteristic, payload, (int)GattWriteType.NoResponse);
                return status == (int)CurrentBluetoothStatusCodes.Success;
            }
            else
            {
#pragma warning disable CA1422
                characteristic.WriteType = GattWriteType.NoResponse;
                characteristic.SetValue(payload);
                return gatt.WriteCharacteristic(characteristic);
#pragma warning restore CA1422
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool EnableTxNotifications(BluetoothGatt gatt, BluetoothGattCharacteristic txCharacteristic)
    {
        try
        {
            gatt.SetCharacteristicNotification(txCharacteristic, enable: true);
            var cccd = txCharacteristic.GetDescriptor(UUID.FromString(TrueGearBlePacketEncoder.ClientCharacteristicConfigUuid.ToString()));
            if (cccd == null) return false;

            byte[] enableValue = BluetoothGattDescriptor.EnableNotificationValue?.ToArray() ?? [0x01, 0x00];
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                return gatt.WriteDescriptor(cccd, enableValue) == (int)CurrentBluetoothStatusCodes.Success;
            }
            else
            {
#pragma warning disable CA1422
                cccd.SetValue(enableValue);
                return gatt.WriteDescriptor(cccd);
#pragma warning restore CA1422
            }
        }
        catch
        {
            // Ignore missing permissions or transient GATT descriptor errors
            return false;
        }
    }

    private void HandleTelemetryBytes(byte[]? value)
    {
        if (value == null || value.Length < TrueGearBlePacketEncoder.PacketLength) return;
        if (TrueGearBlePacketEncoder.TryParseTelemetry(value, out var tel))
        {
            LastTelemetry = tel;
            BatteryLevelPct = tel.MainBatteryPct;
            TelemetryReceived?.Invoke(tel);
        }
    }

    private void EnsureAdapter()
    {
        _bluetoothManager ??= _context.GetSystemService(Context.BluetoothService) as BluetoothManager;
        _adapter ??= _bluetoothManager?.Adapter;
    }

    private sealed class TrueGearScanCallback(AndroidTrueGearBleBridge owner) : ScanCallback
    {
        public override void OnScanResult(ScanCallbackType callbackType, ScanResult? result)
        {
            try
            {
                var device = result?.Device;
                if (device == null) return;
                // Na Quest 3 (Android 12-14) pierwszy pakiet reklamowy często ma nazwę tylko w ScanRecord.DeviceName zanim trafi do device.Name
                string name = string.Empty;
                try { name = device.Name ?? string.Empty; } catch { }
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = result?.ScanRecord?.DeviceName ?? string.Empty;
                }
                if (name.Contains(TrueGearBlePacketEncoder.DeviceNamePrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string addr = device.Address ?? string.Empty;
                    owner.DeviceDiscovered?.Invoke(new DiscoveredBleDevice(name, addr, result?.Rssi ?? -99));

                    if (owner._autoConnectOnScan && !owner.IsConnected)
                    {
                        owner._autoConnectOnScan = false;
                        owner.StopScan();
                        owner.ConnectToDevice(device);
                    }
                }
            }
            catch
            {
                // Brak BLUETOOTH_CONNECT w trakcie skanowania nie może zabić procesu
            }
        }
        public override void OnScanFailed(ScanFailure errorCode)
        {
            owner.StopScan();
            owner.ReportError($"TrueGear BLE scan failed ({errorCode}).");
        }
    }

    private sealed class TrueGearGattCallback(AndroidTrueGearBleBridge owner) : BluetoothGattCallback
    {
        public override void OnConnectionStateChange(BluetoothGatt? gatt, GattStatus status, ProfileState newState)
        {
            if (gatt == null) return;
            try
            {
                if (status == GattStatus.Success && newState == ProfileState.Connected)
                {
                    lock (owner._gattLock)
                    {
                        if (!ReferenceEquals(owner._gatt, gatt))
                        {
                            try { gatt.Close(); } catch { }
                            return;
                        }
                    }
                    gatt.RequestConnectionPriority(GattConnectionPriority.High);
                    gatt.DiscoverServices();
                }
                else
                {
                    string? err = status != GattStatus.Success
                        ? $"TrueGear BLE connection error (GATT status: {status})."
                        : null;
                    owner.HandleGattDisconnected(gatt, allowReconnect: true, errorMessage: err);
                }
            }
            catch (Exception ex)
            {
                owner.HandleGattDisconnected(gatt, allowReconnect: true, errorMessage: $"TrueGear BLE connection error: {ex.Message}");
            }
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, GattStatus status)
        {
            if (gatt == null) return;

            try
            {
                if (status != GattStatus.Success)
                {
                    owner.HandleGattDisconnected(gatt, allowReconnect: true, errorMessage: $"TrueGear BLE service discovery failed ({status}).");
                    return;
                }

                var service = gatt.GetService(UUID.FromString(TrueGearBlePacketEncoder.ServiceUuid.ToString()));
                var rxChar = service?.GetCharacteristic(UUID.FromString(TrueGearBlePacketEncoder.RxCharacteristicUuid.ToString()));
                var txChar = service?.GetCharacteristic(UUID.FromString(TrueGearBlePacketEncoder.TxCharacteristicUuid.ToString()));

                if (rxChar == null)
                {
                    owner.HandleGattDisconnected(gatt, allowReconnect: true, errorMessage: "Connected to TrueGear device, but RX characteristic was not found.");
                    return;
                }

                bool waitDescriptorCallback = false;
                lock (owner._gattLock)
                {
                    if (!ReferenceEquals(owner._gatt, gatt))
                    {
                        try { gatt.Close(); } catch { }
                        return;
                    }

                    owner._rxCharacteristic = rxChar;
                    owner._txCharacteristic = txChar;
                    Interlocked.Exchange(ref owner._connectHandshakeDone, 0);
                }

                if (txChar != null)
                {
                    waitDescriptorCallback = EnableTxNotifications(gatt, txChar);
                }

                if (waitDescriptorCallback)
                {
                    owner.ScheduleDescriptorHandshakeFallback(gatt);
                }
                else
                {
                    owner.CompleteConnectedHandshake(gatt);
                }
            }
            catch (Exception ex)
            {
                owner.HandleGattDisconnected(gatt, allowReconnect: true, errorMessage: $"TrueGear BLE service discovery error: {ex.Message}");
            }
        }

        public override void OnDescriptorWrite(BluetoothGatt? gatt, BluetoothGattDescriptor? descriptor, GattStatus status)
        {
            if (!owner.IsActiveGatt(gatt))
                return;
            owner.CompleteConnectedHandshake(gatt);
        }

        public override void OnCharacteristicChanged(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value)
        {
            if (!owner.IsActiveGatt(gatt))
                return;
            owner.HandleTelemetryBytes(value);
        }

#pragma warning disable CA1422
        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            if (!owner.IsActiveGatt(gatt))
                return;
            owner.HandleTelemetryBytes(characteristic?.GetValue());
        }
#pragma warning restore CA1422
    }

    private bool IsActiveGatt(BluetoothGatt? gatt)
    {
        if (gatt == null)
            return false;

        lock (_gattLock)
        {
            return ReferenceEquals(_gatt, gatt);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyStop();
        Task? pendingWriter = ShutdownAndReturnPendingWriter();
        if (pendingWriter == null || pendingWriter.IsCompleted)
        {
            _wakeSignal.Dispose();
        }
        else
        {
            _ = pendingWriter.ContinueWith(
                static (_, state) =>
                {
                    try { ((SemaphoreSlim)state!).Dispose(); } catch { }
                },
                _wakeSignal,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
