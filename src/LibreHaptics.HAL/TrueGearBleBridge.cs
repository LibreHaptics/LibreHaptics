using System.Diagnostics;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

public sealed record TrueGearBridgeOptions
{
    public double FlowControlMs { get; init; } = TrueGearBlePacketEncoder.MinFlowControlIntervalMs;
    public double RefreshIntervalMs { get; init; } = TrueGearBlePacketEncoder.VibroRefreshIntervalMs;
    public double MinErmHoldMs { get; init; } = TrueGearBlePacketEncoder.MinErmHoldMs;
    public double MinEmsRetriggerMs { get; init; } = 95.0;
    public int EmergencyGapMs { get; init; } = 20;
    public int DisposeEmergencyWaitMs { get; init; } = 85;
    public double WriteTimeoutMs { get; init; } = 120.0;
    public int[] ReconnectDelaysMs { get; init; } = [3_000, 6_000, 12_000];
}

/// <summary>
/// Cross-platform BLE GATT bridge for TrueGear (ME02 + Arm EMS L/R) over
/// <see cref="IBleGattTransport"/> and <see cref="IBleScanner"/>.
/// Preserves v0.5.1 tuning (35 ms flow control, 80 ms refresh, 95 ms ERM hold,
/// hysteresis/cooldown/full-auto EMS gate, fair ERM/EMS alternation, 0x81 telemetry,
/// and EMS-first EmergencyStop serialization).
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

    private readonly IBleGattTransport _transport;
    private readonly IBleScanner _scanner;
    private readonly bool _ownsScanner;
    private readonly bool _ownsTransport;
    private readonly TrueGearBridgeOptions _options;
    private readonly IReadOnlyList<ActuatorDefinition> _topology = DeviceTopologies.CreateTrueGearVest();

    private readonly object _lifecycleLock = new();
    private readonly object _txLock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly ManualResetEventSlim _emergencyCompletedEvent = new(true);

    private readonly float[] _currentMotorGains = new float[40];
    private readonly float[] _lastSentMotorGains = new float[40];
    private readonly Queue<byte[]> _pendingTestFrames = new();

    private CancellationTokenSource? _writerCts;
    private Task? _writerTask;
    private CancellationTokenSource? _reconnectCts;
    private CancellationTokenSource? _connectCts;

    private bool _hasNewMotorData;
    private bool _hasActiveLastSentMotors;
    private bool _pendingZeroAfterHold;
    private bool _pendingForceZeroShake;
    private long _vibroBurstStartTicks;
    private long _lastSendTicks;

    private TxStage _txStage = TxStage.Idle;
    private byte[]? _pendingEmsFrame;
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
    private int _vestIntensityPct = 70;
    private int _emsIntensityPct = 30;
    private int _reconnectAttempts;
    private long _lastScanRequestTicks;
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
                        Array.Clear(_currentMotorGains);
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
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Erm;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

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

        IReadOnlyList<DiscoveredBleDevice> known = _scanner.GetKnownSystemDevices(BleDeviceNameFilters.IsTrueGearName);
        if (known.Count == 0)
            return false;

        DiscoveredBleDevice? match = !string.IsNullOrWhiteSpace(TargetDeviceAddress)
            ? known.FirstOrDefault(d => string.Equals(d.Address.Trim(), TargetDeviceAddress, StringComparison.OrdinalIgnoreCase))
            : known[0];

        if (match == null)
            return false;

        TargetDeviceAddress ??= match.Address.Trim();
        _ = ConnectAsync(match.Address);
        return true;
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
            return true;

        _lastScanRequestTicks = now;

        int clampedTimeout = Math.Clamp(timeoutMs, 2_000, 25_000);
        Action<DiscoveredBleDevice>? autoConnectHandler = null;
        if (autoConnect)
        {
            autoConnectHandler = dev =>
            {
                if (_disposed || IsConnected || _isConnecting || _manualShutdown)
                    return;

                if (!string.IsNullOrWhiteSpace(TargetDeviceAddress) &&
                    !string.Equals(dev.Address.Trim(), TargetDeviceAddress, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _ = ConnectAsync(dev.Address);
            };
            _scanner.DeviceDiscovered += autoConnectHandler;
        }

        try
        {
            await _scanner.StartScanAsync(BleDeviceNameFilters.IsTrueGearName, clampedTimeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            ReportError($"TrueGear BLE scan failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (autoConnectHandler != null)
            {
                _scanner.DeviceDiscovered -= autoConnectHandler;
            }
        }
    }

    public Task StopScanAsync() => _scanner.StopScanAsync();

    public async Task<bool> ConnectAsync(string address, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(address))
            return false;

        string normalized = address.Trim();
        TargetDeviceAddress = normalized;
        _manualShutdown = false;
        CancelReconnectLoop();
        EnsureWriterLoopStarted();

        CancellationTokenSource linkedCts;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return false;

            _connectCts?.Cancel();
            _connectCts?.Dispose();
            _connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts = _connectCts;
            _isConnecting = true;
        }

        try
        {
            await _scanner.StopScanAsync().ConfigureAwait(false);
            bool ok = await _transport.ConnectAsync(normalized, linkedCts.Token).ConfigureAwait(false);
            if (!ok)
            {
                _isConnecting = false;
                return false;
            }

            if (!_transport.HasCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid))
            {
                ReportError($"Connected to {normalized}, but TrueGear RX characteristic was not found.");
                await _transport.DisconnectAsync().ConfigureAwait(false);
                _isConnecting = false;
                return false;
            }

            // Wait for TX notify (0x81 telemetry) CCCD enablement before announcing connected
            if (_transport.HasCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid))
            {
                await _transport
                    .EnableNotificationsAsync(
                        TrueGearBlePacketEncoder.ServiceUuid,
                        TrueGearBlePacketEncoder.TxCharacteristicUuid,
                        linkedCts.Token)
                    .ConfigureAwait(false);
            }

            _reconnectAttempts = 0;
            _isConnecting = false;
            _isConnected = true;
            ConnectionStateChanged?.Invoke(true);
            SignalWriter();
            return true;
        }
        catch (OperationCanceledException)
        {
            _isConnecting = false;
            return false;
        }
        catch (Exception ex)
        {
            _isConnecting = false;
            ReportError($"TrueGear BLE connection to {normalized} failed: {ex.Message}");
            return false;
        }
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
    {
        if (_disposed || !IsConnected || _pendingEmergencyStop)
            return;

        bool shouldWake = false;
        lock (_txLock)
        {
            int torsoCount = Math.Min(40, actuatorGains.Length);
            for (int i = 0; i < torsoCount; i++)
            {
                float gain = float.IsFinite(actuatorGains[i]) ? Math.Clamp(actuatorGains[i], 0f, 1f) : 0f;
                if (gain > _currentMotorGains[i])
                    _currentMotorGains[i] = gain;
            }

            _hasNewMotorData = true;
            shouldWake = true;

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

                if (triggerLeft || triggerRight)
                {
                    float peakArm = MathF.Max(triggerLeft ? leftGain : 0f, triggerRight ? rightGain : 0f);
                    float maxMa = float.IsFinite(validEms.MaxCurrentMa) ? validEms.MaxCurrentMa : 0f;
                    float safetyScale = Math.Clamp(maxMa / 80.0f, 0f, 1f);
                    byte strength = (byte)Math.Clamp((int)MathF.Round(peakArm * safetyScale * 100f), 0, 100);
                    ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength, emsSlider, EmsBasePower);

                    if (current > 0)
                    {
                        double dtMs = Math.Min(triggerLeft ? dtLeftMs : 1000.0, triggerRight ? dtRightMs : 1000.0);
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

                        ushort endMs = dtMs < 150.0 ? (ushort)110 : (ushort)(140 + (strength * 80) / 100);
                        byte startPct = dtMs < 150.0 ? (byte)45 : (byte)35;

                        _pendingEmsFrame = TrueGearBlePacketEncoder.EncodeArmEmsFrame(
                            current,
                            triggerLeft,
                            triggerRight,
                            TrueGearBleEmsType.FadeIn,
                            startMs: 0,
                            endMs: endMs,
                            interval: 2,
                            startPercent: startPct);
                        _txStage = SendWakeBeforeEms ? TxStage.Wake : TxStage.Ems;
                        shouldWake = true;
                    }
                }
            }
            else
            {
                _pendingEmsFrame = null;
                _txStage = TxStage.Idle;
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
    {
        if (!IsConnected || _disposed)
            return;

        byte emsPct = EmsIntensityPct;
        byte[] frame;
        if (emsPct == 0)
        {
            frame = TrueGearBlePacketEncoder.EncodeZeroEmsFrame();
        }
        else
        {
            ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength0To100: 100, emsPct, EmsBasePower);
            ushort endMs = (ushort)Math.Clamp(120 + (emsPct * 130) / 100, 120, 250);
            frame = TrueGearBlePacketEncoder.EncodeArmEmsFrame(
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
            Array.Clear(_currentMotorGains);
            Array.Clear(_lastSentMotorGains);
            _pendingTestFrames.Clear();
            _hasNewMotorData = false;
            _hasActiveLastSentMotors = false;
            _vibroBurstStartTicks = 0;
            _pendingZeroAfterHold = false;
            _pendingForceZeroShake = false;
            _txStage = TxStage.Idle;
            _pendingEmsFrame = null;
            _prevLeftArmGain = 0f;
            _prevRightArmGain = 0f;
            _leftArmGateOpen = false;
            _rightArmGateOpen = false;
            LastSentVibroIntensity = 0;
        }

        if (_transport.IsConnected)
        {
            _emergencyCompletedEvent.Reset();
            _pendingEmergencyStop = true;
            SignalWriter();
        }
        else
        {
            _emergencyCompletedEvent.Set();
        }
    }

    public void Shutdown()
    {
        _manualShutdown = true;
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
        StopWriterLoop();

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

    private void StopWriterLoop()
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

        if (writerTask != null)
        {
            try { writerTask.Wait(350); } catch { }
        }

        cts?.Dispose();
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
                        _pendingEmergencyStop = false;
                        _emergencyCompletedEvent.Set();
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
                                _ = await WritePayloadWithTimeoutAsync(zeroEms, CancellationToken.None).ConfigureAwait(false);
                                _lastSendTicks = Stopwatch.GetTimestamp();
                            }
                        }

                        if (_transport.IsConnected)
                        {
                            try { await Task.Delay(Math.Max(1, _options.EmergencyGapMs), ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (_disposed) { }

                            if (_transport.IsConnected)
                            {
                                _ = await WritePayloadWithTimeoutAsync(zeroVibro, CancellationToken.None).ConfigureAwait(false);
                                _lastSendTicks = Stopwatch.GetTimestamp();
                            }
                        }

                        LastSentVibroIntensity = 0;
                        _pendingEmergencyStop = false;
                        _emergencyCompletedEvent.Set();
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

                // 3. Flow-control (35 ms) / refresh (80 ms) / ERM hold (95 ms) / fair ERM-EMS alternation
                long now = Stopwatch.GetTimestamp();
                double elapsedMs = _lastSendTicks == 0
                    ? _options.RefreshIntervalMs
                    : (now - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;

                if (readyToTx && elapsedMs >= _options.FlowControlMs)
                {
                    byte[]? frameToSend = null;

                    lock (_txLock)
                    {
                        bool vibroChanged = false;
                        bool vibroAllZero = true;
                        double burstElapsedMs = _vibroBurstStartTicks == 0
                            ? _options.MinErmHoldMs
                            : (now - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                        bool ermHoldExpired = burstElapsedMs >= _options.MinErmHoldMs;
                        bool dueToZeroAfterHold = _pendingZeroAfterHold && _hasActiveLastSentMotors && ermHoldExpired;
                        bool forceZeroNow = _pendingForceZeroShake && _hasActiveLastSentMotors;

                        if (_hasNewMotorData || elapsedMs >= _options.RefreshIntervalMs || dueToZeroAfterHold || forceZeroNow)
                        {
                            for (int i = 0; i < 40; i++)
                            {
                                if (MathF.Abs(_currentMotorGains[i] - _lastSentMotorGains[i]) > 0.02f) vibroChanged = true;
                                if (_currentMotorGains[i] > 0.01f) vibroAllZero = false;
                            }
                        }

                        bool deferZeroForErmHold = !forceZeroNow && vibroAllZero && _hasActiveLastSentMotors && !ermHoldExpired;
                        if (deferZeroForErmHold)
                            _pendingZeroAfterHold = true;

                        bool vibroReady = !deferZeroForErmHold &&
                            (forceZeroNow ||
                             ((_hasNewMotorData || elapsedMs >= _options.RefreshIntervalMs || dueToZeroAfterHold) &&
                              (vibroChanged || dueToZeroAfterHold || (!vibroAllZero && elapsedMs >= _options.RefreshIntervalMs))));
                        bool emsReady = _txStage == TxStage.Ems && _pendingEmsFrame != null;

                        if (_txStage == TxStage.Wake)
                        {
                            frameToSend = TrueGearBlePacketEncoder.EncodeWakeFrame();
                            _txStage = TxStage.Ems;
                            _lastTxWasVibro = false;
                        }
                        else if (emsReady && (!vibroReady || vibroAllZero || _lastTxWasVibro))
                        {
                            frameToSend = _pendingEmsFrame;
                            _pendingEmsFrame = null;
                            _txStage = TxStage.Idle;
                            _lastTxWasVibro = false;
                        }
                        else if (_hasNewMotorData || elapsedMs >= _options.RefreshIntervalMs || dueToZeroAfterHold || forceZeroNow)
                        {
                            if (vibroReady)
                            {
                                if (vibroAllZero || forceZeroNow || VestIntensityPct == 0)
                                {
                                    frameToSend = TrueGearBlePacketEncoder.EncodeZeroShakeFrame();
                                    _hasActiveLastSentMotors = false;
                                    _vibroBurstStartTicks = 0;
                                    _pendingZeroAfterHold = false;
                                    _pendingForceZeroShake = false;
                                    _lastTxWasVibro = false;
                                }
                                else
                                {
                                    frameToSend = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(_currentMotorGains, VestIntensityPct);
                                    if (!_hasActiveLastSentMotors)
                                        _vibroBurstStartTicks = now;
                                    _hasActiveLastSentMotors = true;
                                    _pendingZeroAfterHold = false;
                                    _lastTxWasVibro = true;
                                }

                                Array.Copy(_currentMotorGains, _lastSentMotorGains, 40);
                                Array.Clear(_currentMotorGains);
                            }

                            _hasNewMotorData = false;
                        }
                    }

                    if (frameToSend != null)
                    {
                        await SendFrameAsync(frameToSend, ct).ConfigureAwait(false);
                    }
                }

                // 4. Compute exact wait duration (Timeout.Infinite when fully idle)
                bool hasPending;
                bool hasActive;
                double remainingErmHoldMs = 0.0;
                long afterNow = Stopwatch.GetTimestamp();

                lock (_txLock)
                {
                    hasPending = _hasNewMotorData || _txStage != TxStage.Idle || _pendingTestFrames.Count > 0 || _pendingForceZeroShake;
                    hasActive = _hasActiveLastSentMotors;
                    if (hasActive && _pendingZeroAfterHold && _vibroBurstStartTicks != 0)
                    {
                        double elapsedHold = (afterNow - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                        remainingErmHoldMs = Math.Max(0.0, _options.MinErmHoldMs - elapsedHold);
                        if (remainingErmHoldMs <= 0.0)
                            hasPending = true;
                    }
                }

                double elapsedAfterMs = _lastSendTicks == 0
                    ? _options.RefreshIntervalMs
                    : (afterNow - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;

                int waitMs = BleWriterSchedule.ComputeTrueGearWaitMs(
                    isConnected: _isConnected && _transport.IsConnected,
                    hasPendingDataOrEms: hasPending,
                    hasActiveLastSentMotors: hasActive,
                    elapsedSinceSendMs: elapsedAfterMs,
                    minFlowControlMs: _options.FlowControlMs,
                    refreshIntervalMs: _options.RefreshIntervalMs,
                    remainingErmHoldMs: remainingErmHoldMs);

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

    private async Task SendFrameAsync(byte[] frame, CancellationToken ct)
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
    }

    private async Task<bool> WritePayloadWithTimeoutAsync(byte[] payload, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter((int)Math.Ceiling(Math.Max(20.0, _options.WriteTimeoutMs)));
            return await _transport
                .WriteWithoutResponseAsync(
                    TrueGearBlePacketEncoder.ServiceUuid,
                    TrueGearBlePacketEncoder.RxCharacteristicUuid,
                    payload.AsMemory(),
                    timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            return false;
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
        _emergencyCompletedEvent.Set();
        HasBatteryReading = false;
        BatteryLevelPct = 0;
        LastSentVibroIntensity = 0;
        LeftArmEmsConnected = false;
        LeftArmBatteryPct = 0;
        RightArmEmsConnected = false;
        RightArmBatteryPct = 0;

        lock (_txLock)
        {
            Array.Clear(_currentMotorGains);
            Array.Clear(_lastSentMotorGains);
            _pendingTestFrames.Clear();
            _hasNewMotorData = false;
            _hasActiveLastSentMotors = false;
            _vibroBurstStartTicks = 0;
            _pendingZeroAfterHold = false;
            _pendingForceZeroShake = false;
            _txStage = TxStage.Idle;
            _pendingEmsFrame = null;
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
        if (delays == null || delays.Length == 0)
            return;

        int attemptIndex = Interlocked.Increment(ref _reconnectAttempts) - 1;
        if (attemptIndex < 0 || attemptIndex >= delays.Length)
            return;

        int delayMs = Math.Max(1, delays[attemptIndex]);
        string? target = TargetDeviceAddress;
        if (string.IsNullOrWhiteSpace(target))
            return;

        CancelReconnectLoop();
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
                if (!_manualShutdown && !_disposed && !IsConnected)
                {
                    await ConnectAsync(target, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CancelReconnectLoop()
    {
        var cts = Interlocked.Exchange(ref _reconnectCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void CancelConnectAttempt()
    {
        var cts = Interlocked.Exchange(ref _connectCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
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
        if (BleDeviceNameFilters.IsTrueGearName(device.Name))
        {
            DeviceDiscovered?.Invoke(device);
        }
    }

    private void OnScannerStateChanged(bool scanning) => ScanningStateChanged?.Invoke(scanning);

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

        Shutdown();

        _transport.ConnectionStateChanged -= OnTransportConnectionStateChanged;
        _transport.CharacteristicNotificationReceived -= OnCharacteristicNotification;
        _transport.TransportError -= OnTransportError;
        _scanner.DeviceDiscovered -= OnScannerDeviceDiscovered;
        _scanner.ScanningStateChanged -= OnScannerStateChanged;

        if (_ownsTransport)
            _transport.Dispose();
        if (_ownsScanner)
            _scanner.Dispose();

        _wakeSignal.Dispose();
        _emergencyCompletedEvent.Dispose();
    }
}
