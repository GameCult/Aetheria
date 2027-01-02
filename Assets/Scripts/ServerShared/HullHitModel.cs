using System;
using System.Collections.Generic;
using System.Numerics;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using float3 = CultMath.float3;
using int2 = CultMath.int2;

// Pure netstandard2.1, allowUnsafeCode=false, noEngineReferences=true 3D posed-hull hit geometry, canonical per-part
// schematic projection frames, static local-space AABB BVHs, and unfolded schematic layout
// (rulings cut-t6-cultmath-managed and cut-t6-posed-3d-parts-per-part-schematics).

public static class GlbFrame
{
    private static readonly Matrix4x4 FlipX = Matrix4x4.CreateScale(-1f, 1f, 1f);

    // glTF is right-handed (+X port, +Y up, +Z bow); Sim/Unity is left-handed (+X starboard, +Y up, +Z bow).
    public static float3 ToSimPoint(Vector3 glbPoint) => float3(-glbPoint.X, glbPoint.Y, glbPoint.Z);

    public static float3 ToSimVector(Vector3 glbVector) => float3(-glbVector.X, glbVector.Y, glbVector.Z);

    // Converts a row-vector glTF transform M_glb into a row-vector Sim transform M_sim = FlipX * M_glb * FlipX.
    public static Matrix4x4 ToSimMatrix(in Matrix4x4 glbRowMajor) => FlipX * glbRowMajor * FlipX;

    // Row-vector point transform matching System.Numerics.Matrix4x4 convention.
    public static float3 TransformPoint(float3 p, in Matrix4x4 m) => float3(
        p.x * m.M11 + p.y * m.M21 + p.z * m.M31 + m.M41,
        p.x * m.M12 + p.y * m.M22 + p.z * m.M32 + m.M42,
        p.x * m.M13 + p.y * m.M23 + p.z * m.M33 + m.M43);

    // Row-vector direction transform (ignores translation, preserves scale so unnormalized inverse rays return world t).
    public static float3 TransformVector(float3 v, in Matrix4x4 m) => float3(
        v.x * m.M11 + v.y * m.M21 + v.z * m.M31,
        v.x * m.M12 + v.y * m.M22 + v.z * m.M32,
        v.x * m.M13 + v.y * m.M23 + v.z * m.M33);

    // Ship-local Sim frame (+X starboard, +Y up, +Z bow) to World Sim frame, matching Entity.ToWorldPoint.
    public static Matrix4x4 ShipToWorldMatrix(float3 position, float2 direction)
    {
        var fwd = lengthsq(direction) > 1e-12f ? normalize(direction) : float2(0f, 1f);
        var right = float2(fwd.y, -fwd.x);
        return new Matrix4x4(
            right.x, 0f, right.y, 0f,
            0f, 1f, 0f, 0f,
            fwd.x, 0f, fwd.y, 0f,
            position.x, position.y, position.z, 1f);
    }
}

public sealed class PartSchematicFrame
{
    public readonly float3 Origin;
    public readonly float3 AxisU;
    public readonly float3 AxisV;
    public readonly float3 Normal;
    public readonly float CellSize;

    public PartSchematicFrame(float3 origin, float3 axisU, float3 axisV, float3 normal, float cellSize)
    {
        Origin = origin;
        AxisU = axisU;
        AxisV = axisV;
        Normal = normal;
        CellSize = cellSize;
    }

    public static PartSchematicFrame FromBasis(PartSchematicBasis basis)
    {
        if (basis == null) throw new ArgumentNullException(nameof(basis));
        if (!ValidateBasis(basis, out var error))
            throw new InvalidOperationException($"Invalid PartSchematicBasis: {error}");
        return new PartSchematicFrame(basis.Origin, normalize(basis.AxisU), normalize(basis.AxisV), normalize(basis.Normal), basis.CellSize);
    }

    // Core's default canonical frame matches Entity.ToSchematicPoint / Entity.ToWorldPoint exactly:
    // u = x / cellSize + com.x, v = z / cellSize + com.y.
    public static PartSchematicFrame DefaultCore(Shape coreShape, float cellSize)
    {
        var com = coreShape != null && coreShape.Coordinates.Length > 0 ? coreShape.CenterOfMass : float2.zero;
        var origin = float3(-com.x * cellSize, 0f, -com.y * cellSize);
        return new PartSchematicFrame(origin, float3(1f, 0f, 0f), float3(0f, 0f, 1f), float3(0f, 1f, 0f), cellSize);
    }

    public static bool ValidateBasis(PartSchematicBasis basis, out string error)
    {
        if (basis == null)
        {
            error = "basis is null";
            return false;
        }
        if (!IsFinite(basis.Origin) || !IsFinite(basis.AxisU) || !IsFinite(basis.AxisV) || !IsFinite(basis.Normal) || !float.IsFinite(basis.CellSize))
        {
            error = "all basis vectors and CellSize must be finite";
            return false;
        }
        if (basis.CellSize <= 1e-4f)
        {
            error = "CellSize must be positive";
            return false;
        }
        const float tol = 1e-3f;
        var lenU = length(basis.AxisU);
        var lenV = length(basis.AxisV);
        var lenN = length(basis.Normal);
        if (MathF.Abs(lenU - 1f) > tol || MathF.Abs(lenV - 1f) > tol || MathF.Abs(lenN - 1f) > tol)
        {
            error = "AxisU, AxisV, and Normal must be unit vectors";
            return false;
        }
        if (MathF.Abs(dot(basis.AxisU, basis.AxisV)) > tol ||
            MathF.Abs(dot(basis.AxisU, basis.Normal)) > tol ||
            MathF.Abs(dot(basis.AxisV, basis.Normal)) > tol)
        {
            error = "AxisU, AxisV, and Normal must be mutually orthogonal";
            return false;
        }
        var c = cross(basis.AxisU, basis.AxisV);
        if (MathF.Abs(dot(c, basis.Normal)) < 0.99f)
        {
            error = "AxisU, AxisV, and Normal must form an orthonormal 3D frame";
            return false;
        }
        error = null;
        return true;
    }

