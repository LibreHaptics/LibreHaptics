// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using SharpGLTF.Schema2;

namespace LibreHaptics.Creator.Core.Geometry
{
    /// <summary>
    /// Loads a 3D mannequin mesh from a binary glTF (.glb) file and normalizes it
    /// to full-body TCS space: solar plexus at (0,0,0),
    /// total height 3.2 (feet ≈ −1.8, crown ≈ +1.4),
    /// torso (waist → collarbones) in Y [−1.0..1.0], front facing +Z.
    /// If the file is missing or fails to load, the caller falls back to TcsMannequinMeshBuilder.
    /// </summary>
    public static class GlbMeshLoader
    {
        /// <summary>Model file path relative to the application output directory.</summary>
        public const string ModelRelativePath = "models/human_body.glb";

        /// <summary>
        /// Searches for the model in order: application directory → CWD → CWD/PROJEKT.
        /// Returns the full path, or null if not found.
        /// </summary>
        public static string? FindModelPath()
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, ModelRelativePath),
                Path.Combine(AppContext.BaseDirectory, "human_body.glb"),
                Path.Combine(Directory.GetCurrentDirectory(), ModelRelativePath),
                Path.Combine(Directory.GetCurrentDirectory(), "human_body.glb"),
                Path.Combine(Directory.GetCurrentDirectory(), "PROJEKT", "human_body.glb"),
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>
        /// Attempts to load and normalize the model. Never throws; returns null on failure.
        /// </summary>
        public static TcsMesh? TryLoadPreferredMesh()
        {
            try
            {
                string? path = FindModelPath();
                if (path == null) return null;
                return LoadNormalized(path);
            }
            catch
            {
                return null;
            }
        }

        private static readonly Lazy<TcsMesh> SharedMannequinMesh = new(
            () => TryLoadPreferredMesh() ?? TcsMannequinMeshBuilder.CreateCanonicalMannequin(),
            isThreadSafe: true);

        /// <summary>
        /// Returns the shared instance of the active mannequin mesh (GLB or procedural fallback)
        /// so the 3D viewport and trajectory tools use the same geometry without reloading the file.
        /// </summary>
        public static TcsMesh GetSharedMannequinMesh() => SharedMannequinMesh.Value;

