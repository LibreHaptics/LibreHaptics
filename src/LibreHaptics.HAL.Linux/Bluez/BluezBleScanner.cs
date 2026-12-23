// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;

namespace LibreHaptics.HAL.Linux.Bluez;

/// <summary>
/// <see cref="IBleScanner"/> implementation backed by BlueZ over D-Bus (<see cref="BluezAdapterSession"/>).
/// Emits only devices whose advertised name matches the provided filter predicate.
/// </summary>
public sealed class BluezBleScanner : IBleScanner
{
    private readonly BluezAdapterSession _session;
    private readonly bool _ownsSession;
    private readonly ConcurrentDictionary<string, DiscoveredBleDevice> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _scanLock = new();

    private CancellationTokenSource? _scanCts;
    private Func<string, bool>? _activeFilter;
    private bool _holdingDiscovery;
    private bool _disposed;

    public bool IsScanning => _holdingDiscovery;

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ScanningStateChanged;
    public event Action<string>? ScannerError;

    public BluezBleScanner(BluezAdapterSession? session = null, bool ownsSession = false)
    {
        _session = session ?? new BluezAdapterSession();
        _ownsSession = ownsSession;
        _session.DeviceDiscoveredOrUpdated += OnSessionDeviceUpdated;
        _session.SessionError += OnSessionError;
    }

    public async Task StartScanAsync(Func<string, bool> nameFilter, int timeoutMs = 12000, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(nameFilter);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await StopScanAsync().ConfigureAwait(false);

        int clampedTimeout = Math.Clamp(timeoutMs, 2_000, 25_000);
        CancellationTokenSource scanCts;

        lock (_scanLock)
        {
            if (_disposed)
                return;

            _seen.Clear();
            _activeFilter = nameFilter;
            _scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            scanCts = _scanCts;
        }

        if (!await _session.AcquireDiscoveryAsync(scanCts.Token).ConfigureAwait(false))
        {
            lock (_scanLock)
            {
                _activeFilter = null;
                _scanCts?.Dispose();
                _scanCts = null;
            }
            return;
        }

        _holdingDiscovery = true;
        ScanningStateChanged?.Invoke(true);

        try
        {
            var objects = await _session.GetManagedObjectsAsync(scanCts.Token).ConfigureAwait(false);
            foreach (var kvp in objects)
            {
                if (kvp.Value.TryGetValue(BluezAdapterSession.DeviceInterface, out var props) &&
                    BluezAdapterSession.TryExtractDeviceSnapshot(kvp.Key, props, out var snap))
                {
                    EmitIfMatches(snap, nameFilter);
                }
            }
        }
        catch
        {
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(clampedTimeout, scanCts.Token).ConfigureAwait(false);
                await StopScanAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public async Task StopScanAsync()
    {
        CancellationTokenSource? cts;
        bool wasHolding;

        lock (_scanLock)
        {
            cts = _scanCts;
            _scanCts = null;
            _activeFilter = null;
            wasHolding = _holdingDiscovery;
            _holdingDiscovery = false;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (wasHolding)
        {
            await _session.ReleaseDiscoveryAsync().ConfigureAwait(false);
            ScanningStateChanged?.Invoke(false);
        }
    }

    public IReadOnlyList<DiscoveredBleDevice> GetConnectedSystemDevices(Func<string, bool> nameFilter)
    {
        ArgumentNullException.ThrowIfNull(nameFilter);
        if (_disposed)
            return Array.Empty<DiscoveredBleDevice>();

        try
        {
            var objects = _session.GetManagedObjectsAsync().GetAwaiter().GetResult();
            var list = new List<DiscoveredBleDevice>();
            foreach (var kvp in objects)
            {
                if (!kvp.Value.TryGetValue(BluezAdapterSession.DeviceInterface, out var props))
                    continue;

                if (!BluezAdapterSession.TryExtractDeviceSnapshot(kvp.Key, props, out var snap))
                    continue;

                if (!snap.Connected)
                    continue;

                if (!string.IsNullOrWhiteSpace(snap.Name) && nameFilter(snap.Name))
                {
                    list.Add(new DiscoveredBleDevice(snap.Name, snap.Address, snap.Rssi));
                }
            }
            return list;
        }
        catch
        {
            return Array.Empty<DiscoveredBleDevice>();
        }
    }

    public IReadOnlyList<DiscoveredBleDevice> GetKnownSystemDevices(Func<string, bool> nameFilter)
    {
        ArgumentNullException.ThrowIfNull(nameFilter);
        if (_disposed)
            return Array.Empty<DiscoveredBleDevice>();

        try
        {
            var objects = _session.GetManagedObjectsAsync().GetAwaiter().GetResult();
            var connected = new List<DiscoveredBleDevice>();
            var paired = new List<DiscoveredBleDevice>();
            foreach (var kvp in objects)
            {
                if (!kvp.Value.TryGetValue(BluezAdapterSession.DeviceInterface, out var props))
                    continue;

                if (!BluezAdapterSession.TryExtractDeviceSnapshot(kvp.Key, props, out var snap))
                    continue;

                if (!snap.Connected && !snap.Paired)
                    continue;

                if (!string.IsNullOrWhiteSpace(snap.Name) && nameFilter(snap.Name))
                {
                    var dev = new DiscoveredBleDevice(snap.Name, snap.Address, snap.Rssi);
                    if (snap.Connected)
                        connected.Add(dev);
                    else
                        paired.Add(dev);
                }
            }

            if (paired.Count == 0)
                return connected;

            connected.AddRange(paired);
            return connected;
        }
        catch
        {
            return Array.Empty<DiscoveredBleDevice>();
        }
    }

    private void OnSessionError(string error) => ScannerError?.Invoke(error);

    private void OnSessionDeviceUpdated(BluezDeviceSnapshot snap)
    {
        Func<string, bool>? filter = _activeFilter;
        if (!_holdingDiscovery || filter == null)
            return;

        EmitIfMatches(snap, filter);
    }

    private void EmitIfMatches(BluezDeviceSnapshot snap, Func<string, bool> nameFilter)
    {
        if (string.IsNullOrWhiteSpace(snap.Address))
            return;

        string address = snap.Address.Trim();
        _seen.TryGetValue(address, out DiscoveredBleDevice? existing);
        string resolvedName = !string.IsNullOrWhiteSpace(snap.Name)
            ? snap.Name
            : (existing?.Name ?? string.Empty);

        if (string.IsNullOrWhiteSpace(resolvedName) || !nameFilter(resolvedName))
            return;

        int resolvedRssi = snap.Rssi > -99 ? snap.Rssi : (existing?.Rssi ?? -99);
        var candidate = new DiscoveredBleDevice(resolvedName, address, resolvedRssi);
        _seen[address] = candidate;
        DeviceDiscovered?.Invoke(candidate);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { StopScanAsync().GetAwaiter().GetResult(); } catch { }
        _session.DeviceDiscoveredOrUpdated -= OnSessionDeviceUpdated;
        _session.SessionError -= OnSessionError;
        if (_ownsSession)
            _session.Dispose();
    }
}