    private static bool IsFinite(float3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

    public float2 LocalPointToUV(float3 localPoint)
    {
        var d = localPoint - Origin;
        return float2(dot(d, AxisU) / CellSize, dot(d, AxisV) / CellSize);
    }

    public float3 CellCenterLocal(int2 cell) =>
        Origin + AxisU * (cell.x * CellSize) + AxisV * (cell.y * CellSize);

    // 1:1 local-point-to-cell projection: maps a hit point in part-local mesh space to its canonical schematic cell.
    // If the mesh bevel/boundary rounds slightly outside occupied cells, snaps to the nearest occupied cell so valid
    // hits on part geometry always resolve to an occupied cell on that part's schematic.
    public bool LocalPointToCell(float3 localPoint, Shape shape, out int2 cell)
    {
        cell = int2.zero;
        if (shape == null || shape.Coordinates.Length == 0) return false;
        var uv = LocalPointToUV(localPoint);
        var cx = (int)MathF.Floor(uv.x + 0.5f);
        var cy = (int)MathF.Floor(uv.y + 0.5f);
        if (cx >= 0 && cy >= 0 && cx < shape.Width && cy < shape.Height && shape.Cells[cx, cy])
        {
            cell = int2(cx, cy);
            return true;
        }

        var bestDist = float.PositiveInfinity;
        var coords = shape.Coordinates;
        for (var i = 0; i < coords.Length; i++)
        {
            var c = coords[i];
            var dx = uv.x - c.x;
            var dy = uv.y - c.y;
            var d2 = dx * dx + dy * dy;
            if (d2 < bestDist)
            {
                bestDist = d2;
                cell = c;
            }
        }
        return true;
    }

    // Walks every occupied schematic cell crossed by the part-local segment [localEntry, localExit], ordered near-to-far
    // by segment parameter s in [0, 1].
    public void WalkSegmentCells(float3 localEntry, float3 localExit, Shape shape, List<(int2 Cell, float TEntry, float TExit)> results)
    {
        if (shape == null || shape.Coordinates.Length == 0) return;
        var p0 = LocalPointToUV(localEntry);
        var p1 = LocalPointToUV(localExit);
        var d = p1 - p0;

        var isNonDegenerate = lengthsq(d) > 1e-8f;
        var startCount = results.Count;
        var coords = shape.Coordinates;
        for (var i = 0; i < coords.Length; i++)
        {
            var c = coords[i];
            // For non-degenerate UV segments, require positive interior span so an exit wall touching an adjacent
            // air-gap cell boundary (t0 == t1) never falsely counts that unentered neighbor cell as hit.
            if (ClipSegmentToUnitCell(p0, d, c, out var t0, out var t1) &&
                (!isNonDegenerate || t1 - t0 > 1e-5f))
                results.Add((c, t0, t1));
        }

        if (results.Count == startCount)
        {
            if (LocalPointToCell(localEntry, shape, out var fallback))
                results.Add((fallback, 0f, 1f));
            return;
        }

        if (results.Count - startCount > 1)
        {
            // Insertion sort on the newly appended slice (near-to-far by TEntry, tie-break by cell coordinates).
            for (var i = startCount + 1; i < results.Count; i++)
            {
                var key = results[i];
                var j = i - 1;
                while (j >= startCount && CompareSegmentCell(results[j], key) > 0)
                {
                    results[j + 1] = results[j];
                    j--;
                }
                results[j + 1] = key;
            }
        }
    }

    private static int CompareSegmentCell((int2 Cell, float TEntry, float TExit) a, (int2 Cell, float TEntry, float TExit) b)
    {
        var cmp = a.TEntry.CompareTo(b.TEntry);
        if (cmp != 0) return cmp;
        cmp = a.Cell.x.CompareTo(b.Cell.x);
        return cmp != 0 ? cmp : a.Cell.y.CompareTo(b.Cell.y);
    }

    private static bool ClipSegmentToUnitCell(float2 p0, float2 d, int2 cell, out float tEnter, out float tExit)
    {
        tEnter = 0f;
        tExit = 1f;
        var minX = cell.x - 0.5f;
        var maxX = cell.x + 0.5f;
        var minY = cell.y - 0.5f;
        var maxY = cell.y + 0.5f;

        if (!ClipAxis(p0.x, d.x, minX, maxX, ref tEnter, ref tExit)) return false;
        if (!ClipAxis(p0.y, d.y, minY, maxY, ref tEnter, ref tExit)) return false;
        return tExit >= tEnter;
    }

    private static bool ClipAxis(float origin, float dir, float minB, float maxB, ref float tEnter, ref float tExit)
    {
        if (MathF.Abs(dir) < 1e-8f)
            return origin >= minB && origin <= maxB;
        var inv = 1f / dir;
        var t0 = (minB - origin) * inv;
        var t1 = (maxB - origin) * inv;
        if (t0 > t1) (t0, t1) = (t1, t0);
        if (t0 > tEnter) tEnter = t0;
        if (t1 < tExit) tExit = t1;
        return tEnter <= tExit;
    }
}

public sealed class MeshBvh
{
    public readonly struct Triangle
    {
        public readonly float3 V0;
        public readonly float3 V1;
        public readonly float3 V2;

        public Triangle(float3 v0, float3 v1, float3 v2)
        {
            V0 = v0;
            V1 = v1;
            V2 = v2;
        }
    }

    public readonly struct RayHit
    {
        public readonly float T;
        public readonly float3 LocalPoint;
        public readonly float3 LocalNormal;
        public readonly int TriangleIndex;
        // True when dot(cross(V1 - V0, V2 - V0), rayDir) < 0 (ray hits the triangle's positive-winding side).
        public readonly bool FrontFace;

        public RayHit(float t, float3 localPoint, float3 localNormal, int triangleIndex, bool frontFace = true)
        {
            T = t;
            LocalPoint = localPoint;
            LocalNormal = localNormal;
            TriangleIndex = triangleIndex;
            FrontFace = frontFace;
        }
    }

    private struct Node
    {
        public float3 Min;
        public float3 Max;
        public int LeftOrFirst;
        public int Count; // > 0 => leaf; 0 => internal (children are LeftOrFirst and LeftOrFirst + 1)
    }

    private const int LeafMax = 4;

    private readonly Triangle[] _triangles;
    private readonly Node[] _nodes;

