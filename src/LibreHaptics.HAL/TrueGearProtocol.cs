// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LibreHaptics.HAL;

/// <summary>
/// Typ ścieżki w protokole TrueGear EffectObject / .eff_asset (`"Shake"` lub `"Electrical"`).
/// </summary>
[JsonConverter(typeof(TrueGearActionTypeJsonConverter))]
public enum TrueGearActionType
{
    Shake = 0,
    Electrical = 1
}

/// <summary>
/// Tryb interpolacji mocy w ścieżce TrueGear (`"Const"`, `"Fade"`, `"FadeInAndOut"`).
/// </summary>
[JsonConverter(typeof(TrueGearIntensityModeJsonConverter))]
public enum TrueGearIntensityMode
{
    Const = 0,
    Fade = 1,
    FadeInAndOut = 2
}

/// <summary>
/// Pojedyncza ścieżka w obiekcie TrueGear <see cref="TrueGearEffectObject"/> (zgodna z dokumentacja TrueGear.md v2.1 §6.1).
/// </summary>
public sealed class TrueGearTrackObject
{
    [JsonPropertyName("action_type")]
    public TrueGearActionType ActionType { get; set; } = TrueGearActionType.Shake;

    [JsonPropertyName("intensity_mode")]
    public TrueGearIntensityMode IntensityMode { get; set; } = TrueGearIntensityMode.Const;

    [JsonPropertyName("start_time")]
    public int StartTime { get; set; }

    [JsonPropertyName("end_time")]
    public int EndTime { get; set; }

    [JsonPropertyName("stop_name")]
    public string StopName { get; set; } = string.Empty;

    [JsonPropertyName("start_intensity")]
    public int StartIntensity { get; set; }

    [JsonPropertyName("end_intensity")]
    public int EndIntensity { get; set; }

    /// <summary>Wyłącznie dla EMS: pojedynczy impuls zamiast serii (w JSON SDK kodowane jako "True"/"False").</summary>
    [JsonPropertyName("once")]
    [JsonConverter(typeof(TrueGearFlexibleBoolJsonConverter))]
    public bool Once { get; set; }

    /// <summary>Wyłącznie dla EMS: odstęp między impulsami.</summary>
    [JsonPropertyName("interval")]
    public int Interval { get; set; }

    /// <summary>Shake: 0..19 (przód) i 100..119 (tył); Electrical: 0 (Opaska Lewa) i 100 (Opaska Prawa).</summary>
    [JsonPropertyName("index")]
    public List<int> Index { get; set; } = new();
}

/// <summary>
/// Model obiektu efektu TrueGear (.eff_asset oraz zawartość Base64 pola Body/Result w WebSocket).
/// </summary>
public sealed class TrueGearEffectObject
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("uuid")]
    public string? Uuid { get; set; }

    [JsonPropertyName("keep")]
    [JsonConverter(typeof(TrueGearFlexibleBoolJsonConverter))]
    public bool Keep { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; }

    [JsonPropertyName("tracks")]
    public List<TrueGearTrackObject>? Tracks { get; set; }

    /// <summary>Alternatywna nazwa pola w części wariantów SDK (`trackList` zamiast `tracks`).</summary>
    [JsonPropertyName("trackList")]
    public List<TrueGearTrackObject>? TrackList { get; set; }

    [JsonIgnore]
    public List<TrueGearTrackObject> EffectiveTracks =>
        Tracks is { Count: > 0 } ? Tracks : (TrackList ?? new List<TrueGearTrackObject>());
}

/// <summary>
/// Koperta wiadomości WebSocket protokołu TrueGear (`ws://127.0.0.1:18233/v1/tact/`).
/// </summary>
public sealed class TrueGearWireMessage
{
    [JsonPropertyName("Method")]
    public string Method { get; set; } = string.Empty;

