// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;

namespace LibreHaptics.Relay.Android;

/// <summary>
/// Immutable snapshot of relay, engine, and BLE bridge state consumed by <see cref="MainActivity"/>.
/// </summary>
public sealed record RelayBridgeSnapshot
{
    public bool RelayEnabled { get; init; }
    public string RelayPin { get; init; } = string.Empty;
    public int RelayListenPort { get; init; } = LanRelayProtocol.DefaultRelayPort;
    public bool KillSwitchActive { get; init; }
    public int ActiveVoices { get; init; }
    public string ActiveGameId { get; init; } = "*";
    public string? LastError { get; init; }
    public required LanRelayStatusSnapshot Relay { get; init; }

    public bool TrueGearEnabled { get; init; }
    public bool TrueGearConnected { get; init; }
    public bool TrueGearScanning { get; init; }
    public byte TrueGearBatteryPct { get; init; }
    public byte TrueGearVestIntensityPct { get; init; }
    public byte TrueGearEmsIntensityPct { get; init; }
    public float EmsMaxCurrentMa { get; init; } = 45.0f;
    public bool TrueGearLeftArmConnected { get; init; }
    public byte TrueGearLeftArmBatteryPct { get; init; }
    public bool TrueGearRightArmConnected { get; init; }
    public byte TrueGearRightArmBatteryPct { get; init; }

    public bool BhapticsVestEnabled { get; init; }
    public string BhapticsVestAddress { get; init; } = string.Empty;
    public bool BhapticsVestConnected { get; init; }
    public bool BhapticsScanning { get; init; }
    public byte BhapticsVestBatteryPct { get; init; }
    public bool BhapticsVestHasBattery { get; init; }
    public BhapticsDeviceModel BhapticsModel { get; init; } = BhapticsDeviceModel.TactSuitX40;
    public byte BhapticsVestIntensityPct { get; init; }

    public bool BhapticsTactosyEnabled { get; init; }
    public string BhapticsTactosyLeftAddress { get; init; } = string.Empty;
    public string BhapticsTactosyRightAddress { get; init; } = string.Empty;
    public bool BhapticsLeftConnected { get; init; }
    public byte BhapticsLeftBatteryPct { get; init; }
    public bool BhapticsLeftHasBattery { get; init; }
    public bool BhapticsRightConnected { get; init; }
    public byte BhapticsRightBatteryPct { get; init; }
    public bool BhapticsRightHasBattery { get; init; }
    public byte BhapticsTactosyIntensityPct { get; init; }

    public IReadOnlyList<DiscoveredBleDevice> DiscoveredDevices { get; init; } = Array.Empty<DiscoveredBleDevice>();
}
