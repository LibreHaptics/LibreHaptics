// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;
using Tmds.DBus.Protocol;

namespace LibreHaptics.HAL.Linux.Bluez;

/// <summary>
/// <see cref="IBleGattTransport"/> implementation backed by BlueZ D-Bus GATT interfaces.
/// </summary>
public sealed class BluezGattTransport : IBleGattTransport
{
    private readonly BluezAdapterSession _session;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly SemaphoreSlim _gattOpLock = new(1, 1);
    private readonly ConcurrentDictionary<(Guid Service, Guid Char), (string Path, bool SupportsWriteWithoutResponse)> _characteristicPaths = new();
    private readonly ConcurrentDictionary<string, Guid> _notifiedCharPathToUuid = new(StringComparer.Ordinal);
    private readonly object _stateLock = new();

    private TaskCompletionSource<bool>? _servicesResolvedTcs;
    private string? _devicePath;
    private volatile bool _connected;
    private bool _disposed;

    public bool IsConnected => _connected;
    public string? ConnectedAddress { get; private set; }
    public string? ConnectedName { get; private set; }

    public event Action<bool>? ConnectionStateChanged;
    public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
    public event Action<string>? TransportError;

    public BluezGattTransport(BluezAdapterSession session)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _session.DevicePropertiesChanged += OnDevicePropertiesChanged;
        _session.CharacteristicValueChanged += OnCharacteristicValueChanged;
        _session.SessionError += OnSessionError;
    }

    public async Task<bool> ConnectAsync(string address, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(address))
            return false;

        await _connectionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return false;

            await DisconnectLockedAsync().ConfigureAwait(false);

            if (!await _session.EnsureConnectedAsync(ct).ConfigureAwait(false))
                return false;

            string normalizedAddr = address.Trim();
            var objects = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
            (string? foundPath, BluezDeviceSnapshot? foundSnap) = FindDeviceByAddress(objects, normalizedAddr);

            if (string.IsNullOrWhiteSpace(foundPath))
            {
                bool discovered = await ProbeDeviceInBluezAsync(normalizedAddr, timeoutMs: 4000, ct).ConfigureAwait(false);
                if (discovered)
                {
                    await Task.Delay(150, ct).ConfigureAwait(false);
                    objects = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
                    (foundPath, foundSnap) = FindDeviceByAddress(objects, normalizedAddr);
                }
            }

            if (string.IsNullOrWhiteSpace(foundPath))
            {
                TransportError?.Invoke($"BLE device {normalizedAddr} was not found in BlueZ. Scan first before connecting.");
                return false;
            }

            var resolvedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                _devicePath = foundPath;
                _servicesResolvedTcs = resolvedTcs;
            }

            if (foundSnap?.ServicesResolved == true)
            {
                resolvedTcs.TrySetResult(true);
            }

            try
            {
                if (foundSnap?.Connected != true)
                {
                    await ConnectDeviceWithRetryAsync(foundPath, ct).ConfigureAwait(false);
                }

                // Re-check managed objects after ConnectAsync in case ServicesResolved already became true
                var postConnectObjects = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
                if (postConnectObjects.TryGetValue(foundPath, out var devIfaces) &&
                    devIfaces.TryGetValue(BluezAdapterSession.DeviceInterface, out var devProps) &&
                    BluezAdapterSession.TryGetBool(devProps, "ServicesResolved"))
                {
                    resolvedTcs.TrySetResult(true);
                }

                bool resolved = resolvedTcs.Task.IsCompleted
                    ? await resolvedTcs.Task.ConfigureAwait(false)
                    : await resolvedTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(8000), ct).ConfigureAwait(false);

                if (!resolved)
                {
                    TransportError?.Invoke($"BLE device {normalizedAddr} disconnected before GATT services were resolved.");
                    await DisconnectLockedAsync().ConfigureAwait(false);
                    return false;
                }

                postConnectObjects = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
                if (!postConnectObjects.TryGetValue(foundPath, out var finalIfaces) ||
                    !finalIfaces.TryGetValue(BluezAdapterSession.DeviceInterface, out var finalProps) ||
                    !BluezAdapterSession.TryGetBool(finalProps, "Connected") ||
                    !BluezAdapterSession.TryGetBool(finalProps, "ServicesResolved"))
                {
                    TransportError?.Invoke($"BLE device {normalizedAddr} disconnected before connection completed.");
                    await DisconnectLockedAsync().ConfigureAwait(false);
                    return false;
                }

                BuildCharacteristicMap(foundPath, postConnectObjects);

                bool aborted = false;
                lock (_stateLock)
                {
                    if (_disposed || !string.Equals(_devicePath, foundPath, StringComparison.Ordinal))
                    {
                        aborted = true;
                    }
                    else
                    {
                        ConnectedAddress = normalizedAddr;
                        ConnectedName = foundSnap?.Name;
                        _connected = true;
                    }
                }

                if (aborted)
                {
                    await DisconnectLockedAsync().ConfigureAwait(false);
                    return false;
                }

                ConnectionStateChanged?.Invoke(true);
                return true;
            }
            catch (TimeoutException)
            {
                TransportError?.Invoke($"Timed out waiting for BlueZ GATT service discovery on {normalizedAddr}.");
                await DisconnectLockedAsync().ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException)
            {
                await DisconnectLockedAsync().ConfigureAwait(false);
                return false;
            }
            catch (Exception ex)
            {
                TransportError?.Invoke($"BlueZ connection error ({normalizedAddr}): {ex.Message}");
                await DisconnectLockedAsync().ConfigureAwait(false);
                return false;
            }
            finally
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_servicesResolvedTcs, resolvedTcs))
                        _servicesResolvedTcs = null;
                }
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private static (string? Path, BluezDeviceSnapshot? Snapshot) FindDeviceByAddress(
        Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> objects,
        string normalizedAddr)
    {
        foreach (var kvp in objects)
        {
            if (kvp.Value.TryGetValue(BluezAdapterSession.DeviceInterface, out var props) &&
                BluezAdapterSession.TryExtractDeviceSnapshot(kvp.Key, props, out var snap) &&
                string.Equals(snap.Address, normalizedAddr, StringComparison.OrdinalIgnoreCase))
            {
                return (kvp.Key, snap);
            }
        }

        return (null, null);
    }

    private async Task<bool> ProbeDeviceInBluezAsync(string normalizedAddr, int timeoutMs, CancellationToken ct)
    {
        var foundTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnDiscovered(BluezDeviceSnapshot snap)
        {
            if (string.Equals(snap.Address, normalizedAddr, StringComparison.OrdinalIgnoreCase))
            {
                foundTcs.TrySetResult(true);
            }
        }

        _session.DeviceDiscoveredOrUpdated += OnDiscovered;
        bool acquired = false;
        try
        {
            acquired = await _session.AcquireDiscoveryAsync(ct).ConfigureAwait(false);
            if (!acquired)
                return false;

            var existing = await _session.GetManagedObjectsAsync(ct).ConfigureAwait(false);
            if (FindDeviceByAddress(existing, normalizedAddr).Path != null)
                return true;

            return await foundTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
        finally
        {
            _session.DeviceDiscoveredOrUpdated -= OnDiscovered;
            if (acquired)
            {
                await _session.ReleaseDiscoveryAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ConnectDeviceWithRetryAsync(string devicePath, CancellationToken ct)
    {
        try
        {
            await _session.ConnectDeviceAsync(devicePath, ct).ConfigureAwait(false);
        }
        catch (DBusException ex) when (ex.ErrorName is "org.bluez.Error.Failed" or "org.bluez.Error.InProgress")
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            await _session.ConnectDeviceAsync(devicePath, ct).ConfigureAwait(false);
        }
    }

    public async Task DisconnectAsync()
    {
        await _connectionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task DisconnectLockedAsync()
    {
        string? devPath;
        bool wasConnected;
        List<string> notifyPaths;

        lock (_stateLock)
        {
            devPath = _devicePath;
            _devicePath = null;
            wasConnected = _connected;
            _connected = false;
            _servicesResolvedTcs?.TrySetCanceled();
            _servicesResolvedTcs = null;
            notifyPaths = _notifiedCharPathToUuid.Keys.ToList();
            _notifiedCharPathToUuid.Clear();
            _characteristicPaths.Clear();
            ConnectedAddress = null;
            ConnectedName = null;
        }

        foreach (string charPath in notifyPaths)
        {
            try { await _session.SetCharacteristicNotifyAsync(charPath, enable: false).ConfigureAwait(false); } catch { }
        }

        if (!string.IsNullOrEmpty(devPath))
        {
            await _session.DisconnectDeviceAsync(devPath).ConfigureAwait(false);
        }

        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }
    }

    public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid)
        => _characteristicPaths.ContainsKey((serviceUuid, characteristicUuid));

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

        if (!_characteristicPaths.TryGetValue((serviceUuid, characteristicUuid), out var charInfo))
            return BleWriteResult.Fail(BleWriteFailureReason.CharacteristicNotFound);

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

            bool ok = await _session.WriteCharacteristicAsync(charInfo.Path, payload, charInfo.SupportsWriteWithoutResponse, ct).ConfigureAwait(false);
            return ok
                ? BleWriteResult.Ok
                : BleWriteResult.Fail(
                    BleWriteFailureReason.RejectedByStack,
                    charInfo.SupportsWriteWithoutResponse
                        ? "BlueZ WriteValue(command) failed."
                        : "BlueZ WriteValue(request) failed.");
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
        if (!_connected || !_characteristicPaths.TryGetValue((serviceUuid, characteristicUuid), out var charInfo))
            return null;

        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return null;

            return await _session.ReadCharacteristicAsync(charInfo.Path, ct).ConfigureAwait(false);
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
        if (!_connected || !_characteristicPaths.TryGetValue((serviceUuid, characteristicUuid), out var charInfo))
            return false;

        string charPath = charInfo.Path;
        await _gattOpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_connected)
                return false;

            _notifiedCharPathToUuid[charPath] = characteristicUuid;
            bool ok = await _session.SetCharacteristicNotifyAsync(charPath, enable: true, ct).ConfigureAwait(false);
            if (!ok)
                _notifiedCharPathToUuid.TryRemove(charPath, out _);
            return ok;
        }
        catch
        {
            _notifiedCharPathToUuid.TryRemove(charPath, out _);
            return false;
        }
        finally
        {
            _gattOpLock.Release();
        }
    }

    private void BuildCharacteristicMap(
        string devicePath,
        Dictionary<string, Dictionary<string, Dictionary<string, VariantValue>>> objects)
    {
        _characteristicPaths.Clear();

        var servicePathToUuid = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var kvp in objects)
        {
            if (!kvp.Key.StartsWith(devicePath + "/", StringComparison.Ordinal))
                continue;

            if (kvp.Value.TryGetValue(BluezAdapterSession.GattServiceInterface, out var svcProps))
            {
                string svcUuidStr = BluezAdapterSession.TryGetString(svcProps, "UUID");
                if (Guid.TryParse(svcUuidStr, out Guid svcUuid))
                {
                    servicePathToUuid[kvp.Key] = svcUuid;
                }
            }
        }

        foreach (var kvp in objects)
        {
            if (!kvp.Key.StartsWith(devicePath + "/", StringComparison.Ordinal))
                continue;

            if (!kvp.Value.TryGetValue(BluezAdapterSession.GattCharacteristicInterface, out var charProps))
                continue;

            string charUuidStr = BluezAdapterSession.TryGetString(charProps, "UUID");
            if (!Guid.TryParse(charUuidStr, out Guid charUuid))
                continue;

            if (!charProps.TryGetValue("Service", out VariantValue svcPathVal) ||
                svcPathVal.Type != VariantValueType.ObjectPath)
            {
                continue;
            }

            string svcPath = svcPathVal.GetObjectPathAsString();
            if (servicePathToUuid.TryGetValue(svcPath, out Guid serviceUuid))
            {
                bool supportsWriteWithoutResponse = true;
                if (charProps.TryGetValue("Flags", out VariantValue flagsVal) && flagsVal.Type == VariantValueType.Array)
                {
                    try
                    {
                        string[] flags = flagsVal.GetArray<string>();
                        bool hasWwr = flags.Any(f => string.Equals(f, "write-without-response", StringComparison.OrdinalIgnoreCase));
                        bool hasWrite = flags.Any(f => string.Equals(f, "write", StringComparison.OrdinalIgnoreCase));
                        supportsWriteWithoutResponse = hasWwr || !hasWrite;
                    }
                    catch
                    {
                        supportsWriteWithoutResponse = true;
                    }
                }

                _characteristicPaths[(serviceUuid, charUuid)] = (kvp.Key, supportsWriteWithoutResponse);
            }
        }
    }

    private void OnDevicePropertiesChanged(string objectPath, string interfaceName, Dictionary<string, VariantValue> changed)
    {
        TaskCompletionSource<bool>? pendingResolvedTcs = null;
        TaskCompletionSource<bool>? pendingDisconnectedTcs = null;
        bool notifyDisconnected = false;

        lock (_stateLock)
        {
            if (!string.Equals(objectPath, _devicePath, StringComparison.Ordinal))
                return;

            if (changed.TryGetValue("ServicesResolved", out VariantValue resolvedVal) &&
                resolvedVal.Type == VariantValueType.Bool &&
                resolvedVal.GetBool())
            {
                pendingResolvedTcs = _servicesResolvedTcs;
            }

            if (changed.TryGetValue("Connected", out VariantValue connVal) &&
                connVal.Type == VariantValueType.Bool &&
                !connVal.GetBool())
            {
                pendingDisconnectedTcs = _servicesResolvedTcs;
                _devicePath = null;

                if (_connected)
                {
                    _connected = false;
                    _notifiedCharPathToUuid.Clear();
                    _characteristicPaths.Clear();
                    ConnectedAddress = null;
                    ConnectedName = null;
                    notifyDisconnected = true;
                }
            }
        }

        pendingDisconnectedTcs?.TrySetResult(false);
        pendingResolvedTcs?.TrySetResult(true);

        if (notifyDisconnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }
    }

    private void OnCharacteristicValueChanged(string charPath, byte[] value)
    {
        if (_notifiedCharPathToUuid.TryGetValue(charPath, out Guid charUuid))
        {
            CharacteristicNotificationReceived?.Invoke(charUuid, value);
        }
    }

    private void OnSessionError(string error) => TransportError?.Invoke(error);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try { DisconnectAsync().GetAwaiter().GetResult(); } catch { }
        _session.DevicePropertiesChanged -= OnDevicePropertiesChanged;
        _session.CharacteristicValueChanged -= OnCharacteristicValueChanged;
        _session.SessionError -= OnSessionError;
        _gattOpLock.Dispose();
        _connectionLock.Dispose();
    }
}
