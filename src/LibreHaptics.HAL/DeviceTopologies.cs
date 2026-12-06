using System.Numerics;
using LibreHaptics.Common.ABI;
using LibreHaptics.Common.Coordinates;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

/// <summary>
/// Standardowe topologie urządzeń haptycznych w przestrzeni współrzędnych TCS.
/// </summary>
public static class DeviceTopologies
{
    /// <summary>
    /// Topologia kamizelki bHaptics TactSuit X40 (20 silników przód + 20 tył w siatce 4x5).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsX40()
    {
        var list = new List<ActuatorDefinition>(40);
        ReadOnlySpan<float> xCols = [-0.75f, -0.25f, 0.25f, 0.75f];
        ReadOnlySpan<float> yRows = [0.80f, 0.40f, 0.00f, -0.40f, -0.80f];

        int idx = 0;
        // Przód: indeksy 0..19
        for (int r = 0; r < yRows.Length; r++)
        {
            for (int c = 0; c < xCols.Length; c++)
            {
                list.Add(new ActuatorDefinition(
                    idx,
                    "bhaptics_x40",
                    $"Front_R{r}_C{c}",
                    new Vector3(xCols[c], yRows[r], 1.0f),
                    LH_ZoneHint.Torso,
                    isFront: true,
                    isEms: false));
                idx++;
            }
        }

        // Tył: indeksy 20..39
        for (int r = 0; r < yRows.Length; r++)
        {
            for (int c = 0; c < xCols.Length; c++)
            {
                list.Add(new ActuatorDefinition(
                    idx,
                    "bhaptics_x40",
                    $"Back_R{r}_C{c}",
                    new Vector3(xCols[c], yRows[r], -1.0f),
                    LH_ZoneHint.Torso,
                    isFront: false,
                    isEms: false));
                idx++;
            }
        }

        return list;
    }

    /// <summary>
    /// Topologia kamizelki bHaptics TactSuit X16 (8 silników przód + 8 tył w siatce 4x2).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsX16()
    {
        var list = new List<ActuatorDefinition>(16);
        ReadOnlySpan<float> xCols = [-0.75f, -0.25f, 0.25f, 0.75f];
        ReadOnlySpan<float> yRows = [0.45f, -0.45f];

        int idx = 0;
        for (int r = 0; r < yRows.Length; r++)
        {
            for (int c = 0; c < xCols.Length; c++)
            {
                list.Add(new ActuatorDefinition(
                    idx,
                    "bhaptics_x16",
                    $"Front_R{r}_C{c}",
                    new Vector3(xCols[c], yRows[r], 1.0f),
                    LH_ZoneHint.Torso,
                    isFront: true,
                    isEms: false));
                idx++;
            }
        }

        for (int r = 0; r < yRows.Length; r++)
        {
            for (int c = 0; c < xCols.Length; c++)
            {
                list.Add(new ActuatorDefinition(
                    idx,
                    "bhaptics_x16",
                    $"Back_R{r}_C{c}",
                    new Vector3(xCols[c], yRows[r], -1.0f),
                    LH_ZoneHint.Torso,
                    isFront: false,
                    isEms: false));
                idx++;
            }
        }

        return list;
    }

    /// <summary>
    /// Topologia kamizelki OWO Skin (10 elektrod EMS mapowanych przez <see cref="TcsCoordinateSystem.GetOwoMuscleCoordinates"/>).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateOwoSkin10()
    {
        string[] names =
        [
            "Pectoral_R", "Pectoral_L",
            "Abdominal_R", "Abdominal_L",
            "Arm_R", "Arm_L",
            "Dorsal_R", "Dorsal_L",
            "Lumbar_R", "Lumbar_L"
        ];

        var list = new List<ActuatorDefinition>(10);
        for (int i = 0; i < 10; i++)
        {
            var (pos, zone) = TcsCoordinateSystem.GetOwoMuscleCoordinates(i);
            list.Add(new ActuatorDefinition(
                i,
                "owo_skin",
                names[i],
                pos.ToSystemVector3(),
                zone,
                isFront: pos.Z >= 0f,
                isEms: true));
        }
        return list;
    }

    /// <summary>
    /// Domyślna topologia DIY ESP32 (16 kanałów na torsie).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateDiy16() =>
        CreateBhapticsX16().Select(a => new ActuatorDefinition(
            a.Index,
            "diy_esp32",
            a.Name,
            a.PositionTcs,
            a.Zone,
            a.IsFront,
            isEms: false)).ToList();