    [JsonPropertyName("Body")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Body { get; set; }

    [JsonPropertyName("Result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Result { get; set; }

    [JsonPropertyName("EventName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EventName { get; set; }
}

/// <summary>
/// Konwerter JSON dla <see cref="TrueGearActionType"/> akceptujący zarówno string ("Shake"/"Electrical") jak i liczbę (0/1).
/// </summary>
public sealed class TrueGearActionTypeJsonConverter : JsonConverter<TrueGearActionType>
{
    public override TrueGearActionType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
            return num == 1 ? TrueGearActionType.Electrical : TrueGearActionType.Shake;

        if (reader.TokenType == JsonTokenType.String)
        {
            string? s = reader.GetString()?.Trim();
            if (string.Equals(s, "Electrical", StringComparison.OrdinalIgnoreCase) || s == "1")
                return TrueGearActionType.Electrical;
            return TrueGearActionType.Shake;
        }

        return TrueGearActionType.Shake;
    }

    public override void Write(Utf8JsonWriter writer, TrueGearActionType value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value == TrueGearActionType.Electrical ? "Electrical" : "Shake");
    }
}

/// <summary>
/// Konwerter JSON dla <see cref="TrueGearIntensityMode"/> akceptujący stringi ("Const"/"Fade"/"FadeInAndOut") i liczby.
/// </summary>
public sealed class TrueGearIntensityModeJsonConverter : JsonConverter<TrueGearIntensityMode>
{
    public override TrueGearIntensityMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            return num switch
            {
                1 => TrueGearIntensityMode.Fade,
                2 => TrueGearIntensityMode.FadeInAndOut,
                _ => TrueGearIntensityMode.Const
            };
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? s = reader.GetString()?.Trim();
            if (string.Equals(s, "Fade", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "LinearGradient", StringComparison.OrdinalIgnoreCase))
                return TrueGearIntensityMode.Fade;
            if (string.Equals(s, "FadeInAndOut", StringComparison.OrdinalIgnoreCase))
                return TrueGearIntensityMode.FadeInAndOut;
            return TrueGearIntensityMode.Const;
        }

        return TrueGearIntensityMode.Const;
    }

    public override void Write(Utf8JsonWriter writer, TrueGearIntensityMode value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            TrueGearIntensityMode.Fade => "Fade",
            TrueGearIntensityMode.FadeInAndOut => "FadeInAndOut",
            _ => "Const"
        });
    }
}

/// <summary>
/// Konwerter JSON dla pól logicznych TrueGear kodowanych jako `"True"` / `"False"` lub natywny bool.
/// </summary>
public sealed class TrueGearFlexibleBoolJsonConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.True) return true;
        if (reader.TokenType == JsonTokenType.False) return false;
        if (reader.TokenType == JsonTokenType.String)
            return string.Equals(reader.GetString()?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
            return num != 0;
        return false;
    }

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value ? "True" : "False");
    }
}

/// <summary>
/// Pomocnik kodowania/dekodowania ramek JSON i Base64 dla protokołu TrueGear (zgodny z v2.1).
/// </summary>
public static class TrueGearProtocol
{
    public const int DefaultPort = 18233;
    public const string DefaultPath = "/v1/tact/";

    /// <summary>Indeks SDK lewej opaski EMS na ramię (dokumentacja TrueGear.md §1 i §4.2).</summary>
    public const int EmsLeftArmCanonicalIndex = 0;

    /// <summary>Indeks SDK prawej opaski EMS na ramię (dokumentacja TrueGear.md §1 i §4.2).</summary>
    public const int EmsRightArmCanonicalIndex = 100;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Konwertuje indeks w wewnętrznej topologii (0..39) na kanoniczny indeks silnika TrueGear (0..19 przód, 100..119 tył).
    /// </summary>
    public static int TopologyIndexToCanonicalMotorIndex(int topologyIndex) =>
        topologyIndex < 20 ? topologyIndex : 100 + (topologyIndex - 20);

    /// <summary>
    /// Konwertuje kanoniczny indeks silnika TrueGear (0..19 lub 100..119) na indeks w topologii (0..39).
    /// Zwraca -1 dla indeksu spoza zakresu.
    /// </summary>
    public static int CanonicalMotorIndexToTopologyIndex(int canonicalIndex)
    {
        if (canonicalIndex is >= 0 and <= 19) return canonicalIndex;
        if (canonicalIndex is >= 100 and <= 119) return 20 + (canonicalIndex - 100);
        return -1;
    }

