// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System;
using System.Collections.Generic;
using System.Numerics;

namespace LibreHaptics.Creator.Core.Geometry
{
    /// <summary>
    /// Represents a 3D triangle mesh with vertex positions, normals, and indices.
    /// </summary>
    public sealed class TcsMesh
    {
        public Vector3[] Vertices { get; }
        public Vector3[] Normals { get; }
        public int[] Indices { get; }

        public TcsMesh(Vector3[] vertices, Vector3[] normals, int[] indices)
        {
            Vertices = vertices ?? throw new ArgumentNullException(nameof(vertices));
            Normals = normals ?? throw new ArgumentNullException(nameof(normals));
            Indices = indices ?? throw new ArgumentNullException(nameof(indices));

            if (vertices.Length != normals.Length)
            {
                throw new ArgumentException("Vertex count and normal count must match.");
            }
        }

        /// <summary>
        /// Returns an interleaved vertex array ready for an OpenGL VBO:
        /// Position (X, Y, Z) + Normal (NX, NY, NZ) -> 6 floats per vertex.
        /// </summary>
        public float[] ToInterleavedVertexArray()
        {
            float[] buffer = new float[Indices.Length * 6];
            int ptr = 0;

            for (int i = 0; i < Indices.Length; i++)
            {
                int idx = Indices[i];
                var v = Vertices[idx];
                var n = Normals[idx];

                buffer[ptr++] = v.X;
                buffer[ptr++] = v.Y;
                buffer[ptr++] = v.Z;
                buffer[ptr++] = n.X;
                buffer[ptr++] = n.Y;
                buffer[ptr++] = n.Z;
            }

            return buffer;
        }
    }
}