        /// <summary>
        /// Loads a .glb file via SharpGLTF and normalizes it to TCS. Throws on format errors.
        /// </summary>
        public static TcsMesh LoadNormalized(string glbPath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(glbPath);
            if (!File.Exists(glbPath))
                throw new FileNotFoundException($"GLB model not found: {glbPath}", glbPath);

            var model = ModelRoot.Load(glbPath);
            if (model.LogicalMeshes.Count == 0)
                throw new InvalidDataException("GLB file contains no meshes.");

            var positions = new List<Vector3>(20000);
            var normals = new List<Vector3>(20000);
            var indices = new List<int>(100000);

            foreach (var mesh in model.LogicalMeshes)
            {
                // Node world matrix (scene rotation/scale, e.g. rotating the model upright).
                var wm = System.Numerics.Matrix4x4.Identity;
                var node = model.LogicalNodes.FirstOrDefault(n => n.Mesh == mesh);
                if (node != null)
                {
                    var m = node.WorldMatrix;
                    wm = new System.Numerics.Matrix4x4(
                        m.M11, m.M12, m.M13, m.M14,
                        m.M21, m.M22, m.M23, m.M24,
                        m.M31, m.M32, m.M33, m.M34,
                        m.M41, m.M42, m.M43, m.M44);
                }

                foreach (var prim in mesh.Primitives)
                {
                    if (prim.DrawPrimitiveType != PrimitiveType.TRIANGLES)
                        continue;
                    if (!prim.VertexAccessors.TryGetValue("POSITION", out var posAcc))
                        continue;

                    int baseIndex = positions.Count;
                    var posArray = posAcc.AsVector3Array();
                    Vector3[]? norArray = null;
                    if (prim.VertexAccessors.TryGetValue("NORMAL", out var norAcc) && norAcc.Count == posAcc.Count)
                    {
                        norArray = norAcc.AsVector3Array().ToArray();
                    }

                    for (int i = 0; i < posArray.Count; i++)
                    {
                        var p = posArray[i];
                        // Scene world matrix (rotation + uniform scale).
                        // NO mirroring: world space already has the head at the top (Y≈0)
                        // and feet at the bottom (Y≈−4.47), so nothing is flipped.
                        var pw = Vector3.Transform(new Vector3(p.X, p.Y, p.Z), wm);
                        positions.Add(pw);
                        if (norArray != null)
                        {
                            var n = norArray[i];
                            var nw = Vector3.TransformNormal(new Vector3(n.X, n.Y, n.Z), wm);
                            normals.Add(nw.LengthSquared() > 1e-12f ? Vector3.Normalize(nw) : Vector3.Zero);
                        }
                        else
                        {
                            normals.Add(Vector3.Zero);
                        }
                    }

                    var idxAcc = prim.IndexAccessor;
                    if (idxAcc != null)
                    {
                        foreach (uint idx in idxAcc.AsIndicesArray())
                        {
                            indices.Add(baseIndex + (int)idx);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < posArray.Count; i++)
                        {
                            indices.Add(baseIndex + i);
                        }
                    }
                }
            }

            if (positions.Count == 0 || indices.Count == 0)
                throw new InvalidDataException("GLB file contains no triangle geometry.");

            var verts = positions.ToArray();
            var nors = normals.ToArray();

            // Missing normals in file -> compute from triangles (same as TcsMannequinMeshBuilder).
            if (nors.All(n => n.LengthSquared() < 1e-12f))
            {
                nors = CalculateNormals(verts, indices.ToArray());
            }
            else
            {
                for (int i = 0; i < nors.Length; i++)
                {
                    nors[i] = nors[i].LengthSquared() > 1e-12f ? Vector3.Normalize(nors[i]) : Vector3.UnitZ;
                }
            }

            NormalizeToTcs(verts, nors);
            return new TcsMesh(verts, nors, indices.ToArray());
        }

        /// <summary>
        /// Normalizes vertices to full-body human TCS space:
        /// scale = 3.2 / distance(ankles → crown),
        /// solar plexus (58% of that distance from ankles) at (0,0,0),
        /// X/Z centered on the bounding box midpoint. Uniform scale across
        /// all axes keeps model proportions intact.
        /// Uses anatomical anchors instead of raw bbox: ankles = min |X| in leg band,
        /// crown = max Y near small |X|, so the head starts around ~Y +1.2 and legs
        /// end around ~Y −1.7 instead of forcing them to fill ±bounds.
        /// Front faces +Z (face Z-centroid test, fallback: 180° rotation around Y).
        /// </summary>
        internal static void NormalizeToTcs(Vector3[] verts, Vector3[] nors)
        {
            // 1. Bounding box in world space (model is already upright).
            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (var v in verts)
            {
                if (v.X < minX) minX = v.X;
                if (v.X > maxX) maxX = v.X;
                if (v.Y < minY) minY = v.Y;
                if (v.Y > maxY) maxY = v.Y;
                if (v.Z < minZ) minZ = v.Z;
                if (v.Z > maxZ) maxZ = v.Z;
            }

            // 2. Full-body TCS scale:
            // Feet (minY) ≈ −1.8, crown (maxY) ≈ +1.4, total height = 3.2 TCS units.
            // Solar plexus at (0,0,0), 1.8 units above feet (minY + totalHeight * (1.8 / 3.2)).
            float totalHeight = Math.Max(maxY - minY, 1e-6f);
            float scale = 3.2f / totalHeight;

            float centerX = (minX + maxX) * 0.5f;
            float chestY = minY + totalHeight * (1.8f / 3.2f);
            float centerZ = (minZ + maxZ) * 0.5f;

            for (int i = 0; i < verts.Length; i++)
            {
                var v = verts[i];
                verts[i] = new Vector3((v.X - centerX) * scale, (v.Y - chestY) * scale, (v.Z - centerZ) * scale);
            }

            // 4. Front to +Z: face = vertices with normals pointing toward +Z
            // (N.Z > 0.5) in the upper half of the model (Y > 0, above solar plexus).
            // Face Z centroid determines front: > 0 means already correct;
            // otherwise rotate 180° around Y.
            double faceSum = 0;
            int faceCnt = 0;
            for (int i = 0; i < verts.Length; i++)
            {
                if (verts[i].Y <= 0) continue;
                if (nors[i].Z > 0.5f) { faceSum += verts[i].Z; faceCnt++; }
            }
            bool needFlip = faceCnt > 0 && faceSum / faceCnt < 0;
            if (needFlip)
            {
                // Rotate 180° around Y: (x, y, z) -> (-x, y, -z), normals likewise.
                for (int i = 0; i < verts.Length; i++)
                {
                    var v = verts[i];
                    verts[i] = new Vector3(-v.X, v.Y, -v.Z);
                    var n = nors[i];
                    nors[i] = new Vector3(-n.X, n.Y, -n.Z);
                }
            }

            // 5. Renormalize normals after affine transforms.
            for (int i = 0; i < nors.Length; i++)
            {
                nors[i] = nors[i].LengthSquared() > 1e-12f ? Vector3.Normalize(nors[i]) : Vector3.UnitZ;
            }
        }