    public float3 BoundsMin { get; }
    public float3 BoundsMax { get; }
    public int TriangleCount => _triangles.Length;
    public ReadOnlySpan<Triangle> Triangles => _triangles;
    // Signed volume computed with the same cross(V1 - V0, V2 - V0) winding used by IntersectTriangle.
    // IsTopologicallyClosed verifies directed half-edge balance (every u->v matched by v->u) on the
    // non-canceling triangle shell of a 3D bounding volume, rejecting open plates (including duplicated
    // same-winding or double-sided zero-thickness open sheets) while accepting closed multi-lobe meshes
    // that mix outward and mirrored inward lobes even when their signed volumes cancel to 0.
    public float SignedVolume { get; }
    public bool IsTopologicallyClosed { get; }
    public bool HasClosedVolume => IsTopologicallyClosed;
    public bool OutwardFrontFace => SignedVolume > 0f;

    private MeshBvh(Triangle[] triangles, Node[] nodes, float3 boundsMin, float3 boundsMax, float signedVolume, bool isTopologicallyClosed)
    {
        _triangles = triangles;
        _nodes = nodes;
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
        SignedVolume = signedVolume;
        IsTopologicallyClosed = isTopologicallyClosed;
    }

    public static MeshBvh FromTriangles(Triangle[] triangles)
    {
        if (triangles == null || triangles.Length == 0)
            return new MeshBvh(Array.Empty<Triangle>(), Array.Empty<Node>(), float3.zero, float3.zero, 0f, false);

        var tris = new Triangle[triangles.Length];
        Array.Copy(triangles, tris, triangles.Length);
        var centroids = new float3[tris.Length];
        for (var i = 0; i < tris.Length; i++)
            centroids[i] = (tris[i].V0 + tris[i].V1 + tris[i].V2) * (1f / 3f);

        var nodes = new List<Node>(Math.Max(1, tris.Length * 2));
        nodes.Add(default);
        BuildInto(tris, centroids, 0, tris.Length, nodes, 0);
        var root = nodes[0];

        var isClosed = CheckTopologicallyClosed(tris, root.Min, root.Max);
        var signedVolume = 0f;
        if (isClosed)
        {
            var refPt = (root.Min + root.Max) * 0.5f;
            var vol6 = 0d;
            for (var i = 0; i < tris.Length; i++)
            {
                var v0 = tris[i].V0;
                double e1x = tris[i].V1.x - v0.x, e1y = tris[i].V1.y - v0.y, e1z = tris[i].V1.z - v0.z;
                double e2x = tris[i].V2.x - v0.x, e2y = tris[i].V2.y - v0.y, e2z = tris[i].V2.z - v0.z;
                var nx = e1y * e2z - e1z * e2y;
                var ny = e1z * e2x - e1x * e2z;
                var nz = e1x * e2y - e1y * e2x;
                vol6 += ((double)v0.x - refPt.x) * nx + ((double)v0.y - refPt.y) * ny + ((double)v0.z - refPt.z) * nz;
            }
            signedVolume = double.IsFinite(vol6) ? (float)(vol6 / 6.0) : 0f;
        }

        return new MeshBvh(tris, nodes.ToArray(), root.Min, root.Max, signedVolume, isClosed);
    }

    private static bool CheckTopologicallyClosed(Triangle[] tris, float3 bMin, float3 bMax)
    {
        if (tris.Length < 4) return false;
        if (bMax.x - bMin.x <= 1e-6f || bMax.y - bMin.y <= 1e-6f || bMax.z - bMin.z <= 1e-6f)
            return false;

        var extent = max(max(bMax.x - bMin.x, bMax.y - bMin.y), bMax.z - bMin.z);
        var invSnap = extent > 1e-6f ? 1e5d / extent : 1e5d;

        (long X, long Y, long Z) Quantize(float3 p) => (
            (long)Math.Round(((double)p.x - bMin.x) * invSnap),
            (long)Math.Round(((double)p.y - bMin.y) * invSnap),
            (long)Math.Round(((double)p.z - bMin.z) * invSnap));

        static int Compare((long X, long Y, long Z) a, (long X, long Y, long Z) b)
        {
            var c = a.X.CompareTo(b.X);
            if (c != 0) return c;
            c = a.Y.CompareTo(b.Y);
            return c != 0 ? c : a.Z.CompareTo(b.Z);
        }

        // Directed half-edge balance: on a closed oriented 2-manifold (even with non-manifold shared
        // interior walls or disjoint outward + mirrored-inward lobes), every directed edge u->v is
        // balanced by an opposite v->u (net balance == 0). Also track net oriented triangle multiplicity
        // so double-sided zero-thickness open sheets (every triangle canceled by its exact opposite) leave
        // fewer than 4 surviving triangles and are rejected alongside duplicated same-winding open plates.
        var edges = new Dictionary<((long, long, long), (long, long, long)), int>(tris.Length * 2);
        var triBalance = new Dictionary<((long, long, long), (long, long, long), (long, long, long)), int>(tris.Length);

        void AddEdge((long, long, long) u, (long, long, long) v)
        {
            int dir;
            ((long, long, long), (long, long, long)) key;
            if (Compare(u, v) <= 0) { key = (u, v); dir = 1; }
            else { key = (v, u); dir = -1; }
            edges.TryGetValue(key, out var balance);
            edges[key] = balance + dir;
        }

        void AddTriangle((long, long, long) a, (long, long, long) b, (long, long, long) c)
        {
            // Rotate so the smallest vertex is first (cyclic rotation preserves orientation).
            if (Compare(b, a) < 0 && Compare(b, c) <= 0) (a, b, c) = (b, c, a);
            else if (Compare(c, a) < 0 && Compare(c, b) < 0) (a, b, c) = (c, a, b);

            int ori;
            ((long, long, long), (long, long, long), (long, long, long)) key;
            if (Compare(b, c) <= 0) { key = (a, b, c); ori = 1; }
            else { key = (a, c, b); ori = -1; }
            triBalance.TryGetValue(key, out var net);
            triBalance[key] = net + ori;
        }

        for (var i = 0; i < tris.Length; i++)
        {
            var a = Quantize(tris[i].V0);
            var b = Quantize(tris[i].V1);
            var c = Quantize(tris[i].V2);
            if (a.Equals(b) || b.Equals(c) || c.Equals(a)) continue;
            AddTriangle(a, b, c);
            AddEdge(a, b);
            AddEdge(b, c);
            AddEdge(c, a);
        }

        if (edges.Count == 0) return false;
        var survivingTriangles = 0;
        foreach (var kv in triBalance)
            if (kv.Value != 0) survivingTriangles++;
        if (survivingTriangles < 4) return false;

        foreach (var kv in edges)
            if (kv.Value != 0) return false;
        return true;
    }

