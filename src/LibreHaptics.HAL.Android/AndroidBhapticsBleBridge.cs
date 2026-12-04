using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Serialization;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.OS;
using Java.Util;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL.Android;

/// <summary>
/// Informacja o wykrytym urządzeniu BLE bHaptics podczas skanowania.
/// </summary>
public sealed record DiscoveredBleDevice(string Name, string Address, int Rssi)
{
    [JsonIgnore]
    public string SignalLabel => Rssi > -99 ? $"{Rssi} dBm" : string.Empty;

    [JsonIgnore]
    public bool IsTactosy => AndroidBhapticsBleBridge.IsTactosyDeviceName(Name);

    public override string ToString() =>
        Rssi > -99 ? $"{Name} · {Address} ({Rssi} dBm)" : $"{Name} · {Address}";
}

/// <summary>
/// Natywny sterownik Bluetooth Low Energy dla Meta Horizon OS (Android 12–14 ARM64),
/// obsługujący kamizelki bHaptics TactSuit X40/X16 oraz opaski Tactosy.
/// Wymusza GattConnectionPriority.High (~11–15 ms) i throttling kolejki zapisu GATT.
/// </summary>
public sealed class AndroidBhapticsBleBridge : IHardwareBridge
{
    public const int DefaultScanTimeoutMs = 12_000; // Poniżej progu Androida 30 s dla "Unoptimized Bluetooth Scan"
    private const double MinBleFrameIntervalMs = 12.0; // ~83 Hz dopasowane do interwału BLE High (~11.25–15 ms)
    private const double BatteryPollFallbackIntervalMs = 15_000.0; // Odczyt baterii BLE co 15 s gdy brak CCCD Notify
    private const double BatteryPollNotifyFallbackIntervalMs = 60_000.0; // Rzadki zapasowy odczyt co 60 s gdy działa Notify

    private readonly Context _context;
    private readonly BhapticsBlePacketEncoder _encoder;
    private readonly IReadOnlyList<ActuatorDefinition> _topology;
    private readonly PeakHoldFrameLatch _latch;
    private readonly float[] _writerGainsScratch;
    private readonly ConcurrentQueue<byte[]> _writeQueue = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _gattLock = new();
    private readonly object _scanLock = new();
    private readonly object _writerLifecycleLock = new();

    private BluetoothManager? _bluetoothManager;
    private BluetoothAdapter? _adapter;
    private BluetoothLeScanner? _scanner;
    private BluetoothGatt? _gatt;
    private BluetoothGattCharacteristic? _txCharacteristic;
    private BluetoothGattCharacteristic? _batteryCharacteristic;
    private BleGattCallback? _gattCallback;
    private BleScanCallback? _scanCallback;
    private CancellationTokenSource? _scanTimeoutCts;
    private CancellationTokenSource? _writerCts;
    private Task? _writerTask;

    private volatile bool _isScanning;
    private volatile bool _isWriting;
    private volatile bool _batteryNotifyEnabled;
    private long _lastWriteStartTicks;
    private long _lastBatteryPollTicks;
    private bool _disposed;

    public string TargetDeviceAddress { get; set; }
    public BhapticsDeviceModel DeviceModel => _encoder.Model;

    public string BridgeId => $"lh.bridge.bhaptics.ble.{DeviceModel.ToString().ToLowerInvariant()}";
    public string DeviceName => $"bHaptics BLE ({DeviceModel})";
    public SupportedModalities Modalities => SupportedModalities.Vibration;
    public bool IsConnected { get; private set; }
    public bool IsScanning => _isScanning;
    public byte BatteryLevelPct { get; private set; }
    public bool HasBatteryReading { get; private set; }

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<byte>? BatteryLevelChanged;
    public event Action<bool>? ScanStateChanged;

    public static bool IsTactosyDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("Tactosy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TactSleeve", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arm", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hand", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Foot", StringComparison.OrdinalIgnoreCase);
    }

