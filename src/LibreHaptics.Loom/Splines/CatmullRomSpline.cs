// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;

namespace LibreHaptics.Loom.Splines
{
    /// <summary>
    /// Interpolator trójwymiarowych krzywych sklejanych Catmull-Rom w układzie TCS.
    /// Używany do wyliczania gładkich trajektorii uderzeń, cięć mieczem i fali uderzeniowej.
    /// </summary>
    public static class CatmullRomSpline
    {
        /// <summary>
        /// Interpoluje pozycję pomiędzy węzłami p1 a p2, uwzględniając punkty sterujące p0 i p3.
        /// u in [0.0 .. 1.0]
        /// </summary>
        public static Vector3 Interpolate(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u)
        {
            u = Math.Clamp(u, 0.0f, 1.0f);
            float u2 = u * u;
            float u3 = u2 * u;

            return 0.5f * (
                (2.0f * p1) +
                (-p0 + p2) * u +
                (2.0f * p0 - 5.0f * p1 + 4.0f * p2 - p3) * u2 +
                (-p0 + 3.0f * p1 - 3.0f * p2 + p3) * u3
            );
        }

        /// <summary>
        /// Ewaluuje pozycję na całej wielopunktowej ścieżce dla znormalizowanego postępu t in [0.0 .. 1.0].
        /// </summary>
        public static Vector3 EvaluatePath(IReadOnlyList<Vector3> points, float t)
        {
            if (points == null || points.Count == 0) return Vector3.Zero;
            if (points.Count == 1) return points[0];
            if (points.Count == 2) return Vector3.Lerp(points[0], points[1], Math.Clamp(t, 0f, 1f));

            t = Math.Clamp(t, 0.0f, 1.0f);
            int numSegments = points.Count - 1;
            float totalProgress = t * numSegments;
            int segIndex = Math.Min((int)totalProgress, numSegments - 1);
            float segmentU = totalProgress - segIndex;

            Vector3 p0 = segIndex > 0 ? points[segIndex - 1] : points[0];
            Vector3 p1 = points[segIndex];
            Vector3 p2 = points[segIndex + 1];
            Vector3 p3 = (segIndex + 2 < points.Count) ? points[segIndex + 2] : p2;

            return Interpolate(p0, p1, p2, p3, segmentU);
        }
    }
}
