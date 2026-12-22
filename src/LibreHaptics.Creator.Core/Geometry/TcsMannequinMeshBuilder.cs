// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;

namespace LibreHaptics.Creator.Core.Geometry
{
    /// <summary>
    /// Builder for a normalized human anatomical mesh (TCS Mannequin Mesh)
    /// for a FULL silhouette: solar plexus at (0,0,0), torso Y [-1.0 .. 1.0]
    /// (waist → collarbones), head up to Y ≈ +1.4, feet down to Y ≈ −1.8.
    /// Zone layout: Torso [-1.0 .. 1.0], Head (Y > 1.0),
    /// Arms (|X| &gt; 1.0), and Legs (Y &lt; -1.0).
    /// Proportions match GlbMeshLoader (scale 3.2, chestY 58%).
    /// </summary>
    public static class TcsMannequinMeshBuilder
    {
        /// <summary>
        /// Creates the canonical 3D mannequin mesh normalized to the TCS coordinate system.
        /// </summary>
        public static TcsMesh CreateCanonicalMannequin()
        {
            var vertices = new List<Vector3>();
            var indices = new List<int>();

            // 1. Torso - generated as profiled anatomical rings
            // (Y, radiusX, radiusZ_front, radiusZ_back, centerZ)
            (float y, float rx, float rzFront, float rzBack, float cz)[] torsoRings =
            [
                (-1.0f, 0.55f, 0.40f, 0.38f, 0.00f), // Waist / hips (Y = -1.0)
                (-0.7f, 0.58f, 0.43f, 0.40f, 0.02f), // Navel / lower abdomen
                (-0.3f, 0.64f, 0.47f, 0.43f, 0.03f), // Lower ribs
                ( 0.0f, 0.70f, 0.52f, 0.46f, 0.04f), // Solar plexus (Y = 0.0)
                ( 0.3f, 0.75f, 0.58f, 0.48f, 0.04f), // Chest / sternum
                ( 0.6f, 0.78f, 0.60f, 0.49f, 0.03f), // Pectorals
                ( 0.85f, 0.80f, 0.54f, 0.46f, 0.02f), // Upper chest
                ( 1.0f, 0.72f, 0.44f, 0.40f, 0.00f)  // Collarbones (Y = +1.0)
            ];

            const int segments = 16;
            int ringVertexCount = segments;
            int torsoStartIdx = vertices.Count;

            for (int r = 0; r < torsoRings.Length; r++)
            {
                var ring = torsoRings[r];
                for (int s = 0; s < segments; s++)
                {
                    float angle = (float)(s * 2.0 * Math.PI / segments);
                    float sin = MathF.Sin(angle);
                    float cos = MathF.Cos(angle);

                    float x = cos * ring.rx;
                    float z = (sin >= 0 ? sin * ring.rzFront : sin * ring.rzBack) + ring.cz;
                    float y = ring.y;

                    vertices.Add(new Vector3(x, y, z));
                }
            }

            // Torso triangles connecting consecutive rings
            for (int r = 0; r < torsoRings.Length - 1; r++)
            {
                int r0 = torsoStartIdx + r * ringVertexCount;
                int r1 = torsoStartIdx + (r + 1) * ringVertexCount;

                for (int s = 0; s < segments; s++)
                {
                    int next = (s + 1) % segments;

                    int i0 = r0 + s;
                    int i1 = r0 + next;
                    int i2 = r1 + next;
                    int i3 = r1 + s;

                    // Outward-facing quad: (i0, i2, i1) and (i0, i3, i2)
                    indices.Add(i0); indices.Add(i2); indices.Add(i1);
                    indices.Add(i0); indices.Add(i3); indices.Add(i2);
                }
            }

            // 2. Neck and Head (Y = 1.0 .. 1.4, forehead Z ~ 0.5)
            // Crown ≈ +1.4 (full-body TCS, matching GlbMeshLoader).
            AddEllipsoid(vertices, indices,
                center: new Vector3(0.0f, 1.24f, 0.10f),
                radii: new Vector3(0.26f, 0.20f, 0.30f),
                rings: 8, sectors: 12);

            // Neck connecting chest to head
            AddCylinder(vertices, indices,
                bottomCenter: new Vector3(0.0f, 0.98f, 0.05f),
                topCenter: new Vector3(0.0f, 1.12f, 0.07f),
                radius: 0.18f, segments: 10);

            // 3. Upper limbs (A-Pose):
            // Right arm (X > 0, extended outward and downward)
            AddLimb(vertices, indices,
                start: new Vector3(0.72f, 0.95f, 0.0f),
                mid: new Vector3(1.25f, 0.50f, 0.05f),
                end: new Vector3(1.68f, 0.05f, 0.10f),
                radiusStart: 0.17f, radiusMid: 0.14f, radiusEnd: 0.11f, segments: 8);

            // Left arm (X < 0, symmetrical)
            AddLimb(vertices, indices,
                start: new Vector3(-0.72f, 0.95f, 0.0f),
                mid: new Vector3(-1.25f, 0.50f, 0.05f),
                end: new Vector3(-1.68f, 0.05f, 0.10f),
                radiusStart: 0.17f, radiusMid: 0.14f, radiusEnd: 0.11f, segments: 8);

            // 4. Lower limbs (Y < -1.0), soles exactly at Y = -1.8:
            // Right leg
            AddLimb(vertices, indices,
                start: new Vector3(0.30f, -1.0f, 0.0f),
                mid: new Vector3(0.33f, -1.4f, 0.02f),
                end: new Vector3(0.34f, -1.75f, 0.05f),
                radiusStart: 0.22f, radiusMid: 0.16f, radiusEnd: 0.11f, segments: 8);

            // Left leg
            AddLimb(vertices, indices,
                start: new Vector3(-0.30f, -1.0f, 0.0f),
                mid: new Vector3(-0.33f, -1.4f, 0.02f),
                end: new Vector3(-0.34f, -1.75f, 0.05f),
                radiusStart: 0.22f, radiusMid: 0.16f, radiusEnd: 0.11f, segments: 8);

            // 5. Hands (|X| 1.7..1.9) - spheres at arm ends, target for Tactosy Hands / ForceTube.
            AddEllipsoid(vertices, indices,
                center: new Vector3(1.80f, 0.02f, 0.12f),
                radii: new Vector3(0.11f, 0.13f, 0.12f),
                rings: 6, sectors: 10);
            AddEllipsoid(vertices, indices,
                center: new Vector3(-1.80f, 0.02f, 0.12f),
                radii: new Vector3(0.11f, 0.13f, 0.12f),
                rings: 6, sectors: 10);

            // 6. Feet (soles at Y = -1.8) - ellipsoids at leg ends, target for Tactosy Feet.
            AddEllipsoid(vertices, indices,
                center: new Vector3(0.34f, -1.71f, 0.12f),
                radii: new Vector3(0.12f, 0.09f, 0.24f),
                rings: 6, sectors: 10);
            AddEllipsoid(vertices, indices,
                center: new Vector3(-0.34f, -1.71f, 0.12f),
                radii: new Vector3(0.12f, 0.09f, 0.24f),
                rings: 6, sectors: 10);

            // Compute vertex normals for smooth Blinn-Phong lighting
            var normals = CalculateNormals(vertices, indices);

            return new TcsMesh(vertices.ToArray(), normals, indices.ToArray());
        }

