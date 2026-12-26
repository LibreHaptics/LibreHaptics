using System.Text.Json;
using LibreHaptics.Common.ABI;
using LibreHaptics.HAL;

namespace LibreHaptics.Player.Tests;

public sealed class TrueGearTests
{
    [Fact]
    public void TrueGearTopology_Has40VibroMotors_And2ArmEmsChannels()
    {
        var topology = DeviceTopologies.CreateTrueGearVest();
        Assert.Equal(42, topology.Count);

        // 0..19 przód Vibro, 20..39 tył Vibro
        Assert.Equal(20, topology.Take(20).Count(a => a.IsFront && !a.IsEms));
        Assert.Equal(20, topology.Skip(20).Take(20).Count(a => !a.IsFront && !a.IsEms));

        // 40..41 dwa kanały EMS na ramionach (dokumentacja TrueGear.md §1 i §4.2: 0 = Lewa, 100 = Prawa)
        Assert.True(topology[40].IsEms && topology[40].Zone == LH_ZoneHint.ArmLeft && topology[40].PositionTcs.X < -1.0f);
        Assert.True(topology[41].IsEms && topology[41].Zone == LH_ZoneHint.ArmRight && topology[41].PositionTcs.X > 1.0f);

        // Mapowanie kanoniczne 0..19 oraz 100..119
        Assert.Equal(0, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(0));
        Assert.Equal(19, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(19));
        Assert.Equal(100, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(20));
        Assert.Equal(119, TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(39));
        Assert.Equal(20, TrueGearProtocol.CanonicalMotorIndexToTopologyIndex(100));
        Assert.Equal(39, TrueGearProtocol.CanonicalMotorIndexToTopologyIndex(119));
    }

    [Fact]
    public void TrueGearProtocol_ParsesOfficialSpecV21_LeftHandPickupItem_AndMindDeathWave()
    {
        // Dokładny Base64 z dokumentacja TrueGear.md §6.2 (linia 220)
        const string officialBase64 =
            "eyJuYW1lIjoiTGVmdEhhbmRQaWNrdXBJdGVtIiwidXVpZCI6IkxlZnRIYW5kUGlja3VwSXRlbSIsImtlZXAiOiJGYWxzZSIsInByaW9yaXR5IjowLCJ0cmFja3MiOlt7InN0YXJ0X3RpbWUiOjAsImVuZF90aW1lIjoxMDAsInN0b3BfbmFtZSI6IiIsInN0YXJ0X2ludGVuc2l0eSI6MzAsImVuZF9pbnRlbnNpdHkiOjUsImludGVuc2l0eV9tb2RlIjoiQ29uc3QiLCJhY3Rpb25fdHlwZSI6IlNoYWtlIiwib25jZSI6IkZhbHNlIiwiaW50ZXJ2YWwiOjAsImluZGV4IjpbMCw0XX0seyJzdGFydF90aW1lIjowLCJlbmRfdGltZSI6MjAwLCJzdG9wX25hbWUiOiIiLCJzdGFydF9pbnRlbnNpdHkiOjEwLCJlbmRfaW50ZW5zaXR5Ijo1LCJpbnRlbnNpdHlfbW9kZSI6IkNvbnN0IiwiYWN0aW9uX3R5cGUiOiJFbGVjdHJpY2FsIiwib25jZSI6IkZhbHNlIiwiaW50ZXJ2YWwiOjEwLCJpbmRleCI6WzAsMTAwXX1dfQ==";

        var effect = TrueGearProtocol.DecodeEffectBody(officialBase64);
        Assert.NotNull(effect);
        Assert.Equal("LeftHandPickupItem", effect!.Name);
        Assert.False(effect.Keep);
        Assert.Equal(2, effect.EffectiveTracks.Count);

        var shake = effect.EffectiveTracks[0];
        Assert.Equal(TrueGearActionType.Shake, shake.ActionType);
        Assert.Equal(TrueGearIntensityMode.Const, shake.IntensityMode);
        Assert.Equal(new[] { 0, 4 }, shake.Index);

        var ems = effect.EffectiveTracks[1];
        Assert.Equal(TrueGearActionType.Electrical, ems.ActionType);
        Assert.False(ems.Once);
        Assert.Equal(10, ems.Interval);
        Assert.Equal(new[] { 0, 100 }, ems.Index);

        // Test jednorazowego impulsu EMS z end_time == 0 i once == "True" (MindDeathWave z §6.3)
        const string mindDeathWaveJson = """
        {
          "name": "MindDeathWave",
          "uuid": "MindDeathWave",
          "keep": "False",
          "tracks": [
            {
              "start_time": 0, "end_time": 0, "stop_name": "",
              "start_intensity": 30, "end_intensity": 20,
              "intensity_mode": "Const", "action_type": "Electrical",
              "once": "True", "interval": 1,
              "index": [0, 100]
            }
          ]
        }
        """;
        var mindWave = TrueGearProtocol.DecodeEffectBody(mindDeathWaveJson);
        Assert.NotNull(mindWave);
        Assert.True(mindWave!.EffectiveTracks[0].Once);
    }