    // Exact Van Oosterom-Strackee solid-angle generalized winding number in double precision.
    // Coplanar triangles subtend 0 solid angle and are skipped before Atan2 so the IEEE-754 signed-zero
    // branch cut Atan2(±0.0, den < 0) = ±π can never flip shared-wall interiors or exterior faces.
    // Uses |winding| > 0.55 so closed multi-lobe meshes mixing outward (+1) and mirrored inward (-1)
    // lobes both classify as solid while hollow cavities (winding = 0) and exterior faces (±0.5) stay outside.
    public bool ContainsPoint(float3 p)
    {
        if (!HasClosedVolume) return false;
        if (p.x < BoundsMin.x || p.x > BoundsMax.x ||
            p.y < BoundsMin.y || p.y > BoundsMax.y ||
            p.z < BoundsMin.z || p.z > BoundsMax.z)
            return false;

        var px = (double)p.x;
        var py = (double)p.y;
        var pz = (double)p.z;
        var sum = 0d;
        for (var i = 0; i < _triangles.Length; i++)
        {
            ref readonly var tri = ref _triangles[i];
            var ax = tri.V0.x - px; var ay = tri.V0.y - py; var az = tri.V0.z - pz;
            var bx = tri.V1.x - px; var by = tri.V1.y - py; var bz = tri.V1.z - pz;
            var cx = tri.V2.x - px; var cy = tri.V2.y - py; var cz = tri.V2.z - pz;

            var la = Math.Sqrt(ax * ax + ay * ay + az * az);
            var lb = Math.Sqrt(bx * bx + by * by + bz * bz);
            var lc = Math.Sqrt(cx * cx + cy * cy + cz * cz);
            if (la <= 1e-12 || lb <= 1e-12 || lc <= 1e-12) continue;

            var num = ax * (by * cz - bz * cy) + ay * (bz * cx - bx * cz) + az * (bx * cy - by * cx);
            if (Math.Abs(num) <= 1e-12 * la * lb * lc) continue;

            var den = la * lb * lc
                + (ax * bx + ay * by + az * bz) * lc
                + (bx * cx + by * cy + bz * cz) * la
                + (cx * ax + cy * ay + cz * az) * lb;
            sum += Math.Atan2(num, den);
        }
        var winding = sum / (2.0 * Math.PI);
        return Math.Abs(winding) > 0.55;
    }

    public static MeshBvh FromBox(float3 minCorner, float3 maxCorner)
    {
        var p000 = float3(minCorner.x, minCorner.y, minCorner.z);
        var p100 = float3(maxCorner.x, minCorner.y, minCorner.z);
        var p010 = float3(minCorner.x, maxCorner.y, minCorner.z);
        var p110 = float3(maxCorner.x, maxCorner.y, minCorner.z);
        var p001 = float3(minCorner.x, minCorner.y, maxCorner.z);
        var p101 = float3(maxCorner.x, minCorner.y, maxCorner.z);
        var p011 = float3(minCorner.x, maxCorner.y, maxCorner.z);
        var p111 = float3(maxCorner.x, maxCorner.y, maxCorner.z);

        return FromTriangles(new[]
        {
            // -Z
            new Triangle(p000, p010, p110), new Triangle(p000, p110, p100),
            // +Z
            new Triangle(p001, p111, p011), new Triangle(p001, p101, p111),
            // -X
            new Triangle(p000, p001, p011), new Triangle(p000, p011, p010),
            // +X
            new Triangle(p100, p111, p101), new Triangle(p100, p110, p111),
            // -Y
            new Triangle(p000, p100, p101), new Triangle(p000, p101, p001),
            // +Y
            new Triangle(p010, p111, p110), new Triangle(p010, p011, p111),
        });
    }

    public static MeshBvh FromShapeSlab(Shape shape, PartSchematicFrame frame, float halfThickness)
    {
        var tris = new List<Triangle>(shape.Coordinates.Length * 8);
        var halfN = frame.Normal * halfThickness;

        static bool HasCell(Shape s, int x, int y) =>
            x >= 0 && y >= 0 && x < s.Width && y < s.Height && s.Cells[x, y];

        float3 Corner(float u, float v, float3 nOff) =>
            frame.Origin + frame.AxisU * (u * frame.CellSize) + frame.AxisV * (v * frame.CellSize) + nOff;

        foreach (var c in shape.Coordinates)
        {
            // Compute shared corner coordinates directly from half-integer grid lines so adjacent cells share
            // bit-for-bit identical vertices even on rotated/skewed 3D schematic frames.
            var u0 = c.x - 0.5f;
            var u1 = c.x + 0.5f;
            var v0 = c.y - 0.5f;
            var v1 = c.y + 0.5f;
            var p000 = Corner(u0, v0, -halfN);
            var p100 = Corner(u1, v0, -halfN);
            var p010 = Corner(u0, v1, -halfN);
            var p110 = Corner(u1, v1, -halfN);
            var p001 = Corner(u0, v0, halfN);
            var p101 = Corner(u1, v0, halfN);
            var p011 = Corner(u0, v1, halfN);
            var p111 = Corner(u1, v1, halfN);

            // Emit only the closed outer boundary of the slab (top/bottom faces plus exposed side walls),
            // omitting shared interior walls between adjacent occupied cells.
            tris.Add(new Triangle(p000, p010, p110)); tris.Add(new Triangle(p000, p110, p100));
            tris.Add(new Triangle(p001, p111, p011)); tris.Add(new Triangle(p001, p101, p111));
            if (!HasCell(shape, c.x - 1, c.y)) { tris.Add(new Triangle(p000, p001, p011)); tris.Add(new Triangle(p000, p011, p010)); }
            if (!HasCell(shape, c.x + 1, c.y)) { tris.Add(new Triangle(p100, p111, p101)); tris.Add(new Triangle(p100, p110, p111)); }
            if (!HasCell(shape, c.x, c.y - 1)) { tris.Add(new Triangle(p000, p100, p101)); tris.Add(new Triangle(p000, p101, p001)); }
            if (!HasCell(shape, c.x, c.y + 1)) { tris.Add(new Triangle(p010, p111, p110)); tris.Add(new Triangle(p010, p011, p111)); }
        }
        return FromTriangles(tris.ToArray());
    }

