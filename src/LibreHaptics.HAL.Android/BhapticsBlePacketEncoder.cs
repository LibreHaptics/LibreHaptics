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
/// Czysty, w pełni testowalny enkoder ramek PWM (0–100) / 4-bit nibble (0–15) do pakietów GATT BLE
/// dla bHaptics TactSuit X40/X16 (oraz Air), Tactal i Tactosy.
/// Bez zależności od Android SDK — umożliwia kalibrację bajtów i testy jednostkowe na desktopie.
/// </summary>
public sealed class BhapticsBlePacketEncoder
{
    /// <summary>Domyślna łagodna krzywa perceptualna ERM (podbija ciche i średnie poziomy, zachowując 1.0 → 15/15).</summary>
    public const float DefaultVibroGamma = 0.72f;
    /// <summary>Minimalny czas podtrzymania rozruchu silników ERM przed wysłaniem ramki zerującej (ms).</summary>
    public const int MinErmHoldMs = 75;

    public BhapticsDeviceModel Model { get; }
    public BhapticsGattProfile Profile { get; }
    /// <summary>Liczba fizycznych silników dla wybranego modelu.</summary>
    public int MotorCount { get; }
    /// <summary>Długość pakietu GATT BLE (2 nibble na bajt).</summary>
    public int PacketByteLength => (MotorCount + 1) / 2;

    public BhapticsBlePacketEncoder(
        BhapticsDeviceModel model = BhapticsDeviceModel.TactSuitX40,
        BhapticsGattProfile? profile = null)
    {
        Model = model;
        Profile = profile ?? BhapticsGattProfile.DefaultNordicUart;
        MotorCount = GetMotorCount(model);
    }

    /// <summary>
    /// Zwraca liczbę silników dla znanego modelu bHaptics.
    /// </summary>
    public static int GetMotorCount(BhapticsDeviceModel model) => model switch
    {
        BhapticsDeviceModel.TactSuitX40 => 40,
        BhapticsDeviceModel.TactSuitX16 => 16,
        BhapticsDeviceModel.TactalHead => 6,
        BhapticsDeviceModel.TactosyArm => 3,
        BhapticsDeviceModel.TactosyArmLeft => 3,
        BhapticsDeviceModel.TactosyArmRight => 3,
        _ => 40
    };

    /// <summary>
    /// Rozpoznaje model urządzenia bHaptics na podstawie nazwy reklamowej BLE.
    /// Zwraca <see langword="null"/>, gdy nazwa nie wskazuje jednoznacznie modelu (zachowuje wybór użytkownika).
    /// </summary>
    public static BhapticsDeviceModel? DetectModelFromDeviceName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        if (name.Contains("X16", StringComparison.OrdinalIgnoreCase))
            return BhapticsDeviceModel.TactSuitX16;

        if (name.Contains("X40", StringComparison.OrdinalIgnoreCase))
            return BhapticsDeviceModel.TactSuitX40;

        if ((name.Contains("TactSuit", StringComparison.OrdinalIgnoreCase) &&
             name.Contains("Air", StringComparison.OrdinalIgnoreCase)) ||
            ContainsWord(name, "Air"))
        {
            return BhapticsDeviceModel.TactSuitX16;
        }

        if (name.Contains("Tactal", StringComparison.OrdinalIgnoreCase))
            return BhapticsDeviceModel.TactalHead;

        if (name.Contains("Tactosy", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("TactSleeve", StringComparison.OrdinalIgnoreCase))
        {
            return BhapticsDeviceModel.TactosyArm;
        }

        return null;
    }

    private static bool ContainsWord(string text, string word)
    {
        int start = 0;
        while (start <= text.Length - word.Length)
        {
            int idx = text.IndexOf(word, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                return false;

            bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int end = idx + word.Length;
            bool rightOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk)
                return true;

            start = idx + 1;
        }
        return false;
    }

    /// <summary>
    /// Koduje znormalizowane wzmocnienia [0..1] w pakiet GATT BLE zgodny z natywnym protokołem bHaptics / TrueShifter V3:
    /// 4-bitowe nibble (0..15) pakowane po 2 silniki w bajt:
    /// - TactSuit X40 (40 silników): 1 pakiet 20-bajtowy,
    /// - TactSuit X16 / Air (16 silników): 1 pakiet 8-bajtowy,
    /// - Tactal (6 silników): 1 pakiet 3-bajtowy,
    /// - Tactosy / TactSleeve L/R (3 silniki): 1 pakiet 2-bajtowy ([m0|m1, m2|0]).
    /// Zachowuje liniowe kodowanie (100%, gamma = 1.0) dla wstecznej kompatybilności.
    /// </summary>
    public List<byte[]> EncodeFrame(ReadOnlySpan<float> actuatorGains)
    {
        int motorCount = Model switch
        {
            BhapticsDeviceModel.TactSuitX40 => 40,
            BhapticsDeviceModel.TactSuitX16 => 16,
            BhapticsDeviceModel.TactalHead => 6,
            BhapticsDeviceModel.TactosyArm or
            BhapticsDeviceModel.TactosyArmLeft or
            BhapticsDeviceModel.TactosyArmRight => 3,
            _ => Math.Clamp(actuatorGains.Length, 1, 40)
        };

        int byteCount = (motorCount + 1) / 2;
        var packet = new byte[byteCount];
        EncodeNibblePackedTo(actuatorGains, packet, motorCount, intensityPct: 100, gamma: 1.0f);
        return new List<byte[]>(1) { packet };
    }

