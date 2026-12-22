// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;

namespace LibreHaptics.Creator.Core.Geometry
{
    /// <summary>
    /// Represents a 3D ray with origin Origin and normalized direction Direction.
    /// </summary>
    public readonly struct Ray3D
    {
        public Vector3 Origin { get; }
        public Vector3 Direction { get; }

        public Ray3D(Vector3 origin, Vector3 direction)
        {
            Origin = origin;
            Direction = Vector3.Normalize(direction);
        }

        public Vector3 GetPoint(float distance) => Origin + Direction * distance;
    }

    /// <summary>
    /// Result of casting a ray against a geometry mesh.
    /// </summary>
    public readonly struct RaycastHit
    {
        public bool HasHit { get; }
        public Vector3 Point { get; }
        public Vector3 Normal { get; }
        public float Distance { get; }
        public int TriangleIndex { get; }

        public RaycastHit(bool hasHit, Vector3 point, Vector3 normal, float distance, int triangleIndex)
        {
            HasHit = hasHit;
            Point = point;
            Normal = normal;
            Distance = distance;
            TriangleIndex = triangleIndex;
        }

        public static RaycastHit None => new(false, Vector3.Zero, Vector3.Zero, float.MaxValue, -1);
    }

    /// <summary>
    /// 3D raycasting engine implementing the Moller-Trumbore algorithm
    /// and screen-space ray unprojection.
    /// </summary>
    public static class MeshRaycaster
    {
        private const float Epsilon = 1e-7f;

        /// <summary>
        /// Casts a ray from a screen point (viewportX, viewportY) into 3D scene space.
        /// </summary>
        public static Ray3D CreateRayFromScreen(
            float screenX,
            float screenY,
            float viewportWidth,
            float viewportHeight,
            in Matrix4x4 viewMatrix,
            in Matrix4x4 projectionMatrix)
        {
            if (viewportWidth <= 0 || viewportHeight <= 0)
                return new Ray3D(Vector3.Zero, Vector3.UnitZ);

            // Normalized Device Coordinates (NDC) [-1.0 .. 1.0]
            float xNdc = (2.0f * screenX / viewportWidth) - 1.0f;
            float yNdc = 1.0f - (2.0f * screenY / viewportHeight);

            var viewProj = viewMatrix * projectionMatrix;
            if (!Matrix4x4.Invert(viewProj, out var invViewProj))
            {
                return new Ray3D(Vector3.Zero, Vector3.UnitZ);
            }

            // Unproject near and far clip-plane points
            var nearPointClip = new Vector4(xNdc, yNdc, -1.0f, 1.0f);
            var farPointClip = new Vector4(xNdc, yNdc, 1.0f, 1.0f);

            var nearWorld = Vector4.Transform(nearPointClip, invViewProj);
            var farWorld = Vector4.Transform(farPointClip, invViewProj);

            if (MathF.Abs(nearWorld.W) > Epsilon) nearWorld /= nearWorld.W;
            if (MathF.Abs(farWorld.W) > Epsilon) farWorld /= farWorld.W;

            var rayOrigin = new Vector3(nearWorld.X, nearWorld.Y, nearWorld.Z);
            var rayFar = new Vector3(farWorld.X, farWorld.Y, farWorld.Z);
            var rayDir = Vector3.Normalize(rayFar - rayOrigin);

            return new Ray3D(rayOrigin, rayDir);
        }