    public void ComputeBasisExtent(PartSchematicFrame frame, out float spanU, out float spanV)
    {
        if (_triangles.Length == 0)
        {
            spanU = 0f;
            spanV = 0f;
            return;
        }
        var minU = float.PositiveInfinity;
        var maxU = float.NegativeInfinity;
        var minV = float.PositiveInfinity;
        var maxV = float.NegativeInfinity;
        for (var i = 0; i < _triangles.Length; i++)
        {
            Accumulate(frame.LocalPointToUV(_triangles[i].V0));
            Accumulate(frame.LocalPointToUV(_triangles[i].V1));
            Accumulate(frame.LocalPointToUV(_triangles[i].V2));
        }
        spanU = maxU - minU;
        spanV = maxV - minV;

        void Accumulate(float2 uv)
        {
            if (uv.x < minU) minU = uv.x;
            if (uv.x > maxU) maxU = uv.x;
            if (uv.y < minV) minV = uv.y;
            if (uv.y > maxV) maxV = uv.y;
        }
    }

    // Zero-allocation stack BVH raycast. Balanced object-median BuildInto bounds tree depth to <= 30 for any
    // .NET array (N <= 2^31 - 1), so DFS stack depth never exceeds 31 < 64.
    // localDir need NOT be normalized: passing the inverse-transformed world unit ray direction returns t directly in world metric units.
    public bool Raycast(float3 localOrigin, float3 localDir, float tMin, float tMax, out RayHit bestHit)
    {
        bestHit = default;
        if (_nodes.Length == 0) return false;

        var invDir = float3(
            MathF.Abs(localDir.x) > 1e-12f ? 1f / localDir.x : float.PositiveInfinity,
            MathF.Abs(localDir.y) > 1e-12f ? 1f / localDir.y : float.PositiveInfinity,
            MathF.Abs(localDir.z) > 1e-12f ? 1f / localDir.z : float.PositiveInfinity);

        Span<int> stack = stackalloc int[64];
        var sp = 0;
        if (!IntersectAabb(localOrigin, invDir, _nodes[0].Min, _nodes[0].Max, tMin, tMax, out _))
            return false;
        stack[sp++] = 0;

        var hitAny = false;
        var closest = tMax;

        while (sp > 0)
        {
            var idx = stack[--sp];
            ref readonly var node = ref _nodes[idx];
            if (!IntersectAabb(localOrigin, invDir, node.Min, node.Max, tMin, closest, out _))
                continue;

            if (node.Count > 0)
            {
                var end = node.LeftOrFirst + node.Count;
                for (var i = node.LeftOrFirst; i < end; i++)
                {
                    if (IntersectTriangle(localOrigin, localDir, _triangles[i], tMin, closest, out var t, out var n, out var frontFace))
                    {
                        closest = t;
                        hitAny = true;
                        bestHit = new RayHit(t, localOrigin + localDir * t, n, i, frontFace);
                    }
                }
            }
            else
            {
                var left = node.LeftOrFirst;
                var right = left + 1;
                var hitLeft = IntersectAabb(localOrigin, invDir, _nodes[left].Min, _nodes[left].Max, tMin, closest, out var tLeft);
                var hitRight = IntersectAabb(localOrigin, invDir, _nodes[right].Min, _nodes[right].Max, tMin, closest, out var tRight);
                if (hitLeft && hitRight)
                {
                    if (sp + 2 > stack.Length)
                        throw new InvalidOperationException("MeshBvh.Raycast traversal stack overflow.");
                    // Push far child first so the near child is popped first and tightens closest earlier.
                    if (tLeft <= tRight)
                    {
                        stack[sp++] = right;
                        stack[sp++] = left;
                    }
                    else
                    {
                        stack[sp++] = left;
                        stack[sp++] = right;
                    }
                }
                else if (hitLeft || hitRight)
                {
                    if (sp + 1 > stack.Length)
                        throw new InvalidOperationException("MeshBvh.Raycast traversal stack overflow.");
                    stack[sp++] = hitLeft ? left : right;
                }
            }
        }
        return hitAny;
    }

    // Collects all triangle hits along the ray in [tMin, tMax], sorted near-to-far by T.
    public int RaycastAll(float3 localOrigin, float3 localDir, float tMin, float tMax, List<RayHit> hits)
    {
        if (_nodes.Length == 0) return 0;

        var invDir = float3(
            MathF.Abs(localDir.x) > 1e-12f ? 1f / localDir.x : float.PositiveInfinity,
            MathF.Abs(localDir.y) > 1e-12f ? 1f / localDir.y : float.PositiveInfinity,
            MathF.Abs(localDir.z) > 1e-12f ? 1f / localDir.z : float.PositiveInfinity);

        Span<int> stack = stackalloc int[64];
        var sp = 0;
        stack[sp++] = 0;

        var startCount = hits.Count;
        while (sp > 0)
        {
            var idx = stack[--sp];
            ref readonly var node = ref _nodes[idx];
            if (!IntersectAabb(localOrigin, invDir, node.Min, node.Max, tMin, tMax, out _))
                continue;

            if (node.Count > 0)
            {
                var end = node.LeftOrFirst + node.Count;
                for (var i = node.LeftOrFirst; i < end; i++)
                {
                    if (IntersectTriangle(localOrigin, localDir, _triangles[i], tMin, tMax, out var t, out var n, out var frontFace))
                        hits.Add(new RayHit(t, localOrigin + localDir * t, n, i, frontFace));
                }
            }
            else
            {
                var left = node.LeftOrFirst;
                var right = left + 1;
                if (sp + 2 > stack.Length)
                    throw new InvalidOperationException("MeshBvh.RaycastAll traversal stack overflow.");
                stack[sp++] = right;
                stack[sp++] = left;
            }
        }

        var added = hits.Count - startCount;
        if (added > 1)
        {
            for (var i = startCount + 1; i < hits.Count; i++)
            {
                var key = hits[i];
                var j = i - 1;
                while (j >= startCount && hits[j].T > key.T)
                {
                    hits[j + 1] = hits[j];
                    j--;
                }
                hits[j + 1] = key;
            }
        }
        return added;
    }

