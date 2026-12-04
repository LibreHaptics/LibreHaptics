namespace LibreHaptics.HAL.Android;

/// <summary>
/// Model urządzenia bHaptics dla enkodera pakietów GATT BLE.
/// </summary>
public enum BhapticsDeviceModel
{
    TactSuitX40 = 0,
    TactSuitX16 = 1,
    TactosyArm = 2,
    TactalHead = 3,
    TactosyArmLeft = 4,
    TactosyArmRight = 5
}

/// <summary>
/// Konfiguracja UUID serwisu i charakterystyk GATT Nordic UART dla urządzeń bHaptics.
/// Wydzielona jako osobna, czysta struktura ułatwiająca kalibrację pod konkretny firmware.
/// </summary>
public sealed record BhapticsGattProfile(
    Guid ServiceUuid,
    Guid TxCharacteristicUuid,
    Guid RxCharacteristicUuid,
    byte FrontCommandByte = 0x10,
    byte BackCommandByte = 0x11,
    int MaxPacketSize = 20)
{
    public static BhapticsGattProfile DefaultNordicUart { get; } = new(
        ServiceUuid: Guid.Parse("6e400001-b5a3-f393-e0a9-e50e24dcca9e"),
        TxCharacteristicUuid: Guid.Parse("6e400002-b5a3-f393-e0a9-e50e24dcca9e"),
        RxCharacteristicUuid: Guid.Parse("6e400003-b5a3-f393-e0a9-e50e24dcca9e"));

    /// <summary>Natywna charakterystyka baterii bHaptics (0x0008 w serwisie 6e400001, uint16 LE 0..100%).</summary>
    public static Guid BhapticsBatteryCharacteristicUuid { get; } = Guid.Parse("6e400008-b5a3-f393-e0a9-e50e24dcca9e");

    /// <summary>Standardowy serwis BLE Battery Service (0x180F) i charakterystyka Battery Level (0x2A19, 1B 0..100%).</summary>
    public static Guid StandardBatteryServiceUuid { get; } = Guid.Parse("0000180f-0000-1000-8000-00805f9b34fb");
    public static Guid StandardBatteryLevelCharacteristicUuid { get; } = Guid.Parse("00002a19-0000-1000-8000-00805f9b34fb");
    public static Guid ClientCharacteristicConfigUuid { get; } = Guid.Parse("00002902-0000-1000-8000-00805f9b34fb");
}

/// <summary>
/// Czysty, w pełni testowalny enkoder ramek PWM (0–100) do pakietów GATT BLE dla bHaptics TactSuit X40/X16 i Tactosy.
/// Bez zależności od Android SDK — umożliwia kalibrację bajtów i testy jednostkowe na desktopie.
/// </summary>
public sealed class BhapticsBlePacketEncoder
{
    public BhapticsDeviceModel Model { get; }
    public BhapticsGattProfile Profile { get; }

    public BhapticsBlePacketEncoder(
        BhapticsDeviceModel model = BhapticsDeviceModel.TactSuitX40,
        BhapticsGattProfile? profile = null)
    {
        Model = model;
        Profile = profile ?? BhapticsGattProfile.DefaultNordicUart;
    }

    /// <summary>
    /// Koduje znormalizowane wzmocnienia [0..1] w pakiet GATT BLE zgodny z natywnym protokołem bHaptics / TrueShifter V3:
    /// 4-bitowe nibble (0..15) pakowane po 2 silniki w bajt:
    /// - TactSuit X40 (40 silników): 1 pakiet 20-bajtowy,
    /// - TactSuit X16 (16 silników): 1 pakiet 8-bajtowy,
    /// - Tactosy / TactSleeve L/R (3 silniki): 1 pakiet 2-bajtowy ([m0|m1, m2|0]).
    /// </summary>
    public List<byte[]> EncodeFrame(ReadOnlySpan<float> actuatorGains)
    {
        var packets = new List<byte[]>(1);

        switch (Model)
        {
            case BhapticsDeviceModel.TactSuitX40:
                packets.Add(EncodeNibblePacked(actuatorGains, motorCount: 40));
                break;

            case BhapticsDeviceModel.TactSuitX16:
                packets.Add(EncodeNibblePacked(actuatorGains, motorCount: 16));
                break;

            case BhapticsDeviceModel.TactosyArm:
            case BhapticsDeviceModel.TactosyArmLeft:
            case BhapticsDeviceModel.TactosyArmRight:
                packets.Add(EncodeNibblePacked(actuatorGains, motorCount: 3));
                break;

            default:
                packets.Add(EncodeNibblePacked(actuatorGains, motorCount: Math.Clamp(actuatorGains.Length, 1, 40)));
                break;
        }

        return packets;
    }

    /// <summary>
    /// Generuje pakiet awaryjnego wyzerowania wszystkich kanałów (wszystkie nibble = 0x0).
    /// </summary>
    public List<byte[]> EncodeZeroFrame()
    {
        return EncodeFrame(ReadOnlySpan<float>.Empty);
    }

    private static byte[] EncodeNibblePacked(ReadOnlySpan<float> gains, int motorCount)
    {
        int byteCount = (motorCount + 1) / 2;
        var packet = new byte[byteCount];

        for (int i = 0; i < motorCount; i += 2)
        {
            byte hi = i < gains.Length ? QuantizeNibble0To15(gains[i]) : (byte)0;
            byte lo = (i + 1 < motorCount && i + 1 < gains.Length) ? QuantizeNibble0To15(gains[i + 1]) : (byte)0;
            packet[i / 2] = (byte)((hi << 4) | lo);
        }

        return packet;
    }

    public static byte QuantizeNibble0To15(float normalizedGain)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f) return 0;
        return (byte)Math.Clamp((int)MathF.Round(normalizedGain * 15f), 0, 15);
    }

    public static byte QuantizePwm0To100(float normalizedGain)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f) return 0;
        return (byte)Math.Clamp((int)MathF.Round(normalizedGain * 100f), 0, 100);
    }
}
