// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using Windows.Devices.Bluetooth;

namespace LibreHaptics.HAL.Windows.Ble;

[SupportedOSPlatform("windows10.0.19041.0")]
public sealed record WinRtBleDeviceRecord(
    ulong BluetoothAddress,
    BluetoothAddressType? AddressType,
    string? DeviceId,
    string? LocalName,
    long LastSeenTicks);

/// <summary>
/// Thread-safe cache preserving WinRT <see cref="BluetoothAddressType"/> and <c>DeviceInformation.Id</c>
/// metadata between <see cref="WinRtBleScanner"/> discovery and <see cref="WinRtGattTransport"/> connections.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public sealed class WinRtBleDeviceRegistry
{
    public static WinRtBleDeviceRegistry Shared { get; } = new();

    private readonly ConcurrentDictionary<ulong, WinRtBleDeviceRecord> _records = new();

    public void RecordAdvertisement(ulong bluetoothAddress, BluetoothAddressType addressType, string? localName)
    {
        if (bluetoothAddress == 0)
            return;

        long now = Stopwatch.GetTimestamp();
        string? normalizedName = string.IsNullOrWhiteSpace(localName) ? null : localName.Trim();

        _records.AddOrUpdate(
            bluetoothAddress,
            addr => new WinRtBleDeviceRecord(addr, addressType, null, normalizedName, now),
            (addr, existing) => new WinRtBleDeviceRecord(
                addr,
                addressType,
                existing.DeviceId,
                normalizedName ?? existing.LocalName,
                now));
    }

    public void RecordSystemDevice(
        ulong bluetoothAddress,
        BluetoothAddressType addressType,
        string? deviceId,
        string? localName)
    {
        if (bluetoothAddress == 0)
            return;

        long now = Stopwatch.GetTimestamp();
        string? normalizedId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        string? normalizedName = string.IsNullOrWhiteSpace(localName) ? null : localName.Trim();

        _records.AddOrUpdate(
            bluetoothAddress,
            addr => new WinRtBleDeviceRecord(addr, addressType, normalizedId, normalizedName, now),
            (addr, existing) => new WinRtBleDeviceRecord(
                addr,
                addressType,
                normalizedId ?? existing.DeviceId,
                normalizedName ?? existing.LocalName,
                now));
    }

    public bool TryGet(ulong bluetoothAddress, out WinRtBleDeviceRecord? record)
        => _records.TryGetValue(bluetoothAddress, out record);

    public bool TryGetName(ulong bluetoothAddress, out string name)
    {
        if (_records.TryGetValue(bluetoothAddress, out WinRtBleDeviceRecord? record) &&
            !string.IsNullOrWhiteSpace(record.LocalName))
        {
            name = record.LocalName;
            return true;
        }

        name = string.Empty;
        return false;
    }
}