    /// <summary>
    /// Topologia hybrydowej kamizelki TrueGear Vest (zgodna z dokumentacja TrueGear.md v2.1):
    /// 20 silników przód (siatka 5x4, kanoniczne indeksy 0..19, Z=+1.0),
    /// 20 silników tył (siatka 5x4, kanoniczne indeksy 100..119, Z=-1.0),
    /// oraz 2 niezależne opaski EMS na ramionach: indeks 40 = Opaska Lewa (SDK index 0), indeks 41 = Opaska Prawa (SDK index 100).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateTrueGearVest()
    {
        var list = new List<ActuatorDefinition>(42);
        ReadOnlySpan<float> xCols = [-0.75f, -0.25f, 0.25f, 0.75f];
        ReadOnlySpan<float> yRows = [0.80f, 0.40f, 0.00f, -0.40f, -0.80f];

        int idx = 0;
        // Przód Vibro: topologia 0..19 -> TrueGear index 0..19
        for (int r = 0; r < yRows.Length; r++)
        {
            for (int c = 0; c < xCols.Length; c++)
            {
                list.Add(new ActuatorDefinition(
                    idx,
                    "truegear_vest",
                    $"TG_Front_R{r}_C{c}",
                    new Vector3(xCols[c], yRows[r], 1.0f),
                    LH_ZoneHint.Torso,
                    isFront: true,
                    isEms: false));
                idx++;
            }
        }

        // Tył Vibro: topologia 20..39 -> TrueGear index 100..119
        for (int r = 0; r < yRows.Length; r++)
        {
            for (int c = 0; c < xCols.Length; c++)
            {
                list.Add(new ActuatorDefinition(
                    idx,
                    "truegear_vest",
                    $"TG_Back_R{r}_C{c}",
                    new Vector3(xCols[c], yRows[r], -1.0f),
                    LH_ZoneHint.Torso,
                    isFront: false,
                    isEms: false));
                idx++;
            }
        }

        // 2 niezależne opaski EMS na ramionach (dokumentacja TrueGear.md §1 i §4.2: index 0 = Lewa, index 100 = Prawa)
        list.Add(new ActuatorDefinition(
            idx++,
            "truegear_vest",
            "TG_EMS_Arm_Left",
            new Vector3(-1.4f, 0.35f, 0.2f),
            LH_ZoneHint.ArmLeft,
            isFront: true,
            isEms: true));

        list.Add(new ActuatorDefinition(
            idx,
            "truegear_vest",
            "TG_EMS_Arm_Right",
            new Vector3(1.4f, 0.35f, 0.2f),
            LH_ZoneHint.ArmRight,
            isFront: true,
            isEms: true));

        return list;
    }

    /// <summary>
    /// Topologia opaski ramiennej bHaptics Tactosy / TactSleeve (3 silniki wibracyjne ERM na lewe lub prawe przedramię).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsTactosyArm(bool isLeft)
    {
        float x = isLeft ? -1.40f : 1.40f;
        var zone = isLeft ? LH_ZoneHint.ArmLeft : LH_ZoneHint.ArmRight;
        string deviceId = isLeft ? "bhaptics_tactosy_left" : "bhaptics_tactosy_right";
        string prefix = isLeft ? "Tactosy_L" : "Tactosy_R";

        return
        [
            new ActuatorDefinition(0, deviceId, $"{prefix}_Upper", new Vector3(x, 0.45f, 0.25f), zone, isFront: true, isEms: false),
            new ActuatorDefinition(1, deviceId, $"{prefix}_Mid",   new Vector3(x, 0.35f, 0.25f), zone, isFront: true, isEms: false),
            new ActuatorDefinition(2, deviceId, $"{prefix}_Lower", new Vector3(x, 0.25f, 0.25f), zone, isFront: true, isEms: false)
        ];
    }

    /// <summary>
    /// Topologia maski twarzowej bHaptics Tactal (6 silników wibracyjnych ERM w łuku na czole).
    /// </summary>
    public static IReadOnlyList<ActuatorDefinition> CreateBhapticsTactal()
    {
        ReadOnlySpan<float> xCols = [-0.60f, -0.36f, -0.12f, 0.12f, 0.36f, 0.60f];
        var list = new List<ActuatorDefinition>(6);
        for (int i = 0; i < xCols.Length; i++)
        {
            list.Add(new ActuatorDefinition(
                i,
                "bhaptics_tactal",
                $"Tactal_{i}",
                new Vector3(xCols[i], 1.35f, 1.0f),
                LH_ZoneHint.Head,
                isFront: true,
                isEms: false));
        }
        return list;
    }
}
