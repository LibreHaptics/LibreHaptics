// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;
using LibreHaptics.Core.LHFX.Models;

namespace LibreHaptics.Creator.Converters.Optimization
{
    /// <summary>
    /// Implementacja trójwymiarowego algorytmu Ramera-Douglasa-Peuckera (RDP)
    /// do redukcji nadmiarowości klatek kluczowych i upraszczania ścieżek krzywych Catmull-Rom.
    /// Zgodny z wymaganiem specyfikacji: redukcja do minimum punktów przy tolerancji błędu &lt; 1.5 mm.
    /// </summary>
    public static class SplineDecimator3D
    {
        public const float DefaultToleranceEpsilonMeters = 0.0015f; // 1.5 mm

        /// <summary>
        /// Upraszcza listę wektorów 3D eliminując punkty leżące bliżej odcinka niż epsilon.
        /// </summary>
        public static List<Vector3> Decimate(IReadOnlyList<Vector3> points, float epsilon = DefaultToleranceEpsilonMeters)
        {
            if (points == null || points.Count <= 2)
            {
                return points != null ? new List<Vector3>(points) : new List<Vector3>();
            }

            var keepIndices = new bool[points.Count];
            keepIndices[0] = true;
            keepIndices[points.Count - 1] = true;

            RdpRecursive(points, 0, points.Count - 1, epsilon, keepIndices);

            var result = new List<Vector3>();
            for (int i = 0; i < points.Count; i++)
            {
                if (keepIndices[i])
                {
                    result.Add(points[i]);
                }
            }

            return result;
        }

        /// <summary>
        /// Upraszcza listę klatek kluczowych LhfxKeyframe w przestrzeni 3D.
        /// Tworzy nowe instancje klatek (deep copy), aby nie mutować źródłowych obiektów.
        /// </summary>
        public static List<LhfxKeyframe> DecimateKeyframes(IReadOnlyList<LhfxKeyframe> keyframes, float epsilon = DefaultToleranceEpsilonMeters)
        {
            if (keyframes == null || keyframes.Count <= 2)
            {
                if (keyframes == null) return new List<LhfxKeyframe>();
                var clone = new List<LhfxKeyframe>(keyframes.Count);
                foreach (var k in keyframes) clone.Add(CloneKeyframe(k));
                return clone;
            }

            var points = new Vector3[keyframes.Count];
            for (int i = 0; i < keyframes.Count; i++)
            {
                var pos = keyframes[i].Position ?? new LhfxPosition();
                points[i] = new Vector3(pos.X, pos.Y, pos.Z);
            }

            var keepIndices = new bool[keyframes.Count];
            keepIndices[0] = true;
            keepIndices[keyframes.Count - 1] = true;

            RdpRecursive(points, 0, points.Length - 1, epsilon, keepIndices);

            var result = new List<LhfxKeyframe>();
            for (int i = 0; i < keyframes.Count; i++)
            {
                if (keepIndices[i])
                {
                    result.Add(CloneKeyframe(keyframes[i]));
                }
            }

            return result;
        }

        private static LhfxKeyframe CloneKeyframe(LhfxKeyframe src)
        {
            var pos = src.Position ?? new LhfxPosition();
            return new LhfxKeyframe
            {
                TimeMs = src.TimeMs,
                SpreadRadius = src.SpreadRadius,
                EnergyMultiplier = src.EnergyMultiplier,
                Position = new LhfxPosition(pos.X, pos.Y, pos.Z)
            };
        }

        private static void RdpRecursive(IReadOnlyList<Vector3> points, int startIndex, int endIndex, float epsilon, bool[] keepIndices)
        {
            if (endIndex <= startIndex + 1) return;

            float maxDistance = 0.0f;
            int maxIndex = startIndex;

            var a = points[startIndex];
            var b = points[endIndex];

            for (int i = startIndex + 1; i < endIndex; i++)
            {
                float dist = DistancePointToSegment(points[i], a, b);
                if (dist > maxDistance)
                {
                    maxDistance = dist;
                    maxIndex = i;
                }
            }

            if (maxDistance > epsilon)
            {
                keepIndices[maxIndex] = true;
                RdpRecursive(points, startIndex, maxIndex, epsilon, keepIndices);
                RdpRecursive(points, maxIndex, endIndex, epsilon, keepIndices);
            }
        }

        private static float DistancePointToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            var ab = b - a;
            float abLengthSquared = ab.LengthSquared();

            if (abLengthSquared < 1e-9f)
            {
                return Vector3.Distance(p, a);
            }

            // Rzut punktu P na odcinek AB
            float t = Vector3.Dot(p - a, ab) / abLengthSquared;
            t = Math.Clamp(t, 0.0f, 1.0f);

            var closestPoint = a + ab * t;
            return Vector3.Distance(p, closestPoint);
        }
    }
}
