// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text.Json.Serialization;

namespace LibreHaptics.HAL;

/// <summary>
/// Metadata for a BLE haptic device discovered during adapter scanning.
/// </summary>
public sealed record DiscoveredBleDevice(string Name, string Address, int Rssi)
{
    [JsonIgnore]
    public string SignalLabel => Rssi > -99 ? $"{Rssi} dBm" : string.Empty;

    [JsonIgnore]
    public bool IsTactosy => IsTactosyDeviceName(Name);

    public override string ToString() =>
        Rssi > -99 ? $"{Name} · {Address} ({Rssi} dBm)" : $"{Name} · {Address}";

    public static bool IsTactosyDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("Tactosy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TactSleeve", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arm", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hand", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Foot", StringComparison.OrdinalIgnoreCase);
    }
}