    [Fact]
    public void TrueGearWebSocketBridge_LoopbackGuard_BlocksSamePortLoopback()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new TrueGearWebSocketBridge("ws://127.0.0.1:18233/v1/tact/", guardedLocalVirtualTrueGearPort: 18233));

        Assert.Throws<InvalidOperationException>(() =>
            new TrueGearWebSocketBridge("ws://localhost:18233/v1/tact/", guardedLocalVirtualTrueGearPort: 18233));

        using var remote = new TrueGearWebSocketBridge("ws://192.168.1.60:18233/v1/tact/", guardedLocalVirtualTrueGearPort: 18233);
        Assert.Equal("192.168.1.60", remote.TargetUri.Host);

        using var localPlayer = new TrueGearWebSocketBridge("ws://127.0.0.1:18233/v1/tact/", guardedLocalVirtualTrueGearPort: null);
        Assert.Equal(18233, localPlayer.TargetUri.Port);
    }

    [Fact]
    public void TrueGearWebSocketBridge_EncodesHybridShakeAndArmElectrical_AndZeroFrame()
    {
        float[] gains = new float[42];
        gains[3] = 0.90f;   // Przód prawy górny (kanoniczny 3)
        gains[20] = 0.50f;  // Tył lewy górny (kanoniczny 100)
        gains[40] = 0.80f;  // Opaska EMS Lewa (kanoniczny 0)
        gains[41] = 0.0f;   // Opaska EMS Prawa nieaktywna

        var emsEnabled = new EmsFrameParameters(MaxCurrentMa: 64f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true);
        string? wireJson = TrueGearWebSocketBridge.BuildFrameJson(gains, emsEnabled);

        Assert.NotNull(wireJson);
        using (var wireDoc = JsonDocument.Parse(wireJson!))
        {
            Assert.Equal("play_no_registered", wireDoc.RootElement.GetProperty("Method").GetString());
            string bodyBase64 = wireDoc.RootElement.GetProperty("Body").GetString()!;
            var decoded = TrueGearProtocol.DecodeEffectBody(bodyBase64);

            Assert.NotNull(decoded);
            Assert.Contains(decoded!.EffectiveTracks, t =>
                t.ActionType == TrueGearActionType.Shake && t.Index.Contains(3));
            Assert.Contains(decoded.EffectiveTracks, t =>
                t.ActionType == TrueGearActionType.Shake && t.Index.Contains(100));
            Assert.Contains(decoded.EffectiveTracks, t =>
                t.ActionType == TrueGearActionType.Electrical && t.Index.Contains(0) && !t.Index.Contains(100));
        }

        // Gdy SafetyGuard wyłączy EMS (Anti-Tetanus / Kill-Switch), ścieżka Electrical NIE może się pojawić
        string? vibroOnlyJson = TrueGearWebSocketBridge.BuildFrameJson(gains, EmsFrameParameters.Disabled);
        using (var wireDoc = JsonDocument.Parse(vibroOnlyJson!))
        {
            var decoded = TrueGearProtocol.DecodeEffectBody(wireDoc.RootElement.GetProperty("Body").GetString()!);
            Assert.DoesNotContain(decoded!.EffectiveTracks, t => t.ActionType == TrueGearActionType.Electrical);
        }

        // Ramka zerująca SafetyGuard (0..19, 100..119 oraz EMS [0, 100] z mocą 0)
        string zeroWire = TrueGearProtocol.EncodeZeroFrame();
        using (var zeroDoc = JsonDocument.Parse(zeroWire))
        {
            var decodedZero = TrueGearProtocol.DecodeEffectBody(zeroDoc.RootElement.GetProperty("Body").GetString()!);
            var shakeZero = decodedZero!.EffectiveTracks.Single(t => t.ActionType == TrueGearActionType.Shake);
            var emsZero = decodedZero.EffectiveTracks.Single(t => t.ActionType == TrueGearActionType.Electrical);
            Assert.Equal(40, shakeZero.Index.Count);
            Assert.Equal(0, shakeZero.StartIntensity);
            Assert.Equal(0, shakeZero.EndIntensity);
            Assert.Contains(0, emsZero.Index);
            Assert.Contains(100, emsZero.Index);
            Assert.Equal(0, emsZero.StartIntensity);
        }
    }

    [Fact]
    public void TrueGearBlePacketEncoder_Encodes20ByteShakeFrameAndParses0x81Telemetry()
    {
        // Test Ramki A (0x01): indeksy 0 (G1 R1 Lewy Zewn = 0x8000), 19 (G4 R5 Prawy Zewn = 0x0040),
        // 100 (G2 R1 Lewy Zewn = 0x8000), 106 (G3 R2 Środek-Prawy = 0x4000)
        // Czas trwania 150 ms -> Big Endian [0x00, 0x96] (przykład z dokumentacja TrueGear.md §3.1)
        byte[] pkt = TrueGearBlePacketEncoder.EncodeShakeFrame(
            canonicalMotorIndices: [0, 19, 100, 106],
            startIntensity0To255: 200,
            endIntensity0To255: 100,
            startTimeMs: 0,
            endTimeMs: 150,
            keep: false);

        Assert.Equal(20, pkt.Length);
        Assert.Equal(0x68, pkt[0]);
        Assert.Equal(0x68, pkt[1]);
        Assert.Equal(0x01, pkt[2]);
        Assert.Equal(0x01, pkt[3]); // Shake
        Assert.Equal(0x00, pkt[7]);
        Assert.Equal(0x96, pkt[8]); // 150 ms BE
        Assert.Equal(200, pkt[9]);
        Assert.Equal(100, pkt[10]);

        // G1 (Przód-Lewo): 0x8000
        Assert.Equal(0x80, pkt[11]);
        Assert.Equal(0x00, pkt[12]);
        // G2 (Tył-Lewo): 0x8000
        Assert.Equal(0x80, pkt[13]);
        Assert.Equal(0x00, pkt[14]);
        // G3 (Tył-Prawo): 0x4000
        Assert.Equal(0x40, pkt[15]);
        Assert.Equal(0x00, pkt[16]);
        // G4 (Przód-Prawo): 0x0040
        Assert.Equal(0x00, pkt[17]);
        Assert.Equal(0x40, pkt[18]);
        // Tail
        Assert.Equal(0x16, pkt[19]);

        // Ramka EMS Fade-In (0x12) 1:1 ze specyfikacją TrueShifter V3.2 (main.cpp linie 489-539)
        // basePower=2 (base=200), slider=30 (100+14*30=520), strength=100 -> current = 200*520/1000 = 104
        ushort current = TrueGearBlePacketEncoder.CalculateEmsCurrent(strength0To100: 100, slider0To100: 30, basePower: 2);
        Assert.Equal(104, current);

        byte[] emsLeftOnly = TrueGearBlePacketEncoder.EncodeArmEmsFrame(
            current,
            leftArm: true,
            rightArm: false,
            TrueGearBleEmsType.FadeIn,
            startMs: 0,
            endMs: 250,
            interval: 2,
            startPercent: 35);

        Assert.Equal(20, emsLeftOnly.Length);
        Assert.Equal(0x68, emsLeftOnly[0]);
        Assert.Equal(0x68, emsLeftOnly[1]);
        Assert.Equal(0x01, emsLeftOnly[2]);
        Assert.Equal(0x12, emsLeftOnly[3]); // FadeIn
        Assert.Equal(22, emsLeftOnly[4]);   // stała z ems_frame_template
        Assert.Equal(0x00, emsLeftOnly[7]);
        Assert.Equal(0xFA, emsLeftOnly[8]); // 250 ms BE
        Assert.Equal(2, emsLeftOnly[9]);    // interval
        // StartI = 104 * 35 / 100 = 36 (0x0024), EndI = 104 (0x0068)
        Assert.Equal(0x00, emsLeftOnly[11]);
        Assert.Equal(36, emsLeftOnly[12]);
        Assert.Equal(0x00, emsLeftOnly[13]);
        Assert.Equal(104, emsLeftOnly[14]);
        // bmp_a (ARM_L) = 0xF000, bmp_b (ARM_R) = 0x0000
        Assert.Equal(0xF0, emsLeftOnly[15]);
        Assert.Equal(0x00, emsLeftOnly[16]);
        Assert.Equal(0x00, emsLeftOnly[17]);
        Assert.Equal(0x00, emsLeftOnly[18]);
        Assert.Equal(0x16, emsLeftOnly[19]);

        // Test single 40-motor vibration frame (0..100 hardware scaling with ERM deadzone & gamma 0.90)
        float[] gains40 = new float[40];
        gains40[0] = 1.0f;  // G1 0x8000
        gains40[39] = 0.5f; // G3 0x0040 (>= 0.40 * 1.0 activation floor)
        byte[] singleVibro = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(gains40, vestIntensityPct: 50);
        Assert.Equal(20, singleVibro.Length);
        Assert.Equal(50, singleVibro[9]); // 100 * 0.50 = 50
        Assert.Equal(0x80, singleVibro[11]); // G1 high
        Assert.Equal(0x40, singleVibro[16]); // G3 low (0x0040)

        // Test parsera telemetrii 0x81 (przykład z dokumentacja TrueGear.md §5: 0x0E 0xB0 = 3760 mV -> 54%)
        byte[] telPacket = new byte[20];
        telPacket[0] = 0x68;
        telPacket[1] = 0x68;
        telPacket[3] = 0x81;
        telPacket[9] = 0x0E;  // 3760 mV Big Endian
        telPacket[10] = 0xB0;
        telPacket[11] = 0x01; // Lewa opaska EMS aktywna
        telPacket[13] = 0x10; // 4150 mV = 0x1036 -> 100%
        telPacket[14] = 0x36;
        telPacket[15] = 0x00; // Prawa opaska EMS niepodłączona
        telPacket[19] = 0x16;

        Assert.True(TrueGearBlePacketEncoder.TryParseTelemetry(telPacket, out var telemetry));
        Assert.Equal(3760, telemetry.MainVoltageMv);
        Assert.Equal(54, telemetry.MainBatteryPct);
        Assert.True(telemetry.LeftArmEmsConnected);
        Assert.Equal(100, telemetry.LeftArmBatteryPct);
        Assert.False(telemetry.RightArmEmsConnected);
    }

    [Fact]
    public void BleWriterSchedule_TrueGear_SleepsIndefinitelyInIdle_AndHonors35msFlowControlAnd80msRefresh()
    {
        // 1. Rozłączony -> Timeout.Infinite
        Assert.Equal(Timeout.Infinite, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: false, hasPendingDataOrEms: true, hasActiveLastSentMotors: true, elapsedSinceSendMs: 0));

        // 2. Pełny Idle (brak oczekujących danych i wygaszone silniki) -> Timeout.Infinite (0 wybudzeń/s)
        Assert.Equal(Timeout.Infinite, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: false, elapsedSinceSendMs: 500));

        // 3. Nowe dane w oknie 35 ms Flow Control (minęło 12 ms) -> czeka dokładnie 23 ms
        Assert.Equal(23, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: true, hasActiveLastSentMotors: false, elapsedSinceSendMs: 12.0));

        // 4. Nowe dane po upływie >= 35 ms -> 0 ms (gotowe do natychmiastowej wysyłki)
        Assert.Equal(0, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: true, hasActiveLastSentMotors: true, elapsedSinceSendMs: 36.0));

        // 5. No new data, active motors -> wakes at explicit 80 ms refresh interval (35 ms elapsed -> 45 ms wait)
        Assert.Equal(45, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 35.0, refreshIntervalMs: 80.0));

        // 6. Active motors and elapsed >= 80 ms -> 0 ms (immediate refresh or zero frame)
        Assert.Equal(0, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 80.5, refreshIntervalMs: 80.0));

        // 6b. Packet-duration effective refresh & independent vibro timer (EMS write must not reset vibro refresh)
        Assert.Equal(80.0, BleWriterSchedule.ComputeTrueGearEffectiveRefreshMs(
            TrueGearBlePacketEncoder.DefaultVibroDurationMs,
            TrueGearBlePacketEncoder.VibroRefreshIntervalMs,
            35.0), 3);
        Assert.Equal(1000.0, BleWriterSchedule.ComputeTrueGearEffectiveRefreshMs(1200, 1000.0, 35.0), 3);
        Assert.Equal(85.0, BleWriterSchedule.ComputeTrueGearEffectiveRefreshMs(110, 1000.0, 35.0), 3);
        Assert.Equal(55.0, BleWriterSchedule.ComputeTrueGearEffectiveRefreshMs(80, 1000.0, 35.0), 3);
        Assert.Equal(25, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true,
            hasPendingDataOrEms: false,
            hasActiveLastSentMotors: true,
            elapsedSinceSendMs: 10.0,
            refreshIntervalMs: 1000.0,
            elapsedSinceVibroMs: 995.0));

        // 7. Odroczone wyciszenie po krótkim strzale (brak nowych danych, pozostały ERM Spin-Up Hold = 55 ms, od ramki minęło 10 ms):
        // Zamiast spać 70 ms do pełnego odświeżenia (80 ms), wątek budzi się po 55 ms dokładnie na zakończenie ERM Hold
        Assert.Equal(55, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 10.0, remainingErmHoldMs: 55.0));

        // 8. Odroczone wyciszenie, gdy remainingErmHoldMs = 15 ms, a okno 35 ms Flow Control ma jeszcze 20 ms -> wygrywa max(20, 15) = 20 ms
        Assert.Equal(20, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: false, hasActiveLastSentMotors: true, elapsedSinceSendMs: 15.0, remainingErmHoldMs: 15.0));

        // 9. Nowy strzał/EMS (hasPendingDataOrEms = true) NIE jest blokowany przez poprzedni ERM Hold (obowiązuje 35 ms Flow Control)
        Assert.Equal(0, BleWriterSchedule.ComputeTrueGearWaitMs(
            isConnected: true, hasPendingDataOrEms: true, hasActiveLastSentMotors: true, elapsedSinceSendMs: 40.0, remainingErmHoldMs: 55.0));
    }

    [Fact]
    public void TrueGearEncoder_VibroGammaCurve_BoostsMidRangeSignalsWhilePreservingPeakAndMaskThreshold()
    {
        // At maxGain = 0.50 and vestIntensityPct = 80 with VibroGamma = 0.90, MinKick = 10, MaxScale = 100:
        // effectiveMinStart = 9.0, effectiveMax = 80.0, norm = (0.50 - 0.05) / 0.95 = 0.4737,
        // shaped = 0.4737^0.90 = 0.5105 -> intensity ~ 45.
        float[] midGains = new float[40];
        midGains[0] = 0.50f; // row 0, col 0 -> G1 0x8000 (frame[11] = 0x80)
        midGains[1] = 0.10f; // row 0, col 1 -> 0.10 < 0.50 * 0.40 (0.20) -> excluded from G1 mask (0x0400)
        midGains[2] = 0.25f; // row 0, col 2 -> 0.25 >= 0.20 -> sets bit in G4 mask (0x8000 -> frame[17] = 0x80)
        midGains[4] = 0.30f; // row 1, col 0 -> 0.30 >= 0.20 -> sets bit in G1 mask (0x4000 -> frame[11] |= 0x40)

        byte[] frame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(midGains, vestIntensityPct: 80);
        Assert.Equal(20, frame.Length);
        Assert.True(frame[9] >= 43 && frame[9] <= 47, $"Expected deadzone+gamma intensity ~45, got {frame[9]}");

        // Verify G1 mask (idx 0 = 0x8000, idx 1 excluded, idx 4 = 0x4000 -> 0xC0) and G4 (idx 2 = 0x8000 -> 0x80)
        Assert.Equal(0xC0, frame[11]); // 0x80 | 0x40 (without 0x04 from idx 1)
        Assert.Equal(0x00, frame[12]);
        Assert.Equal(0x80, frame[17]); // G4 high (idx 2)

        // Zero input must still return a zero frame (all masks = 0, intensity = 0)
        byte[] zeroFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(new float[40], vestIntensityPct: 100);
        Assert.Equal(0, zeroFrame[9]);
        Assert.Equal(0, zeroFrame[11]);
    }

    [Fact]
    public void TrueGearEncoder_HardwareIntensity_UsesFull0To100Scale_AndTestFrameStaysWithin100()
    {
        Assert.Equal((byte)0, TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.05f, 100));
        // norm = 0.01/0.95 = 0.01053, shaped = 0.01659 -> 10 + 0.01659 * 90 = 11.49 -> 11
        Assert.Equal((byte)11, TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.06f, 100));
        Assert.Equal((byte)100, TrueGearBlePacketEncoder.MapGainToHardwareIntensity(1.00f, 100));
        Assert.Equal((byte)80, TrueGearBlePacketEncoder.MapGainToHardwareIntensity(1.00f, 80));
        Assert.Equal((byte)50, TrueGearBlePacketEncoder.MapGainToHardwareIntensity(1.00f, 50));

        // Verify full separation above old saturation threshold (gain 0.35 < 0.64 < 1.00)
        byte g35 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.35f, 80);
        byte g64 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(0.64f, 80);
        byte g100 = TrueGearBlePacketEncoder.MapGainToHardwareIntensity(1.00f, 80);
        Assert.True(g35 < g64 && g64 < g100 && g100 == 80, $"Expected strict separation 0.35 ({g35}) < 0.64 ({g64}) < 1.00 ({g100}) == 80");

        byte[] testDefault = TrueGearBlePacketEncoder.EncodeTestVibrationFrame(70);
        byte[] testMax = TrueGearBlePacketEncoder.EncodeTestVibrationFrame(100);
        byte[] testMin = TrueGearBlePacketEncoder.EncodeTestVibrationFrame(1);
        Assert.Equal((byte)70, testDefault[9]);
        Assert.Equal((byte)100, testMax[9]);
        Assert.Equal((byte)1, testMin[9]);
        Assert.Equal((byte)0, TrueGearBlePacketEncoder.EncodeTestVibrationFrame(0)[9]);
    }

    [Fact]
    public void TrueGearEncoder_ShouldEmitVibroUpdate_UsesDefaultDeadband1_AndSupportsCustomDeadband()
    {
        float[] baseGains = new float[40];
        baseGains[0] = 0.50f;
        byte[] baseline = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(baseGains, vestIntensityPct: 80);
        ulong baseMask = TrueGearBlePacketEncoder.ExtractMotorMask(baseline);
        byte baseEnd = baseline[10];

        // First active frame must always emit
        Assert.True(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(false, 0, 0, baseline));

        // Default deadband is 1: identical frame suppressed, 1-unit changes and downward decays emit
        Assert.Equal(1, TrueGearBlePacketEncoder.DefaultVibroIntensityDeadband);
        byte[] identical = TrueGearBlePacketEncoder.EncodeShakeFrame([0], baseEnd, baseEnd);
        Assert.False(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(true, baseMask, baseEnd, identical));

        byte[] oneUnitStep = TrueGearBlePacketEncoder.EncodeShakeFrame([0], (byte)(baseEnd + 1), (byte)(baseEnd + 1));
        Assert.True(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(true, baseMask, baseEnd, oneUnitStep));

        byte[] oneUnitDecay = TrueGearBlePacketEncoder.EncodeShakeFrame([0], baseEnd, (byte)Math.Max(0, baseEnd - 1));
        Assert.True(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(true, baseMask, baseEnd, oneUnitDecay));

        // Motor bitmask change must always emit even at identical intensity
        byte[] maskChange = TrueGearBlePacketEncoder.EncodeShakeFrame([0, 4], baseEnd, baseEnd);
        Assert.True(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(true, baseMask, baseEnd, maskChange));

        // Zero candidate only emits when motors are currently active
        byte[] zeroFrame = TrueGearBlePacketEncoder.EncodeZeroShakeFrame();
        Assert.True(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(true, baseMask, baseEnd, zeroFrame));
        Assert.False(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(false, 0, 0, zeroFrame));

        // Explicit custom deadband (5) suppresses smaller wobbles and allows >= 5 jumps
        byte[] wobble = TrueGearBlePacketEncoder.EncodeShakeFrame([0], (byte)(baseEnd + 3), (byte)(baseEnd + 3));
        Assert.False(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(true, baseMask, baseEnd, wobble, intensityDeadband: 5));

        byte[] largeJump = TrueGearBlePacketEncoder.EncodeShakeFrame([0], (byte)(baseEnd + 5), (byte)(baseEnd + 5));
        Assert.True(TrueGearBlePacketEncoder.ShouldEmitVibroUpdate(true, baseMask, baseEnd, largeJump, intensityDeadband: 5));
    }

    [Fact]
    public void TrueGearEncoder_EncodeSingleVibroFrame_Uses120msSteady_AndResponsiveDecayThreshold()
    {
        Assert.Equal((ushort)120, TrueGearBlePacketEncoder.DefaultVibroDurationMs);

        float[] peak = new float[40];
        float[] latest = new float[40];
        peak[0] = 0.50f;
        latest[0] = 0.49f; // drop = 0.01 < MinDecayDropThreshold (0.02)

        byte[] steadyFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(peak, latest, vestIntensityPct: 80);
        Assert.Equal(TrueGearBlePacketEncoder.DefaultVibroDurationMs, TrueGearBlePacketEncoder.ExtractDurationMs(steadyFrame));
        Assert.Equal(steadyFrame[9], steadyFrame[10]);
        Assert.True(steadyFrame[9] <= 100);

        latest[0] = 0.45f; // drop = 0.05 >= 0.02 -> mild decay ramp with shortened duration
        byte[] mildDecayFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(peak, latest, vestIntensityPct: 80);
        Assert.True(mildDecayFrame[9] > mildDecayFrame[10]);
        Assert.InRange(TrueGearBlePacketEncoder.ExtractDurationMs(mildDecayFrame), (ushort)75, (ushort)100);

        latest[0] = 0.20f; // drop = 0.30 >= 0.02 -> strong decay ramp with shortened duration
        byte[] decayFrame = TrueGearBlePacketEncoder.EncodeSingleVibroFrame(peak, latest, vestIntensityPct: 80);
        Assert.True(decayFrame[9] > decayFrame[10]);
        Assert.InRange(TrueGearBlePacketEncoder.ExtractDurationMs(decayFrame), (ushort)75, (ushort)100);
    }
}
