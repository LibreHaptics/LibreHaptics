using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Models;
using LibreHaptics.Player.Core.Services;

namespace LibreHaptics.Player.Tests;

public sealed class ReleaseHardeningTests
{
    [Fact]
    public void SafetyGuard_Sanitizes_NaN_And_Infinity_Without_Bypassing_Iec_Clamp()
    {
        var guard = new SafetyGuard();
        guard.UserMaxCurrentMa = float.NaN;
        Assert.True(float.IsFinite(guard.UserMaxCurrentMa));
        Assert.Equal(0f, guard.UserMaxCurrentMa);

        guard.UserMaxCurrentMa = float.PositiveInfinity;
        Assert.True(float.IsFinite(guard.UserMaxCurrentMa));
        Assert.Equal(0f, guard.UserMaxCurrentMa); // fail-safe 0 mA dla wartości niefinitywnych

        guard.UserMaxCurrentMa = 999f;
        Assert.Equal(SafetyGuard.MaxSafeCurrentMa, guard.UserMaxCurrentMa);

        guard.UserMaxCurrentMa = 45f;
        float[] gains = [float.NaN, float.PositiveInfinity, 0.5f];
        EmsFrameParameters? badEms = new EmsFrameParameters(
            MaxCurrentMa: float.NaN,
            FrequencyHz: float.PositiveInfinity,
            PulseWidthUs: float.NaN,
            Enabled: true);

        guard.ValidateAndClampFrame(gains, ref badEms);
        Assert.All(gains, g => Assert.True(float.IsFinite(g) && g is >= 0f and <= 1f));
        Assert.NotNull(badEms);
        Assert.False(badEms.Value.Enabled);
        Assert.Equal(0f, badEms.Value.MaxCurrentMa);
        Assert.True(float.IsFinite(badEms.Value.FrequencyHz));
        Assert.True(float.IsFinite(badEms.Value.PulseWidthUs));

        // Wysoki prąd + długa szerokość impulsu musi zostać ścięty do 25 uC
        float[] highGains = [1.0f];
        EmsFrameParameters? highCharge = new EmsFrameParameters(80f, 100f, 500f, Enabled: true);
        guard.ValidateAndClampFrame(highGains, ref highCharge);
        Assert.NotNull(highCharge);
        Assert.True(highCharge.Value.Enabled);
        double chargeUc = highCharge.Value.MaxCurrentMa * highCharge.Value.PulseWidthUs / 1000.0;
        Assert.True(chargeUc <= SafetyGuard.MaxChargeUc + 1e-3,
            $"Expected <= 25 uC, got {chargeUc:F3} uC");
    }

    [Fact]
    public void LoomLiteEngine_Sanitizes_NonFinite_Packet_And_Expires_Voice()
    {
        var clock = new AdaptiveLoomClock(normalFrequencyHz: 100, combatFrequencyHz: 200);
        using var engine = new LoomLiteEngine(clock: clock);
        var mockBridge = new MockHardwareBridge(
            topology: DeviceTopologies.CreateBhapticsX40(),
            modalities: SupportedModalities.Vibration | SupportedModalities.EMS,
            bridgeId: "test.bridge",
            deviceName: "Test");
        mockBridge.Initialize();
        engine.RegisterBridge(mockBridge);

        var toxic = LH_EventPacket.CreateKinetic(
            new Vector3(float.NaN, float.NegativeInfinity, float.NaN),
            energy: float.NaN,
            sharpness: float.PositiveInfinity,
            baseFreqHz: float.NaN,
            decayMs: float.PositiveInfinity,
            spreadRadius: float.NaN,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso);

        engine.EnqueuePacket(in toxic, startDelayMs: double.NaN);
        for (int i = 0; i < 30; i++)
        {
            engine.ProcessTick(10.0);
        }

        Assert.Equal(0, engine.ActiveVoiceCount);
        if (mockBridge.LastFrame != null)
        {
            Assert.All(mockBridge.LastFrame.Gains, g => Assert.True(float.IsFinite(g)));
        }
    }

    [Fact]
    public void OwoUdpBridge_Disabled_Or_Null_Ems_Returns_Zero_Current_Scale()
    {
        Assert.Equal(0f, OwoUdpBridge.ComputeEffectiveCurrentScale(null));
        Assert.Equal(0f, OwoUdpBridge.ComputeEffectiveCurrentScale(new EmsFrameParameters(60f, 100f, 200f, Enabled: false)));
        Assert.Equal(0f, OwoUdpBridge.ComputeEffectiveCurrentScale(new EmsFrameParameters(float.NaN, 100f, 200f, Enabled: true)));

        float enabledHalf = OwoUdpBridge.ComputeEffectiveCurrentScale(new EmsFrameParameters(40f, 100f, 200f, Enabled: true));
        Assert.InRange(enabledHalf, 0.49f, 0.51f);
    }