    private static void BuildInto(Triangle[] tris, float3[] centroids, int start, int count, List<Node> nodes, int targetIndex)
    {
        var bMin = float3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var bMax = float3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        var cMin = bMin;
        var cMax = bMax;

        for (var i = start; i < start + count; i++)
        {
            ExpandBounds(ref bMin, ref bMax, tris[i].V0);
            ExpandBounds(ref bMin, ref bMax, tris[i].V1);
            ExpandBounds(ref bMin, ref bMax, tris[i].V2);
            ExpandBounds(ref cMin, ref cMax, centroids[i]);
        }

        if (count <= LeafMax)
        {
            nodes[targetIndex] = new Node { Min = bMin, Max = bMax, LeftOrFirst = start, Count = count };
            return;
        }

        // Balanced object-median split along the longest centroid axis bounds depth strictly to O(log2 N)
        // even on exponentially skewed geometry.
        var extent = cMax - cMin;
        var axis = extent.x >= extent.y && extent.x >= extent.z ? 0 : extent.y >= extent.z ? 1 : 2;
        var mid = start + count / 2;
        PartitionMedian(tris, centroids, start, count, axis, mid);

        // Allocate children contiguously at leftIndex and leftIndex + 1.
        var leftIndex = nodes.Count;
        nodes.Add(default);
        nodes.Add(default);
        BuildInto(tris, centroids, start, mid - start, nodes, leftIndex);
        BuildInto(tris, centroids, mid, start + count - mid, nodes, leftIndex + 1);

        nodes[targetIndex] = new Node { Min = bMin, Max = bMax, LeftOrFirst = leftIndex, Count = 0 };
    }

    private static float AxisValue(float3 v, int axis) => axis == 0 ? v.x : axis == 1 ? v.y : v.z;

    private static void Swap(Triangle[] tris, float3[] centroids, int a, int b)
    {
        (tris[a], tris[b]) = (tris[b], tris[a]);
        (centroids[a], centroids[b]) = (centroids[b], centroids[a]);
    }

    private static void PartitionMedian(Triangle[] tris, float3[] centroids, int start, int count, int axis, int target)
    {
        var lo = start;
        var hi = start + count - 1;
        while (lo < hi)
        {
            var m = lo + ((hi - lo) >> 1);
            var a = AxisValue(centroids[lo], axis);
            var b = AxisValue(centroids[m], axis);
            var c = AxisValue(centroids[hi], axis);
            float pivot;
            if ((a <= b && b <= c) || (c <= b && b <= a)) pivot = b;
            else if ((b <= a && a <= c) || (c <= a && a <= b)) pivot = a;
            else pivot = c;

            int lt = lo, i = lo, gt = hi;
            while (i <= gt)
            {
                var v = AxisValue(centroids[i], axis);
                if (v < pivot)
                {
                    Swap(tris, centroids, lt, i);
                    lt++;
                    i++;
                }
                else if (v > pivot)
                {
                    Swap(tris, centroids, i, gt);
                    gt--;
                }
                else
                {
                    i++;
                }
            }

            if (target < lt) hi = lt - 1;
            else if (target > gt) lo = gt + 1;
            else return;
        }
    }

    private static void ExpandBounds(ref float3 bMin, ref float3 bMax, float3 p)
    {
        bMin = float3(min(bMin.x, p.x), min(bMin.y, p.y), min(bMin.z, p.z));
        bMax = float3(max(bMax.x, p.x), max(bMax.y, p.y), max(bMax.z, p.z));
    }

    private static bool IntersectAabb(float3 origin, float3 invDir, float3 bMin, float3 bMax, float tMin, float tMax, out float tEnter)
    {
        var tx0 = (bMin.x - origin.x) * invDir.x;
        var tx1 = (bMax.x - origin.x) * invDir.x;
        if (float.IsNaN(tx0)) tx0 = float.NegativeInfinity;
        if (float.IsNaN(tx1)) tx1 = float.PositiveInfinity;
        if (tx0 > tx1) (tx0, tx1) = (tx1, tx0);
        tMin = max(tMin, tx0);
        tMax = min(tMax, tx1);
        if (tMax < tMin) { tEnter = tMin; return false; }

        var ty0 = (bMin.y - origin.y) * invDir.y;
        var ty1 = (bMax.y - origin.y) * invDir.y;
        if (float.IsNaN(ty0)) ty0 = float.NegativeInfinity;
        if (float.IsNaN(ty1)) ty1 = float.PositiveInfinity;
        if (ty0 > ty1) (ty0, ty1) = (ty1, ty0);
        tMin = max(tMin, ty0);
        tMax = min(tMax, ty1);
        if (tMax < tMin) { tEnter = tMin; return false; }

        var tz0 = (bMin.z - origin.z) * invDir.z;
        var tz1 = (bMax.z - origin.z) * invDir.z;
        if (float.IsNaN(tz0)) tz0 = float.NegativeInfinity;
        if (float.IsNaN(tz1)) tz1 = float.PositiveInfinity;
        if (tz0 > tz1) (tz0, tz1) = (tz1, tz0);
        tMin = max(tMin, tz0);
        tMax = min(tMax, tz1);
        tEnter = tMin;
        return tMax >= tMin;
    }

    // Möller–Trumbore double-sided triangle intersection (hull plates/petals may be hit from either side).
    private static bool IntersectTriangle(float3 origin, float3 dir, in Triangle tri, float tMin, float tMax, out float t, out float3 normal, out bool frontFace)
    {
        t = 0f;
        normal = float3.zero;
        frontFace = true;
        var e1 = tri.V1 - tri.V0;
        var e2 = tri.V2 - tri.V0;
        var p = cross(dir, e2);
        var det = dot(e1, p);
        if (MathF.Abs(det) < 1e-10f) return false;

        var invDet = 1f / det;
        var s = origin - tri.V0;
        var u = dot(s, p) * invDet;
        if (u < -1e-6f || u > 1f + 1e-6f) return false;

        var q = cross(s, e1);
        var v = dot(dir, q) * invDet;
        if (v < -1e-6f || u + v > 1f + 1e-6f) return false;

        t = dot(e2, q) * invDet;
        if (t < tMin || t > tMax) return false;

        var rawNormal = cross(e1, e2);
        var lenSq = dot(rawNormal, rawNormal);
        var windingDot = dot(rawNormal, dir);
        frontFace = windingDot < 0f;
        normal = lenSq > 1e-12f ? rawNormal / MathF.Sqrt(lenSq) : float3(0f, 1f, 0f);
        if (windingDot > 0f) normal = -normal;
        return true;
    }
}

public sealed class HullHitModel
{
    public sealed class PartVolume
    {
        public readonly int PartIndex;
        public readonly string Id;
        public readonly MeshBvh Bvh;
        public readonly PartSchematicFrame Frame;
        public readonly Shape Shape;
        public readonly string JointId;
        public readonly int JointIndex;
        public readonly Matrix4x4 RestPartToJointGlb;
        public readonly Matrix4x4 RestPartToShipSim;
        public readonly bool IsTwoSided;

