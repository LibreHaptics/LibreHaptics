// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Numerics;
using LibreHaptics.Creator.Core.Geometry;
using Xunit;

namespace LibreHaptics.Tests
{
    public sealed class MannequinRaycastTests
    {
        [Fact]
        public void MannequinMesh_BuildsSuccessfully_HasSaneTcsTopology()
        {
            var mesh = TcsMannequinMeshBuilder.CreateCanonicalMannequin();

            Assert.NotNull(mesh);
            Assert.True(mesh.Vertices.Length > 200, "Mannequin should have at least a few hundred vertices.");
            Assert.True(mesh.Indices.Length > 600, "Mannequin should have at least a few hundred triangles.");
            Assert.Equal(mesh.Vertices.Length, mesh.Normals.Length);

            // Verify normals are normalized (length ~1.0)
            foreach (var n in mesh.Normals)
            {
                Assert.InRange(n.Length(), 0.95f, 1.05f);
            }
        }

        [Fact]
        public void MollerTrumbore_IntersectionDirectHit_ReturnsValidHit()
        {
            var v0 = new Vector3(-1, -1, 0);
            var v1 = new Vector3(1, -1, 0);
            var v2 = new Vector3(0, 1, 0);

            var ray = new Ray3D(new Vector3(0, 0, 5), new Vector3(0, 0, -1));

            bool hit = MeshRaycaster.IntersectTriangleMollerTrumbore(
                in ray, in v0, in v1, in v2,
                out float dist, out float u, out float v);

            Assert.True(hit);
            Assert.Equal(5.0f, dist, precision: 3);
            Assert.True(u >= 0 && v >= 0 && (u + v) <= 1.0f);
        }

        [Fact]
        public void MollerTrumbore_MissOutsideTriangle_ReturnsFalse()
        {
            var v0 = new Vector3(-1, -1, 0);
            var v1 = new Vector3(1, -1, 0);
            var v2 = new Vector3(0, 1, 0);

            // Ray missing the triangle
            var ray = new Ray3D(new Vector3(10, 10, 5), new Vector3(0, 0, -1));

            bool hit = MeshRaycaster.IntersectTriangleMollerTrumbore(
                in ray, in v0, in v1, in v2,
                out float dist, out _, out _);

            Assert.False(hit);
        }

        [Fact]
        public void Raycast_ChestFront_HitsAnatomicChestSurface()
        {
            var mesh = TcsMannequinMeshBuilder.CreateCanonicalMannequin();

            // Front ray aimed at the chest (Y = 0.4, Z = 5.0 along -Z)
            var ray = new Ray3D(new Vector3(0.0f, 0.4f, 5.0f), new Vector3(0.0f, 0.0f, -1.0f));
            var hit = mesh.Raycast(in ray);

            Assert.True(hit.HasHit);
            Assert.InRange(hit.Point.Z, 0.3f, 0.8f); // Front chest surface
            Assert.InRange(hit.Point.Y, 0.35f, 0.45f);
            Assert.True(hit.Normal.Z > 0.5f, "Chest normal should point forward (+Z).");
        }

        [Fact]
        public void Raycast_Back_HitsAnatomicBackSurface()
        {
            var mesh = TcsMannequinMeshBuilder.CreateCanonicalMannequin();

            // Back ray aimed at the back (Y = 0.4, Z = -5.0 along +Z)
            var ray = new Ray3D(new Vector3(0.0f, 0.4f, -5.0f), new Vector3(0.0f, 0.0f, 1.0f));
            var hit = mesh.Raycast(in ray);

            Assert.True(hit.HasHit);
            Assert.InRange(hit.Point.Z, -0.65f, -0.3f); // Back surface
            Assert.True(hit.Normal.Z < -0.5f, "Back normal should point backward (-Z).");
        }

        [Fact]
        public void Raycast_Head_HitsAnatomicHead()
        {
            var mesh = TcsMannequinMeshBuilder.CreateCanonicalMannequin();

            // Ray aimed at the head (Y = 1.4, Z = 5.0 along -Z)
            var ray = new Ray3D(new Vector3(0.0f, 1.4f, 5.0f), new Vector3(0.0f, 0.0f, -1.0f));
            var hit = mesh.Raycast(in ray);

            Assert.True(hit.HasHit);
            Assert.True(hit.Point.Y > 1.1f, "Head hit point must have Y > 1.1.");
        }

        [Fact]
        public void ScreenUnproject_CreatesValidRayDirection()
        {
            var view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 3), Vector3.Zero, Vector3.UnitY);
            var proj = Matrix4x4.CreatePerspectiveFieldOfView((float)(Math.PI / 4.0), 1.0f, 0.1f, 100.0f);

            // Screen center (400, 300) in an 800x600 viewport
            var ray = MeshRaycaster.CreateRayFromScreen(400, 300, 800, 600, in view, in proj);

            Assert.InRange(ray.Direction.Z, -1.05f, -0.95f);
            Assert.InRange(ray.Direction.X, -0.05f, 0.05f);
            Assert.InRange(ray.Direction.Y, -0.05f, 0.05f);
        }

        [Fact]
        public void ScreenRaycast_CenterScreen_HitsMannequinChest()
        {
            var mesh = TcsMannequinMeshBuilder.CreateCanonicalMannequin();
            var view = Matrix4x4.CreateLookAt(new Vector3(0, 0, 2.8f), Vector3.Zero, Vector3.UnitY);
            var proj = Matrix4x4.CreatePerspectiveFieldOfView((float)(Math.PI / 4.0), 800f / 600f, 0.1f, 100.0f);

            var ray = MeshRaycaster.CreateRayFromScreen(400, 300, 800, 600, in view, in proj);
            var hit = mesh.Raycast(in ray);

            Assert.True(hit.HasHit);
            Assert.True(hit.Point.Z > 0.3f, "Front torso hit point should have positive Z.");
            Assert.InRange(hit.Point.X, -0.1f, 0.1f);
        }
    }
}
