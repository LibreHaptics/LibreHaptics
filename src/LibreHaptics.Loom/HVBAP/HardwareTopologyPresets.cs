using System;
using System.Collections.Generic;
using System.Numerics;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Loom.HVBAP
{
    /// <summary>
    /// Współdzielona biblioteka geometrii aktuatorów sprzętu haptycznego w układzie TCS (bez zależności UI).
    /// Używana przez LibreHapticsCreator (Viewport 3D / Tryb Prosty), CLI oraz serwer MCP.
    /// </summary>
    public static class HardwareTopologyPresets
    {
        public static readonly IReadOnlyList<string> AllOverlayIds = new[]
        {
            "bhaptics_x40",
            "bhaptics_x16",
            "owo_skin",
            "bhaptics_tactal",
            "bhaptics_tactosy_arms",
            "bhaptics_tactosy_hands",
            "bhaptics_tactosy_feet",
            "forcetube_stock",
            "truegear_vest",
        };

        /// <summary>
        /// Rozwiązuje identyfikator nakładki (z obsługą popularnych aliasów) na listę aktuatorów w przestrzeni TCS.
        /// </summary>
        public static List<ActuatorDefinition> CreateById(string overlayId)
        {
            string normalized = overlayId?.Trim().ToLowerInvariant() ?? string.Empty;
            return normalized switch
            {
                "bhaptics_x40" or "x40" => CreateBhapticsX40(),
                "bhaptics_x16" or "x16" => CreateBhapticsX16(),
                "owo_skin" or "owo" => CreateOwoSkin(),
                "bhaptics_tactal" or "tactal" => CreateBhapticsTactal(),
                "bhaptics_tactosy_arms" or "tactosy_arms" => CreateBhapticsTactosyArms(),
                "bhaptics_tactosy_hands" or "tactosy_hands" => CreateBhapticsTactosyHands(),
                "bhaptics_tactosy_feet" or "tactosy_feet" => CreateBhapticsTactosyFeet(),
                "forcetube_stock" or "forcetube" => CreateForceTubeStock(),
                "truegear_vest" or "truegear" => CreateTrueGearVest(),
                _ => CreateBhapticsX40(),
            };
        }

        /// <summary>
        /// bHaptics TactSuit X40: 40 aktuatorów (20 z przodu w siatce 4x5, 20 z tyłu w siatce 4x5).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsX40()
        {
            var list = new List<ActuatorDefinition>(40);
            int idx = 0;

            float[] rowsY = { 0.70f, 0.35f, 0.0f, -0.35f, -0.70f };
            float[] colsX = { -0.55f, -0.18f, 0.18f, 0.55f };

            for (int r = 0; r < 5; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_x40",
                        $"X40_Front_R{r}C{c}",
                        new Vector3(colsX[c], rowsY[r], 1.0f),
                        LH_ZoneHint.Torso,
                        isFront: true));
                }
            }

            for (int r = 0; r < 5; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++,
                        "bhaptics_x40",
                        $"X40_Back_R{r}C{c}",
                        new Vector3(colsX[c], rowsY[r], -1.0f),
                        LH_ZoneHint.Torso,
                        isFront: false));
                }
            }

            return list;
        }

        /// <summary>
        /// bHaptics TactSuit X16: 16 aktuatorów (8 z przodu w siatce 4x2, 8 z tyłu w siatce 4x2).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsX16()
        {
            var list = new List<ActuatorDefinition>(16);
            int idx = 0;

            float[] rowsY = { 0.40f, -0.40f };
            float[] colsX = { -0.55f, -0.18f, 0.18f, 0.55f };

            for (int r = 0; r < 2; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++, "bhaptics_x16", $"X16_Front_R{r}C{c}",
                        new Vector3(colsX[c], rowsY[r], 1.0f), LH_ZoneHint.Torso, isFront: true));
                }
            }

            for (int r = 0; r < 2; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    list.Add(new ActuatorDefinition(
                        idx++, "bhaptics_x16", $"X16_Back_R{r}C{c}",
                        new Vector3(colsX[c], rowsY[r], -1.0f), LH_ZoneHint.Torso, isFront: false));
                }
            }

            return list;
        }

        /// <summary>
        /// OWO Skin: 10 stref elektrod EMS (Reguła Parzystości: Parzyste = Prawe, Nieparzyste = Lewe).
        /// </summary>
        public static List<ActuatorDefinition> CreateOwoSkin()
        {
            return new List<ActuatorDefinition>
            {
                new(0, "owo_skin", "Pectoral_R", new Vector3(0.40f, 0.45f, 1.0f), LH_ZoneHint.Torso, isFront: true, isEms: true),
                new(1, "owo_skin", "Pectoral_L", new Vector3(-0.40f, 0.45f, 1.0f), LH_ZoneHint.Torso, isFront: true, isEms: true),
                new(2, "owo_skin", "Abdominal_R", new Vector3(0.30f, -0.40f, 1.0f), LH_ZoneHint.Torso, isFront: true, isEms: true),
                new(3, "owo_skin", "Abdominal_L", new Vector3(-0.30f, -0.40f, 1.0f), LH_ZoneHint.Torso, isFront: true, isEms: true),
                new(4, "owo_skin", "Arm_R", new Vector3(1.20f, 0.30f, 0.20f), LH_ZoneHint.ArmRight, isFront: true, isEms: true),
                new(5, "owo_skin", "Arm_L", new Vector3(-1.20f, 0.30f, 0.20f), LH_ZoneHint.ArmLeft, isFront: true, isEms: true),
                new(6, "owo_skin", "Dorsal_R", new Vector3(0.40f, 0.45f, -1.0f), LH_ZoneHint.Torso, isFront: false, isEms: true),
                new(7, "owo_skin", "Dorsal_L", new Vector3(-0.40f, 0.45f, -1.0f), LH_ZoneHint.Torso, isFront: false, isEms: true),
                new(8, "owo_skin", "Lumbar_R", new Vector3(0.30f, -0.40f, -1.0f), LH_ZoneHint.Torso, isFront: false, isEms: true),
                new(9, "owo_skin", "Lumbar_L", new Vector3(-0.30f, -0.40f, -1.0f), LH_ZoneHint.Torso, isFront: false, isEms: true),
            };
        }

        /// <summary>
        /// bHaptics Tactal: 6 aktuatorów na czole (opaska głowy).
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactal()
        {
            var list = new List<ActuatorDefinition>(6);
            float[] xs = { -0.20f, -0.12f, -0.04f, 0.04f, 0.12f, 0.20f };
            for (int i = 0; i < 6; i++)
            {
                float x = xs[i];
                float z = 0.60f - Math.Abs(x) * 0.50f;
                float y = 1.42f - Math.Abs(x) * 0.20f;
                list.Add(new ActuatorDefinition(i, "bhaptics_tactal", $"Tactal_F{i}",
                    new Vector3(x, y, z), LH_ZoneHint.Head, isFront: true));
            }
            return list;
        }

        /// <summary>
        /// bHaptics Tactosy Arms: po 6 aktuatorów na przedramię L/R.
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosyArms()
        {
            var list = new List<ActuatorDefinition>(12);
            int idx = 0;
            float[] xs = { 1.32f, 1.41f, 1.50f };
            float[] ys = { 0.55f, 0.42f, 0.30f };
            foreach (float side in new[] { 1.0f, -1.0f })
            {
                LH_ZoneHint zone = side > 0 ? LH_ZoneHint.ArmRight : LH_ZoneHint.ArmLeft;
                string tag = side > 0 ? "R" : "L";
                for (int i = 0; i < 3; i++)
                {
                    list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_arms", $"TactosyArm_{tag}_F{i}",
                        new Vector3(side * xs[i], ys[i], 0.10f), zone, isFront: true));
                    list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_arms", $"TactosyArm_{tag}_B{i}",
                        new Vector3(side * xs[i], ys[i], -0.10f), zone, isFront: false));
                }
            }
            return list;
        }

        /// <summary>
        /// bHaptics Tactosy Hands: po 3 aktuatory na dłoń/rękawicę L/R.
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosyHands()
        {
            var list = new List<ActuatorDefinition>(6);
            int idx = 0;
            foreach (float side in new[] { 1.0f, -1.0f })
            {
                LH_ZoneHint zone = side > 0 ? LH_ZoneHint.HandRight : LH_ZoneHint.HandLeft;
                string tag = side > 0 ? "R" : "L";
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_hands", $"TactosyHand_{tag}_Palm",
                    new Vector3(side * 1.80f, 0.10f, 0.30f), zone, isFront: true));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_hands", $"TactosyHand_{tag}_Back",
                    new Vector3(side * 1.80f, 0.10f, -0.05f), zone, isFront: false));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_hands", $"TactosyHand_{tag}_Wrist",
                    new Vector3(side * 1.70f, 0.12f, 0.10f), zone, isFront: true));
            }
            return list;
        }

        /// <summary>
        /// bHaptics Tactosy Feet: po 3 aktuatory na stopę L/R.
        /// </summary>
        public static List<ActuatorDefinition> CreateBhapticsTactosyFeet()
        {
            var list = new List<ActuatorDefinition>(6);
            int idx = 0;
            foreach (float side in new[] { 1.0f, -1.0f })
            {
                string tag = side > 0 ? "R" : "L";
                float x = side * 0.33f;
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_feet", $"TactosyFoot_{tag}_Toe",
                    new Vector3(x, -1.70f, 0.25f), LH_ZoneHint.Feet, isFront: true));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_feet", $"TactosyFoot_{tag}_Heel",
                    new Vector3(x, -1.70f, -0.25f), LH_ZoneHint.Feet, isFront: false));
                list.Add(new ActuatorDefinition(idx++, "bhaptics_tactosy_feet", $"TactosyFoot_{tag}_Ankle",
                    new Vector3(x, -1.58f, 0.0f), LH_ZoneHint.Feet, isFront: true));
            }
            return list;
        }

        /// <summary>
        /// ForceTube kolba VR: 2 punkty kopnięcia na wysokości dłoni (L/R).
        /// </summary>
        public static List<ActuatorDefinition> CreateForceTubeStock()
        {
            return new List<ActuatorDefinition>
            {
                new(0, "forcetube_stock", "Stock_R",
                    new Vector3(1.75f, 0.10f, 0.30f), LH_ZoneHint.HandRight, isFront: true),
                new(1, "forcetube_stock", "Stock_L",
                    new Vector3(-1.75f, 0.10f, 0.30f), LH_ZoneHint.HandLeft, isFront: true),
            };
        }

        /// <summary>
        /// TrueGear Vest: 40 silników na torsie + 2 kanały EMS na bicepsach (lewa i prawa ręka).
        /// </summary>
        public static List<ActuatorDefinition> CreateTrueGearVest()
        {
            var list = new List<ActuatorDefinition>(42);
            int idx = 0;
            float[] rowsY = { 0.70f, 0.35f, 0.0f, -0.35f, -0.70f };
            float[] colsX = { -0.55f, -0.18f, 0.18f, 0.55f };
            foreach (bool front in new[] { true, false })
            {
                for (int r = 0; r < 5; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        list.Add(new ActuatorDefinition(
                            idx++,
                            "truegear_vest",
                            $"TrueGear_{(front ? "Front" : "Back")}_R{r}C{c}",
                            new Vector3(colsX[c], rowsY[r], front ? 1.0f : -1.0f),
                            LH_ZoneHint.Torso,
                            isFront: front));
                    }
                }
            }
            list.Add(new ActuatorDefinition(idx++, "truegear_vest", "TrueGear_EMS_Bicep_L",
                new Vector3(-1.20f, 0.35f, 0.15f), LH_ZoneHint.ArmLeft, isFront: true, isEms: true));
            list.Add(new ActuatorDefinition(idx++, "truegear_vest", "TrueGear_EMS_Bicep_R",
                new Vector3(1.20f, 0.35f, 0.15f), LH_ZoneHint.ArmRight, isFront: true, isEms: true));
            return list;
        }
    }
}
