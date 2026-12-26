// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;

namespace LibreHaptics.Player.Core;

/// <summary>
/// Pure, platform-neutral helpers for the standalone Android phone LAN Relay Bridge app.
/// </summary>
public static class RelayBridgeHelpers
{
    public const string DefaultAndroidDeviceName = "Android Relay";

    /// <summary>
    /// Formats a human-readable device name from Android manufacturer and model strings,
    /// avoiding duplicate manufacturer prefixes and capping output to <see cref="LanRelayProtocol.MaxNameBytes"/> UTF-8 bytes.
    /// </summary>
    public static string FormatAndroidDeviceName(string? manufacturer, string? model)
    {
        string cleanManufacturer = CollapseWhitespace(manufacturer);
        string cleanModel = CollapseWhitespace(model);

        string combined;
        if (string.IsNullOrEmpty(cleanManufacturer) && string.IsNullOrEmpty(cleanModel))
        {
            combined = DefaultAndroidDeviceName;
        }
        else if (string.IsNullOrEmpty(cleanManufacturer))
        {
            combined = cleanModel;
        }
        else if (string.IsNullOrEmpty(cleanModel))
        {
            combined = cleanManufacturer;
        }
        else if (cleanModel.StartsWith(cleanManufacturer, StringComparison.OrdinalIgnoreCase))
        {
            combined = cleanModel;
        }
        else
        {
            combined = $"{cleanManufacturer} {cleanModel}";
        }

        return TruncateUtf8Bytes(combined, LanRelayProtocol.MaxNameBytes);
    }

    /// <summary>
    /// Normalizes a <see cref="PlayerConfig"/> for the receiver-only Android Relay Bridge app.
    /// Returns <c>true</c> if any property was modified and the config should be persisted.
    /// </summary>
    public static bool EnsureRelayReceiverConfig(PlayerConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);

        bool changed = false;

        if (cfg.LanRelayListenPort is < 1 or > 65535)
        {
            cfg.LanRelayListenPort = LanRelayProtocol.DefaultRelayPort;
            changed = true;
        }

        string normalizedPin = LanNetworkHelper.NormalizePin(cfg.LanRelayPin);
        if (string.IsNullOrEmpty(normalizedPin))
        {
            cfg.LanRelayPin = LanNetworkHelper.GenerateRandomPin();
            changed = true;
        }
        else if (!string.Equals(cfg.LanRelayPin, normalizedPin, StringComparison.Ordinal))
        {
            cfg.LanRelayPin = normalizedPin;
            changed = true;
        }

        if (cfg.LanRelayMode == LanRelayMode.Sender || !Enum.IsDefined(cfg.LanRelayMode))
        {
            cfg.LanRelayMode = LanRelayMode.Receiver;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Creates a default <see cref="PlayerConfig"/> tailored for the Android phone Relay Bridge app.
    /// </summary>
    public static PlayerConfig CreateDefaultAndroidRelayConfig()
    {
        return new PlayerConfig
        {
            LanRelayMode = LanRelayMode.Receiver,
            LanRelayListenPort = LanRelayProtocol.DefaultRelayPort,
            LanRelayPin = LanNetworkHelper.GenerateRandomPin(),
            TrueGearBleEnabled = true,
            TrueGearVestIntensityPct = 80,
            TrueGearEmsIntensityPct = 30,
            EmsMaxCurrentMa = 45.0f,
            BhapticsBleEnabled = false,
            BhapticsModel = BhapticsDeviceModel.TactSuitX40,
            BhapticsVestIntensityPct = 80,
            BhapticsTactosyEnabled = false,
            BhapticsTactosyIntensityPct = 80
        };
    }

    /// <summary>
    /// Formats a concise connected hardware summary string matching <c>LoomRuntimeHost</c>.
    /// </summary>
    public static string FormatConnectedDevicesSummary(
        bool trueGearConnected,
        bool tgLeftArm,
        bool tgRightArm,
        bool bhapticsVestConnected,
        BhapticsDeviceModel bhapticsModel,
        bool tactosyLeftConnected,
        bool tactosyRightConnected)
    {
        var parts = new List<string>(3);

        if (trueGearConnected)
        {
            string suffix = (tgLeftArm, tgRightArm) switch
            {
                (true, true) => " + Arms EMS",
                (true, false) => " + L Arm EMS",
                (false, true) => " + R Arm EMS",
                _ => string.Empty
            };
            parts.Add($"TrueGear{suffix}");
        }

        if (bhapticsVestConnected)
        {
            parts.Add(bhapticsModel == BhapticsDeviceModel.TactSuitX16 ? "TactSuit X16" : "TactSuit X40");
        }

        if (tactosyLeftConnected || tactosyRightConnected)
        {
            parts.Add((tactosyLeftConnected, tactosyRightConnected) switch
            {
                (true, true) => "Tactosy L/R",
                (true, false) => "Tactosy L",
                _ => "Tactosy R"
            });
        }

        return parts.Count > 0 ? string.Join(", ", parts) : "No devices connected";
    }

    private static string CollapseWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length);
        bool prevWasSpace = false;
        foreach (char c in value.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!prevWasSpace)
                {
                    sb.Append(' ');
                    prevWasSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevWasSpace = false;
            }
        }

        return sb.ToString();
    }

    private static string TruncateUtf8Bytes(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;

        var sb = new StringBuilder();
        int bytesUsed = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (bytesUsed + runeBytes > maxBytes)
                break;

            sb.Append(rune);
            bytesUsed += runeBytes;
        }

        return sb.ToString().TrimEnd();
    }
}
