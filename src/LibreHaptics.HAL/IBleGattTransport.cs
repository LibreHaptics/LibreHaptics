namespace LibreHaptics.HAL;

/// <summary>
/// Shared BLE advertisement name filters. Both bHaptics and TrueGear expose the same
/// Nordic UART GATT service UUID (6e400001-b5a3-f393-e0a9-e50e24dcca9e), so device
/// discovery MUST distinguish them by advertised name.
/// </summary>
public static class BleDeviceNameFilters
{
    public static bool IsBhapticsName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return name.Contains("Tact", StringComparison.OrdinalIgnoreCase)
            || name.Contains("bHaptics", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTrueGearName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        return name.Contains(TrueGearBlePacketEncoder.DeviceNamePrefix, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Platform-neutral BLE adapter scanner boundary (Linux BlueZ D-Bus, Windows WinRT).
/// </summary>
public interface IBleScanner : IDisposable
{
    bool IsScanning { get; }

    event Action<DiscoveredBleDevice>? DeviceDiscovered;
    event Action<bool>? ScanningStateChanged;

    Task StartScanAsync(Func<string, bool> nameFilter, int timeoutMs = 12000, CancellationToken ct = default);
    Task StopScanAsync();
    IReadOnlyList<DiscoveredBleDevice> GetKnownSystemDevices(Func<string, bool> nameFilter);
}

/// <summary>
/// Platform-neutral BLE GATT client boundary separating TX state machines in <c>LibreHaptics.HAL</c>
/// from native Linux BlueZ D-Bus and Windows WinRT transports.
/// </summary>
public interface IBleGattTransport : IDisposable
{
    bool IsConnected { get; }
    string? ConnectedAddress { get; }
    string? ConnectedName { get; }

    event Action<bool>? ConnectionStateChanged;
    event Action<Guid, byte[]>? CharacteristicNotificationReceived;
    event Action<string>? TransportError;

    Task<bool> ConnectAsync(string address, CancellationToken ct = default);
    Task DisconnectAsync();

    bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid);

    Task<bool> WriteWithoutResponseAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default);

    Task<byte[]?> ReadCharacteristicAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default);

    Task<bool> EnableNotificationsAsync(
        Guid serviceUuid,
        Guid characteristicUuid,
        CancellationToken ct = default);
}