        public PartVolume(int partIndex, string id, MeshBvh bvh, PartSchematicFrame frame, Shape shape,
            string jointId, int jointIndex, Matrix4x4 restPartToJointGlb, Matrix4x4 restPartToShipSim, bool isTwoSided = false)
        {
            PartIndex = partIndex;
            Id = id;
            Bvh = bvh;
            Frame = frame;
            Shape = shape;
            JointId = jointId;
            JointIndex = jointIndex;
            RestPartToJointGlb = restPartToJointGlb;
            RestPartToShipSim = restPartToShipSim;
            IsTwoSided = isTwoSided;
        }
    }

    public sealed class MountVolume
    {
        public readonly string AnchorId;
        public readonly string Role;
        public readonly int PartIndex;
        public readonly string HardpointTransform;
        public readonly int2[] HardpointCells;
        public readonly MeshBvh Bvh;
        public readonly Matrix4x4 RestMountToPartSim;
        public readonly PartFace Face;

        public MountVolume(string anchorId, string role, int partIndex, string hardpointTransform, int2[] hardpointCells,
            MeshBvh bvh, Matrix4x4 restMountToPartSim, PartFace face = PartFace.Outer)
        {
            AnchorId = anchorId;
            Role = role;
            PartIndex = partIndex;
            HardpointTransform = hardpointTransform;
            HardpointCells = hardpointCells;
            Bvh = bvh;
            RestMountToPartSim = restMountToPartSim;
            Face = face;
        }
    }

    public sealed class JointNode
    {
        public readonly string Id;
        public readonly int ParentIndex;
        public readonly Matrix4x4 RestLocalGlb;
        public readonly ShipJoint Joint;

        public JointNode(string id, int parentIndex, Matrix4x4 restLocalGlb, ShipJoint joint)
        {
            Id = id;
            ParentIndex = parentIndex;
            RestLocalGlb = restLocalGlb;
            Joint = joint;
        }
    }

    public sealed class WeaponJointNode
    {
        public readonly string JointId;
        public readonly int PartIndex;
        public readonly string HardpointTransform;
        public readonly string[] HardpointTransforms;
        public readonly ItemRotation Rotation;
        public readonly float FiringArc;

        public WeaponJointNode(string jointId, int partIndex,
            string hardpointTransform, string[] hardpointTransforms, ItemRotation rotation, float firingArc)
        {
            JointId = jointId;
            PartIndex = partIndex;
            HardpointTransform = hardpointTransform;
            HardpointTransforms = hardpointTransforms ?? Array.Empty<string>();
            Rotation = rotation;
            FiringArc = firingArc;
        }
    }

    public bool Is3DPosed { get; }
    public PartVolume[] Parts { get; }
    public MountVolume[] Mounts { get; }
    public JointNode[] Joints { get; }
    public WeaponJointNode[] WeaponJoints { get; }
    public Dictionary<string, int> JointIndexById { get; }

    public HullHitModel(bool is3DPosed, PartVolume[] parts, MountVolume[] mounts, JointNode[] joints,
        WeaponJointNode[] weaponJoints = null)
    {
        Is3DPosed = is3DPosed;
        Parts = parts ?? Array.Empty<PartVolume>();
        Mounts = mounts ?? Array.Empty<MountVolume>();
        Joints = joints ?? Array.Empty<JointNode>();
        WeaponJoints = weaponJoints ?? Array.Empty<WeaponJointNode>();
        JointIndexById = new Dictionary<string, int>(Joints.Length, StringComparer.Ordinal);
        for (var i = 0; i < Joints.Length; i++)
            JointIndexById[Joints[i].Id] = i;
    }

    // Evaluates forward kinematics for all joints in glTF space, then converts each part's transform to Sim space.
    public void ComputePartTransforms(IReadOnlyDictionary<string, float[]> jointPoses, Matrix4x4[] partToShipSim, Matrix4x4[] shipToPartSim)
    {
        var jointWorldGlb = Joints.Length > 0 ? new Matrix4x4[Joints.Length] : Array.Empty<Matrix4x4>();
        for (var i = 0; i < Joints.Length; i++)
        {
            var node = Joints[i];
            var rotGlb = Matrix4x4.Identity;
            if (jointPoses != null && jointPoses.TryGetValue(node.Id, out var angles) && angles != null)
            {
                var dofs = Math.Min(angles.Length, node.Joint.Min?.Length ?? 0);
                for (var d = 0; d < dofs; d++)
                {
                    var deg = Math.Clamp(angles[d], node.Joint.Min[d], node.Joint.Max[d]);
                    if (MathF.Abs(deg) <= 1e-6f) continue;
                    var axis = new Vector3(node.Joint.Axes[3 * d], node.Joint.Axes[3 * d + 1], node.Joint.Axes[3 * d + 2]);
                    var axisLenSq = axis.LengthSquared();
                    if (!float.IsFinite(axisLenSq) || axisLenSq <= 1e-12f) continue;
                    rotGlb *= Matrix4x4.CreateFromAxisAngle(axis / MathF.Sqrt(axisLenSq), deg * (MathF.PI / 180f));
                }
            }
            var localPosed = rotGlb * node.RestLocalGlb;
            jointWorldGlb[i] = node.ParentIndex >= 0 ? localPosed * jointWorldGlb[node.ParentIndex] : localPosed;
        }

        for (var p = 0; p < Parts.Length; p++)
        {
            var part = Parts[p];
            Matrix4x4 toShip;
            if (part.JointIndex >= 0 && part.JointIndex < jointWorldGlb.Length)
                toShip = GlbFrame.ToSimMatrix(part.RestPartToJointGlb * jointWorldGlb[part.JointIndex]);
            else
                toShip = part.RestPartToShipSim;

            partToShipSim[p] = toShip;
            if (!Matrix4x4.Invert(toShip, out shipToPartSim[p]))
                shipToPartSim[p] = Matrix4x4.Identity;
        }
    }