    /// <summary>
    /// Bezalokacyjnie koduje ramkę wzmocnień [0..1] do prealokowanego bufora <paramref name="destination"/>
    /// z uwzględnieniem skalowania mocy (<paramref name="intensityPct"/>) i krzywej gamma (<paramref name="gamma"/>).
    /// Zwraca liczbę zapisanych bajtów (<see cref="PacketByteLength"/>).
    /// </summary>
    public int EncodeFrameTo(
        ReadOnlySpan<float> actuatorGains,
        Span<byte> destination,
        byte intensityPct = 100,
        float gamma = 1.0f)
    {
        int byteCount = PacketByteLength;
        if (destination.Length < byteCount)
            throw new ArgumentException($"Destination buffer must be at least {byteCount} bytes.", nameof(destination));

        EncodeNibblePackedTo(actuatorGains, destination, MotorCount, intensityPct, gamma);
        return byteCount;
    }

    /// <summary>
    /// Bezalokacyjnie zapisuje ramkę zerującą (wszystkie nibble = 0x0) do <paramref name="destination"/>.
    /// Zwraca liczbę zapisanych bajtów (<see cref="PacketByteLength"/>).
    /// </summary>
    public int EncodeZeroFrameTo(Span<byte> destination)
    {
        int byteCount = PacketByteLength;
        if (destination.Length < byteCount)
            throw new ArgumentException($"Destination buffer must be at least {byteCount} bytes.", nameof(destination));

        destination[..byteCount].Clear();
        return byteCount;
    }

    /// <summary>
    /// Generuje pakiet awaryjnego wyzerowania wszystkich kanałów (wszystkie nibble = 0x0).
    /// </summary>
    public List<byte[]> EncodeZeroFrame()
    {
        return EncodeFrame(ReadOnlySpan<float>.Empty);
    }

    private static void EncodeNibblePackedTo(
        ReadOnlySpan<float> gains,
        Span<byte> destination,
        int motorCount,
        byte intensityPct,
        float gamma)
    {
        for (int i = 0; i < motorCount; i += 2)
        {
            byte hi = i < gains.Length ? QuantizeNibble0To15(gains[i], intensityPct, gamma) : (byte)0;
            byte lo = (i + 1 < motorCount && i + 1 < gains.Length)
                ? QuantizeNibble0To15(gains[i + 1], intensityPct, gamma)
                : (byte)0;
            destination[i / 2] = (byte)((hi << 4) | lo);
        }
    }

    public static byte QuantizeNibble0To15(float normalizedGain)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f) return 0;
        return (byte)Math.Clamp((int)MathF.Round(normalizedGain * 15f), 0, 15);
    }

    /// <summary>
    /// Kwantyzuje wzmocnienie [0..1] do 4-bitowego nibble [0..15] ze skalowaniem procentowym i opcjonalną krzywą gamma.
    /// W trybie gamma (<c>gamma != 1.0</c>) gwarantuje <c>nibble &gt;= 1</c> dla <c>gain &gt;= 0.02</c> i <c>intensityPct &gt; 0</c>.
    /// </summary>
    public static byte QuantizeNibble0To15(float normalizedGain, byte intensityPct, float gamma)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f || intensityPct == 0)
            return 0;

        float clampedGain = Math.Clamp(normalizedGain, 0f, 1f);
        float scale = Math.Clamp((int)intensityPct, 0, 100) / 100f;

        if (!float.IsFinite(gamma) || gamma <= 0f || MathF.Abs(gamma - 1.0f) < 1e-4f)
            return (byte)Math.Clamp((int)MathF.Round(clampedGain * scale * 15f), 0, 15);

        float shaped = MathF.Pow(clampedGain, gamma) * scale;
        int nibble = Math.Clamp((int)MathF.Round(shaped * 15f), 0, 15);
        if (nibble == 0 && clampedGain >= 0.02f)
            nibble = 1;

        return (byte)nibble;
    }

    public static byte QuantizePwm0To100(float normalizedGain)
    {
        if (!float.IsFinite(normalizedGain) || normalizedGain <= 0f) return 0;
        return (byte)Math.Clamp((int)MathF.Round(normalizedGain * 100f), 0, 100);
    }
}