    [Fact]
    public void TrueGearBlePacketEncoder_CalculateEmsCurrent_Zero_Slider_Returns_Zero()
    {
        Assert.Equal((ushort)0, TrueGearBlePacketEncoder.CalculateEmsCurrent(strength0To100: 100, slider0To100: 0, basePower: 2));
        Assert.Equal((ushort)0, TrueGearBlePacketEncoder.CalculateEmsCurrent(strength0To100: 0, slider0To100: 50, basePower: 2));
        Assert.True(TrueGearBlePacketEncoder.CalculateEmsCurrent(strength0To100: 100, slider0To100: 30, basePower: 2) > 0);
    }

    [Fact]
    public void BleWriterSchedule_TrueGear_WaitMs_Does_Not_Spin_During_Erm_Hold()
    {
        // Po 82 ms od ostatniej wysyłki (Refresh=80 ms), ale przy aktywnym podtrzymaniu ERM (remainingErmHoldMs=13 ms)
        // i braku nowych danych/EMS wątek powinien spać dokładnie 13 ms, a nie 0/1 ms.
        int waitMs = BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true,
            hasPendingDataOrEms: false,
            hasActiveLastSentMotors: true,
            elapsedSinceSendMs: 82.0,
            remainingErmHoldMs: 13.0);

        Assert.Equal(13, waitMs);
    }

    [Fact]
    public void AdaptiveLoomClock_Concurrent_Events_And_Dispose_Never_Throw()
    {
        using var clock = new AdaptiveLoomClock(normalFrequencyHz: 250, combatFrequencyHz: 500, idleTimeoutMs: 20.0);
        int ticks = 0;
        clock.Start(_ =>
        {
            Interlocked.Increment(ref ticks);
            return false;
        });

        Parallel.For(0, 64, i =>
        {
            if (i % 3 == 0) clock.NotifyEvent(LH_BusID.CriticalImpact, 0.8f);
            else if (i % 3 == 1) clock.AdvanceTime(25.0, hasActiveVoices: false);
            else clock.ForceIdle();
        });

        clock.Stop();
        clock.ForceIdle();
        Assert.Equal(LoomClockMode.Idle, clock.CurrentMode);
    }

    [Fact]
    public void LoomMixer_ThreadSafe_And_Sanitizes_NonFinite_Inputs()
    {
        var mixer = new LoomMixer();
        mixer.SetBusGain(LH_BusID.CriticalImpact, float.NaN);
        Assert.Equal(1.0f, mixer.GetBusGain(LH_BusID.CriticalImpact));

        Parallel.For(0, 128, i =>
        {
            var bus = (LH_BusID)(i % 5);
            mixer.SetBusGain(bus, (i % 10) * 0.1f);
            mixer.NotifyPacket(bus, 0.8f);
            mixer.UpdateDucking(4.0);
            float e = mixer.ComputeEffectiveEnergy(bus, 0.5f, LH_Flags.None);
            Assert.True(float.IsFinite(e));
        });
    }

    [Theory]
    [InlineData(null, "*")]
    [InlineData("", "*")]
    [InlineData("*", "*")]
    [InlineData("standalone-Lambda1VR", "standalone-Lambda1VR")]
    [InlineData("../secret", "*")]
    [InlineData("foo/bar", "*")]
    [InlineData("foo\\bar", "*")]
    [InlineData("/etc/passwd", "*")]
    [InlineData("..", "*")]
    public void LhfxAssetRegistry_SanitizeGameId_Blocks_Path_Traversal(string? input, string expected)
    {
        Assert.Equal(expected, LhfxAssetRegistry.SanitizeGameId(input));
    }

    [Fact]
    public void GameVersionComparer_Missing_JsonProperty_Returns_Null_Not_OpenBrace()
    {
        string json = "{\n  \"name\": \"SomeMod\"\n}";
        Assert.Null(GameVersionComparer.TryExtractVersionFromContent(json, "version"));
        Assert.Null(GameVersionComparer.TryExtractVersionFromContent(json, null));

        string numericJson = "{ \"meta\": { \"version\": 2 } }";
        Assert.Equal("2", GameVersionComparer.TryExtractVersionFromContent(numericJson, "meta.version"));
    }

    [Fact]
    public void GameCatalogEntry_Resolves_Relative_ManifestUrl_And_Sanitizes_FileName()
    {
        var entry = new GameCatalogEntry
        {
            Id = "demo-mod",
            ManifestUrl = "mods/demo/librehaptics-mod.json",
            DownloadUrl = "releases/demo.lhfxpack"
        };

        entry.ResolveRelativeUrls("https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/standalone-games.json");

        Assert.Equal("https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/mods/demo/librehaptics-mod.json", entry.ManifestUrl);
        Assert.Equal("https://raw.githubusercontent.com/LibreHaptics/LibreHaptics-Catalog/main/releases/demo.lhfxpack", entry.DownloadUrl);

        Assert.Equal("evil.apk", GameCatalogEntry.SanitizeSingleFileName("../../evil.apk", "fallback.apk"));
        Assert.Equal("fallback.apk", GameCatalogEntry.SanitizeSingleFileName("..", "fallback.apk"));
        Assert.Equal("fallback.apk", GameCatalogEntry.SanitizeSingleFileName("   ", "fallback.apk"));
    }
}
