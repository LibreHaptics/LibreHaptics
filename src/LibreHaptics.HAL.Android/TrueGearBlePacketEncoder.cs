namespace LibreHaptics.HAL.Android;

/// <summary>
/// Telemetria zwrotna z kamizelki TrueGear (20-bajtowy pakiet TX Notify z bajtem [3] == 0x81).
/// </summary>
public readonly record struct TrueGearTelemetry(
    ushort MainVoltageMv,
    byte MainBatteryPct,
    bool LeftArmEmsConnected,
    ushort LeftArmVoltageMv,
    byte LeftArmBatteryPct,
    bool RightArmEmsConnected,
    ushort RightArmVoltageMv,
    byte RightArmBatteryPct);

/// <summary>
/// Tryb impulsu EMS w surowym protokole BLE TrueGear (zweryfikowany w TrueShifter V3.2).
/// </summary>
public enum TrueGearBleEmsType : byte
{
    Once = 0x10,
    Const = 0x11,
    /// <summary>Miękka rampa narastania Fade-In (StartI &lt; EndI) — głębszy skurcz bez kłucia skóry.</summary>
    FadeIn = 0x12
}

/// <summary>
/// Czysty, w pełni testowalny enkoder 20-bajtowych ramek BLE oraz parser telemetrii `0x81` dla kamizelki TrueGear (ME02 / NUS).
/// Oparty na zweryfikowanym na sprzęcie protokole BLE TrueGear (`dokumentacja TrueGear.md` v2.1 + TrueShifter V3.2):
/// - Wibracje torsu (`0x01`): pojedyncza 20-bajtowa ramka (G1..G4 bitmapy, 120 ms, Flow Control 35 ms, odświeżanie 80 ms, pełna skala 0..235 + ramka zerująca `0xFFC0`),
/// - EMS ramion (`0x10`/`0x11`/`0x12`): `[11..12]=StartI BE`, `[13..14]=EndI BE`, `[15..16]=0xF000 (ARM_L)`, `[17..18]=0xF000 (ARM_R)`,
/// - Telemetria TX Notify (`0x81`): napięcie torsu `[9..10]` oraz opasek EMS L `[11, 13..14]` i R `[15, 17..18]`.
/// </summary>
public sealed class TrueGearBlePacketEncoder
{
    public const string DeviceNamePrefix = "Truegear";
    public const int PacketLength = 20;
    public const int MinFlowControlIntervalMs = 35; // SEND_MIN_INTERVAL z TrueShifter V3.2
    public const int VibroRefreshIntervalMs = 80;   // Ciągłe odświeżanie wewnątrz okna 120 ms (bez przerw nawet z EMS)
    public const int MinErmHoldMs = 95;             // Minimalny czas utrzymania rozruchu wirników ERM przed ramką zerującą
    public const ushort DefaultVibroDurationMs = 120;
    public const int MaxVibroHardwareScale = 235;   // Pełny zakres bajtu 0..255 (dokumentacja TrueGear.md §3.1)
    public const int MinKickHardwareScale = 20;     // Subtelny próg startu wirnika ERM (bez spłaszczania dynamiki)
    public const float VibroGamma = 0.60f;          // Krzywa perceptualna kompensująca tłumienie H-VBAP × tanh na ERM

    public const byte HeaderByte = 0x68;
    public const byte TailByte = 0x16;
    public const byte ActionTypeShake = 0x01;
    public const byte TelemetryMarkerByte = 0x81;

    public const ushort EmsArmLeftMask = 0xF000;  // bmp_a ([15..16])
    public const ushort EmsArmRightMask = 0xF000; // bmp_b ([17..18])

    public static Guid ServiceUuid { get; } = Guid.Parse("6e400001-b5a3-f393-e0a9-e50e24dcca9e");
    /// <summary>Charakterystyka RX kamizelki (Write Without Response — nadawanie do kamizelki).</summary>
    public static Guid RxCharacteristicUuid { get; } = Guid.Parse("6e400002-b5a3-f393-e0a9-e50e24dcca9e");
    /// <summary>Charakterystyka TX kamizelki (Notify — telemetria baterii i status obwodów EMS).</summary>
    public static Guid TxCharacteristicUuid { get; } = Guid.Parse("6e400003-b5a3-f393-e0a9-e50e24dcca9e");
    public static Guid ClientCharacteristicConfigUuid { get; } = Guid.Parse("00002902-0000-1000-8000-00805f9b34fb");

    private const ushort FullGroupMask = 0xFFC0; // Wszystkie 10 silników w grupie (5x2: 0x8000..0x0040)

