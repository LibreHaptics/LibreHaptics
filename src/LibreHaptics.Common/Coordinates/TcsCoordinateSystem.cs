// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Common.Coordinates
{
    /// <summary>
    /// Silnik transformacji przestrzennych i rzutowania współrzędnych do znormalizowanego układu TCS.
    /// </summary>
    public static class TcsCoordinateSystem
    {
        public const float DefaultTorsoHalfWidthM = 0.25f;
        public const float DefaultTorsoHeightM = 0.60f;
        public const float DefaultTorsoHalfDepthM = 0.15f;

        /// <summary>
        /// Transformuje punkt trafienia w przestrzeni świata gry do układu TCS gracza przy użyciu odwrotności kwaternionu.
        /// </summary>
        public static void CalculateTCS(
            Vector3 hitWorldPos,
            Vector3 playerChestPos,
            Quaternion playerChestRot,
            float playerTorsoHeightM,
            out float tcsX,
            out float tcsY,
            out float tcsZ,
            out LH_ZoneHint zoneHint)
        {
            if (playerTorsoHeightM <= 0f)
                playerTorsoHeightM = DefaultTorsoHeightM;

            // 1. Relatywny wektor w świecie
            Vector3 worldDelta = hitWorldPos - playerChestPos;

            // 2. Obrót do lokalnej przestrzeni klatki piersiowej gracza
            Quaternion invRot = Quaternion.Inverse(playerChestRot);
            Vector3 localDelta = Vector3.Transform(worldDelta, invRot);

            // 3. Normalizacja osi względem anatomicznych proporcji torsu
            float halfTorsoWidth = DefaultTorsoHalfWidthM;
            float halfTorsoHeight = playerTorsoHeightM * 0.5f;
            float halfTorsoDepth = DefaultTorsoHalfDepthM;

            tcsX = localDelta.X / halfTorsoWidth;
            tcsY = localDelta.Y / halfTorsoHeight;
            tcsZ = Math.Clamp(localDelta.Z / halfTorsoDepth, -1.0f, 1.0f);

            var tcs = new TcsVector3(tcsX, tcsY, tcsZ);
            zoneHint = tcs.DetermineZoneHint();

            if (zoneHint == LH_ZoneHint.Torso)
            {
                tcsX = Math.Clamp(tcsX, -1.0f, 1.0f);
                tcsY = Math.Clamp(tcsY, -1.0f, 1.0f);
            }
        }

        /// <summary>
        /// Konwertuje współrzędne kątowe bHaptics (xzAngle: 0..360 deg, yShift: -0.5..0.5) do układu TCS.
        /// </summary>
        public static TcsVector3 FromBhapticsAngles(float xzAngleDeg, float yShift)
        {
            float rad = xzAngleDeg * MathF.PI / 180.0f;
            float x = -MathF.Sin(rad);
            float z = MathF.Cos(rad);
            float y = Math.Clamp(yShift * 2.0f, -1.0f, 1.0f);

            return new TcsVector3(x, y, z);
        }

        /// <summary>
        /// Konwertuje współrzędne 2D ścieżki bHaptics (x: 0..1, y: 0..1, isBack: bool) do układu TCS.
        /// </summary>
        public static TcsVector3 FromBhapticsPath2D(float xNorm, float yNorm, bool isBack)
        {
            float x = (xNorm - 0.5f) * 2.0f;
            float y = -(yNorm - 0.5f) * 2.0f; // Odwrócenie osi pionowej
            float z = isBack ? -1.0f : 1.0f;

            return new TcsVector3(Math.Clamp(x, -1.0f, 1.0f), Math.Clamp(y, -1.0f, 1.0f), z);
        }

        /// <summary>
        /// Zwraca referencyjną pozycję TCS dla strefy mięśniowej kamizelki OWO (indeksy 0..9).
        /// </summary>
        public static (TcsVector3 Position, LH_ZoneHint Zone) GetOwoMuscleCoordinates(int muscleIndex)
        {
            return muscleIndex switch
            {
                0 => (new TcsVector3(0.4f, 0.4f, 1.0f), LH_ZoneHint.Torso),     // Pectoral R
                1 => (new TcsVector3(-0.4f, 0.4f, 1.0f), LH_ZoneHint.Torso),    // Pectoral L
                2 => (new TcsVector3(0.3f, -0.4f, 1.0f), LH_ZoneHint.Torso),    // Abdominal R
                3 => (new TcsVector3(-0.3f, -0.4f, 1.0f), LH_ZoneHint.Torso),   // Abdominal L
                4 => (new TcsVector3(1.3f, 0.3f, 0.3f), LH_ZoneHint.ArmRight),  // Arm / Side R
                5 => (new TcsVector3(-1.3f, 0.3f, 0.3f), LH_ZoneHint.ArmLeft),  // Arm / Side L
                6 => (new TcsVector3(0.4f, 0.4f, -1.0f), LH_ZoneHint.Torso),    // Dorsal R
                7 => (new TcsVector3(-0.4f, 0.4f, -1.0f), LH_ZoneHint.Torso),   // Dorsal L
                8 => (new TcsVector3(0.3f, -0.4f, -1.0f), LH_ZoneHint.Torso),   // Lumbar R
                9 => (new TcsVector3(-0.3f, -0.4f, -1.0f), LH_ZoneHint.Torso),   // Lumbar L
                _ => (TcsVector3.SolarPlexus, LH_ZoneHint.Torso)
            };
        }
    }
}
