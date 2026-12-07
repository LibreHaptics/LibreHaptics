using System.Diagnostics;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Java.Util;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL.Android;

/// <summary>
/// Natywny sterownik Bluetooth LE dla kamizelki TrueGear (ME02 / Nordic UART Service) na Meta Horizon OS (Android 12–14).
/// Zgodny ze zweryfikowanym protokołem TrueGear BLE (`dokumentacja TrueGear.md` v2.1 + TrueShifter V3.2):
/// - Skanowanie BLE z filtrem nazwy "Truegear" (case-insensitive) i opcjonalnym auto-łączeniem,
/// - Włączenie Notify + CCCD (0x01, 0x00) na TX (...0003) bez handshake'a ➔ cykliczna telemetria baterii i opasek EMS (`0x81`),
/// - Sprawiedliwa naprzemienność TX (opcjonalny TX_WAKE + synchronizacja rozruchu ERM `0x01` z EMS `0x12`, Flow Control 35 ms, odświeżanie 80 ms, aktywne zerowanie `EncodeZeroShakeFrame`),
/// - Pełna obsługa ramek wibracji `0x01` (40 silników w 1 ramce 20B) oraz EMS opasek ramion `0x12` (Fade-In, bmp_a=0xF000 / bmp_b=0xF000).
/// </summary>
public sealed class AndroidTrueGearBleBridge : IHardwareBridge
{
    public const int DefaultScanTimeoutMs = 15_000; // Auto-stop gdy kamizelka jest wyłączona lub poza zasięgiem
    private const long MinFlowControlTicks = TimeSpan.TicksPerMillisecond * TrueGearBlePacketEncoder.MinFlowControlIntervalMs; // 35 ms
    private const long RefreshIntervalTicks = TimeSpan.TicksPerMillisecond * TrueGearBlePacketEncoder.VibroRefreshIntervalMs;  // 80 ms
    private const double MinEmsRetriggerMs = 95.0; // Minimalny odstęp między kolejnymi ramkami 0x12, aby nie zagłodzić wibracji 0x01

    private enum TxStage { Idle, Wake, Ems }

    private readonly Context _context;
    private readonly IReadOnlyList<ActuatorDefinition> _topology = DeviceTopologies.CreateTrueGearVest();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _gattLock = new();
    private readonly object _txLock = new();
    private readonly object _scanLock = new();
    private readonly object _writerLifecycleLock = new();

    private readonly float[] _currentMotorGains = new float[40];
    private readonly float[] _lastSentMotorGains = new float[40];
    private bool _hasNewMotorData;
    private bool _hasActiveLastSentMotors;
    private bool _lastTxWasVibro;
    private TxStage _txStage = TxStage.Idle;
    private byte[]? _pendingEmsFrame;

    private BluetoothManager? _bluetoothManager;
    private BluetoothAdapter? _adapter;
    private BluetoothLeScanner? _scanner;
    private BluetoothGatt? _gatt;
    private BluetoothGattCharacteristic? _rxCharacteristic;
    private BluetoothGattCharacteristic? _txCharacteristic;
    private TrueGearGattCallback? _gattCallback;
    private TrueGearScanCallback? _scanCallback;
    private CancellationTokenSource? _scanTimeoutCts;
    private CancellationTokenSource? _writerCts;
    private Task? _writerTask;

    private long _lastSendTicks;
    private long _vibroBurstStartTicks;
    private bool _pendingZeroAfterHold;
    private long _lastArmLeftTicks;
    private long _lastArmRightTicks;
    private float _prevLeftArmGain;
    private float _prevRightArmGain;
    private bool _leftArmGateOpen;
    private bool _rightArmGateOpen;
    private long _lastScanStartTicks;
    private bool _autoConnectOnScan;
    private volatile bool _isScanning;
    private bool _disposed;

    public byte VestIntensityPct { get; set; } = 70;
    public byte EmsIntensityPct { get; set; } = 30;
    public byte EmsBasePower { get; set; } = 2;
    public bool SendWakeBeforeEms { get; set; } = false;
    public TrueGearTelemetry? LastTelemetry { get; private set; }

