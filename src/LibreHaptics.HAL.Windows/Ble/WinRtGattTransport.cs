// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Runtime.Versioning;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace LibreHaptics.HAL.Windows.Ble;

/// <summary>
/// Windows WinRT <see cref="IBleGattTransport"/> implementation managing address-type-aware device open,
/// persistent <see cref="GattSession"/> handling, resilient GATT discovery, CCCD notify registration,
/// serialized writes, and leak-free <see cref="GattDeviceService"/> disposal.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WinRtGattTransport : IBleGattTransport
{
    private readonly WinRtBleDeviceRegistry _registry;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly SemaphoreSlim _gattOpLock = new(1, 1);
    private readonly ConcurrentDictionary<(Guid Service, Guid Char), GattCharacteristic> _characteristics = new();
    private readonly List<GattDeviceService> _openedServices = new();
    private readonly List<GattCharacteristic> _notifiedCharacteristics = new();
    private readonly object _stateLock = new();

    private BluetoothLEDevice? _device;
    private GattSession? _gattSession;
    private volatile bool _connected;
    private bool _disposed;

    public bool IsConnected => _connected;
    public string? ConnectedAddress { get; private set; }
    public string? ConnectedName { get; private set; }

    public event Action<bool>? ConnectionStateChanged;
    public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
    public event Action<string>? TransportError;

    public WinRtGattTransport(WinRtBleDeviceRegistry? registry = null)
    {
        _registry = registry ?? WinRtBleDeviceRegistry.Shared;
    }

    public async Task<bool> ConnectAsync(string address, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!WinRtBleAddressHelper.TryParseMacAddress(address, out ulong btAddr))
        {
            TransportError?.Invoke($"Invalid BLE MAC address: '{address}'.");
            return false;
        }

        await _connectionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return false;

            await DisconnectLockedAsync().ConfigureAwait(false);

            BluetoothLEDevice? device = null;
            GattSession? session = null;
            var discoveredServices = new List<GattDeviceService>();
            var undisposedServices = new List<GattDeviceService>();
            var charMap = new Dictionary<(Guid Service, Guid Char), GattCharacteristic>();
            bool committed = false;

            try
            {
                device = await OpenDeviceAsync(btAddr, ct).ConfigureAwait(false);
                if (device == null)
                {
                    TransportError?.Invoke($"Windows could not open BLE device {address}.");
                    return false;
                }

                // Hold a GattSession with MaintainConnection on Windows 10 so unpaired links are not dropped after discovery.
                try
                {
                    session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId)
                        .AsTask(ct)
                        .WaitAsync(TimeSpan.FromSeconds(4), ct)
                        .ConfigureAwait(false);
                    if (session != null && session.CanMaintainConnection)
                    {
                        session.MaintainConnection = true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    session?.Dispose();
                    session = null;
                }

                GattDeviceServicesResult? svcResult = await DiscoverServicesWithRetryAsync(device, ct).ConfigureAwait(false);
                if (svcResult == null || svcResult.Status != GattCommunicationStatus.Success)
                {
                    string statusText = svcResult != null ? svcResult.Status.ToString() : "Timeout";
                    TransportError?.Invoke($"WinRT GATT service discovery failed for {address} ({statusText}).");
                    return false;
                }

                undisposedServices.AddRange(svcResult.Services);

                foreach (GattDeviceService service in svcResult.Services)
                {
                    if (ct.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(ct);
                    }

                    bool keepService = false;
                    try
                    {
                        GattCharacteristicsResult? charResult = await DiscoverCharacteristicsWithRetryAsync(service, ct).ConfigureAwait(false);
                        if (charResult is { Status: GattCommunicationStatus.Success, Characteristics.Count: > 0 })
                        {
                            foreach (GattCharacteristic ch in charResult.Characteristics)
                            {
                                charMap[(service.Uuid, ch.Uuid)] = ch;
                            }
                            discoveredServices.Add(service);
                            undisposedServices.Remove(service);
                            keepService = true;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // Protected system GATT services may deny access on Windows 10; isolate them so NUS discovery completes.
                    }
                    finally
                    {
                        if (!keepService)
                        {
                            undisposedServices.Remove(service);
                            try { service.Dispose(); } catch { }
                        }
                    }
                }

                if (charMap.Count == 0)
                {
                    TransportError?.Invoke($"WinRT GATT characteristic discovery returned no usable characteristics for {address}.");
                    return false;
                }

                lock (_stateLock)
                {
                    if (_disposed)
                        return false;

                    _device = device;
                    _gattSession = session;
                    _device.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
                    _openedServices.AddRange(discoveredServices);
                    foreach (var kvp in charMap)
                        _characteristics[kvp.Key] = kvp.Value;

                    ConnectedAddress = WinRtBleAddressHelper.FormatMacAddress(btAddr);
                    ConnectedName = device.Name;
                    _connected = true;
                    committed = true;
                }

                // Note: BluetoothLEPreferredConnectionParametersRequest (ThroughputOptimized) requires Windows 11 SDK
                // (10.0.22000+), whereas this project targets net8.0-windows10.0.19041.0.

                ConnectionStateChanged?.Invoke(true);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                TransportError?.Invoke($"WinRT BLE connection failed ({address}): {ex.Message}");
                return false;
            }
            finally
            {
                foreach (GattDeviceService remaining in undisposedServices)
                {
                    try { remaining.Dispose(); } catch { }
                }
                undisposedServices.Clear();

                if (!committed)
                {
                    DisposeUncommittedResources(discoveredServices, session, device);
                }
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        if (_disposed)
            return;

        try
        {
            await _connectionLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            await DisconnectLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            try { _connectionLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task DisconnectIfDeviceMatchesAsync(BluetoothLEDevice expectedDevice)
    {
        if (_disposed)
            return;

        try
        {
            await _connectionLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            lock (_stateLock)
            {
                if (!ReferenceEquals(_device, expectedDevice))
                    return;
            }

            await DisconnectLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            try { _connectionLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task DisconnectLockedAsync()
    {
        BluetoothLEDevice? device;
        GattSession? session;
        List<GattDeviceService> servicesToDispose;
        List<GattCharacteristic> notifiedChars;
        bool wasConnected;

        lock (_stateLock)
        {
            device = _device;
            _device = null;
            session = _gattSession;
            _gattSession = null;
            wasConnected = _connected;
            _connected = false;
            servicesToDispose = new List<GattDeviceService>(_openedServices);
            _openedServices.Clear();
            notifiedChars = new List<GattCharacteristic>(_notifiedCharacteristics);
            _notifiedCharacteristics.Clear();
            _characteristics.Clear();
        }

        if (device != null)
        {
            device.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
        }

        bool linkStillConnected = false;
        try
        {
            linkStillConnected = device?.ConnectionStatus == BluetoothConnectionStatus.Connected;
        }
        catch
        {
        }

        foreach (GattCharacteristic ch in notifiedChars)
        {
            ch.ValueChanged -= OnCharacteristicValueChanged;
            if (!linkStillConnected)
                continue;

            try
            {
                await ch.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.None)
                    .AsTask()
                    .WaitAsync(TimeSpan.FromMilliseconds(350))
                    .ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (session != null)
        {
            try { session.MaintainConnection = false; } catch { }
            try { session.Dispose(); } catch { }
        }

        foreach (GattDeviceService service in servicesToDispose)
        {
            try { service.Dispose(); } catch { }
        }

        if (device != null)
        {
            try { device.Dispose(); } catch { }
        }

        ConnectedAddress = null;
        ConnectedName = null;

        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }
    }

    private async Task<BluetoothLEDevice?> OpenDeviceAsync(ulong btAddr, CancellationToken ct)
    {
        BluetoothLEDevice? device = null;
        if (_registry.TryGet(btAddr, out WinRtBleDeviceRecord? rec) && rec != null)
        {
            if (!string.IsNullOrWhiteSpace(rec.DeviceId))
            {
                device = await TryOpenByIdAsync(rec.DeviceId, ct).ConfigureAwait(false);
            }

            if (device == null && rec.AddressType.HasValue)
            {
                device = await TryOpenByAddressTypeAsync(btAddr, rec.AddressType.Value, ct).ConfigureAwait(false);
            }
        }

        if (device == null)
        {
            BluetoothAddressType? probedType = await ProbeAdvertisementAsync(btAddr, timeoutMs: 3000, ct).ConfigureAwait(false);
            if (probedType.HasValue)
            {
                device = await TryOpenByAddressTypeAsync(btAddr, probedType.Value, ct).ConfigureAwait(false);
            }
        }

        device ??= await TryOpenByAddressAsync(btAddr, ct).ConfigureAwait(false);
        device ??= await TryOpenByAddressTypeAsync(btAddr, BluetoothAddressType.Random, ct).ConfigureAwait(false);
        device ??= await TryOpenByAddressTypeAsync(btAddr, BluetoothAddressType.Public, ct).ConfigureAwait(false);

        if (device != null)
        {
            _registry.RecordSystemDevice(btAddr, device.BluetoothAddressType, device.DeviceId, device.Name);
        }

        return device;
    }

    private static async Task<BluetoothLEDevice?> TryOpenByIdAsync(string deviceId, CancellationToken ct)
    {
        try
        {
            return await BluetoothLEDevice.FromIdAsync(deviceId)
                .AsTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<BluetoothLEDevice?> TryOpenByAddressAsync(ulong btAddr, CancellationToken ct)
    {
        try
        {
            return await BluetoothLEDevice.FromBluetoothAddressAsync(btAddr)
                .AsTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<BluetoothLEDevice?> TryOpenByAddressTypeAsync(ulong btAddr, BluetoothAddressType addressType, CancellationToken ct)
    {
        try
        {
            return await BluetoothLEDevice.FromBluetoothAddressAsync(btAddr, addressType)
                .AsTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private async Task<BluetoothAddressType?> ProbeAdvertisementAsync(ulong btAddr, int timeoutMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<BluetoothAddressType?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };

        void OnReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            if (args.BluetoothAddress != btAddr)
                return;

            string? localName = args.Advertisement?.LocalName;
            _registry.RecordAdvertisement(btAddr, args.BluetoothAddressType, string.IsNullOrWhiteSpace(localName) ? null : localName);
            tcs.TrySetResult(args.BluetoothAddressType);
        }

        void OnStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
        {
            tcs.TrySetResult(null);
        }

        watcher.Received += OnReceived;
        watcher.Stopped += OnStopped;

        try
        {
            watcher.Start();
            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            watcher.Received -= OnReceived;
            watcher.Stopped -= OnStopped;
            try
            {
                if (watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started ||
                    watcher.Status == BluetoothLEAdvertisementWatcherStatus.Stopping)
                {
                    watcher.Stop();
                }
            }
            catch
            {
            }
        }
    }

    private static async Task<GattDeviceServicesResult?> DiscoverServicesWithRetryAsync(BluetoothLEDevice device, CancellationToken ct)
    {
        GattDeviceServicesResult? result = null;
        bool shouldFallbackCached = false;

        try
        {
            result = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(8), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            result = null;
        }

        if (result == null || result.Status == GattCommunicationStatus.Unreachable)
        {
            await Task.Delay(400, ct).ConfigureAwait(false);
            try
            {
                result = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached)
                    .AsTask(ct)
                    .WaitAsync(TimeSpan.FromSeconds(8), ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                result = null;
            }
        }

        if (result == null ||
            result.Status is GattCommunicationStatus.Unreachable or GattCommunicationStatus.AccessDenied)
        {
            shouldFallbackCached = true;
        }

        if (shouldFallbackCached)
        {
            try
            {
                result = await device.GetGattServicesAsync(BluetoothCacheMode.Cached)
                    .AsTask(ct)
                    .WaitAsync(TimeSpan.FromSeconds(5), ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        return result;
    }

    private static async Task<GattCharacteristicsResult?> DiscoverCharacteristicsWithRetryAsync(GattDeviceService service, CancellationToken ct)
    {
        GattCharacteristicsResult? result = null;
        try
        {
            result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            result = null;
        }

        if (result == null ||
            result.Status is GattCommunicationStatus.AccessDenied or GattCommunicationStatus.Unreachable)
        {
            try
            {
                result = await service.GetCharacteristicsAsync(BluetoothCacheMode.Cached)
                    .AsTask(ct)
                    .WaitAsync(TimeSpan.FromSeconds(4), ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        return result;
    }

    private static void DisposeUncommittedResources(
        List<GattDeviceService> services,
        GattSession? session,
        BluetoothLEDevice? device)
    {
        if (session != null)
        {
            try { session.MaintainConnection = false; } catch { }
            try { session.Dispose(); } catch { }
        }

        foreach (GattDeviceService service in services)
        {
            try { service.Dispose(); } catch { }
        }

        if (device != null)
        {
            try { device.Dispose(); } catch { }
        }
    }

    public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid)
        => _characteristics.ContainsKey((serviceUuid, characteristicUuid));

    public async Task<bool> WriteWithoutResponseAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
        => (await WriteWithoutResponseDetailedAsync(serviceUuid, characteristicUuid, payload, ct).ConfigureAwait(false)).Success;

    public async Task<BleWriteResult> WriteWithoutResponseDetailedAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        if (!_connected)
            return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

        if (!_characteristics.TryGetValue((serviceUuid, characteristicUuid), out GattCharacteristic? ch))
            return BleWriteResult.Fail(BleWriteFailureReason.CharacteristicNotFound);

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

            GattWriteOption option = ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)
                ? GattWriteOption.WriteWithoutResponse
                : GattWriteOption.WriteWithResponse;

            IBuffer buffer = MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment) && segment.Array != null
                ? segment.Array.AsBuffer(segment.Offset, segment.Count)
                : payload.ToArray().AsBuffer();
            GattWriteResult result = await ch.WriteValueWithResultAsync(buffer, option)
                .AsTask(ct)
                .ConfigureAwait(false);
            if (result.Status == GattCommunicationStatus.Success)
                return BleWriteResult.Ok;

            string detail = result.ProtocolError.HasValue
                ? $"WinRT GATT write failed ({result.Status}, proto=0x{result.ProtocolError.Value:X2})"
                : $"WinRT GATT write failed ({result.Status})";
            return BleWriteResult.Fail(BleWriteFailureReason.RejectedByStack, detail);
        }
        catch (OperationCanceledException)
        {
            return BleWriteResult.Fail(BleWriteFailureReason.Cancelled);
        }
        catch (Exception ex)
        {
            return BleWriteResult.Fail(BleWriteFailureReason.TransportException, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    public async Task<byte[]?> ReadCharacteristicAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default)
    {
        if (!_connected || !_characteristics.TryGetValue((serviceUuid, characteristicUuid), out GattCharacteristic? ch))
            return null;

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return null;

            GattReadResult result = await ch.ReadValueAsync(BluetoothCacheMode.Uncached)
                .AsTask(ct)
                .ConfigureAwait(false);
            if (result.Status != GattCommunicationStatus.Success || result.Value == null)
                return null;

            return result.Value.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    public async Task<bool> EnableNotificationsAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default)
    {
        if (!_connected || !_characteristics.TryGetValue((serviceUuid, characteristicUuid), out GattCharacteristic? ch))
            return false;

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return false;

            GattClientCharacteristicConfigurationDescriptorValue cccdValue =
                ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)
                    ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                    : GattClientCharacteristicConfigurationDescriptorValue.Indicate;

            lock (_stateLock)
            {
                if (!_notifiedCharacteristics.Contains(ch))
                {
                    ch.ValueChanged += OnCharacteristicValueChanged;
                    _notifiedCharacteristics.Add(ch);
                }
            }

            GattWriteResult result = await ch
                .WriteClientCharacteristicConfigurationDescriptorWithResultAsync(cccdValue)
                .AsTask(ct)
                .WaitAsync(TimeSpan.FromSeconds(4), ct)
                .ConfigureAwait(false);

            if (result.Status == GattCommunicationStatus.Unreachable && _connected && !ct.IsCancellationRequested)
            {
                await Task.Delay(200, ct).ConfigureAwait(false);
                if (!_connected)
                {
                    RemoveNotifiedCharacteristic(ch);
                    return false;
                }

                result = await ch
                    .WriteClientCharacteristicConfigurationDescriptorWithResultAsync(cccdValue)
                    .AsTask(ct)
                    .WaitAsync(TimeSpan.FromSeconds(4), ct)
                    .ConfigureAwait(false);
            }

            if (result.Status != GattCommunicationStatus.Success)
            {
                RemoveNotifiedCharacteristic(ch);
                string detail = result.ProtocolError.HasValue
                    ? $"WinRT CCCD enable failed for {characteristicUuid} ({result.Status}, proto=0x{result.ProtocolError.Value:X2})."
                    : $"WinRT CCCD enable failed for {characteristicUuid} ({result.Status}).";
                TransportError?.Invoke(detail);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            RemoveNotifiedCharacteristic(ch);
            return false;
        }
        catch (Exception ex)
        {
            RemoveNotifiedCharacteristic(ch);
            TransportError?.Invoke($"WinRT CCCD enable error for {characteristicUuid}: {ex.Message}");
            return false;
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    private void RemoveNotifiedCharacteristic(GattCharacteristic ch)
    {
        lock (_stateLock)
        {
            _notifiedCharacteristics.Remove(ch);
        }
        ch.ValueChanged -= OnCharacteristicValueChanged;
    }

    private void OnCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        if (args.CharacteristicValue == null)
            return;

        byte[] data = args.CharacteristicValue.ToArray();
        CharacteristicNotificationReceived?.Invoke(sender.Uuid, data);
    }

    private void OnDeviceConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected && _connected)
        {
            _ = Task.Run(() => DisconnectIfDeviceMatchesAsync(sender));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { DisconnectAsync().GetAwaiter().GetResult(); } catch { }
        _gattOpLock.Dispose();
        _connectionLock.Dispose();
    }
}