    public AndroidBhapticsBleBridge(
        Context context,
        string targetDeviceAddress = "",
        BhapticsDeviceModel model = BhapticsDeviceModel.TactSuitX40,
        BhapticsGattProfile? gattProfile = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        TargetDeviceAddress = targetDeviceAddress;
        _encoder = new BhapticsBlePacketEncoder(model, gattProfile);
        _topology = model switch
        {
            BhapticsDeviceModel.TactSuitX16 => DeviceTopologies.CreateBhapticsX16(),
            BhapticsDeviceModel.TactosyArmLeft or BhapticsDeviceModel.TactosyArm => DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true),
            BhapticsDeviceModel.TactosyArmRight => DeviceTopologies.CreateBhapticsTactosyArm(isLeft: false),
            _ => DeviceTopologies.CreateBhapticsX40()
        };
        _latch = new PeakHoldFrameLatch(_topology.Count, MinBleFrameIntervalMs);
        _writerGainsScratch = new float[_topology.Count];
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Erm;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    public void StartScan(int timeoutMs = DefaultScanTimeoutMs)
    {
        if (_disposed) return;
        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return;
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

                _scanCallback ??= new BleScanCallback(this);
                try { _scanner.StopScan(_scanCallback); } catch { }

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
        catch
        {
            // Brak uprawnień BLUETOOTH_SCAN lub niedostępny stos BLE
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
        if (string.IsNullOrWhiteSpace(TargetDeviceAddress)) return false;

        StopScan();
        StopWriterLoop();

        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return false;

            var device = _adapter.GetRemoteDevice(TargetDeviceAddress.Trim().ToUpperInvariant());
            if (device == null) return false;

            BluetoothGatt? gatt;
            lock (_gattLock)
            {
                try { _gatt?.Close(); } catch { }
                _isWriting = false;
                _gattCallback = new BleGattCallback(this);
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
            // Nieprawidłowy adres MAC lub brak uprawnień BLUETOOTH_CONNECT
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
            _isWriting = false;
            _batteryNotifyEnabled = false;
            HasBatteryReading = false;
            BatteryLevelPct = 0;
            _txCharacteristic = null;
            _batteryCharacteristic = null;
            _latch.Reset();
            while (_writeQueue.TryDequeue(out _)) { }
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
        if (!IsConnected || _disposed || _txCharacteristic == null) return;

        // Peak-Hold Latch: kumulujemy szczyty między oknami BLE (~12 ms), opróżniane przez wątek StartWriterLoop
        _latch.Latch(actuatorGains, ems);
        SignalWriter();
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

    public void EmergencyStop()
    {
        _latch.Reset();
        while (_writeQueue.TryDequeue(out _)) { }

        var zeroPackets = _encoder.EncodeZeroFrame();
        lock (_gattLock)
        {
            if (_gatt == null || _txCharacteristic == null) return;
            foreach (var pkt in zeroPackets)
            {
                WriteGattPacketImmediate(_gatt, _txCharacteristic, pkt);
            }
        }
    }

    private void StartWriterLoop()
    {
        StopWriterLoop();

        lock (_writerLifecycleLock)
        {
            _writerCts = new CancellationTokenSource();
            var ct = _writerCts.Token;
            _writerTask = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            long nowTicks = Stopwatch.GetTimestamp();
                            bool readyToTx = IsConnected && _txCharacteristic != null;

                            if (readyToTx &&
                                _latch.TryConsumeReadyFrame(nowTicks, _writerGainsScratch, out _, out bool isAllZero))
                            {
                                if (_writeQueue.Count > 6)
                                {
                                    while (_writeQueue.TryDequeue(out _)) { }
                                }

                                var packets = isAllZero
                                    ? _encoder.EncodeZeroFrame()
                                    : _encoder.EncodeFrame(_writerGainsScratch);
                                foreach (var p in packets)
                                {
                                    _writeQueue.Enqueue(p);
                                }
                            }

                            double writeElapsedMs = _isWriting && _lastWriteStartTicks != 0
                                ? (nowTicks - _lastWriteStartTicks) * 1000.0 / Stopwatch.Frequency
                                : 0.0;
                            if (_isWriting && writeElapsedMs >= BleWriterSchedule.DefaultBhapticsWriteTimeoutMs)
                            {
                                _isWriting = false;
                                writeElapsedMs = 0.0;
                            }

                            if (!_isWriting && _writeQueue.TryDequeue(out var pkt))
                            {
                                lock (_gattLock)
                                {
                                    if (_gatt != null && _txCharacteristic != null && IsConnected)
                                    {
                                        _isWriting = true;
                                        _lastWriteStartTicks = Stopwatch.GetTimestamp();
                                        if (!WriteGattPacketImmediate(_gatt, _txCharacteristic, pkt))
                                            _isWriting = false;
                                    }
                                }
                                continue;
                            }

                            double batteryPollIntervalMs = _batteryNotifyEnabled
                                ? BatteryPollNotifyFallbackIntervalMs
                                : BatteryPollFallbackIntervalMs;
                            bool hasBattChar = _batteryCharacteristic != null;
                            double nextBatteryPollRemMs = double.PositiveInfinity;

                            if (readyToTx && hasBattChar)
                            {
                                double sincePollMs = _lastBatteryPollTicks == 0
                                    ? batteryPollIntervalMs
                                    : (nowTicks - _lastBatteryPollTicks) * 1000.0 / Stopwatch.Frequency;
                                nextBatteryPollRemMs = batteryPollIntervalMs - sincePollMs;

                                if (!_isWriting && nextBatteryPollRemMs <= 0.0)
                                {
                                    _lastBatteryPollTicks = nowTicks;
                                    nextBatteryPollRemMs = batteryPollIntervalMs;
                                    lock (_gattLock)
                                    {
                                        if (_gatt != null && _batteryCharacteristic != null && IsConnected)
                                        {
                                            _isWriting = true;
                                            _lastWriteStartTicks = Stopwatch.GetTimestamp();
                                            bool readStarted = false;
                                            try { readStarted = _gatt.ReadCharacteristic(_batteryCharacteristic); } catch { }
                                            if (!readStarted)
                                                _isWriting = false;
                                        }
                                    }
                                }
                            }

                            int latchWaitMs = readyToTx ? _latch.GetRemainingWaitMs(nowTicks) : Timeout.Infinite;
                            int waitMs = BleWriterSchedule.ComputeBhapticsWaitMs(
                                isConnected: readyToTx,
                                isWriting: _isWriting,
                                writeElapsedMs: writeElapsedMs,
                                hasQueuedPacket: !_writeQueue.IsEmpty,
                                latchRemainingWaitMs: latchWaitMs,
                                hasBatteryCharacteristic: hasBattChar,
                                nextBatteryPollRemainingMs: nextBatteryPollRemMs);

                            if (waitMs == 0)
                            {
                                if (!readyToTx) waitMs = Timeout.Infinite;
                                else continue;
                            }

                            await _wakeSignal.WaitAsync(waitMs, ct).ConfigureAwait(false);
                        }
                        catch (global::System.OperationCanceledException)
                        {
                            break;
                        }
                        catch
                        {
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

    private static bool WriteGattPacketImmediate(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] payload)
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

    private void EnsureAdapter()
    {
        _bluetoothManager ??= _context.GetSystemService(Context.BluetoothService) as BluetoothManager;
        _adapter ??= _bluetoothManager?.Adapter;
    }

    private sealed class BleScanCallback(AndroidBhapticsBleBridge owner) : ScanCallback
    {
        public override void OnScanResult(ScanCallbackType callbackType, ScanResult? result)
        {
            try
            {
                var device = result?.Device;
                if (device == null) return;
                string name = string.Empty;
                try { name = device.Name ?? string.Empty; } catch { }
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = result?.ScanRecord?.DeviceName ?? string.Empty;
                }
                if (string.IsNullOrEmpty(name)) return;

                if (name.Contains("Tact", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("bHaptics", StringComparison.OrdinalIgnoreCase))
                {
                    owner.DeviceDiscovered?.Invoke(new DiscoveredBleDevice(name, device.Address ?? string.Empty, result?.Rssi ?? -99));
                }
            }
            catch
            {
                // Izolacja SecurityException podczas skanowania BLE
            }
        }
    }

    private sealed class BleGattCallback(AndroidBhapticsBleBridge owner) : BluetoothGattCallback
    {
        public override void OnConnectionStateChange(BluetoothGatt? gatt, GattStatus status, ProfileState newState)
        {
            if (gatt == null) return;
            try
            {
                if (newState == ProfileState.Connected)
                {
                    // Wymuszenie minimalnego opóźnienia ~11–15 ms (Connection Priority High)
                    gatt.RequestConnectionPriority(GattConnectionPriority.High);
                    gatt.DiscoverServices();
                }
                else if (newState == ProfileState.Disconnected)
                {
                    bool wasActive = false;
                    lock (owner._gattLock)
                    {
                        try { gatt.Close(); } catch { }
                        if (ReferenceEquals(owner._gatt, gatt))
                        {
                            owner._gatt = null;
                            owner.IsConnected = false;
                            owner._isWriting = false;
                            owner._batteryNotifyEnabled = false;
                            owner.HasBatteryReading = false;
                            owner.BatteryLevelPct = 0;
                            owner._txCharacteristic = null;
                            owner._batteryCharacteristic = null;
                            owner._latch.Reset();
                            while (owner._writeQueue.TryDequeue(out _)) { }
                            wasActive = true;
                        }
                    }

                    if (wasActive)
                    {
                        owner.ConnectionStateChanged?.Invoke(false);
                    }
                }
            }
            catch
            {
                try { gatt.Close(); } catch { }
            }
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, GattStatus status)
        {
            if (gatt == null || status != GattStatus.Success) return;

            try
            {
                var serviceUuid = UUID.FromString(owner._encoder.Profile.ServiceUuid.ToString());
                var txUuid = UUID.FromString(owner._encoder.Profile.TxCharacteristicUuid.ToString());

                var service = gatt.GetService(serviceUuid);
                var txChar = service?.GetCharacteristic(txUuid);
                if (txChar != null)
                {
                    // Charakterystyka baterii: najpierw natywna bHaptics (0x0008), fallback na standardowy BLE BAS (0x180F / 0x2A19)
                    var bhBattUuid = UUID.FromString(BhapticsGattProfile.BhapticsBatteryCharacteristicUuid.ToString());
                    var battChar = service?.GetCharacteristic(bhBattUuid);
                    if (battChar == null)
                    {
                        var basSvc = gatt.GetService(UUID.FromString(BhapticsGattProfile.StandardBatteryServiceUuid.ToString()));
                        battChar = basSvc?.GetCharacteristic(UUID.FromString(BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid.ToString()));
                    }

                    owner._txCharacteristic = txChar;
                    owner._batteryCharacteristic = battChar;
                    owner._batteryNotifyEnabled = false;
                    owner._lastBatteryPollTicks = 0;
                    owner.IsConnected = true;
                    owner.ConnectionStateChanged?.Invoke(true);

                    bool gattOpInFlight = false;
                    if (battChar != null)
                    {
                        try
                        {
                            gatt.SetCharacteristicNotification(battChar, true);
                            var cccd = battChar.GetDescriptor(UUID.FromString(BhapticsGattProfile.ClientCharacteristicConfigUuid.ToString()));
                            if (cccd != null && BluetoothGattDescriptor.EnableNotificationValue != null)
                            {
                                owner._batteryNotifyEnabled = true;
                                owner._isWriting = true;
                                owner._lastWriteStartTicks = Stopwatch.GetTimestamp();
                                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                                {
                                    int res = gatt.WriteDescriptor(cccd, BluetoothGattDescriptor.EnableNotificationValue.ToArray());
                                    gattOpInFlight = res == (int)CurrentBluetoothStatusCodes.Success;
                                }
                                else
                                {
#pragma warning disable CA1422
                                    cccd.SetValue(BluetoothGattDescriptor.EnableNotificationValue.ToArray());
                                    gattOpInFlight = gatt.WriteDescriptor(cccd);
#pragma warning restore CA1422
                                }
                                if (!gattOpInFlight) owner._isWriting = false;
                            }
                            else
                            {
                                owner._lastBatteryPollTicks = Stopwatch.GetTimestamp();
                                owner._isWriting = true;
                                owner._lastWriteStartTicks = Stopwatch.GetTimestamp();
                                gattOpInFlight = gatt.ReadCharacteristic(battChar);
                                if (!gattOpInFlight) owner._isWriting = false;
                            }
                        }
                        catch
                        {
                            owner._isWriting = false;
                            gattOpInFlight = false;
                        }
                    }

                    if (!gattOpInFlight)
                    {
                        owner.SignalWriter();
                    }
                }
            }
            catch
            {
                owner._isWriting = false;
            }
        }

        public override void OnDescriptorWrite(BluetoothGatt? gatt, BluetoothGattDescriptor? descriptor, GattStatus status)
        {
            bool readStarted = false;
            if (gatt != null && owner._batteryCharacteristic != null && owner.IsConnected)
            {
                owner._lastBatteryPollTicks = Stopwatch.GetTimestamp();
                owner._isWriting = true;
                owner._lastWriteStartTicks = Stopwatch.GetTimestamp();
                try { readStarted = gatt.ReadCharacteristic(owner._batteryCharacteristic); } catch { }
            }

            if (!readStarted)
            {
                owner._isWriting = false;
                owner.SignalWriter();
            }
        }

        public override void OnCharacteristicRead(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value, GattStatus status)
        {
            if (status == GattStatus.Success && IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(value);
            }
            owner._isWriting = false;
            owner.SignalWriter();
        }

#pragma warning disable CA1422
        public override void OnCharacteristicRead(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, GattStatus status)
        {
            if (status == GattStatus.Success && characteristic != null && IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(characteristic.GetValue());
            }
            owner._isWriting = false;
            owner.SignalWriter();
        }

        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            if (characteristic != null && IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(characteristic.GetValue());
            }
        }
#pragma warning restore CA1422

        public override void OnCharacteristicChanged(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value)
        {
            if (IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(value);
            }
        }

        private bool IsBatteryCharacteristic(BluetoothGattCharacteristic characteristic)
        {
            string? uuid = characteristic.Uuid?.ToString();
            if (string.IsNullOrWhiteSpace(uuid)) return false;
            return string.Equals(uuid, BhapticsGattProfile.BhapticsBatteryCharacteristicUuid.ToString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(uuid, BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        public override void OnCharacteristicWrite(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, GattStatus status)
        {
            owner._isWriting = false;
            owner.SignalWriter();
        }
    }

    private void ApplyBatteryPayload(byte[]? data)
    {
        if (data == null || data.Length == 0) return;
        int rawPct = data.Length >= 2
            ? (data[0] | (data[1] << 8))
            : data[0];
        if (rawPct < 0 || rawPct > 100)
        {
            // Niektóre firmware'y mogą zwrócić sam bajt 0..100 w data[0] + śmieć w data[1]
            rawPct = data[0];
        }
        byte clamped = (byte)Math.Clamp(rawPct, 0, 100);
        bool changed = !HasBatteryReading || BatteryLevelPct != clamped;
        BatteryLevelPct = clamped;
        HasBatteryReading = true;
        if (changed)
        {
            BatteryLevelChanged?.Invoke(clamped);
        }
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
