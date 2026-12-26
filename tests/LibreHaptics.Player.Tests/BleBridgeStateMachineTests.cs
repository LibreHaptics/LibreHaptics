using System.Collections.Concurrent;
using System.Diagnostics;
using LibreHaptics.HAL;

namespace LibreHaptics.Player.Tests;

public sealed class BleBridgeStateMachineTests
{
    [Fact]
    public void NameFilters_DistinguishBhapticsAndTrueGear_DespiteSharedNusUuid()
    {
        Assert.Equal(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, TrueGearBlePacketEncoder.ServiceUuid);
        Assert.Equal(BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);

        Assert.True(BleDeviceNameFilters.IsBhapticsName("TactSuit X40"));
        Assert.True(BleDeviceNameFilters.IsBhapticsName("TactSuit Air"));
        Assert.True(BleDeviceNameFilters.IsBhapticsName("Tactosy2_L"));
        Assert.True(BleDeviceNameFilters.IsBhapticsName("Tactal"));
        Assert.False(BleDeviceNameFilters.IsBhapticsName("Truegear-Vest"));
        Assert.False(BleDeviceNameFilters.IsBhapticsName(string.Empty));

        Assert.True(BleDeviceNameFilters.IsTrueGearName("Truegear-Vest"));
        Assert.True(BleDeviceNameFilters.IsTrueGearName("truegear me02"));
        Assert.False(BleDeviceNameFilters.IsTrueGearName("TactSuit X40"));
        Assert.False(BleDeviceNameFilters.IsTrueGearName(null));
    }

    [Fact]
    public async Task BhapticsBridge_BatteryNotifySuccessVsFailure_And_PayloadParsing()
    {
        var transportOk = new FakeBleGattTransport
        {
            EnableNotificationsResult = true,
            ReadResponses =
            {
                [BhapticsGattProfile.BhapticsBatteryCharacteristicUuid] = [88, 0] // uint16 LE = 88%
            }
        };
        transportOk.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
        transportOk.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.BhapticsBatteryCharacteristicUuid);

        var scanner = new FakeBleScanner();
        using var bridgeOk = new BhapticsBleBridge(
            transportOk,
            scanner,
            BhapticsDeviceModel.TactSuitX40,
            options: new BhapticsBridgeOptions
            {
                NotifyBatteryPollIntervalMs = 200,
                FallbackBatteryPollIntervalMs = 20,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridgeOk.ConnectAsync("AA:BB:CC:DD:EE:01"));
        Assert.True(bridgeOk.HasBatteryReading);
        Assert.Equal((byte)88, bridgeOk.BatteryLevelPct);

        // Emit notification with firmware trailing garbage in byte[1] (> 100 uint16 -> fallback to byte[0])
        transportOk.RaiseNotification(BhapticsGattProfile.BhapticsBatteryCharacteristicUuid, [42, 0xFE]);
        Assert.Equal((byte)42, bridgeOk.BatteryLevelPct);

        // Verify fallback polling runs fast (~20 ms) when CCCD enable fails
        var transportFailNotify = new FakeBleGattTransport
        {
            EnableNotificationsResult = false,
            ReadResponses =
            {
                [BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid] = [61]
            }
        };
        transportFailNotify.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
        transportFailNotify.AddCharacteristic(BhapticsGattProfile.StandardBatteryServiceUuid, BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid);

        using var bridgeFallback = new BhapticsBleBridge(
            transportFailNotify,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactSuitX16,
            options: new BhapticsBridgeOptions
            {
                NotifyBatteryPollIntervalMs = 5_000,
                FallbackBatteryPollIntervalMs = 25,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridgeFallback.ConnectAsync("AA:BB:CC:DD:EE:02"));
        Assert.Equal((byte)61, bridgeFallback.BatteryLevelPct);

        transportFailNotify.ReadResponses[BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid] = [55];
        Assert.True(SpinWait.SpinUntil(() => bridgeFallback.BatteryLevelPct == 55, 800));
    }

    [Fact]
    public async Task BhapticsBridge_EnforcesErmHold_Keepalive_IntensityZero_And_EmergencyStopFlush()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactSuitX16,
            initialIntensityPct: 100,
            options: new BhapticsBridgeOptions
            {
                MinIntervalMs = 10.0,
                MinErmHoldMs = 80.0,
                KeepaliveIntervalMs = 140.0,
                EmergencyRetryDelayMs = 5,
                DisposeEmergencyWaitMs = 100,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:16"));

        float[] pulse = new float[16];
        pulse[0] = 1.0f;
        bridge.SubmitFrame(pulse);

        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 800));
        byte[] firstWrite = transport.Writes.First().Payload;
        Assert.Equal(8, firstWrite.Length);
        Assert.True(firstWrite[0] > 0);