    /// <summary>
    /// Ramka budząca wibracje (wake) z TrueShifter V3.2 (używana opcjonalnie przed EMS).
    /// </summary>
    public static byte[] EncodeWakeFrame() =>
        [104, 104, 1, 2, 0, 0, 0, 1, 244, 0, 70, 255, 192, 255, 192, 255, 192, 255, 192, 22];

    /// <summary>
    /// Ramka testu wibracji 4 przednich skrajnych silników: lewy góra i pod nim (`0, 4`) oraz prawy góra i pod nim (`3, 7`)
    /// (w numeracji 1-based: `1, 4, 5, 8`), czas 300 ms, moc modulowana suwakiem <paramref name="vestIntensityPct"/> (0–100%).
    /// </summary>
    public static byte[] EncodeTestVibrationFrame(byte vestIntensityPct = 70)
    {
        int clampedPct = Math.Clamp((int)vestIntensityPct, 0, 100);
        byte scaledPower = (byte)Math.Clamp((clampedPct * 180) / 100, 0, 255);
        if (clampedPct > 0 && scaledPower == 0) scaledPower = 1;

        return EncodeShakeFrame(
            canonicalMotorIndices: [0, 3, 4, 7],
            startIntensity0To255: scaledPower,
            endIntensity0To255: scaledPower,
            startTimeMs: 0,
            endTimeMs: 300,
            keep: false);
    }

    /// <summary>
    /// Wylicza maskę bitową (Grupa 1..4) dla kanonicznego indeksu silnika TrueGear (`0..19` przód, `100..119` tył).
    /// </summary>
    public static void ApplyMotorBitToGroups(
        int canonicalMotorIndex,
        ref ushort group1FrontLeft,
        ref ushort group2BackLeft,
        ref ushort group3BackRight,
        ref ushort group4FrontRight)
    {
        if (canonicalMotorIndex is >= 0 and <= 19)
        {
            int row = canonicalMotorIndex / 4; // 0..4
            int col = canonicalMotorIndex % 4; // 0..3
            if (col == 0) group1FrontLeft |= (ushort)(0x8000 >> row);
            else if (col == 1) group1FrontLeft |= (ushort)(0x0400 >> row);
            else if (col == 2) group4FrontRight |= (ushort)(0x8000 >> row);
            else group4FrontRight |= (ushort)(0x0400 >> row);
        }
        else if (canonicalMotorIndex is >= 100 and <= 119)
        {
            int local = canonicalMotorIndex - 100;
            int row = local / 4; // 0..4
            int col = local % 4; // 0..3
            if (col == 0) group2BackLeft |= (ushort)(0x8000 >> row);
            else if (col == 1) group2BackLeft |= (ushort)(0x0400 >> row);
            else if (col == 2) group3BackRight |= (ushort)(0x8000 >> row);
            else group3BackRight |= (ushort)(0x0400 >> row);
        }
    }

    /// <summary>
    /// Składa 20-bajtową Ramkę A (Wibracje silników torsu, `ActionType = 0x01`, skala mocy `0–255`).
    /// </summary>
    public static byte[] EncodeShakeFrame(
        IEnumerable<int> canonicalMotorIndices,
        byte startIntensity0To255,
        byte endIntensity0To255,
        ushort startTimeMs = 0,
        ushort endTimeMs = DefaultVibroDurationMs,
        bool keep = false)
    {
        ushort g1 = 0, g2 = 0, g3 = 0, g4 = 0;
        foreach (int idx in canonicalMotorIndices)
        {
            ApplyMotorBitToGroups(idx, ref g1, ref g2, ref g3, ref g4);
        }

        return BuildShakePacket(g1, g2, g3, g4, startIntensity0To255, endIntensity0To255, startTimeMs, endTimeMs, keep);
    }