        /// <summary>
        /// Finds ankle Y: within the leg band (8%..38% of height from bottom), selects
        /// the Y bin with the lowest mean |X| (narrowest section = ankles).
        /// Uses 5% H bins; returns the center of the best bin.
        /// </summary>
        private static float FindAnkleY(Vector3[] verts, float minY, float maxY)
        {
            float height = Math.Max(maxY - minY, 1e-6f);
            float lo = minY + height * 0.08f, hi = minY + height * 0.38f;
            const int bins = 6;
            var sumX = new double[bins];
            var cnt = new int[bins];
            foreach (var v in verts)
            {
                if (v.Y < lo || v.Y > hi) continue;
                int b = Math.Clamp((int)((v.Y - lo) / (hi - lo) * bins), 0, bins - 1);
                sumX[b] += Math.Abs(v.X);
                cnt[b]++;
            }
            int best = -1;
            double bestMean = double.MaxValue;
            for (int b = 0; b < bins; b++)
            {
                if (cnt[b] < 10) continue;
                double mean = sumX[b] / cnt[b];
                if (mean < bestMean) { bestMean = mean; best = b; }
            }
            if (best < 0) return minY + height * 0.12f; // fallback: approx. ankle region
            return lo + (best + 0.5f) / bins * (hi - lo);
        }

        /// <summary>
        /// Finds the crown of the head: maximum Y among vertices close to the body
        /// axis (|X| &lt; 0.3) so raised hands are ignored.
        /// </summary>
        private static float FindCrownY(Vector3[] verts)
        {
            float crown = float.MinValue;
            foreach (var v in verts)
            {
                if (Math.Abs(v.X) < 0.3f && v.Y > crown) crown = v.Y;
            }
            return crown == float.MinValue ? verts.Max(v => v.Y) : crown;
        }

        private static Vector3[] CalculateNormals(Vector3[] vertices, int[] indices)
        {
            var normals = new Vector3[vertices.Length];
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                int i0 = indices[t], i1 = indices[t + 1], i2 = indices[t + 2];
                if ((uint)i0 >= (uint)vertices.Length || (uint)i1 >= (uint)vertices.Length || (uint)i2 >= (uint)vertices.Length)
                    continue;
                var face = Vector3.Cross(vertices[i1] - vertices[i0], vertices[i2] - vertices[i0]);
                if (face.LengthSquared() > 1e-12f)
                {
                    face = Vector3.Normalize(face);
                    normals[i0] += face;
                    normals[i1] += face;
                    normals[i2] += face;
                }
            }
            for (int i = 0; i < normals.Length; i++)
            {
                normals[i] = normals[i].LengthSquared() > 1e-12f ? Vector3.Normalize(normals[i]) : Vector3.UnitZ;
            }
            return normals;
        }
    }
}