        private static void AddEllipsoid(List<Vector3> vertices, List<int> indices, Vector3 center, Vector3 radii, int rings, int sectors)
        {
            int baseIdx = vertices.Count;

            for (int r = 0; r <= rings; r++)
            {
                float v = (float)r / rings;
                float phi = v * MathF.PI; // 0 to PI

                for (int s = 0; s <= sectors; s++)
                {
                    float u = (float)s / sectors;
                    float theta = u * 2.0f * MathF.PI; // 0 to 2PI

                    float x = MathF.Sin(phi) * MathF.Cos(theta) * radii.X;
                    float y = MathF.Cos(phi) * radii.Y;
                    float z = MathF.Sin(phi) * MathF.Sin(theta) * radii.Z;

                    vertices.Add(center + new Vector3(x, y, z));
                }
            }

            int stride = sectors + 1;
            for (int r = 0; r < rings; r++)
            {
                for (int s = 0; s < sectors; s++)
                {
                    int i0 = baseIdx + r * stride + s;
                    int i1 = baseIdx + (r + 1) * stride + s;
                    int i2 = baseIdx + (r + 1) * stride + (s + 1);
                    int i3 = baseIdx + r * stride + (s + 1);

                    indices.Add(i0); indices.Add(i2); indices.Add(i1);
                    indices.Add(i0); indices.Add(i3); indices.Add(i2);
                }
            }
        }