    // Synthesizes a shape-extruded box-slab hit model when no GLB package is bound.
    // Legacy un-articulated shape-only hulls set Is3DPosed = false so existing 1D planar Silhouette/Lane pins hold.
    public static HullHitModel BuildFallback(HullData hull, float defaultCellSize, bool force3DPosed = false)
    {
        var partList = hull.Parts ?? new List<HullPartData>();
        var is3D = force3DPosed || partList.Count > 0 || hull.CoreTwoSided || hull.CoreBasis != null;
        var volumes = new PartVolume[1 + partList.Count];

        var coreFrame = hull.CoreBasis != null
            ? PartSchematicFrame.FromBasis(hull.CoreBasis)
            : PartSchematicFrame.DefaultCore(hull.Shape, defaultCellSize);
        var coreBvh = MeshBvh.FromShapeSlab(hull.Shape, coreFrame, defaultCellSize * 0.25f);
        volumes[0] = new PartVolume(0, "core", coreBvh, coreFrame, hull.Shape, null, -1, Matrix4x4.Identity, Matrix4x4.Identity, hull.CoreTwoSided);

        for (var i = 0; i < partList.Count; i++)
        {
            var part = partList[i];
            var frame = part.SchematicBasis != null && PartSchematicFrame.ValidateBasis(part.SchematicBasis, out _)
                ? PartSchematicFrame.FromBasis(part.SchematicBasis)
                : PartSchematicFrame.DefaultCore(part.Shape, defaultCellSize);
            var bvh = MeshBvh.FromShapeSlab(part.Shape, frame, frame.CellSize * 0.25f);
            volumes[i + 1] = new PartVolume(i + 1, part.Id, bvh, frame, part.Shape, null, -1, Matrix4x4.Identity, Matrix4x4.Identity, part.IsTwoSided);
        }

        return new HullHitModel(is3D, volumes, Array.Empty<MountVolume>(), Array.Empty<JointNode>());
    }
}

public sealed class UnfoldedSchematicLayout
{
    public readonly struct PartPlacement
    {
        public readonly int PartIndex;
        public readonly string Id;
        public readonly int2 Offset;
        public readonly int Width;
        public readonly int Height;
        public readonly bool IsTwoSided;

        public PartPlacement(int partIndex, string id, int2 offset, int width, int height, bool isTwoSided = false)
        {
            PartIndex = partIndex;
            Id = id;
            Offset = offset;
            Width = width;
            Height = height;
            IsTwoSided = isTwoSided;
        }
    }

    public PartPlacement[] Placements { get; }
    public int Width { get; }
    public int Height { get; }
    public bool HasTwoSidedParts { get; }

    private readonly Dictionary<int2, (int PartIndex, int2 LocalCell)> _reverse;

    private UnfoldedSchematicLayout(PartPlacement[] placements, int width, int height, bool hasTwoSidedParts,
        Dictionary<int2, (int PartIndex, int2 LocalCell)> reverse)
    {
        Placements = placements;
        Width = width;
        Height = height;
        HasTwoSidedParts = hasTwoSidedParts;
        _reverse = reverse;
    }

    public static UnfoldedSchematicLayout Build(HullData hull)
    {
        var parts = hull.Parts ?? new List<HullPartData>();
        var placements = new PartPlacement[1 + parts.Count];
        var reverse = new Dictionary<int2, (int PartIndex, int2 LocalCell)>();
        var claimedRects = new List<(int MinX, int MinY, int MaxX, int MaxY)>();

        void Place(int partIndex, string id, Shape shape, int2 preferredOffset, bool isTwoSided)
        {
            var w = Math.Max(1, shape?.Width ?? 1);
            var h = Math.Max(1, shape?.Height ?? 1);
            var offset = preferredOffset;

            bool Overlaps(int2 candidate)
            {
                var cMinX = candidate.x;
                var cMinY = candidate.y;
                var cMaxX = candidate.x + w - 1;
                var cMaxY = candidate.y + h - 1;
                for (var r = 0; r < claimedRects.Count; r++)
                {
                    var rect = claimedRects[r];
                    if (cMinX <= rect.MaxX && cMaxX >= rect.MinX && cMinY <= rect.MaxY && cMaxY >= rect.MinY)
                        return true;
                }
                return false;
            }

            if (claimedRects.Count > 0 && Overlaps(offset))
            {
                var maxX = int.MinValue;
                for (var r = 0; r < claimedRects.Count; r++)
                    if (claimedRects[r].MaxX > maxX) maxX = claimedRects[r].MaxX;
                offset = int2(maxX + 2, 0);
            }

            claimedRects.Add((offset.x, offset.y, offset.x + w - 1, offset.y + h - 1));
            placements[partIndex] = new PartPlacement(partIndex, id, offset, w, h, isTwoSided);

            if (shape != null)
            {
                foreach (var c in shape.Coordinates)
                    reverse[offset + c] = (partIndex, c);
            }
        }

        Place(0, "core", hull.Shape, int2.zero, hull.CoreTwoSided);
        for (var i = 0; i < parts.Count; i++)
            Place(i + 1, parts[i].Id, parts[i].Shape, parts[i].UiOffset, parts[i].IsTwoSided);

        var maxW = 0;
        var maxH = 0;
        var hasTwoSided = false;
        for (var i = 0; i < placements.Length; i++)
        {
            var p = placements[i];
            if (p.Offset.x + p.Width > maxW) maxW = p.Offset.x + p.Width;
            if (p.Offset.y + p.Height > maxH) maxH = p.Offset.y + p.Height;
            if (p.IsTwoSided) hasTwoSided = true;
        }

        return new UnfoldedSchematicLayout(placements, maxW, maxH, hasTwoSided, reverse);
    }

    public int2 ToUnfolded(int partIndex, int2 localCell) => Placements[partIndex].Offset + localCell;

    public bool TryFromUnfolded(int2 unfoldedCell, out int partIndex, out int2 localCell)
    {
        if (_reverse.TryGetValue(unfoldedCell, out var entry))
        {
            partIndex = entry.PartIndex;
            localCell = entry.LocalCell;
            return true;
        }
        partIndex = -1;
        localCell = int2.zero;
        return false;
    }
}
