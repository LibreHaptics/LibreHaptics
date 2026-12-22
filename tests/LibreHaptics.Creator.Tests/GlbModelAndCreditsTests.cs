// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.IO;
using System.Linq;
using LibreHaptics.Creator.App.Settings;
using LibreHaptics.Creator.Core.Geometry;
using Xunit;

namespace LibreHaptics.Tests
{
    /// <summary>
    /// Tests for the GLB model (SharpGLTF.Core + GlbMeshLoader) and the credit.txt license notice.
    /// </summary>
    public sealed class GlbModelAndCreditsTests
    {
        private static string FindRepoGlb()
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "models", "human_body.glb"),
                Path.Combine(AppContext.BaseDirectory, "human_body.glb"),
                Path.Combine(Directory.GetCurrentDirectory(), "models", "human_body.glb"),
                Path.Combine(Directory.GetCurrentDirectory(), "PROJEKT", "human_body.glb"),
                Path.Combine(Directory.GetCurrentDirectory(), "..", "..", "..", "src", "LibreHaptics.Creator.App", "Assets", "models", "human_body.glb"),
            };
            var hit = candidates.Select(Path.GetFullPath).FirstOrDefault(File.Exists);
            Assert.True(hit != null, "human_body.glb not found in any known location.");
            return hit!;
        }

        [Fact]
        public void CreditsText_IsNonEmpty_AndMentionsCcBy()
        {
            string text = ModelCreditsService.GetCreditsText();
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.Contains("creativecommons.org/licenses/by/4.0", text);
            Assert.Contains("vistaalienprime", text);
        }

        [Fact]
        public void CreditsFile_ExistsInRepo_AndMatchesService()
        {
            string? path = ModelCreditsService.FindCreditsPath();
            Assert.True(path != null && File.Exists(path));
            string fileText = File.ReadAllText(path!).Trim();
            Assert.False(string.IsNullOrWhiteSpace(fileText));
            Assert.Contains("creativecommons.org/licenses/by/4.0", fileText);
        }

        [Fact]
        public void GlbLoader_ProducesNonEmptyTcsMesh()
        {
            var mesh = GlbMeshLoader.LoadNormalized(FindRepoGlb());
            Assert.NotNull(mesh);
            Assert.True(mesh.Vertices.Length > 1000, $"Vertices: {mesh.Vertices.Length}");
            Assert.True(mesh.Indices.Length > 3000, $"Indices: {mesh.Indices.Length}");
            Assert.Equal(mesh.Vertices.Length, mesh.Normals.Length);
            Assert.Equal(0, mesh.Indices.Length % 3);
            Assert.All(mesh.Indices, i => Assert.InRange(i, 0, mesh.Vertices.Length - 1));
        }

        [Fact]
        public void GlbLoader_NormalizesToTcsSpace()
        {
            var mesh = GlbMeshLoader.LoadNormalized(FindRepoGlb());

            float minX = mesh.Vertices.Min(v => v.X), maxX = mesh.Vertices.Max(v => v.X);
            float minY = mesh.Vertices.Min(v => v.Y), maxY = mesh.Vertices.Max(v => v.Y);

            // Full silhouette: feet approx -1.8, top of head approx +1.4 (total approx 3.2).
            Assert.True(minY >= -2.0f && minY <= -1.6f, $"Feet: {minY:F2} (expected approx -1.8)");
            Assert.True(maxY >= 1.2f && maxY <= 1.6f, $"Top of head: {maxY:F2} (expected approx +1.4)");
            // Torso (waist -> collarbones) within Y [-1.0 .. 1.0].
            Assert.True(minX >= -2.5f && maxX <= 2.5f, $"X: [{minX:F2}..{maxX:F2}]");
            // Chest / sternum (Y 0.2..0.6) - the GLB model has arms
            // in T-pose, so the chest band also includes the shoulder roots.
            var chestX = mesh.Vertices.Where(v => v.Y is >= 0.2f and <= 0.6f).Select(v => Math.Abs(v.X)).ToList();
            Assert.True(chestX.Max() <= 1.3f, $"Chest too wide: {chestX.Max():F2}");
            Assert.True(chestX.Max() >= 0.30f, $"Chest too narrow: {chestX.Max():F2}");
            // Solar plexus at (0,0,0): mean Y of belt vertices within +/-0.3 is close to 0.
            var beltY = mesh.Vertices.Where(v => Math.Abs(v.Y) <= 0.3f).Select(v => v.Y).ToList();
            Assert.True(beltY.Count > 0, "No vertices in solar plexus band Y +/-0.3");
            Assert.True(Math.Abs(beltY.Average()) < 0.15f, $"Solar plexus not at 0: {beltY.Average():F2}");

            // Normals are normalized.
            Assert.All(mesh.Normals, n => Assert.True(
                Math.Abs(n.Length() - 1.0f) < 0.01f, $"|n|={n.Length():F3}"));
        }

        [Fact]
        public void GlbLoader_RaycastHitsChest_AndMissesBellyGap()
        {
            var mesh = GlbMeshLoader.LoadNormalized(FindRepoGlb());

            // Side of sternum (X=0.1, Y=0.4) - solid front geometry.
            // (Exact X=0 is a mesh seam: vertices exist, but there is a gap between triangles.)
            var chestRay = new Ray3D(new System.Numerics.Vector3(0.1f, 0.4f, 3f), new System.Numerics.Vector3(0, 0, -1));
            var chestHit = mesh.Raycast(in chestRay);
            Assert.True(chestHit.HasHit);
            Assert.True(chestHit.Point.Z > 0.05f, $"Expected chest front Z>0.05, got {chestHit.Point.Z:F2}");

            // Side of chest (X=0.35, Y=0.4) - concave mesh gap (navel), ray passes through.
            var gapRay = new Ray3D(new System.Numerics.Vector3(0.35f, 0.4f, 3f), new System.Numerics.Vector3(0, 0, -1));
            Assert.False(mesh.Raycast(in gapRay).HasHit);
        }

        [Fact]
        public void GlbLoader_FrontFacesPositiveZ()
        {
            var mesh = GlbMeshLoader.LoadNormalized(FindRepoGlb());
            // Face = vertices with normals pointing toward +Z in the upper half.
            // (Torso alone is misleading: the back protrudes further than the flat chest.)
            double faceSum = 0;
            int faceCnt = 0;
            for (int i = 0; i < mesh.Vertices.Length; i++)
            {
                if (mesh.Vertices[i].Y <= 0) continue;
                if (mesh.Normals[i].Z > 0.5f) { faceSum += mesh.Vertices[i].Z; faceCnt++; }
            }
            Assert.True(faceCnt > 0, "No face vertices found");
            Assert.True(faceSum / faceCnt > 0, $"Face should be on +Z: {faceSum / faceCnt:F3}");
        }

        [Fact]
        public void CanonicalMannequin_MatchesFullBodyTcsProportions()
        {
            // Procedural fallback must match the GLB proportions:
            // solar plexus at 0, head approx +1.4, feet approx -1.8, torso in [-1..1].
            var mesh = TcsMannequinMeshBuilder.CreateCanonicalMannequin();

            float minY = mesh.Vertices.Min(v => v.Y), maxY = mesh.Vertices.Max(v => v.Y);
            Assert.True(minY >= -2.0f && minY <= -1.6f, $"Fallback feet: {minY:F2} (expected approx -1.8)");
            Assert.True(maxY >= 1.2f && maxY <= 1.6f, $"Fallback top of head: {maxY:F2} (expected approx +1.4)");
            // Solar plexus at 0: procedural torso has a ring exactly at Y = 0.0.
            Assert.True(mesh.Vertices.Any(v => Math.Abs(v.Y) < 1e-6f), "Missing solar plexus ring at Y=0.0");
        }

        [Fact]
        public void TryLoadPreferredMesh_DoesNotThrow_WhenMissing()
        {
            // Regardless of environment (file may or may not exist), this must not throw.
            var mesh = GlbMeshLoader.TryLoadPreferredMesh();
            if (mesh != null)
            {
                Assert.True(mesh.Vertices.Length > 0);
            }
        }
    }
}