        private static void AddCylinder(List<Vector3> vertices, List<int> indices, Vector3 bottomCenter, Vector3 topCenter, float radius, int segments)
        {
            int baseIdx = vertices.Count;
            var dir = topCenter - bottomCenter;

            for (int s = 0; s < segments; s++)
            {
                float angle = (float)(s * 2.0 * Math.PI / segments);
                float x = MathF.Cos(angle) * radius;
                float z = MathF.Sin(angle) * radius;

                vertices.Add(bottomCenter + new Vector3(x, 0, z));
            }

            for (int s = 0; s < segments; s++)
            {
                float angle = (float)(s * 2.0 * Math.PI / segments);
                float x = MathF.Cos(angle) * radius;
                float z = MathF.Sin(angle) * radius;

                vertices.Add(topCenter + new Vector3(x, 0, z));
            }

            for (int s = 0; s < segments; s++)
            {
                int next = (s + 1) % segments;
                int b0 = baseIdx + s;
                int b1 = baseIdx + next;
                int t0 = baseIdx + segments + s;
                int t1 = baseIdx + segments + next;

                indices.Add(b0); indices.Add(t1); indices.Add(b1);
                indices.Add(b0); indices.Add(t0); indices.Add(t1);
            }
        }

        private static void AddLimb(
            List<Vector3> vertices,
            List<int> indices,
            Vector3 start,
            Vector3 mid,
            Vector3 end,
            float radiusStart,
            float radiusMid,
            float radiusEnd,
            int segments)
        {
            int baseIdx = vertices.Count;
            Vector3[] points = [start, mid, end];
            float[] radii = [radiusStart, radiusMid, radiusEnd];

            for (int p = 0; p < points.Length; p++)
            {
                var pt = points[p];
                float r = radii[p];

                for (int s = 0; s < segments; s++)
                {
                    float angle = (float)(s * 2.0 * Math.PI / segments);
                    float y = MathF.Cos(angle) * r;
                    float z = MathF.Sin(angle) * r;

                    vertices.Add(new Vector3(pt.X, pt.Y + y, pt.Z + z));
                }
            }

            for (int sec = 0; sec < 2; sec++)
            {
                int s0 = baseIdx + sec * segments;
                int s1 = baseIdx + (sec + 1) * segments;

                for (int s = 0; s < segments; s++)
                {
                    int next = (s + 1) % segments;
                    int i0 = s0 + s;
                    int i1 = s0 + next;
                    int i2 = s1 + next;
                    int i3 = s1 + s;

                    indices.Add(i0); indices.Add(i2); indices.Add(i1);
                    indices.Add(i0); indices.Add(i3); indices.Add(i2);
                }
            }
        }

        private static Vector3[] CalculateNormals(List<Vector3> vertices, List<int> indices)
        {
            var normals = new Vector3[vertices.Count];

            int triangleCount = indices.Count / 3;
            for (int t = 0; t < triangleCount; t++)
            {
                int i0 = indices[t * 3];
                int i1 = indices[t * 3 + 1];
                int i2 = indices[t * 3 + 2];

                var v0 = vertices[i0];
                var v1 = vertices[i1];
                var v2 = vertices[i2];

                var faceNormal = Vector3.Cross(v1 - v0, v2 - v0);
                if (faceNormal.LengthSquared() > 1e-9f)
                {
                    faceNormal = Vector3.Normalize(faceNormal);
                    normals[i0] += faceNormal;
                    normals[i1] += faceNormal;
                    normals[i2] += faceNormal;
                }
            }

            for (int i = 0; i < normals.Length; i++)
            {
                if (normals[i].LengthSquared() > 1e-9f)
                {
                    normals[i] = Vector3.Normalize(normals[i]);
                }
                else
                {
                    normals[i] = Vector3.UnitZ;
                }
            }

            return normals;
        }
    }
}