        // Immediately submit zero frame: ERM hold (80 ms) must defer zero until >= 80 ms passes
        bridge.SubmitFrame(new float[16]);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Skip(1).Any(w => w.Payload.All(b => b == 0)), 1200));
        var firstEntry = transport.Writes.First();
        var zeroEntry = transport.Writes.Skip(1).First(w => w.Payload.All(b => b == 0));
        double actualHoldMs = (zeroEntry.TimestampTicks - firstEntry.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
        Assert.True(
            actualHoldMs >= 70.0,
            $"Expected ERM hold (80 ms) to defer zero frame, but zero arrived after {actualHoldMs:F1} ms");

        // Test keepalive on sustained non-zero burst, then IntensityPct = 0 immediate zero
        bridge.SubmitFrame(pulse);
        int writesBeforeKeepalive = transport.Writes.Count;
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= writesBeforeKeepalive + 2, 1200));

        int countBeforeMute = transport.Writes.Count;
        bridge.IntensityPct = 0;
        Assert.True(SpinWait.SpinUntil(
            () => transport.Writes.Skip(countBeforeMute).Any(w => w.Payload.All(b => b == 0)),
            500));

        // Verify Dispose calls EmergencyStop and transmits zero frame before disconnecting
        bridge.IntensityPct = 100;
        int countBeforeFinalPulse = transport.Writes.Count;
        bridge.SubmitFrame(pulse);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count > countBeforeFinalPulse, 800));
        int countBeforeDispose = transport.Writes.Count;
        bridge.Dispose();
        Assert.Contains(transport.Writes.Skip(countBeforeDispose), w => w.Payload.All(b => b == 0));
    }

    [Fact]
    public async Task BhapticsBridge_RetriesEmergencyStop_And_ReconnectsWithBackoff()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactalHead,
            options: new BhapticsBridgeOptions
            {
                EmergencyRetryDelayMs = 5,
                DisposeEmergencyWaitMs = 100,
                ReconnectDelaysMs = [20, 40]
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:03"));

        // Fail first EmergencyStop write attempt; retry must succeed
        transport.FailNextWrites = 1;
        bridge.EmergencyStop();
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(w => w.Payload.All(b => b == 0)), 800));

        // Drop transport connection unexpectedly -> reconnect backoff triggers
        transport.SimulateUnexpectedDisconnect();
        Assert.False(bridge.IsConnected);
        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 1000));
        Assert.True(transport.ConnectCalls >= 2);
    }

    [Fact]
    public async Task TrueGearBridge_AlternatesErmAndEms_SendsEmsZeroBeforeShakeZero_And_ParsesTelemetry()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 20.0,
                RefreshIntervalMs = 60.0,
                MinErmHoldMs = 50.0,
                MinEmsRetriggerMs = 40.0,
                EmergencyGapMs = 15,
                DisposeEmergencyWaitMs = 100,
                ReconnectDelaysMs = [20]
            });

        TrueGearTelemetry? lastTelemetry = null;
        bridge.TelemetryReceived += t => lastTelemetry = t;

        Assert.False(bridge.HasBatteryReading);
        Assert.Equal((byte)0, bridge.BatteryLevelPct);

        Assert.True(await bridge.ConnectAsync("TT:11:22:33:44:55"));
        Assert.True(bridge.IsConnected);

        // Parse 0x81 telemetry: main 4150 mV (100%), left active 3725 mV (50%), right inactive
        byte[] telemetryPacket = new byte[20];
        telemetryPacket[0] = 0x68;
        telemetryPacket[1] = 0x68;
        telemetryPacket[2] = 0x01;
        telemetryPacket[3] = TrueGearBlePacketEncoder.TelemetryMarkerByte;
        telemetryPacket[9] = 4150 >> 8;
        telemetryPacket[10] = 4150 & 0xFF;
        telemetryPacket[11] = 0x01;
        telemetryPacket[13] = 3725 >> 8;
        telemetryPacket[14] = 3725 & 0xFF;
        telemetryPacket[15] = 0x00;
        telemetryPacket[19] = 0x16;

        transport.RaiseNotification(TrueGearBlePacketEncoder.TxCharacteristicUuid, telemetryPacket);
        Assert.True(bridge.HasBatteryReading);
        Assert.Equal((byte)100, bridge.BatteryLevelPct);
        Assert.True(bridge.LeftArmEmsConnected);
        Assert.Equal((byte)50, bridge.LeftArmBatteryPct);
        Assert.False(bridge.RightArmEmsConnected);
        Assert.Equal((byte)0, bridge.RightArmBatteryPct);
        Assert.NotNull(lastTelemetry);

        // Submit frame with BOTH torso vibration and left arm EMS:
        // fair alternation sends Shake (0x01) first, then FadeIn EMS (0x12) on next slot
        float[] gains = new float[42];
        gains[0] = 0.85f;
        gains[40] = 0.90f;
        bridge.SubmitFrame(gains, new EmsFrameParameters(MaxCurrentMa: 60f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));

        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 2, 1000));
        var initialWrites = transport.Writes.ToArray();
        Assert.Equal(TrueGearBlePacketEncoder.ActionTypeShake, initialWrites[0].Payload[3]);
        Assert.Equal((byte)TrueGearBleEmsType.FadeIn, initialWrites[1].Payload[3]);

        // Test frames go through serialized writer
        int beforeTest = transport.Writes.Count;
        bridge.SendTestVibration();
        bridge.SendTestEmsBothArms();
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= beforeTest + 2, 1000));

        // EmergencyStop MUST transmit EMS zero BEFORE Shake zero
        int beforeEstop = transport.Writes.Count;
        bridge.EmergencyStop();
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= beforeEstop + 2, 1000));

        var estopWrites = transport.Writes.Skip(beforeEstop).ToArray();
        Assert.Equal((byte)TrueGearBleEmsType.Once, estopWrites[0].Payload[3]); // EncodeZeroEmsFrame (0x10, 0 mA)
        Assert.Equal(0, estopWrites[0].Payload[11] | estopWrites[0].Payload[12]);
        Assert.Equal(TrueGearBlePacketEncoder.ActionTypeShake, estopWrites[1].Payload[3]); // EncodeZeroShakeFrame
        Assert.Equal((byte)0, estopWrites[1].Payload[9]);
    }

    [Fact]
    public async Task BhapticsBridge_Reconnect_DoesNotCancelOwnToken_And_RetriesAcrossBackoffDelays()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactSuitX16,
            options: new BhapticsBridgeOptions
            {
                ReconnectDelaysMs = [20, 35, 50]
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:10"));
        Assert.Equal(1, transport.ConnectCalls);

        // First reconnect attempt fails, second attempt must still run (not self-cancelled) and succeed
        transport.FailNextConnects = 1;
        transport.SimulateUnexpectedDisconnect();
        Assert.False(bridge.IsConnected);

        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2000));
        Assert.Equal(3, transport.ConnectCalls);
        Assert.Equal(0, transport.CancelledConnectCalls);
    }

    [Fact]
    public async Task TrueGearBridge_Reconnect_DoesNotCancelOwnToken_And_RetriesAcrossBackoffDelays()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                ReconnectDelaysMs = [20, 35, 50]
            });

        Assert.True(await bridge.ConnectAsync("TT:AA:BB:CC:DD:01"));
        Assert.Equal(1, transport.ConnectCalls);

        transport.FailNextConnects = 1;
        transport.SimulateUnexpectedDisconnect();
        Assert.False(bridge.IsConnected);

        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2000));
        Assert.Equal(3, transport.ConnectCalls);
        Assert.Equal(0, transport.CancelledConnectCalls);
    }

    [Fact]
    public async Task BleBridges_DisposeWithHungWrite_DoesNotThrowObjectDisposedException()
    {
        var transport = new FakeBleGattTransport { WriteDelayMs = 700 };
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactalHead,
            options: new BhapticsBridgeOptions
            {
                WriteTimeoutMs = 900,
                DisposeEmergencyWaitMs = 50,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:99"));
        float[] pulse = new float[6];
        pulse[0] = 1.0f;
        bridge.SubmitFrame(pulse);

        await Task.Delay(40);
        Exception? ex = Record.Exception(() => bridge.Dispose());
        Assert.Null(ex);
        await Task.Delay(750);
    }

    [Fact]
    public async Task BleBridges_TrackWriteFailureReasons_Timeouts_And_LatencyDiagnostics()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactalHead,
            options: new BhapticsBridgeOptions
            {
                MinIntervalMs = 5,
                WriteTimeoutMs = 40,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:77"));

        // 1. Force stack rejection on first write, then allow subsequent write to succeed
        transport.ForcedWriteFailureReason = BleWriteFailureReason.RejectedByStack;
        transport.FailNextWrites = 1;

        float[] pulse = new float[6];
        pulse[0] = 0.8f;
        bridge.SubmitFrame(pulse);
        Assert.True(SpinWait.SpinUntil(() => bridge.GetDiagnostics().FailedWrites >= 1, 1000));
        var diagAfterReject = bridge.GetDiagnostics();
        Assert.Equal(BleWriteFailureReason.RejectedByStack, diagAfterReject.LastFailureReason);

        // 2. Force write timeout (120 ms > WriteTimeoutMs 40 ms)
        transport.ForcedWriteFailureReason = null;
        transport.WriteDelayMs = 120;
        pulse[1] = 0.9f;
        bridge.SubmitFrame(pulse);
        Assert.True(SpinWait.SpinUntil(() => bridge.GetDiagnostics().TimeoutWrites >= 1, 1200));

        var diagAfterTimeout = bridge.GetDiagnostics();
        Assert.Equal(BleWriteFailureReason.Timeout, diagAfterTimeout.LastFailureReason);
        Assert.True(diagAfterTimeout.TotalWrites >= 2);
        Assert.True(diagAfterTimeout.AverageWriteDurationMs >= 0.0);

        // 3. Normal fast write succeeds and records EmergencyStop delivery
        transport.WriteDelayMs = 0;
        bridge.EmergencyStop();
        Assert.True(SpinWait.SpinUntil(() => bridge.LastEmergencyStopDelivered, 1000));
        Assert.True(bridge.GetDiagnostics().LastEmergencyStopDelivered);
    }

    [Fact]
    public async Task TrueGearBridge_SendTestEmsBothArms_ScalesCurrentByValidatedEms()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions { ReconnectDelaysMs = [] });
        bridge.EmsIntensityPct = 50;

        Assert.True(await bridge.ConnectAsync("TT:11:22:33:44:99"));

        bridge.SendTestEmsBothArms(new EmsFrameParameters(MaxCurrentMa: 20f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 1000));
        byte[] lowFrame = transport.Writes.Last().Payload;
        ushort lowEndCurrent = (ushort)((lowFrame[13] << 8) | lowFrame[14]);

        int beforeHigh = transport.Writes.Count;
        bridge.SendTestEmsBothArms(new EmsFrameParameters(MaxCurrentMa: 80f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count > beforeHigh, 1000));
        byte[] highFrame = transport.Writes.Last().Payload;
        ushort highEndCurrent = (ushort)((highFrame[13] << 8) | highFrame[14]);

        Assert.True(lowEndCurrent > 0);
        Assert.True(highEndCurrent > lowEndCurrent);
    }

    private static void WaitPreciseMs(double milliseconds)
    {
        long start = Stopwatch.GetTimestamp();
        var spin = new SpinWait();
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < milliseconds)
        {
            spin.SpinOnce(sleep1Threshold: -1);
        }
    }

    [Fact]
    public async Task TrueGearBridge_SteadyEffectWithSmallWobbles_SendsSingleLongPacketWithoutRestartSpam()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 10.0,
                RefreshIntervalMs = 200.0,
                VibroIntensityDeadband = 5,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("TT:ST:11:22:33:44"));
        Assert.Equal((ushort)120, TrueGearBlePacketEncoder.DefaultVibroDurationMs);

        float[] wobbleLevels = [0.30f, 0.28f, 0.32f, 0.29f];
        var softHints = new VibroFrameHints(ActiveBraking: false, PeakSharpness: 0.15f, DominantFreqHz: 100f);

        float[] initialFrame = new float[42];
        initialFrame[0] = wobbleLevels[0];
        bridge.SubmitFrame(initialFrame, null, in softHints);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 500));
        long firstWriteTicks = transport.Writes.First().TimestampTicks;

        foreach (float level in wobbleLevels.Skip(1))
        {
            WaitPreciseMs(12);
            float[] frame = new float[42];
            frame[0] = level;
            bridge.SubmitFrame(frame, null, in softHints);
        }
        WaitPreciseMs(12);

        var writesAfterWobbles = transport.Writes.ToArray();
        double elapsedSinceFirstMs = Stopwatch.GetElapsedTime(firstWriteTicks).TotalMilliseconds;
        foreach (var w in writesAfterWobbles.Skip(1))
        {
            double deltaMs = Stopwatch.GetElapsedTime(firstWriteTicks, w.TimestampTicks).TotalMilliseconds;
            Assert.True(deltaMs >= 85.0,
                $"Unexpected restart spam write at +{deltaMs:F1} ms (expected only keepalive refresh >= 95 ms).");
        }
        if (elapsedSinceFirstMs < 80.0)
        {
            Assert.Single(writesAfterWobbles);
        }

        byte[] first = writesAfterWobbles[0].Payload;
        Assert.Equal(TrueGearBlePacketEncoder.ActionTypeShake, first[3]);
        Assert.Equal(TrueGearBlePacketEncoder.DefaultVibroDurationMs, TrueGearBlePacketEncoder.ExtractDurationMs(first));
        Assert.Equal(first[9], first[10]);
        Assert.InRange(first[9], (byte)1, (byte)100);

        // Adding a second motor to the mask must emit immediately
        int countBeforeTwoMotors = transport.Writes.Count;
        float[] twoMotors = new float[42];
        twoMotors[0] = 0.30f;
        twoMotors[4] = 0.30f;
        bridge.SubmitFrame(twoMotors, null, in softHints);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count > countBeforeTwoMotors, 800));

        // Dropping to zero must transmit ZeroShake cleanly
        int countBeforeZero = transport.Writes.Count;
        bridge.SubmitFrame(new float[42], null, VibroFrameHints.Default);
        Assert.True(SpinWait.SpinUntil(
            () => transport.Writes.Skip(countBeforeZero).Any(w => w.Payload[3] == TrueGearBlePacketEncoder.ActionTypeShake && w.Payload[9] == 0),
            800));
    }

    [Fact]
    public async Task TrueGearBridge_ColdStartKickstart_HandsOffToSteadyLongPacketWithoutDropout()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 10.0,
                RefreshIntervalMs = TrueGearBlePacketEncoder.VibroRefreshIntervalMs,
                VibroIntensityDeadband = 5,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("TT:KS:11:22:33:44"));

        float[] steady = new float[42];
        steady[0] = 0.50f;
        var sharpHints = new VibroFrameHints(ActiveBraking: false, PeakSharpness: 0.95f, DominantFreqHz: 140f);

        bridge.SubmitFrame(steady, null, in sharpHints);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 500));

        long handoffWaitStart = Stopwatch.GetTimestamp();
        while (transport.Writes.Count < 2 && Stopwatch.GetElapsedTime(handoffWaitStart).TotalMilliseconds < 500.0)
        {
            bridge.SubmitFrame(steady, null, in sharpHints);
            WaitPreciseMs(10);
        }

        Assert.True(transport.Writes.Count >= 2, "Expected kickstart handoff to produce a 2nd steady packet within 500 ms.");
        var initial = transport.Writes.ToArray();
        Assert.True(initial[0].Payload[9] > initial[0].Payload[10],
            $"First write should be cold-start kickstart ramp ({initial[0].Payload[9]} -> {initial[0].Payload[10]})");
        Assert.Equal((ushort)110, TrueGearBlePacketEncoder.ExtractDurationMs(initial[0].Payload));

        Assert.Equal(initial[1].Payload[9], initial[1].Payload[10]);
        Assert.Equal(TrueGearBlePacketEncoder.DefaultVibroDurationMs, TrueGearBlePacketEncoder.ExtractDurationMs(initial[1].Payload));

        long secondWriteTicks = initial[1].TimestampTicks;

        // Additional ~24 ms of identical steady frames must not trigger a premature 3rd write (well below 80 ms refresh)
        for (int i = 0; i < 2; i++)
        {
            bridge.SubmitFrame(steady, null, in sharpHints);
            WaitPreciseMs(12);
        }

        var afterSteady = transport.Writes.ToArray();
        double elapsedSinceSecondMs = Stopwatch.GetElapsedTime(secondWriteTicks).TotalMilliseconds;
        foreach (var w in afterSteady.Skip(2))
        {
            double deltaMs = Stopwatch.GetElapsedTime(secondWriteTicks, w.TimestampTicks).TotalMilliseconds;
            Assert.True(deltaMs >= 70.0,
                $"Unexpected premature 3rd write at +{deltaMs:F1} ms after steady handoff (refresh is {TrueGearBlePacketEncoder.VibroRefreshIntervalMs} ms).");
        }
        if (elapsedSinceSecondMs < 65.0)
        {
            Assert.Equal(2, afterSteady.Length);
        }
    }

    [Fact]
    public async Task TrueGearBridge_DefaultOptions_EmitsSmallDynamicBeatChangesWithoutSwallowing()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 20.0,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("TT:DB:11:22:33:44"));

        var softHints = new VibroFrameHints(ActiveBraking: false, PeakSharpness: 0.15f, DominantFreqHz: 100f);
        float[] beat1 = new float[42];
        beat1[0] = 0.50f;
        bridge.SubmitFrame(beat1, null, in softHints);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 500));

        byte[] first = transport.Writes.First().Payload;
        Assert.Equal((ushort)120, TrueGearBlePacketEncoder.ExtractDurationMs(first));

        // +3 hardware intensity units on the same motor mask (previously swallowed by deadband = 5)
        float[] beat2 = new float[42];
        beat2[0] = 0.54f;
        bridge.SubmitFrame(beat2, null, in softHints);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 2, 150));

        byte[] second = transport.Writes.Skip(1).First().Payload;
        Assert.True(second[9] > first[9], $"Expected beat 2 intensity ({second[9]}) > beat 1 intensity ({first[9]})");
    }

    [Fact]
    public async Task TrueGearBridge_SpatialSweepAndStop_CapsPacketDurationAndStopsCleanly()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 20.0,
                ReconnectDelaysMs = []
            })
        {
            VestIntensityPct = 63
        };

        Assert.True(await bridge.ConnectAsync("TT:SW:11:22:33:44"));

        int[] sweepRows = [0, 4, 8, 16];
        var hints = new VibroFrameHints(ActiveBraking: false, PeakSharpness: 0.75f, DominantFreqHz: 115f);
        foreach (int startMotor in sweepRows)
        {
            float[] frame = new float[42];
            frame[startMotor] = 0.45f;
            frame[startMotor + 1] = 0.45f;
            bridge.SubmitFrame(frame, null, in hints);
            await Task.Delay(40);
        }

        bridge.SubmitFrame(new float[42], null, VibroFrameHints.Default);
        Assert.True(SpinWait.SpinUntil(
            () => transport.Writes.Any(w =>
                w.Payload[3] == TrueGearBlePacketEncoder.ActionTypeShake &&
                w.Payload[9] == 0 &&
                w.Payload[10] == 0),
            800));

        int writesAtStop = transport.Writes.Count;
        await Task.Delay(200);
        Assert.Equal(writesAtStop, transport.Writes.Count);

        var activeWrites = transport.Writes
            .Where(w => w.Payload[3] == TrueGearBlePacketEncoder.ActionTypeShake && w.Payload[9] > 0)
            .ToArray();
        Assert.NotEmpty(activeWrites);
        Assert.All(activeWrites, w =>
            Assert.True(
                TrueGearBlePacketEncoder.ExtractDurationMs(w.Payload) <= TrueGearBlePacketEncoder.DefaultVibroDurationMs,
                $"Expected duration <= {TrueGearBlePacketEncoder.DefaultVibroDurationMs} ms, got {TrueGearBlePacketEncoder.ExtractDurationMs(w.Payload)} ms"));
    }

    [Fact]
    public async Task TrueGearBridge_StartScanAsync_AutoConnectsOnAsyncDiscoveryAfterStartReturns()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        var scanner = new FakeBleScanner
        {
            EmitAsyncAfterStart = true,
            AsyncEmitDelayMs = 40,
            AsyncDevices =
            [
                new DiscoveredBleDevice("Truegear-ME02", "TT:AA:BB:CC:DD:01", -60),
                new DiscoveredBleDevice("Truegear-ME02", "TT:AA:BB:CC:DD:01", -58),
                new DiscoveredBleDevice("Truegear-ME02", "TT:AA:BB:CC:DD:01", -55)
            ]
        };

        using var bridge = new TrueGearBleBridge(
            transport,
            scanner,
            options: new TrueGearBridgeOptions { PairedScanFallbackDelayMs = 0, ReconnectDelaysMs = [] });

        Assert.True(await bridge.StartScanAsync(autoConnect: true, forceRestart: true));
        Assert.False(bridge.IsConnected);

        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2000));
        await Task.Delay(120);
        Assert.Equal(1, transport.ConnectCalls);
        Assert.Equal("TT:AA:BB:CC:DD:01", bridge.TargetDeviceAddress);
    }

    [Fact]
    public async Task TrueGearBridge_StartScanAsync_PrioritizesConnectedSystemDevice_AndFallsBackToScanWhenFailed()
    {
        // A: already connected device is chosen directly without starting an active scan
        var transportA = new FakeBleGattTransport();
        transportA.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transportA.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        var scannerA = new FakeBleScanner
        {
            ConnectedDevices = [new DiscoveredBleDevice("Truegear-Connected", "TT:CC:00:00:00:01", -45)]
        };

        using (var bridgeA = new TrueGearBleBridge(
                   transportA,
                   scannerA,
                   options: new TrueGearBridgeOptions { ReconnectDelaysMs = [] }))
        {
            Assert.True(await bridgeA.StartScanAsync(autoConnect: true));
            Assert.True(bridgeA.IsConnected);
            Assert.Equal(0, scannerA.StartScanCalls);
            Assert.Equal(1, transportA.ConnectCalls);
        }

        // B: failed connected device falls back to active scan and forceRestart allows connecting to a different MAC
        var transportB = new FakeBleGattTransport { FailNextConnects = 1 };
        transportB.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transportB.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        var scannerB = new FakeBleScanner
        {
            ConnectedDevices = [new DiscoveredBleDevice("Truegear-Old", "TT:CC:00:00:00:02", -45)],
            EmitAsyncAfterStart = true,
            AsyncEmitDelayMs = 40,
            AsyncDevices =
            [
                new DiscoveredBleDevice("Truegear-Old", "TT:CC:00:00:00:02", -50),
                new DiscoveredBleDevice("Truegear-New", "TT:NEW:00:00:00:03", -50)
            ]
        };

        using var bridgeB = new TrueGearBleBridge(
            transportB,
            scannerB,
            targetDeviceAddress: "TT:OLD:00:00:00:01",
            options: new TrueGearBridgeOptions { PairedScanFallbackDelayMs = 0, ReconnectDelaysMs = [] });

        Assert.True(await bridgeB.StartScanAsync(autoConnect: true, forceRestart: true));
        Assert.Equal(1, scannerB.StartScanCalls);
        Assert.True(SpinWait.SpinUntil(() => bridgeB.IsConnected, 2000));
        Assert.Equal("TT:NEW:00:00:00:03", transportB.ConnectedAddress);
    }

    [Fact]
    public async Task TrueGearBridge_StartScanAsync_PairedFallbackRunsWhenNoAdvertisementArrives()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        var scanner = new FakeBleScanner
        {
            EmitKnownOnStart = false,
            KnownDevices = [new DiscoveredBleDevice("Truegear-Paired", "TT:PA:00:00:00:01", -55)]
        };

        using var bridge = new TrueGearBleBridge(
            transport,
            scanner,
            options: new TrueGearBridgeOptions { PairedScanFallbackDelayMs = 40, ReconnectDelaysMs = [] });

        Assert.True(await bridge.StartScanAsync(autoConnect: true));
        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2000));
        Assert.Equal("TT:PA:00:00:00:01", transport.ConnectedAddress);
    }

    [Fact]
    public async Task BleBridges_DoNotAnnounceConnectedWhenTransportDropsDuringHandshake()
    {
        // TrueGear drops during EnableNotificationsAsync
        var tgTransport = new FakeBleGattTransport { DisconnectDuringEnableNotifications = true };
        tgTransport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        tgTransport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var tgBridge = new TrueGearBleBridge(
            tgTransport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions { ReconnectDelaysMs = [] });
        bool tgAnnouncedConnected = false;
        tgBridge.ConnectionStateChanged += connected => { if (connected) tgAnnouncedConnected = true; };

        Assert.False(await tgBridge.ConnectAsync("TT:DR:00:00:00:01"));
        Assert.False(tgBridge.IsConnected);
        Assert.False(tgAnnouncedConnected);

        // bHaptics drops during battery notification setup
        var bhTransport = new FakeBleGattTransport { DisconnectDuringEnableNotifications = true };
        bhTransport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
        bhTransport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.BhapticsBatteryCharacteristicUuid);

        using var bhBridge = new BhapticsBleBridge(
            bhTransport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactSuitX16,
            options: new BhapticsBridgeOptions { ReconnectDelaysMs = [] });
        bool bhAnnouncedConnected = false;
        bhBridge.ConnectionStateChanged += connected => { if (connected) bhAnnouncedConnected = true; };

        Assert.False(await bhBridge.ConnectAsync("AA:DR:00:00:00:01"));
        Assert.False(bhBridge.IsConnected);
        Assert.False(bhAnnouncedConnected);
    }

    [Fact]
    public async Task BleBridges_SupersededConnectAttemptDoesNotClearIsConnecting()
    {
        var attempt1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttempt1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttempt2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callNumber = 0;

        var tgTransport = new FakeBleGattTransport
        {
            OnConnectAsync = async (addr, ct) =>
            {
                int n = Interlocked.Increment(ref callNumber);
                if (n == 1)
                {
                    attempt1Entered.TrySetResult();
                    await releaseAttempt1.Task;
                    ct.ThrowIfCancellationRequested();
                    return false;
                }

                attempt2Entered.TrySetResult();
                await releaseAttempt2.Task;
                return !ct.IsCancellationRequested;
            }
        };
        tgTransport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        tgTransport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        var tgScanner = new FakeBleScanner
        {
            ConnectedDevices = [new DiscoveredBleDevice("Truegear-ME02", "TT:02:00:00:00:02", -50)]
        };

        using var tgBridge = new TrueGearBleBridge(
            tgTransport,
            tgScanner,
            options: new TrueGearBridgeOptions { ReconnectDelaysMs = [] });

        Task<bool> first = tgBridge.ConnectAsync("TT:01:00:00:00:01");
        await attempt1Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Task<bool> second = tgBridge.ConnectAsync("TT:02:00:00:00:02");
        await attempt2Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        releaseAttempt1.TrySetResult();
        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));

        // If the superseded first attempt had cleared _isConnecting, TryConnectFromSystemBluetooth would trigger a 3rd connect call.
        Assert.False(tgBridge.TryConnectFromSystemBluetooth());
        Assert.Equal(2, tgTransport.ConnectCalls);

        releaseAttempt2.TrySetResult();
        Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(tgBridge.IsConnected);
    }

    [Fact]
    public void BleBridges_PropagateScannerErrorToBridgeError()
    {
        var tgScanner = new FakeBleScanner();
        using var tgBridge = new TrueGearBleBridge(new FakeBleGattTransport(), tgScanner);
        string? tgError = null;
        tgBridge.BridgeError += err => tgError = err;

        tgScanner.RaiseScannerError("RadioNotAvailable");
        Assert.Equal("RadioNotAvailable", tgError);
        Assert.Equal("RadioNotAvailable", tgBridge.LastError);

        var bhScanner = new FakeBleScanner();
        using var bhBridge = new BhapticsBleBridge(new FakeBleGattTransport(), bhScanner);
        string? bhError = null;
        bhBridge.BridgeError += err => bhError = err;

        bhScanner.RaiseScannerError("Bluetooth disabled");
        Assert.Equal("Bluetooth disabled", bhError);
        Assert.Equal("Bluetooth disabled", bhBridge.LastError);
    }

    [Fact]
    public async Task BhapticsBridge_StartScanAsync_EmitsKnownSystemDevices()
    {
        var scanner = new FakeBleScanner
        {
            EmitKnownOnStart = false,
            KnownDevices = [new DiscoveredBleDevice("TactSuit X40", "AA:BB:CC:DD:EE:40", -55)]
        };

        using var bridge = new BhapticsBleBridge(new FakeBleGattTransport(), scanner, BhapticsDeviceModel.TactSuitX40);
        DiscoveredBleDevice? discovered = null;
        bridge.DeviceDiscovered += dev => discovered = dev;

        Assert.True(await bridge.StartScanAsync());
        Assert.NotNull(discovered);
        Assert.Equal("AA:BB:CC:DD:EE:40", discovered!.Address);
    }

    [Fact]
    public async Task TrueGearBridge_StartScanAsync_FailedConnectedSystemDevice_DoesNotPolluteTargetOrBlockActiveScan()
    {
        var transport = new FakeBleGattTransport { FailNextConnects = 1 };
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        var scanner = new FakeBleScanner
        {
            ConnectedDevices = [new DiscoveredBleDevice("Truegear-Stale", "TT:ST:00:00:00:01", -50)],
            EmitAsyncAfterStart = true,
            AsyncEmitDelayMs = 40,
            AsyncDevices = [new DiscoveredBleDevice("Truegear-Live", "TT:LV:00:00:00:02", -48)]
        };

        using var bridge = new TrueGearBleBridge(
            transport,
            scanner,
            targetDeviceAddress: null,
            options: new TrueGearBridgeOptions { PairedScanFallbackDelayMs = 0, ReconnectDelaysMs = [] });

        Assert.True(await bridge.StartScanAsync(autoConnect: true, forceRestart: false));
        Assert.Equal(1, scanner.StartScanCalls);
        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2000));
        Assert.Equal("TT:LV:00:00:00:02", transport.ConnectedAddress);
        Assert.Equal("TT:LV:00:00:00:02", bridge.TargetDeviceAddress);
    }

    [Fact]
    public async Task TrueGearBridge_StartScanAsync_FailedPairedFallback_ResumesScanAndConnectsLiveAd()
    {
        var transport = new FakeBleGattTransport { FailNextConnects = 1 };
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        var scanner = new FakeBleScanner
        {
            EmitKnownOnStart = false,
            KnownDevices = [new DiscoveredBleDevice("Truegear-Offline", "TT:OF:00:00:00:01", -60)],
            EmitAsyncAfterStart = true,
            EmitAsyncFromScanCall = 2,
            AsyncEmitDelayMs = 40,
            AsyncDevices = [new DiscoveredBleDevice("Truegear-Live", "TT:LV:00:00:00:09", -46)]
        };

        using var bridge = new TrueGearBleBridge(
            transport,
            scanner,
            options: new TrueGearBridgeOptions { PairedScanFallbackDelayMs = 40, ReconnectDelaysMs = [] });

        Assert.True(await bridge.StartScanAsync(autoConnect: true, timeoutMs: 5_000));
        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2500));
        Assert.True(scanner.StartScanCalls >= 2);
        Assert.Equal("TT:LV:00:00:00:09", transport.ConnectedAddress);
        Assert.Equal("TT:LV:00:00:00:09", bridge.TargetDeviceAddress);
    }

    private sealed class FakeBleScanner : IBleScanner
    {
        public bool IsScanning { get; private set; }
        public int StartScanCalls { get; private set; }
        public bool EmitKnownOnStart { get; set; } = true;
        public bool EmitAsyncAfterStart { get; set; }
        public int EmitAsyncFromScanCall { get; set; } = 1;
        public int AsyncEmitDelayMs { get; set; } = 30;
        public List<DiscoveredBleDevice> ConnectedDevices { get; set; } = new();
        public List<DiscoveredBleDevice> KnownDevices { get; set; } = new();
        public List<DiscoveredBleDevice> AsyncDevices { get; set; } = new();

        public event Action<DiscoveredBleDevice>? DeviceDiscovered;
        public event Action<bool>? ScanningStateChanged;
        public event Action<string>? ScannerError;

        public Task StartScanAsync(Func<string, bool> nameFilter, int timeoutMs = 12000, CancellationToken ct = default)
        {
            int callNum = ++StartScanCalls;
            IsScanning = true;
            ScanningStateChanged?.Invoke(true);
            if (EmitKnownOnStart)
            {
                foreach (var d in KnownDevices)
                {
                    if (nameFilter(d.Name))
                        DeviceDiscovered?.Invoke(d);
                }
            }
            if (EmitAsyncAfterStart && callNum >= EmitAsyncFromScanCall && AsyncDevices.Count > 0)
            {
                var snapshot = AsyncDevices.ToList();
                int delayMs = AsyncEmitDelayMs;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    foreach (var d in snapshot)
                    {
                        if (!IsScanning)
                            break;
                        if (nameFilter(d.Name))
                            DeviceDiscovered?.Invoke(d);
                    }
                });
            }
            return Task.CompletedTask;
        }

        public Task StopScanAsync()
        {
            if (IsScanning)
            {
                IsScanning = false;
                ScanningStateChanged?.Invoke(false);
            }
            return Task.CompletedTask;
        }

        public IReadOnlyList<DiscoveredBleDevice> GetConnectedSystemDevices(Func<string, bool> nameFilter)
            => ConnectedDevices.Where(d => nameFilter(d.Name)).ToList();

        public IReadOnlyList<DiscoveredBleDevice> GetKnownSystemDevices(Func<string, bool> nameFilter)
            => KnownDevices.Where(d => nameFilter(d.Name)).ToList();

        public void RaiseScannerError(string message) => ScannerError?.Invoke(message);

        public void Dispose() => IsScanning = false;
    }

    private sealed class FakeBleGattTransport : IBleGattTransport
    {
        private readonly HashSet<(Guid Service, Guid Char)> _chars = new();
        private volatile bool _connected;

        public ConcurrentQueue<(Guid CharUuid, byte[] Payload, long TimestampTicks)> Writes { get; } = new();
        public Dictionary<Guid, byte[]> ReadResponses { get; } = new();
        public bool EnableNotificationsResult { get; set; } = true;
        public bool DisconnectDuringEnableNotifications { get; set; }
        public Func<string, CancellationToken, Task<bool>>? OnConnectAsync { get; set; }
        public int FailNextWrites { get; set; }
        public int FailNextConnects { get; set; }
        public int WriteDelayMs { get; set; }
        public BleWriteFailureReason? ForcedWriteFailureReason { get; set; }
        public int ConnectCalls { get; private set; }
        public int CancelledConnectCalls { get; private set; }

        public bool IsConnected => _connected;
        public string? ConnectedAddress { get; private set; }
        public string? ConnectedName { get; private set; }

        public event Action<bool>? ConnectionStateChanged;
        public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
#pragma warning disable CS0067
        public event Action<string>? TransportError;
#pragma warning restore CS0067

        public void AddCharacteristic(Guid serviceUuid, Guid charUuid) => _chars.Add((serviceUuid, charUuid));

        public async Task<bool> ConnectAsync(string address, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
            {
                CancelledConnectCalls++;
                ct.ThrowIfCancellationRequested();
            }

            ConnectCalls++;
            if (OnConnectAsync != null)
            {
                bool customOk = await OnConnectAsync(address, ct).ConfigureAwait(false);
                if (!customOk)
                    return false;

                ConnectedAddress = address;
                ConnectedName = "FakeBle";
                _connected = true;
                ConnectionStateChanged?.Invoke(true);
                return true;
            }

            if (FailNextConnects > 0)
            {
                FailNextConnects--;
                return false;
            }

            ConnectedAddress = address;
            ConnectedName = "FakeBle";
            _connected = true;
            ConnectionStateChanged?.Invoke(true);
            return true;
        }

        public Task DisconnectAsync()
        {
            if (_connected)
            {
                _connected = false;
                ConnectionStateChanged?.Invoke(false);
            }
            return Task.CompletedTask;
        }

        public void SimulateUnexpectedDisconnect()
        {
            _connected = false;
            ConnectionStateChanged?.Invoke(false);
        }

        public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid)
            => _chars.Contains((serviceUuid, characteristicUuid));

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
            if (WriteDelayMs > 0)
            {
                await Task.Delay(WriteDelayMs, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            if (!_connected)
                return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

            if (FailNextWrites > 0)
            {
                FailNextWrites--;
                var reason = ForcedWriteFailureReason ?? BleWriteFailureReason.RejectedByStack;
                return BleWriteResult.Fail(reason, "Simulated write failure");
            }

            Writes.Enqueue((characteristicUuid, payload.ToArray(), Stopwatch.GetTimestamp()));
            return BleWriteResult.Ok;
        }

        public Task<byte[]?> ReadCharacteristicAsync(
            Guid serviceUuid,
            Guid characteristicUuid,
            CancellationToken ct = default)
        {
            ReadResponses.TryGetValue(characteristicUuid, out byte[]? data);
            return Task.FromResult(data);
        }

        public Task<bool> EnableNotificationsAsync(
            Guid serviceUuid,
            Guid characteristicUuid,
            CancellationToken ct = default)
        {
            if (DisconnectDuringEnableNotifications)
            {
                SimulateUnexpectedDisconnect();
                return Task.FromResult(false);
            }
            return Task.FromResult(EnableNotificationsResult);
        }

        public void RaiseNotification(Guid charUuid, byte[] payload)
            => CharacteristicNotificationReceived?.Invoke(charUuid, payload);

        public void Dispose() => _connected = false;
    }
}