    public string BridgeId => "lh.bridge.truegear.ble.android";
    public string DeviceName => "TrueGear Vest (BLE Native)";
    public SupportedModalities Modalities => SupportedModalities.Vibration | SupportedModalities.EMS;
    public bool IsConnected { get; private set; }
    public bool IsScanning => _isScanning;
    public byte BatteryLevelPct { get; private set; } = 100;
    public byte LastSentVibroIntensity { get; private set; }

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<TrueGearTelemetry>? TelemetryReceived;
    public event Action<bool>? ScanStateChanged;

    public AndroidTrueGearBleBridge(Context context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Erm;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    /// <summary>
    /// Próbuje połączyć się bezpośrednio z kamizelką TrueGear sparowaną lub połączoną w systemowym menu Bluetooth Androida
    /// (`BondedDevices` oraz `GetConnectedDevices(ProfileType.Gatt)`), bez użycia skanera BLE i bez wymogu GPS/Lokalizacji.
    /// </summary>
    public bool TryConnectFromSystemBluetooth()
    {
        if (IsConnected) return true;

        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return false;

            // 1. Sprawdź urządzenia aktualnie połączone na poziomie profilu GATT w systemie Android
            var gattDevices = _bluetoothManager?.GetConnectedDevices(ProfileType.Gatt);
            if (gattDevices != null)
            {
                foreach (var dev in gattDevices)
                {
                    string name = dev?.Name ?? string.Empty;
                    if (dev != null && name.Contains(TrueGearBlePacketEncoder.DeviceNamePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        StopScan();
                        return ConnectToDevice(dev);
                    }
                }
            }

            // 2. Sprawdź urządzenia sparowane w systemowym menu Bluetooth Androida (BondedDevices)
            var bonded = _adapter.BondedDevices;
            if (bonded != null)
            {
                foreach (var dev in bonded)
                {
                    string name = dev?.Name ?? string.Empty;
                    if (dev != null && name.Contains(TrueGearBlePacketEncoder.DeviceNamePrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        StopScan();
                        return ConnectToDevice(dev);
                    }
                }
            }
        }
        catch
        {
            // Ignorujemy brak uprawnień na emulatorach
        }

        return false;
    }

    /// <summary>
    /// Łączy z kamizelką TrueGear: najpierw sprawdza urządzenia sparowane w systemie,
    /// a jeśli nie znaleziono — uruchamia ograniczone czasowo skanowanie BLE LowLatency.
    /// </summary>
    public void StartScan(bool autoConnect = true, bool forceRestart = false, int timeoutMs = DefaultScanTimeoutMs)
    {
        if (_disposed) return;
        try
        {
            if (autoConnect && TryConnectFromSystemBluetooth())
            {
                return;
            }

            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return;

            // Ochrona przed błędem Androida "scanning too frequently" (max 5 skanów / 30 s)
            long now = Stopwatch.GetTimestamp();
            double sinceLastScanSec = _lastScanStartTicks == 0
                ? 999.0
                : (now - _lastScanStartTicks) / (double)Stopwatch.Frequency;
            double minIntervalSec = forceRestart ? 1.2 : 4.5;
            if (sinceLastScanSec < minIntervalSec)
            {
                _autoConnectOnScan = autoConnect;
                return;
            }

            _scanner = _adapter.BluetoothLeScanner;
            if (_scanner == null) return;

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
                catch (OperationCanceledException)
                {
                }
            });
        }
        catch
        {
            // Brak uprawnień BLUETOOTH_SCAN lub brak modułu BLE (np. emulator/Waydroid)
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

    private bool ConnectToDevice(BluetoothDevice device)
    {
        StopScan();
        try
        {
            BluetoothGatt? gatt;
            lock (_gattLock)
            {
                _gatt?.Close();
                _gattCallback = new TrueGearGattCallback(this);
                _gatt = device.ConnectGatt(_context, autoConnect: false, _gattCallback, BluetoothTransports.Le);
                gatt = _gatt;
            }

            if (gatt != null)
            {
                StartWriterLoop();
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public void Shutdown()
    {
        StopScan();
        StopWriterLoop();

        lock (_gattLock)
        {
            IsConnected = false;
            LastSentVibroIntensity = 0;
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
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
    {
        if (!IsConnected || _disposed || _rxCharacteristic == null) return;

        bool shouldWake = false;
        lock (_txLock)
        {
            // Gdy poprzednie okno zostało już ocenione, zerujemy bufor przed kolejnym szczytem Peak-Hold
            if (!_hasNewMotorData)
            {
                Array.Clear(_currentMotorGains);
            }

            // Peak-Hold Latch: zachowujemy szczytową amplitudę każdego silnika pomiędzy kolejnymi oknami wysyłki BLE (35 ms),
            // aby krótkie impulsy (np. strzał 30-50 ms) nie wygasły przed otwarciem okna Flow Control.
            int motorCount = Math.Min(40, actuatorGains.Length);
            bool incomingNonZero = false;
            for (int i = 0; i < motorCount; i++)
            {
                float g = float.IsFinite(actuatorGains[i]) ? Math.Clamp(actuatorGains[i], 0f, 1f) : 0f;
                if (g > 0.01f) incomingNonZero = true;
                if (g > _currentMotorGains[i])
                    _currentMotorGains[i] = g;
            }
            if (incomingNonZero || (_hasActiveLastSentMotors && !_pendingZeroAfterHold))
            {
                _hasNewMotorData = true;
                shouldWake = true;
            }

            // Kolejkowanie ramki EMS ramion (Fade-In 0x12) wyłącznie na zboczu narastającym / po cooldownie,
            // aby pętla DSP (500 Hz / co 2 ms) nie zagładzała ramek wibracji torsu (0x01) w kolejce BLE (35 ms).
            float leftGain = actuatorGains.Length > 40 && float.IsFinite(actuatorGains[40])
                ? Math.Clamp(actuatorGains[40], 0f, 1f)
                : 0f;
            float rightGain = actuatorGains.Length > 41 && float.IsFinite(actuatorGains[41])
                ? Math.Clamp(actuatorGains[41], 0f, 1f)
                : 0f;
            if (leftGain <= 0.03f) _leftArmGateOpen = false;
            if (rightGain <= 0.03f) _rightArmGateOpen = false;

            if (ems is { Enabled: true } validEms && EmsIntensityPct > 0)
            {
                long now = Stopwatch.GetTimestamp();
                double dtLeftMs = _lastArmLeftTicks == 0 ? 1000.0 : (now - _lastArmLeftTicks) * 1000.0 / Stopwatch.Frequency;
                double dtRightMs = _lastArmRightTicks == 0 ? 1000.0 : (now - _lastArmRightTicks) * 1000.0 / Stopwatch.Frequency;

                bool leftEdge = leftGain > 0.05f && (!_leftArmGateOpen || leftGain > _prevLeftArmGain + 0.18f);
                bool rightEdge = rightGain > 0.05f && (!_rightArmGateOpen || rightGain > _prevRightArmGain + 0.18f);

                bool triggerLeft = leftEdge && dtLeftMs >= MinEmsRetriggerMs;
                bool triggerRight = rightEdge && dtRightMs >= MinEmsRetriggerMs;

                if (triggerLeft || triggerRight)
                {
                    float peakArm = MathF.Max(triggerLeft ? leftGain : 0f, triggerRight ? rightGain : 0f);
                    float maxMa = float.IsFinite(validEms.MaxCurrentMa) ? validEms.MaxCurrentMa : 0f;
                    float safetyScale = Math.Clamp(maxMa / 80.0f, 0f, 1f);
                    byte strength = (byte)Math.Clamp((int)MathF.Round(peakArm * safetyScale * 100f), 0, 100);
                    ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength, EmsIntensityPct, EmsBasePower);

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

                        // Detekcja ognia ciągłego (Full-Auto dt < 150 ms) jak w TrueShifter V3.2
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
                WriteWithoutResponse(_gatt, _rxCharacteristic, frame);
                if (frame.Length >= 10 && frame[3] == TrueGearBlePacketEncoder.ActionTypeShake)
                {
                    LastSentVibroIntensity = frame[9];
                }
            }
        }
    }

    public void SendTestEmsBothArms()
    {
        if (!IsConnected || _rxCharacteristic == null) return;
        if (EmsIntensityPct == 0)
        {
            lock (_gattLock)
            {
                if (_gatt != null && _rxCharacteristic != null)
                    WriteWithoutResponse(_gatt, _rxCharacteristic, TrueGearBlePacketEncoder.EncodeZeroEmsFrame());
            }
            return;
        }

        // Modulacja zarówno natężenia prądu (CalculateEmsCurrent), jak i szerokości okna impulsu (120..250 ms) suwakiem EmsIntensityPct
        ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength0To100: 100, EmsIntensityPct, EmsBasePower);
        ushort endMs = (ushort)Math.Clamp(120 + (EmsIntensityPct * 130) / 100, 120, 250);
        byte[] frame = TrueGearBlePacketEncoder.EncodeArmEmsFrame(
            current, leftArm: true, rightArm: true, TrueGearBleEmsType.FadeIn, 0, endMs, interval: 2, startPercent: 35);

        lock (_gattLock)
        {
            if (_gatt != null && _rxCharacteristic != null)
            {
                WriteWithoutResponse(_gatt, _rxCharacteristic, frame);
                if (frame.Length >= 10 && frame[3] == TrueGearBlePacketEncoder.ActionTypeShake)
                {
                    LastSentVibroIntensity = frame[9];
                }
            }
        }
    }

    public void EmergencyStop()
    {
        lock (_txLock)
        {
            Array.Clear(_currentMotorGains);
            Array.Clear(_lastSentMotorGains);
            _hasNewMotorData = false;
            _hasActiveLastSentMotors = false;
            _vibroBurstStartTicks = 0;
            _pendingZeroAfterHold = false;
            _txStage = TxStage.Idle;
            _pendingEmsFrame = null;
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

                            lock (_txLock)
                            {
                                bool vibroChanged = false;
                                bool vibroAllZero = true;
                                double burstElapsedMs = _vibroBurstStartTicks == 0
                                    ? TrueGearBlePacketEncoder.MinErmHoldMs
                                    : (now - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                                bool ermHoldExpired = burstElapsedMs >= TrueGearBlePacketEncoder.MinErmHoldMs;
                                bool dueToZeroAfterHold = _pendingZeroAfterHold && _hasActiveLastSentMotors && ermHoldExpired;

                                if (_hasNewMotorData || elapsedTicks >= RefreshIntervalTicks || dueToZeroAfterHold)
                                {
                                    for (int i = 0; i < 40; i++)
                                    {
                                        if (MathF.Abs(_currentMotorGains[i] - _lastSentMotorGains[i]) > 0.02f) vibroChanged = true;
                                        if (_currentMotorGains[i] > 0.01f) vibroAllZero = false;
                                    }
                                }

                                // Ochrona rozruchu wirników ERM (MinErmHoldMs = 95 ms): nie wysyłamy ramki zerującej
                                // przed upływem 95 ms od startu serii wibracji, aby krótkie impulsy (50-70 ms) były wyraźne.
                                bool deferZeroForErmHold = vibroAllZero && _hasActiveLastSentMotors && !ermHoldExpired;
                                if (deferZeroForErmHold)
                                {
                                    _pendingZeroAfterHold = true;
                                }

                                bool vibroReady = !deferZeroForErmHold &&
                                                  ((_hasNewMotorData || elapsedTicks >= RefreshIntervalTicks || dueToZeroAfterHold) &&
                                                   (vibroChanged || dueToZeroAfterHold || (!vibroAllZero && elapsedTicks >= RefreshIntervalTicks)));
                                bool emsReady = _txStage == TxStage.Ems && _pendingEmsFrame != null;

                                if (_txStage == TxStage.Wake)
                                {
                                    frameToSend = TrueGearBlePacketEncoder.EncodeWakeFrame();
                                    _txStage = TxStage.Ems;
                                    _lastTxWasVibro = false;
                                }
                                // Sprawiedliwa naprzemienność ERM/EMS: przy świeżym strzale ze stanu spoczynku
                                // wysyłamy najpierw wibrację ERM (rozkręcenie wirnika trwa ~35 ms), a w kolejnym slocie
                                // (t + 35 ms) ramkę EMS — dzięki temu impuls elektryczny i odrzut torsu docierają synchronicznie.
                                // Podczas ciągłych wibracji (_lastTxWasVibro == true) EMS ma pierwszeństwo i nigdy nie jest zagłodzony.
                                else if (emsReady && (!vibroReady || vibroAllZero || _lastTxWasVibro))
                                {
                                    frameToSend = _pendingEmsFrame;
                                    _pendingEmsFrame = null;
                                    _txStage = TxStage.Idle;
                                    _lastTxWasVibro = false;
                                }
                                else if (_hasNewMotorData || elapsedTicks >= RefreshIntervalTicks || dueToZeroAfterHold)
                                {
                                    if (vibroReady)
                                    {
                                        if (vibroAllZero)
                                        {
                                            frameToSend = TrueGearBlePacketEncoder.EncodeZeroShakeFrame();
                                            _hasActiveLastSentMotors = false;
                                            _vibroBurstStartTicks = 0;
                                            _pendingZeroAfterHold = false;
                                            _lastTxWasVibro = false;
                                        }
                                        else
                                        {
                                            frameToSend = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(_currentMotorGains, VestIntensityPct);
                                            if (!_hasActiveLastSentMotors)
                                            {
                                                _vibroBurstStartTicks = now;
                                            }
                                            _hasActiveLastSentMotors = true;
                                            _pendingZeroAfterHold = false;
                                            _lastTxWasVibro = true;
                                        }
                                        Array.Copy(_currentMotorGains, _lastSentMotorGains, 40);
                                        // Po faktycznej wysyłce zerujemy bufor Peak-Hold pod kolejne okno
                                        Array.Clear(_currentMotorGains);
                                    }
                                    _hasNewMotorData = false;
                                }
                            }

                            if (frameToSend != null)
                            {
                                lock (_gattLock)
                                {
                                    if (_gatt != null && _rxCharacteristic != null && IsConnected)
                                    {
                                        WriteWithoutResponse(_gatt, _rxCharacteristic, frameToSend);
                                        _lastSendTicks = Stopwatch.GetTimestamp();
                                        if (frameToSend.Length >= 10 && frameToSend[3] == TrueGearBlePacketEncoder.ActionTypeShake)
                                        {
                                            LastSentVibroIntensity = frameToSend[9];
                                        }
                                    }
                                }
                            }
                        }

                        bool hasPending;
                        bool hasActive;
                        double remainingErmHoldMs = 0.0;
                        long afterNow = Stopwatch.GetTimestamp();
                        lock (_txLock)
                        {
                            hasPending = _hasNewMotorData || _txStage != TxStage.Idle;
                            hasActive = _hasActiveLastSentMotors;
                            if (hasActive && _pendingZeroAfterHold && _vibroBurstStartTicks != 0)
                            {
                                double elapsedHold = (afterNow - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                                remainingErmHoldMs = Math.Max(0.0, TrueGearBlePacketEncoder.MinErmHoldMs - elapsedHold);
                                if (remainingErmHoldMs <= 0.0)
                                {
                                    hasPending = true;
                                }
                            }
                        }

                        double elapsedAfterMs = _lastSendTicks == 0
                            ? TrueGearBlePacketEncoder.VibroRefreshIntervalMs
                            : (afterNow - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;

                        int waitMs = BleWriterSchedule.ComputeTrueGearWaitMs(
                            isConnected: IsConnected && _rxCharacteristic != null,
                            hasPendingDataOrEms: hasPending,
                            hasActiveLastSentMotors: hasActive,
                            elapsedSinceSendMs: elapsedAfterMs,
                            remainingErmHoldMs: remainingErmHoldMs);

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

    private void StopWriterLoop()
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
        try { task?.Wait(250); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private void HandleGattDisconnected(BluetoothGatt? gatt)
    {
        lock (_gattLock)
        {
            if (gatt != null && !ReferenceEquals(_gatt, gatt))
            {
                // Spóźniony callback starego uchwytu GATT — zamykamy go bez naruszania aktywnego połączenia
                try { gatt.Close(); } catch { }
                return;
            }

            IsConnected = false;
            LastSentVibroIntensity = 0;
            _rxCharacteristic = null;
            _txCharacteristic = null;
            if (gatt != null)
            {
                try { gatt.Close(); } catch { }
                _gatt = null;
            }
        }

        lock (_txLock)
        {
            Array.Clear(_currentMotorGains);
            Array.Clear(_lastSentMotorGains);
            _hasNewMotorData = false;
            _hasActiveLastSentMotors = false;
            _vibroBurstStartTicks = 0;
            _pendingZeroAfterHold = false;
            _txStage = TxStage.Idle;
            _pendingEmsFrame = null;
            _prevLeftArmGain = 0f;
            _prevRightArmGain = 0f;
            _leftArmGateOpen = false;
            _rightArmGateOpen = false;
        }

        StopWriterLoop();
        ConnectionStateChanged?.Invoke(false);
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

    private static void EnableTxNotifications(BluetoothGatt gatt, BluetoothGattCharacteristic txCharacteristic)
    {
        try
        {
            gatt.SetCharacteristicNotification(txCharacteristic, enable: true);
            var cccd = txCharacteristic.GetDescriptor(UUID.FromString(TrueGearBlePacketEncoder.ClientCharacteristicConfigUuid.ToString()));
            if (cccd == null) return;

            byte[] enableValue = BluetoothGattDescriptor.EnableNotificationValue?.ToArray() ?? [0x01, 0x00];
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                gatt.WriteDescriptor(cccd, enableValue);
            }
            else
            {
#pragma warning disable CA1422
                cccd.SetValue(enableValue);
                gatt.WriteDescriptor(cccd);
#pragma warning restore CA1422
            }
        }
        catch
        {
            // Ignorujemy brak uprawnień lub chwilowy błąd deskryptora GATT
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
    }

    private sealed class TrueGearGattCallback(AndroidTrueGearBleBridge owner) : BluetoothGattCallback
    {
        public override void OnConnectionStateChange(BluetoothGatt? gatt, GattStatus status, ProfileState newState)
        {
            if (gatt == null) return;
            try
            {
                if (newState == ProfileState.Connected)
                {
                    gatt.RequestConnectionPriority(GattConnectionPriority.High);
                    gatt.DiscoverServices();
                }
                else if (newState == ProfileState.Disconnected)
                {
                    owner.HandleGattDisconnected(gatt);
                }
            }
            catch
            {
                owner.HandleGattDisconnected(gatt);
            }
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, GattStatus status)
        {
            if (gatt == null || status != GattStatus.Success) return;

            try
            {
                var service = gatt.GetService(UUID.FromString(TrueGearBlePacketEncoder.ServiceUuid.ToString()));
                var rxChar = service?.GetCharacteristic(UUID.FromString(TrueGearBlePacketEncoder.RxCharacteristicUuid.ToString()));
                var txChar = service?.GetCharacteristic(UUID.FromString(TrueGearBlePacketEncoder.TxCharacteristicUuid.ToString()));

                if (rxChar != null)
                {
                    owner._rxCharacteristic = rxChar;
                    owner._txCharacteristic = txChar;
                    if (txChar != null)
                    {
                        EnableTxNotifications(gatt, txChar);
                    }
                    owner.IsConnected = true;
                    owner.SignalWriter();
                    owner.ConnectionStateChanged?.Invoke(true);
                }
            }
            catch
            {
                // Izolacja wyjątków GATT/SecurityException
            }
        }

        public override void OnCharacteristicChanged(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value)
        {
            owner.HandleTelemetryBytes(value);
        }

#pragma warning disable CA1422
        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            owner.HandleTelemetryBytes(characteristic?.GetValue());
        }
#pragma warning restore CA1422
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyStop();
        Shutdown();
        _wakeSignal.Dispose();
    }
}
