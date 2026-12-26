// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Player.Core;
using Xunit;

namespace LibreHaptics.Player.Tests;

public sealed class RelayBridgeHelpersTests
{
    [Theory]
    [InlineData("Google", "Pixel 8", "Google Pixel 8")]
    [InlineData("Samsung", "Samsung SM-S918B", "Samsung SM-S918B")]
    [InlineData("samsung", "SAMSUNG SM-S918B", "SAMSUNG SM-S918B")]
    [InlineData("  OnePlus  ", "  CPH2449  ", "OnePlus CPH2449")]
    [InlineData(null, "Pixel 7 Pro", "Pixel 7 Pro")]
    [InlineData("Xiaomi", "   ", "Xiaomi")]
    [InlineData(null, null, "Android Relay")]
    [InlineData("   ", "", "Android Relay")]
    public void FormatAndroidDeviceName_NormalizesAndAvoidsDuplicatePrefix(
        string? manufacturer,
        string? model,
        string expected)
    {
        Assert.Equal(expected, RelayBridgeHelpers.FormatAndroidDeviceName(manufacturer, model));
    }

    [Fact]
    public void FormatAndroidDeviceName_TruncatesToMaxUtf8BytesWithoutBreakingRunes()
    {
        string longModel = string.Concat(Enumerable.Repeat("é", 30)); // 60 UTF-8 bytes
        string result = RelayBridgeHelpers.FormatAndroidDeviceName("Brand", longModel);
        Assert.True(Encoding.UTF8.GetByteCount(result) <= LanRelayProtocol.MaxNameBytes);
        Assert.StartsWith("Brand ", result, StringComparison.Ordinal);
        // Ensure valid UTF-8 round-trip
        byte[] bytes = Encoding.UTF8.GetBytes(result);
        Assert.Equal(result, Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void CreateDefaultAndroidRelayConfig_SetsReceiverDefaults()
    {
        var cfg = RelayBridgeHelpers.CreateDefaultAndroidRelayConfig();

        Assert.Equal(LanRelayMode.Receiver, cfg.LanRelayMode);
        Assert.Equal(LanRelayProtocol.DefaultRelayPort, cfg.LanRelayListenPort);
        Assert.Equal(4, cfg.LanRelayPin.Length);
        Assert.True(int.TryParse(cfg.LanRelayPin, out int pinVal) && pinVal is >= 1000 and <= 9999);
        Assert.True(cfg.TrueGearBleEnabled);
        Assert.Equal((byte)80, cfg.TrueGearVestIntensityPct);
        Assert.Equal((byte)30, cfg.TrueGearEmsIntensityPct);
        Assert.Equal(45.0f, cfg.EmsMaxCurrentMa);
        Assert.False(cfg.BhapticsBleEnabled);
        Assert.Equal(BhapticsDeviceModel.TactSuitX40, cfg.BhapticsModel);
        Assert.Equal((byte)80, cfg.BhapticsVestIntensityPct);
        Assert.False(cfg.BhapticsTactosyEnabled);
        Assert.Equal((byte)80, cfg.BhapticsTactosyIntensityPct);
    }

    [Fact]
    public void EnsureRelayReceiverConfig_SeedsMissingPinAndFixesInvalidPortAndSenderMode()
    {
        var cfg = new PlayerConfig
        {
            LanRelayMode = LanRelayMode.Sender,
            LanRelayListenPort = 0,
            LanRelayPin = "   "
        };

        bool changed = RelayBridgeHelpers.EnsureRelayReceiverConfig(cfg);

        Assert.True(changed);
        Assert.Equal(LanRelayMode.Receiver, cfg.LanRelayMode);
        Assert.Equal(LanRelayProtocol.DefaultRelayPort, cfg.LanRelayListenPort);
        Assert.Equal(4, cfg.LanRelayPin.Length);
        Assert.True(int.TryParse(cfg.LanRelayPin, out int pinVal) && pinVal is >= 1000 and <= 9999);
    }

    [Fact]
    public void EnsureRelayReceiverConfig_PreservesValidConfigAndDisabledMode()
    {
        var cfg = new PlayerConfig
        {
            LanRelayMode = LanRelayMode.Disabled,
            LanRelayListenPort = 20000,
            LanRelayPin = "4821"
        };

        bool changed = RelayBridgeHelpers.EnsureRelayReceiverConfig(cfg);

        Assert.False(changed);
        Assert.Equal(LanRelayMode.Disabled, cfg.LanRelayMode);
        Assert.Equal(20000, cfg.LanRelayListenPort);
        Assert.Equal("4821", cfg.LanRelayPin);
    }

    [Fact]
    public void EnsureRelayReceiverConfig_TrimsAndCapsPinAndClampsOutOfRangePort()
    {
        var cfg = new PlayerConfig
        {
            LanRelayMode = LanRelayMode.Receiver,
            LanRelayListenPort = 70000,
            LanRelayPin = "  12345678901234567890  "
        };

        bool changed = RelayBridgeHelpers.EnsureRelayReceiverConfig(cfg);

        Assert.True(changed);
        Assert.Equal(LanRelayProtocol.DefaultRelayPort, cfg.LanRelayListenPort);
        Assert.Equal(LanNetworkHelper.MaxPinLength, cfg.LanRelayPin.Length);
        Assert.Equal("1234567890123456", cfg.LanRelayPin);
    }

    [Theory]
    [InlineData(false, false, false, false, BhapticsDeviceModel.TactSuitX40, false, false, "No devices connected")]
    [InlineData(true, false, false, false, BhapticsDeviceModel.TactSuitX40, false, false, "TrueGear")]
    [InlineData(true, true, false, false, BhapticsDeviceModel.TactSuitX40, false, false, "TrueGear + L Arm EMS")]
    [InlineData(true, false, true, false, BhapticsDeviceModel.TactSuitX40, false, false, "TrueGear + R Arm EMS")]
    [InlineData(true, true, true, false, BhapticsDeviceModel.TactSuitX40, false, false, "TrueGear + Arms EMS")]
    [InlineData(false, false, false, true, BhapticsDeviceModel.TactSuitX40, false, false, "TactSuit X40")]
    [InlineData(false, false, false, true, BhapticsDeviceModel.TactSuitX16, false, false, "TactSuit X16")]
    [InlineData(false, false, false, false, BhapticsDeviceModel.TactSuitX40, true, false, "Tactosy L")]
    [InlineData(false, false, false, false, BhapticsDeviceModel.TactSuitX40, false, true, "Tactosy R")]
    [InlineData(false, false, false, false, BhapticsDeviceModel.TactSuitX40, true, true, "Tactosy L/R")]
    [InlineData(true, true, true, true, BhapticsDeviceModel.TactSuitX16, true, true, "TrueGear + Arms EMS, TactSuit X16, Tactosy L/R")]
    public void FormatConnectedDevicesSummary_MatchesExpectedFormat(
        bool tg,
        bool tgL,
        bool tgR,
        bool vest,
        BhapticsDeviceModel model,
        bool tL,
        bool tR,
        string expected)
    {
        string actual = RelayBridgeHelpers.FormatConnectedDevicesSummary(tg, tgL, tgR, vest, model, tL, tR);
        Assert.Equal(expected, actual);
    }
}