    /// <summary>
    /// Koduje wszystkie 40 silników torsu `[0..1]` w JEDNĄ 20-bajtową ramkę BLE `0x01` (jak w `translate_and_send_to_truegear` z TrueShifter V3.2).
    /// Stosuje próg relatywny (<c>35% maxGain</c>), aby w 1-bitowej masce TrueGear nie zapalać słabego ogona H-VBAP na całej kamizelce.
    /// </summary>
    public static byte[] EncodeSingleVibroFrame(
        ReadOnlySpan<float> actuatorGains,
        byte vestIntensityPct = 80,
        ushort durationMs = DefaultVibroDurationMs)
    {
        int motorCount = Math.Min(40, actuatorGains.Length);
        ushort g1 = 0, g2 = 0, g3 = 0, g4 = 0;
        float maxGain = 0f;

        for (int i = 0; i < motorCount; i++)
        {
            float g = float.IsFinite(actuatorGains[i]) ? Math.Clamp(actuatorGains[i], 0f, 1f) : 0f;
            if (g > maxGain) maxGain = g;
        }

        // 1-bitowa maska TrueGear wysyła wspólną moc szczytową na wszystkie zapalone silniki —
        // odcięcie silników poniżej 35% maxGain zachowuje ostrość górnych/dolnych/bocznych/tylnych klastrów.
        float activationFloor = MathF.Max(0.05f, maxGain * 0.35f);

        for (int i = 0; i < motorCount; i++)
        {
            float g = float.IsFinite(actuatorGains[i]) ? Math.Clamp(actuatorGains[i], 0f, 1f) : 0f;
            if (g < activationFloor) continue;

            int canonical = TrueGearProtocol.TopologyIndexToCanonicalMotorIndex(i);
            ApplyMotorBitToGroups(canonical, ref g1, ref g2, ref g3, ref g4);
        }

        bool anyMotorActive = (g1 | g2 | g3 | g4) != 0;

        // Pełna dynamika sprzętowa TrueGear (0..255 w bajtach [9..10], dokumentacja TrueGear.md §3.1):
        // krzywa gamma (0.60) + sufit 235 kompensują potrójne tłumienie H-VBAP × tanh × suwak,
        // zachowując pełną rozpiętość między klikiem UI, strzałem i eksplozją (1.0^0.60 == 1.0).
        float shapedGain = maxGain > 0f ? MathF.Pow(maxGain, VibroGamma) : 0f;
        int shaped100 = (int)MathF.Round(shapedGain * 100f);
        int clampedVest = Math.Clamp((int)vestIntensityPct, 0, 100);
        int rawLinear = (shaped100 * clampedVest * MaxVibroHardwareScale) / 10000;
        int minKick = (MinKickHardwareScale * clampedVest) / 100;
        int intensity = (anyMotorActive && maxGain > 0.01f && clampedVest > 0)
            ? Math.Clamp(Math.Max(Math.Max(1, minKick), rawLinear), 1, 255)
            : 0;

        return BuildShakePacket(g1, g2, g3, g4, (byte)intensity, (byte)intensity, 0, durationMs, keep: false);
    }

    /// <summary>
    /// Generuje 20-bajtową ramkę zerującą dla wszystkich 40 silników torsu (`0xFFC0` w G1..G4, intensywność `0`).
    /// </summary>
    public static byte[] EncodeZeroShakeFrame() =>
        BuildShakePacket(FullGroupMask, FullGroupMask, FullGroupMask, FullGroupMask, 0, 0, 0, 20, keep: false);

    /// <summary>
    /// Oblicza wartość prądu EMS (`current`) według zweryfikowanej krzywej z TrueShifter V3.2 (`main.cpp` linia 534):
    /// `base = basePower * 100`; `current = (base * (100 + 14 * slider)) / 1000 * strength / 100`.
    /// </summary>
    public static ushort CalculateEmsCurrent(byte strength0To100, byte slider0To100, byte basePower = 2)
    {
        if (slider0To100 == 0 || strength0To100 == 0)
            return 0;

        uint baseVal = (uint)Math.Clamp((int)basePower, 1, 10) * 100u;
        uint clampedSlider = (uint)Math.Clamp((int)slider0To100, 0, 100);
        uint clampedStrength = (uint)Math.Clamp((int)strength0To100, 0, 100);

        uint current = (baseVal * (100u + 14u * clampedSlider)) / 1000u;
        current = (current * clampedStrength) / 100u;
        return (ushort)Math.Min(current, 0xFFFFu);
    }

    /// <summary>
    /// Buduje 20-bajtową ramkę EMS opasek ramion zgodną 1:1 z `build_ems_frame` w TrueShifter V3.2 (`main.cpp` linie 489–512).
    /// - `[0..2] = 0x68, 0x68, 0x01`, `[3] = 0x10/0x11/0x12`, `[4] = 0x16 (22)`,
    /// - `[5..6] = startMs BE`, `[7..8] = endMs BE`, `[9] = interval`, `[10] = 0x00`,
    /// - `[11..12] = startI BE`, `[13..14] = endI BE`,
    /// - `[15..16] = bmpA (0xF000 Lewa opaska)`, `[17..18] = bmpB (0xF000 Prawa opaska)`, `[19] = 0x16`.
    /// </summary>
    public static byte[] EncodeArmEmsFrame(
        ushort current,
        bool leftArm,
        bool rightArm,
        TrueGearBleEmsType pulseType = TrueGearBleEmsType.FadeIn,
        ushort startMs = 0,
        ushort endMs = 180,
        byte interval = 2,
        byte startPercent = 35)
    {
        uint clampedStartPct = pulseType == TrueGearBleEmsType.FadeIn ? Math.Clamp((uint)startPercent, 10u, 100u) : 100u;
        ushort startI = (ushort)Math.Min(((uint)current * clampedStartPct) / 100u, 0xFFFFu);
        ushort endI = current;

        ushort bmpA = leftArm ? EmsArmLeftMask : (ushort)0x0000;
        ushort bmpB = rightArm ? EmsArmRightMask : (ushort)0x0000;

        var frame = new byte[PacketLength];
        frame[0] = HeaderByte;
        frame[1] = HeaderByte;
        frame[2] = 0x01;
        frame[3] = (byte)pulseType;
        frame[4] = 22; // 0x16 z ems_frame_template w TrueShifter V3.2
        WriteUInt16BigEndian(frame, 5, startMs);
        WriteUInt16BigEndian(frame, 7, endMs);
        frame[9] = interval;
        frame[10] = 0x00;
        WriteUInt16BigEndian(frame, 11, startI);
        WriteUInt16BigEndian(frame, 13, endI);
        WriteUInt16BigEndian(frame, 15, bmpA);
        WriteUInt16BigEndian(frame, 17, bmpB);
        frame[19] = TailByte;
        return frame;
    }

