/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using CultMath;
using Godot;

namespace Aetheria.Client.Session;

// Single owner of Sim (CultMath float2/float3/quaternion) <-> Godot (Vector3/Basis/Quaternion) transforms.
// Coordinate contract (matches GlbFrame.ShipToWorldMatrix in Aetheria.Shared):
//   - Right-handed Y-up: +X = right, +Y = up, +Z = forward (nose).
//   - Sim planar float2(x, y) maps to Godot XZ (x, height, y).
//   - Basis(right, up, fwd) is orthonormal with det=+1 and basis.Z == Entity.Direction.
public static class SimCoord
{
    public static Vector3 ToVector3(float3 v) => new(v.x, v.y, v.z);

    public static Vector3 ToVector3(float2 planar, float y = 0f) => new(planar.x, y, planar.y);

    public static float2 ToFloat2(Vector3 v) => new(v.X, v.Z);

    public static float3 ToFloat3(Vector3 v) => new(v.X, v.Y, v.Z);

    public static Vector2 SafeNormalize(float2 direction)
    {
        var lenSq = direction.x * direction.x + direction.y * direction.y;
        if (lenSq > 1e-12f && float.IsFinite(lenSq))
        {
            var inv = 1f / Mathf.Sqrt(lenSq);
            return new Vector2(direction.x * inv, direction.y * inv);
        }
        return new Vector2(0f, 1f);
    }

    public static Basis ToBasis(float2 direction)
    {
        var fwd2 = SafeNormalize(direction);
        var fwd = new Vector3(fwd2.X, 0f, fwd2.Y);
        var up = Vector3.Up;
        var right = new Vector3(fwd2.Y, 0f, -fwd2.X);
        return new Basis(right, up, fwd);
    }

    public static Quaternion ToQuaternion(quaternion q) => new(q.x, q.y, q.z, q.w);

    public static Transform3D ToTransform(float3 position, float2 direction) =>
        new(ToBasis(direction), ToVector3(position));

    public static Transform3D ToTransform(float3 position, quaternion rotation) =>
        new(new Basis(ToQuaternion(rotation)), ToVector3(position));

    public static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static bool IsFinite(Basis b) =>
        IsFinite(b.X) && IsFinite(b.Y) && IsFinite(b.Z);

    public static bool IsFinite(Transform3D t) =>
        IsFinite(t.Origin) && IsFinite(t.Basis);
}
