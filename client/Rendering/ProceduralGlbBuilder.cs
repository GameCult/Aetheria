/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using Fensalir.D3D12;

namespace Aetheria.Client.Rendering;

// Synthesizes in-memory PBR vertex/index geometry for procedural fallback hulls (ships without an
// authored body GLB), asteroids, mines, planets, and suns. Uploaded directly via Fensalir's
// GltfMeshLoader.CreateProcedural without round-tripping through temporary .glb files on disk.
public static class ProceduralGlbBuilder
{
    public static (PbrVertex[] Vertices, uint[] Indices) CreateBeveledBox(Vector3 size)
    {
        var hx = size.X * 0.5f;
        var hy = size.Y * 0.5f;
        var hz = size.Z * 0.5f;

        // 24 vertices (4 per face) with outward CCW winding.
        var verts = new List<PbrVertex>(24);
        var inds = new List<uint>(36);

        void Face(Vector3 n, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            var baseIdx = (uint)verts.Count;
            verts.Add(new PbrVertex { Position = a, Normal = n, Uv = new Vector2(0, 1) });
            verts.Add(new PbrVertex { Position = b, Normal = n, Uv = new Vector2(1, 1) });
            verts.Add(new PbrVertex { Position = c, Normal = n, Uv = new Vector2(1, 0) });
            verts.Add(new PbrVertex { Position = d, Normal = n, Uv = new Vector2(0, 0) });
            inds.Add(baseIdx + 0); inds.Add(baseIdx + 1); inds.Add(baseIdx + 2);
            inds.Add(baseIdx + 0); inds.Add(baseIdx + 2); inds.Add(baseIdx + 3);
        }

        Face(Vector3.UnitZ, new(-hx, -hy, hz), new(hx, -hy, hz), new(hx, hy, hz), new(-hx, hy, hz));
        Face(-Vector3.UnitZ, new(hx, -hy, -hz), new(-hx, -hy, -hz), new(-hx, hy, -hz), new(hx, hy, -hz));
        Face(Vector3.UnitX, new(hx, -hy, hz), new(hx, -hy, -hz), new(hx, hy, -hz), new(hx, hy, hz));
        Face(-Vector3.UnitX, new(-hx, -hy, -hz), new(-hx, -hy, hz), new(-hx, hy, hz), new(-hx, hy, -hz));
        Face(Vector3.UnitY, new(-hx, hy, hz), new(hx, hy, hz), new(hx, hy, -hz), new(-hx, hy, -hz));
        Face(-Vector3.UnitY, new(-hx, -hy, -hz), new(hx, -hy, -hz), new(hx, -hy, hz), new(-hx, -hy, hz));

        return (verts.ToArray(), inds.ToArray());
    }

    public static (PbrVertex[] Vertices, uint[] Indices) CreateIcosphere(float radius, int rings = 6, int segments = 10)
    {
        var verts = new List<PbrVertex>();
        var inds = new List<uint>();

        for (var r = 0; r <= rings; r++)
        {
            var v = (float)r / rings;
            var phi = v * MathF.PI;
            var sinPhi = MathF.Sin(phi);
            var cosPhi = MathF.Cos(phi);

            for (var s = 0; s <= segments; s++)
            {
                var u = (float)s / segments;
                var theta = u * MathF.PI * 2f;
                var n = new Vector3(
                    sinPhi * MathF.Cos(theta),
                    cosPhi,
                    sinPhi * MathF.Sin(theta));
                verts.Add(new PbrVertex { Position = n * radius, Normal = n, Uv = new Vector2(u, v) });
            }
        }

        var stride = segments + 1;
        for (var r = 0; r < rings; r++)
        {
            for (var s = 0; s < segments; s++)
            {
                var i0 = (uint)(r * stride + s);
                var i1 = (uint)(i0 + 1);
                var i2 = (uint)((r + 1) * stride + s);
                var i3 = (uint)(i2 + 1);
                inds.Add(i0); inds.Add(i1); inds.Add(i2);
                inds.Add(i1); inds.Add(i3); inds.Add(i2);
            }
        }

        return (verts.ToArray(), inds.ToArray());
    }