    /// <summary>
    /// Generuje 20-bajtową ramkę natychmiastowego wyzerowania EMS na obu opaskach ramion (`current = 0`).
    /// </summary>
    public static byte[] EncodeZeroEmsFrame() =>
        EncodeArmEmsFrame(0, leftArm: true, rightArm: true, TrueGearBleEmsType.Once, 0, 20, interval: 1, startPercent: 100);

    /// <summary>
    /// Parsuje 20-bajtowy pakiet telemetrii zwrotnej z charakterystyki TX Notify (`[0..1] == 0x68 0x68`, `[3] == 0x81`).
    /// </summary>
    public static bool TryParseTelemetry(ReadOnlySpan<byte> packet, out TrueGearTelemetry telemetry)
    {
        if (packet.Length < PacketLength ||
            packet[0] != HeaderByte ||
            packet[1] != HeaderByte ||
            packet[3] != TelemetryMarkerByte)
        {
            telemetry = default;
            return false;
        }

        ushort mainMv = ReadUInt16BigEndian(packet, 9);
        bool leftActive = packet[11] == 0x01;
        ushort leftMv = ReadUInt16BigEndian(packet, 13);
        bool rightActive = packet[15] == 0x01;
        ushort rightMv = ReadUInt16BigEndian(packet, 17);

        telemetry = new TrueGearTelemetry(
            MainVoltageMv: mainMv,
            MainBatteryPct: VoltageMvToBatteryPercent(mainMv),
            LeftArmEmsConnected: leftActive,
            LeftArmVoltageMv: leftMv,
            LeftArmBatteryPct: leftActive ? VoltageMvToBatteryPercent(leftMv) : (byte)0,
            RightArmEmsConnected: rightActive,
            RightArmVoltageMv: rightMv,
            RightArmBatteryPct: rightActive ? VoltageMvToBatteryPercent(rightMv) : (byte)0);

        return true;
    }

    /// <summary>
    /// Przelicza napięcie ogniwa Li-Po 3.7V (`3300 mV` – `4150 mV`) na procent naładowania (`0–100%`).
    /// </summary>
    public static byte VoltageMvToBatteryPercent(ushort voltageMv)
    {
        if (voltageMv >= 4150) return 100;
        if (voltageMv <= 3300) return 0;
        int pct = ((voltageMv - 3300) * 100) / 850;
        return (byte)Math.Clamp(pct, 0, 100);
    }

    private static byte[] BuildShakePacket(
        ushort g1,
        ushort g2,
        ushort g3,
        ushort g4,
        byte startIntensity0To255,
        byte endIntensity0To255,
        ushort startTimeMs,
        ushort endTimeMs,
        bool keep)
    {
        var packet = new byte[PacketLength];
        packet[0] = HeaderByte;
        packet[1] = HeaderByte;
        packet[2] = 0x01;
        packet[3] = ActionTypeShake;
        packet[4] = keep ? (byte)0x01 : (byte)0x00;
        WriteUInt16BigEndian(packet, 5, startTimeMs);
        WriteUInt16BigEndian(packet, 7, endTimeMs);
        packet[9] = startIntensity0To255;
        packet[10] = endIntensity0To255;
        WriteUInt16BigEndian(packet, 11, g1);
        WriteUInt16BigEndian(packet, 13, g2);
        WriteUInt16BigEndian(packet, 15, g3);
        WriteUInt16BigEndian(packet, 17, g4);
        packet[19] = TailByte;
        return packet;
    }

    private static void WriteUInt16BigEndian(byte[] buffer, int offset, ushort value)
    {
        buffer[offset] = (byte)(value >> 8);
        buffer[offset + 1] = (byte)(value & 0xFF);
    }

    private static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> buffer, int offset) =>
        (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
}
