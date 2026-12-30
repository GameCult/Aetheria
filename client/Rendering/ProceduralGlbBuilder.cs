/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using Fensalir.D3D12;

namespace Aetheria.Client.Rendering;

// Emits minimal valid glTF 2.0 binary (.glb) files so procedural fallback meshes (ships without GLB,
// asteroids, stations, projectiles) load through the single Fensalir GltfMeshLoader owner.
internal static class ProceduralGlbBuilder
{
    public static void WriteMeshGlb(
        string path,
        ReadOnlySpan<PbrVertex> vertices,
        ReadOnlySpan<uint> indices,
        Vector4 baseColor,
        float metallic,
        float roughness,
        Vector3 emissive)
    {
        if (vertices.Length == 0 || indices.Length == 0)
            throw new ArgumentException("Mesh must contain at least one vertex and one index.");

        var minPos = new Vector3(float.PositiveInfinity);
        var maxPos = new Vector3(float.NegativeInfinity);
        foreach (var v in vertices)
        {
            minPos = Vector3.Min(minPos, v.Position);
            maxPos = Vector3.Max(maxPos, v.Position);
        }

        var posByteLen = vertices.Length * 12;
        var nrmByteLen = vertices.Length * 12;
        var uvByteLen = vertices.Length * 8;
        var idxByteLen = indices.Length * 4;

        var posOffset = 0;
        var nrmOffset = posOffset + posByteLen;
        var uvOffset = nrmOffset + nrmByteLen;
        var idxOffset = uvOffset + uvByteLen;
        var binUnpadded = idxOffset + idxByteLen;
        var binPadded = (binUnpadded + 3) & ~3;

        var bin = new byte[binPadded];
        for (var i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            var p = posOffset + i * 12;
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(p, 4), v.Position.X);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(p + 4, 4), v.Position.Y);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(p + 8, 4), v.Position.Z);

            var n = nrmOffset + i * 12;
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(n, 4), v.Normal.X);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(n + 4, 4), v.Normal.Y);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(n + 8, 4), v.Normal.Z);

            var u = uvOffset + i * 8;
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(u, 4), v.Uv.X);
            BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(u + 4, 4), v.Uv.Y);
        }

        for (var i = 0; i < indices.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(idxOffset + i * 4, 4), indices[i]);
        }

        static string F(float v) => v.ToString("G", CultureInfo.InvariantCulture);

        var json =
            "{" +
            "\"asset\":{\"version\":\"2.0\",\"generator\":\"Aetheria.Client\"}," +
            "\"scene\":0,\"scenes\":[{\"nodes\":[0]}]," +
            "\"nodes\":[{\"mesh\":0,\"name\":\"Procedural\"}]," +
            "\"materials\":[{\"name\":\"Mat\",\"pbrMetallicRoughness\":{" +
            $"\"baseColorFactor\":[{F(baseColor.X)},{F(baseColor.Y)},{F(baseColor.Z)},{F(baseColor.W)}]," +
            $"\"metallicFactor\":{F(metallic)},\"roughnessFactor\":{F(roughness)}}}," +
            $"\"emissiveFactor\":[{F(emissive.X)},{F(emissive.Y)},{F(emissive.Z)}]}}]," +
            "\"meshes\":[{\"primitives\":[{\"attributes\":{\"POSITION\":0,\"NORMAL\":1,\"TEXCOORD_0\":2},\"indices\":3,\"material\":0}]}]," +
            "\"accessors\":[" +
            $"{{\"bufferView\":0,\"componentType\":5126,\"count\":{vertices.Length},\"type\":\"VEC3\",\"min\":[{F(minPos.X)},{F(minPos.Y)},{F(minPos.Z)}],\"max\":[{F(maxPos.X)},{F(maxPos.Y)},{F(maxPos.Z)}]}}," +
            $"{{\"bufferView\":1,\"componentType\":5126,\"count\":{vertices.Length},\"type\":\"VEC3\"}}," +
            $"{{\"bufferView\":2,\"componentType\":5126,\"count\":{vertices.Length},\"type\":\"VEC2\"}}," +
            $"{{\"bufferView\":3,\"componentType\":5125,\"count\":{indices.Length},\"type\":\"SCALAR\"}}]," +
            "\"bufferViews\":[" +
            $"{{\"buffer\":0,\"byteOffset\":{posOffset},\"byteLength\":{posByteLen},\"target\":34962}}," +
            $"{{\"buffer\":0,\"byteOffset\":{nrmOffset},\"byteLength\":{nrmByteLen},\"target\":34962}}," +
            $"{{\"buffer\":0,\"byteOffset\":{uvOffset},\"byteLength\":{uvByteLen},\"target\":34962}}," +
            $"{{\"buffer\":0,\"byteOffset\":{idxOffset},\"byteLength\":{idxByteLen},\"target\":34963}}]," +
            $"\"buffers\":[{{\"byteLength\":{binPadded}}}]" +
            "}";

        var jsonBytesRaw = Encoding.UTF8.GetBytes(json);
        var jsonPaddedLen = (jsonBytesRaw.Length + 3) & ~3;
        var totalLen = 12 + 8 + jsonPaddedLen + 8 + binPadded;

        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);

        // GLB Header
        bw.Write(0x46546C67u); // "glTF"
        bw.Write(2u);          // version 2
        bw.Write((uint)totalLen);

        // JSON chunk
        bw.Write((uint)jsonPaddedLen);
        bw.Write(0x4E4F534Au); // "JSON"
        bw.Write(jsonBytesRaw);
        for (var i = jsonBytesRaw.Length; i < jsonPaddedLen; i++)
            bw.Write((byte)0x20); // space padding

        // BIN chunk
        bw.Write((uint)binPadded);
        bw.Write(0x004E4942u); // "BIN\0"
        bw.Write(bin);
    }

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
        var verts = new List<PbrVertex>();
        var inds = new List<uint>();

        void AddBox(Vector3 center, Vector3 size)
        {
            var (bv, bi) = CreateBeveledBox(size);
            var baseIdx = (uint)verts.Count;
            foreach (var v in bv)
                verts.Add(new PbrVertex { Position = v.Position + center, Normal = v.Normal, Uv = v.Uv });
            foreach (var i in bi)
                inds.Add(baseIdx + i);
        }

        var cells = new List<(int x, int y)>();
        if (hull?.Shape?.Cells != null)
        {
            var w = hull.Shape.Cells.GetLength(0);
            var h = hull.Shape.Cells.GetLength(1);
            for (var x = 0; x < w; x++)
            for (var y = 0; y < h; y++)
            {
                if (hull.Shape.Cells[x, y]) cells.Add((x, y));
            }
        }

        if (cells.Count == 0)
        {
            AddBox(Vector3.Zero, isStation ? new Vector3(8f, 3f, 8f) : new Vector3(2.2f, 0.9f, 4.0f));
            AddBox(new Vector3(0f, 0.1f, isStation ? 4.4f : 2.5f), new Vector3(0.9f, 0.5f, 1.2f));
            return (verts.ToArray(), inds.ToArray());
        }

        var minX = int.MaxValue; var maxX = int.MinValue;
        var minY = int.MaxValue; var maxY = int.MinValue;
        foreach (var (cx, cy) in cells)
        {
            if (cx < minX) minX = cx;
            if (cx > maxX) maxX = cx;
            if (cy < minY) minY = cy;
            if (cy > maxY) maxY = cy;
        }

        var centerX = (minX + maxX) * 0.5f;
        var centerY = (minY + maxY) * 0.5f;
        var thickness = isStation ? cellSize * 1.4f : cellSize * 0.72f;
        var boxSize = new Vector3(cellSize * 0.94f, thickness, cellSize * 0.94f);

        // Cap cell count for giant stations so vertex buffers stay lean.
        var step = cells.Count > 256 ? 2 : 1;
        for (var i = 0; i < cells.Count; i += step)
        {
            var (cx, cy) = cells[i];
            // Mirror X to match RH glTF/Fensalir (+X port, -X starboard).
            var pos = new Vector3(-(cx - centerX) * cellSize, 0f, (cy - centerY) * cellSize);
            AddBox(pos, boxSize);
        }

        var halfLength = ((maxY - minY) * 0.5f + 0.5f) * cellSize;
        var halfWidth = ((maxX - minX) * 0.5f + 0.5f) * cellSize;
        if (!isStation)
        {
            AddBox(new Vector3(0f, 0.05f, halfLength + cellSize * 0.5f),
                new Vector3(Math.Clamp(halfWidth * 0.4f, 0.5f, 2.2f), thickness * 0.7f, cellSize * 1.3f));
        }

        return (verts.ToArray(), inds.ToArray());
    }
}