    public static (PbrVertex[] Vertices, uint[] Indices) CreateHullFromCells(
        HullData hull,
        bool isStation,
        float cellSize)
    {
        if (!float.IsFinite(cellSize) || cellSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(cellSize), cellSize, "cellSize must be finite and positive.");

        var verts = new List<PbrVertex>();
        var inds = new List<uint>();

        void AddQuad(Vector3 n, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            var baseIdx = (uint)verts.Count;
            verts.Add(new PbrVertex { Position = a, Normal = n, Uv = new Vector2(0, 1) });
            verts.Add(new PbrVertex { Position = b, Normal = n, Uv = new Vector2(1, 1) });
            verts.Add(new PbrVertex { Position = c, Normal = n, Uv = new Vector2(1, 0) });
            verts.Add(new PbrVertex { Position = d, Normal = n, Uv = new Vector2(0, 0) });
            inds.Add(baseIdx + 0); inds.Add(baseIdx + 1); inds.Add(baseIdx + 2);
            inds.Add(baseIdx + 0); inds.Add(baseIdx + 2); inds.Add(baseIdx + 3);
        }

        void AddBox(Vector3 center, Vector3 size)
        {
            var (bv, bi) = CreateBeveledBox(size);
            var baseIdx = (uint)verts.Count;
            foreach (var v in bv)
                verts.Add(new PbrVertex { Position = v.Position + center, Normal = v.Normal, Uv = v.Uv });
            foreach (var i in bi)
                inds.Add(baseIdx + i);
        }

        var occupied = new HashSet<(int x, int y)>();
        if (hull?.Shape?.Cells != null)
        {
            var w = hull.Shape.Cells.GetLength(0);
            var h = hull.Shape.Cells.GetLength(1);
            for (var x = 0; x < w; x++)
            for (var y = 0; y < h; y++)
            {
                if (hull.Shape.Cells[x, y]) occupied.Add((x, y));
            }
        }

        if (occupied.Count == 0)
        {
            AddBox(Vector3.Zero, isStation ? new Vector3(8f, 3f, 8f) : new Vector3(2.2f, 0.9f, 4.0f));
            AddBox(new Vector3(0f, 0.1f, isStation ? 4.4f : 2.5f), new Vector3(0.9f, 0.5f, 1.2f));
            return (verts.ToArray(), inds.ToArray());
        }

        var minX = int.MaxValue; var maxX = int.MinValue;
        var minY = int.MaxValue; var maxY = int.MinValue;
        foreach (var (cx, cy) in occupied)
        {
            if (cx < minX) minX = cx;
            if (cx > maxX) maxX = cx;
            if (cy < minY) minY = cy;
            if (cy > maxY) maxY = cy;
        }

        var centerX = (minX + maxX) * 0.5f;
        var centerY = (minY + maxY) * 0.5f;
        var halfCell = cellSize * 0.5f;
        var halfThickness = (isStation ? cellSize * 1.4f : cellSize * 0.72f) * 0.5f;

        // Emit a contiguous watertight shell at exact 1.0 * cellSize with interior side faces culled:
        // zero air gaps between adjacent armor cells, zero step=2 Swiss-cheese decimation, and lean geometry even on large stations.
        foreach (var (cx, cy) in occupied)
        {
            // Mirror X to match RH glTF/Fensalir (+X port, -X starboard).
            var px = -(cx - centerX) * cellSize;
            var pz = (cy - centerY) * cellSize;
            var x0 = px - halfCell;
            var x1 = px + halfCell;
            var z0 = pz - halfCell;
            var z1 = pz + halfCell;
            var y0 = -halfThickness;
            var y1 = halfThickness;

            // Top (+Y) and bottom (-Y) faces with outward CCW winding (matches CreateBeveledBox).
            AddQuad(Vector3.UnitY, new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), new(x0, y1, z0));
            AddQuad(-Vector3.UnitY, new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1));

            // Neighbor-culled perimeter walls:
            //   sim +Y == RH +Z, sim -Y == RH -Z
            //   sim -X == RH +X, sim +X == RH -X
            if (!occupied.Contains((cx, cy + 1)))
                AddQuad(Vector3.UnitZ, new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1));
            if (!occupied.Contains((cx, cy - 1)))
                AddQuad(-Vector3.UnitZ, new(x1, y0, z0), new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0));
            if (!occupied.Contains((cx - 1, cy)))
                AddQuad(Vector3.UnitX, new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1));
            if (!occupied.Contains((cx + 1, cy)))
                AddQuad(-Vector3.UnitX, new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0));
        }

        // Raised bow prow + dorsal spine bridge on non-station ships so facing & silhouette read clearly above the nebula.
        var halfLength = ((maxY - minY) * 0.5f + 0.5f) * cellSize;
        var halfWidth = ((maxX - minX) * 0.5f + 0.5f) * cellSize;
        if (!isStation)
        {
            var prowW = Math.Clamp(halfWidth * 0.36f, cellSize * 0.5f, cellSize * 2.2f);
            AddBox(new Vector3(0f, halfThickness * 0.15f, halfLength + cellSize * 0.45f),
                new Vector3(prowW, halfThickness * 1.3f, cellSize * 1.1f));

            var spineW = Math.Clamp(halfWidth * 0.34f, MathF.Min(cellSize * 0.7f, halfWidth), MathF.Max(cellSize * 0.7f, cellSize * 2.4f));
            var maxSpineL = MathF.Max(cellSize * 0.5f, halfLength * 1.6f);
            var minSpineL = MathF.Min(cellSize * 1.5f, maxSpineL);
            var spineL = Math.Clamp(halfLength * 1.15f, minSpineL, maxSpineL);
            AddBox(new Vector3(0f, halfThickness + cellSize * 0.24f, -halfLength * 0.12f),
                new Vector3(spineW, cellSize * 0.48f, spineL));
        }

        return (verts.ToArray(), inds.ToArray());
    }
}
