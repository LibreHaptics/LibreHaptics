// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;
using LibreHaptics.Common.ABI;

namespace LibreHaptics.Common.Coordinates
{
    /// <summary>
    /// Znormalizowany punkt lub wektor w układzie współrzędnych torsu i peryferiów (TCS).
    /// </summary>
    public readonly struct TcsVector3 : IEquatable<TcsVector3>
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public TcsVector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static readonly TcsVector3 Zero = new(0f, 0f, 0f);
        public static readonly TcsVector3 SolarPlexus = new(0f, 0f, 0f);
        public static readonly TcsVector3 ChestFront = new(0f, 0.4f, 1.0f);
        public static readonly TcsVector3 SpineBack = new(0f, 0.4f, -1.0f);
        public static readonly TcsVector3 Forehead = new(0f, 1.4f, 0.6f);

        /// <summary>
        /// Zwraca true, jeśli punkt mieści się w bazowym prostopadłościanie torsu [-1.0 .. 1.0].
        /// </summary>
        public bool IsTorsoCore =>
            X >= -1.0f && X <= 1.0f &&
            Y >= -1.0f && Y <= 1.0f &&
            Z >= -1.0f && Z <= 1.0f;

        /// <summary>
        /// Wyznacza odpowiednią strefę anatomiczną (LH_ZoneHint) na podstawie współrzędnych TCS.
        /// </summary>
        public LH_ZoneHint DetermineZoneHint()
        {
            // Spec: dłoń (|X|>=1.8) przed ramieniem; głowa/stopy po stronie Y;
            // ręce: 1.2 ramię, 1.5 przedramię, 1.8 dłoń — więc 1.6 był zbyt niski.
            if (Y > 1.0f)
                return LH_ZoneHint.Head;
            if (Y < -1.0f)
                return LH_ZoneHint.Feet;
            if (X >= 1.8f)
                return LH_ZoneHint.HandRight;
            if (X > 1.0f)
                return LH_ZoneHint.ArmRight;
            if (X <= -1.8f)
                return LH_ZoneHint.HandLeft;
            if (X < -1.0f)
                return LH_ZoneHint.ArmLeft;

            return LH_ZoneHint.Torso;
        }

        /// <summary>
        /// Ogranicza współrzędne torsu do sześcianu [-1.0 .. 1.0].
        /// </summary>
        public TcsVector3 ClampToTorso()
        {
            return new TcsVector3(
                Math.Clamp(X, -1.0f, 1.0f),
                Math.Clamp(Y, -1.0f, 1.0f),
                Math.Clamp(Z, -1.0f, 1.0f));
        }

        public Vector3 ToSystemVector3() => new(X, Y, Z);
        public static implicit operator Vector3(TcsVector3 tcs) => tcs.ToSystemVector3();
        public static implicit operator TcsVector3(Vector3 v) => new(v.X, v.Y, v.Z);

        public float DistanceTo(TcsVector3 other)
        {
            float dx = X - other.X;
            float dy = Y - other.Y;
            float dz = Z - other.Z;
            return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        public bool Equals(TcsVector3 other) => X.Equals(other.X) && Y.Equals(other.Y) && Z.Equals(other.Z);
        public override bool Equals(object? obj) => obj is TcsVector3 other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(X, Y, Z);
        public override string ToString() => $"TCS({X:F2}, {Y:F2}, {Z:F2})";

        public static bool operator ==(TcsVector3 left, TcsVector3 right) => left.Equals(right);
        public static bool operator !=(TcsVector3 left, TcsVector3 right) => !left.Equals(right);
    }
}