    /// <summary>
    /// Koduje <see cref="TrueGearEffectObject"/> w kanoniczną ramkę WebSocket `play_no_registered` z Base64 polem `Body`.
    /// </summary>
    public static string EncodePlayNoRegistered(TrueGearEffectObject effect) =>
        EncodeWireMethod("play_no_registered", effect);

    /// <summary>
    /// Koduje <see cref="TrueGearEffectObject"/> w alternatywną ramkę WebSocket `play_effect_by_content` z Base64 polem `Body`.
    /// </summary>
    public static string EncodePlayByContent(TrueGearEffectObject effect) =>
        EncodeWireMethod("play_effect_by_content", effect);

    /// <summary>
    /// Serializuje <see cref="TrueGearEffectObject"/> do zakodowanego w Base64 ciągu JSON.
    /// </summary>
    public static string EncodeEffectBodyBase64(TrueGearEffectObject effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        string innerJson = JsonSerializer.Serialize(effect, JsonOptions);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(innerJson));
    }

    /// <summary>
    /// Buduje odpowiedź WebSocket dla metody `seek_by_uuid` z zakodowanym w Base64 obiektem efektu w polu `Result`.
    /// </summary>
    public static string EncodeSeekResponse(TrueGearEffectObject effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        var wire = new TrueGearWireMessage
        {
            Method = "seek_by_uuid",
            Result = EncodeEffectBodyBase64(effect)
        };
        return JsonSerializer.Serialize(wire, JsonOptions);
    }

    private static string EncodeWireMethod(string method, TrueGearEffectObject effect)
    {
        var wire = new TrueGearWireMessage
        {
            Method = method,
            Body = EncodeEffectBodyBase64(effect)
        };
        return JsonSerializer.Serialize(wire, JsonOptions);
    }

    /// <summary>
    /// Dekoduje zawartość pola `Body`/`Result` (Base64 JSON lub surowy JSON) do <see cref="TrueGearEffectObject"/>.
    /// </summary>
    public static TrueGearEffectObject? DecodeEffectBody(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        string trimmed = body.Trim();
        string json;

        if (trimmed.StartsWith('{'))
        {
            json = trimmed;
        }
        else
        {
            byte[] decoded = Convert.FromBase64String(trimmed);
            json = Encoding.UTF8.GetString(decoded);
        }

        return JsonSerializer.Deserialize<TrueGearEffectObject>(json, JsonOptions);
    }

    /// <summary>
    /// Buduje kanoniczną ramkę zerującą dla wszystkich 40 silników (0..19, 100..119) i 2 opasek EMS (0 = Lewa, 100 = Prawa).
    /// </summary>
    public static string EncodeZeroFrame()
    {
        var allMotors = new List<int>(40);
        for (int i = 0; i < 20; i++) allMotors.Add(i);
        for (int i = 100; i < 120; i++) allMotors.Add(i);

        var effect = new TrueGearEffectObject
        {
            Name = "LH_EmergencyZero",
            Uuid = "lh_zero_frame",
            Keep = false,
            Priority = 10,
            Tracks = new List<TrueGearTrackObject>
            {
                new()
                {
                    ActionType = TrueGearActionType.Shake,
                    IntensityMode = TrueGearIntensityMode.Const,
                    StartTime = 0,
                    EndTime = 20,
                    StartIntensity = 0,
                    EndIntensity = 0,
                    Once = false,
                    Interval = 0,
                    Index = allMotors
                },
                new()
                {
                    ActionType = TrueGearActionType.Electrical,
                    IntensityMode = TrueGearIntensityMode.Const,
                    StartTime = 0,
                    EndTime = 0,
                    StartIntensity = 0,
                    EndIntensity = 0,
                    Once = true,
                    Interval = 0,
                    Index = new List<int> { EmsLeftArmCanonicalIndex, EmsRightArmCanonicalIndex }
                }
            }
        };

        return EncodePlayNoRegistered(effect);
    }
}