        /// <summary>
        /// Tests ray intersection against a triangle mesh and returns the closest hit point.
        /// </summary>
        public static RaycastHit Raycast(this TcsMesh mesh, in Ray3D ray)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));

            float closestDistance = float.MaxValue;
            RaycastHit bestHit = RaycastHit.None;

            int triangleCount = mesh.Indices.Length / 3;
            for (int t = 0; t < triangleCount; t++)
            {
                int i0 = mesh.Indices[t * 3];
                int i1 = mesh.Indices[t * 3 + 1];
                int i2 = mesh.Indices[t * 3 + 2];

                var v0 = mesh.Vertices[i0];
                var v1 = mesh.Vertices[i1];
                var v2 = mesh.Vertices[i2];

                if (IntersectTriangleMollerTrumbore(ray, v0, v1, v2, out float distance, out float u, out float v))
                {
                    if (distance > 0 && distance < closestDistance)
                    {
                        closestDistance = distance;
                        var hitPoint = ray.GetPoint(distance);

                        // Interpolate vertex normal
                        var n0 = mesh.Normals[i0];
                        var n1 = mesh.Normals[i1];
                        var n2 = mesh.Normals[i2];
                        float w = 1.0f - u - v;
                        var normal = Vector3.Normalize(w * n0 + u * n1 + v * n2);

                        bestHit = new RaycastHit(true, hitPoint, normal, distance, t);
                    }
                }
            }

            return bestHit;
        }

        /// <summary>
        /// Moller-Trumbore algorithm checking ray-triangle intersection.
        /// </summary>
        public static bool IntersectTriangleMollerTrumbore(
            in Ray3D ray,
            in Vector3 v0,
            in Vector3 v1,
            in Vector3 v2,
            out float distance,
            out float u,
            out float v)
        {
            distance = 0;
            u = 0;
            v = 0;

            var edge1 = v1 - v0;
            var edge2 = v2 - v0;

            var pvec = Vector3.Cross(ray.Direction, edge2);
            float det = Vector3.Dot(edge1, pvec);

            if (det > -Epsilon && det < Epsilon)
                return false; // Ray is parallel to the triangle plane

            float invDet = 1.0f / det;
            var tvec = ray.Origin - v0;

            u = Vector3.Dot(tvec, pvec) * invDet;
            if (u < 0.0f || u > 1.0f)
                return false;

            var qvec = Vector3.Cross(tvec, edge1);
            v = Vector3.Dot(ray.Direction, qvec) * invDet;
            if (v < 0.0f || (u + v) > 1.0f)
                return false;

            distance = Vector3.Dot(edge2, qvec) * invDet;
            return distance > Epsilon;
        }

        /// <summary>
        /// Casts a ray from the front (+Z → -Z) onto the mannequin mesh front surface for the given (x, y).
        /// </summary>
        public static RaycastHit RaycastFrontSurface(this TcsMesh mesh, float x, float y)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));
            var ray = new Ray3D(new Vector3(x, y, 2.5f), -Vector3.UnitZ);
            return mesh.Raycast(in ray);
        }

        /// <summary>
        /// Computes 4 diagonal sword-cut waypoints fitted to the actual chest surface
        /// of the active mannequin mesh (works identically for the GLB model and procedural fallback).
        /// </summary>
        public static Vector3[] BuildDemoChestCutWaypoints(this TcsMesh mesh)
        {
            if (mesh == null) throw new ArgumentNullException(nameof(mesh));

            // 1. Measure the actual half-width of the torso at mid-torso height (Y = 0.35),
            // where in A-pose the arms are far outside and do not affect the measurement.
            float halfW = 0.0f;
            for (float x = 0.04f; x <= 0.90f; x += 0.04f)
            {
                var probe = mesh.RaycastFrontSurface(x, 0.35f);
                if (probe.HasHit && probe.Point.Z > 0.0f)
                {
                    halfW = x;
                }
                else
                {
                    break;
                }
            }

            // 2. Choose anatomical chest range:
            // - slim full-body GLB model (halfW ≈ 0.20..0.32): chest sits higher (Y ≈ 0.24..0.74)
            // - wider procedural torso (halfW ≈ 0.65..0.75): torso Y ∈ [-0.34..0.62]
            (float x, float y)[] targets;
            if (halfW > 0.08f && halfW < 0.45f)
            {
                targets =
                [
                    (-halfW * 0.80f, 0.74f), // Right upper chest / collarbone area
                    (-halfW * 0.28f, 0.58f), // Upper sternum
                    ( halfW * 0.28f, 0.41f), // Solar plexus / lower sternum
                    ( halfW * 0.72f, 0.24f), // Left lower ribs / side of torso
                ];
            }
            else
            {
                float w = halfW > 0.08f ? halfW : 0.70f;
                targets =
                [
                    (-w * 0.78f,  0.62f),
                    (-w * 0.26f,  0.30f),
                    ( w * 0.26f, -0.02f),
                    ( w * 0.72f, -0.34f),
                ];
            }

            // 3. Project each of the 4 points directly onto the mannequin's front skin (+1.2 cm along the normal,
            // so the line does not z-fight with triangles and stays within the shader glow radius).
            var result = new Vector3[targets.Length];
            for (int i = 0; i < targets.Length; i++)
            {
                var (tx, ty) = targets[i];
                var hit = mesh.RaycastFrontSurface(tx, ty);
                if (!hit.HasHit || hit.Point.Z <= 0.0f)
                    hit = mesh.RaycastFrontSurface(tx * 0.75f, ty);
                if (!hit.HasHit || hit.Point.Z <= 0.0f)
                    hit = mesh.RaycastFrontSurface(tx * 0.50f, ty);

                if (hit.HasHit && hit.Point.Z > 0.0f)
                {
                    var n = hit.Normal.LengthSquared() > 1e-9f ? Vector3.Normalize(hit.Normal) : Vector3.UnitZ;
                    result[i] = hit.Point + n * 0.012f;
                }
                else
                {
                    result[i] = new Vector3(tx, ty, 0.24f);
                }
            }

            return result;
        }
    }
}
