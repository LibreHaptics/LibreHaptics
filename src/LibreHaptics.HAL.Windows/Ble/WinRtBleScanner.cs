// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Enumeration;

namespace LibreHaptics.HAL.Windows.Ble;

/// <summary>
/// Windows WinRT <see cref="IBleScanner"/> built on <see cref="BluetoothLEAdvertisementWatcher"/>
/// with Scan-Response local-name caching and bonded/connected system device enumeration.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WinRtBleScanner : IBleScanner
{
    private readonly WinRtBleDeviceRegistry _registry;
    private readonly ConcurrentDictionary<ulong, string> _knownNames = new();
    private readonly object _lock = new();

    private BluetoothLEAdvertisementWatcher? _watcher;
    private CancellationTokenSource? _timeoutCts;
    private Func<string, bool>? _activeFilter;
    private volatile bool _isScanning;
    private bool _disposed;

    public bool IsScanning => _isScanning;

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ScanningStateChanged;
    public event Action<string>? ScannerError;

    public WinRtBleScanner(WinRtBleDeviceRegistry? registry = null)
    {
        _registry = registry ?? WinRtBleDeviceRegistry.Shared;
    }

    public Task StartScanAsync(Func<string, bool> nameFilter, int timeoutMs = 12000, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(nameFilter);
        ObjectDisposedException.ThrowIf(_disposed, this);

        StopScanInternal();

        // Seed known local names from system Bluetooth records so paired peripherals without LocalName in primary ads still match.
        try
        {
            _ = GetKnownSystemDevices(nameFilter);
        }
        catch
        {
        }

        int clampedTimeout = Math.Clamp(timeoutMs, 2_000, 25_000);
        var watcher = new BluetoothLEAdvertisementWatcher
        {
            ScanningMode = BluetoothLEScanningMode.Active
        };
        watcher.Received += OnAdvertisementReceived;
        watcher.Stopped += OnWatcherStopped;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        lock (_lock)
        {
            if (_disposed)
            {
                watcher.Received -= OnAdvertisementReceived;
                watcher.Stopped -= OnWatcherStopped;
                cts.Dispose();
                return Task.CompletedTask;
            }

            _activeFilter = nameFilter;
            _watcher = watcher;
            _timeoutCts = cts;
            _isScanning = true;
        }

        try
        {
            watcher.Start();
            ScanningStateChanged?.Invoke(true);
        }
        catch (Exception ex)
        {
            StopScanInternal();
            ScannerError?.Invoke($"Windows BLE scan failed to start: {ex.Message}");
            throw;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(clampedTimeout, cts.Token).ConfigureAwait(false);
                await StopScanAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });

        return Task.CompletedTask;
    }

    public Task StopScanAsync()
    {
        StopScanInternal();
        return Task.CompletedTask;
    }

    public IReadOnlyList<DiscoveredBleDevice> GetConnectedSystemDevices(Func<string, bool> nameFilter)
    {
        ArgumentNullException.ThrowIfNull(nameFilter);
        if (_disposed)
            return Array.Empty<DiscoveredBleDevice>();

        var results = new Dictionary<string, DiscoveredBleDevice>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string connectedSelector = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
            CollectFromSelector(connectedSelector, nameFilter, results);
        }
        catch
        {
        }

        return results.Values.ToList();
    }

    public IReadOnlyList<DiscoveredBleDevice> GetKnownSystemDevices(Func<string, bool> nameFilter)
    {
        ArgumentNullException.ThrowIfNull(nameFilter);
        if (_disposed)
            return Array.Empty<DiscoveredBleDevice>();

        var results = new Dictionary<string, DiscoveredBleDevice>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string connectedSelector = BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected);
            string pairedSelector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);

            CollectFromSelector(connectedSelector, nameFilter, results);
            CollectFromSelector(pairedSelector, nameFilter, results);
        }
        catch
        {
        }

        return results.Values.ToList();
    }

    private void CollectFromSelector(
        string selector,
        Func<string, bool> nameFilter,
        Dictionary<string, DiscoveredBleDevice> results)
    {
        DeviceInformationCollection infos = DeviceInformation.FindAllAsync(selector).AsTask().GetAwaiter().GetResult();
        foreach (DeviceInformation info in infos)
        {
            if (string.IsNullOrWhiteSpace(info.Name) || !nameFilter(info.Name))
                continue;

            try
            {
                using BluetoothLEDevice? bleDev = BluetoothLEDevice.FromIdAsync(info.Id).AsTask().GetAwaiter().GetResult();
                if (bleDev == null || bleDev.BluetoothAddress == 0)
                    continue;

                _registry.RecordSystemDevice(bleDev.BluetoothAddress, bleDev.BluetoothAddressType, info.Id, info.Name);
                _knownNames[bleDev.BluetoothAddress] = info.Name;

                string mac = WinRtBleAddressHelper.FormatMacAddress(bleDev.BluetoothAddress);
                if (!results.ContainsKey(mac))
                {
                    results[mac] = new DiscoveredBleDevice(info.Name, mac, -55);
                }
            }
            catch
            {
            }
        }
    }

    private void OnAdvertisementReceived(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
    {
        Func<string, bool>? filter = _activeFilter;
        if (!_isScanning || filter == null)
            return;

        string name = args.Advertisement?.LocalName ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(name))
        {
            _knownNames[args.BluetoothAddress] = name;
        }
        else if (!_knownNames.TryGetValue(args.BluetoothAddress, out name!) &&
                 !_registry.TryGetName(args.BluetoothAddress, out name!))
        {
            _registry.RecordAdvertisement(args.BluetoothAddress, args.BluetoothAddressType, null);
            return;
        }

        _registry.RecordAdvertisement(args.BluetoothAddress, args.BluetoothAddressType, name);

        if (!filter(name))
            return;

        string address = WinRtBleAddressHelper.FormatMacAddress(args.BluetoothAddress);
        DeviceDiscovered?.Invoke(new DiscoveredBleDevice(name, address, args.RawSignalStrengthInDBm));
    }

    private void OnWatcherStopped(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementWatcherStoppedEventArgs args)
    {
        bool isActiveWatcher;
        lock (_lock)
        {
            isActiveWatcher = ReferenceEquals(_watcher, sender);
        }

        if (!isActiveWatcher)
            return;

        StopScanInternal();

        if (args.Error != BluetoothError.Success)
        {
            ScannerError?.Invoke($"Windows BLE scan stopped ({args.Error}). Ensure Bluetooth is enabled and supports BLE.");
        }
    }

    private void StopScanInternal()
    {
        BluetoothLEAdvertisementWatcher? watcher;
        CancellationTokenSource? cts;
        bool wasScanning;

        lock (_lock)
        {
            watcher = _watcher;
            cts = _timeoutCts;
            _watcher = null;
            _timeoutCts = null;
            _activeFilter = null;
            wasScanning = _isScanning;
            _isScanning = false;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (watcher != null)
        {
            watcher.Received -= OnAdvertisementReceived;
            watcher.Stopped -= OnWatcherStopped;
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

        if (wasScanning)
        {
            ScanningStateChanged?.Invoke(false);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        StopScanInternal();
    }
}
