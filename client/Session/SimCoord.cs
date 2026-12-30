/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using CultMath;

namespace Aetheria.Client.Session;

// Single owner of LH Sim (CultMath float2/float3/quaternion) <-> RH glTF/Fensalir (System.Numerics row-vector) transforms.
// Coordinate contract:
//   - Sim is LEFT-handed Y-up:  +X = starboard (right), +Y = up, +Z = bow (forward), +yaw = clockwise.
//   - glTF/Fensalir is RIGHT-handed Y-up: +X = port (left), +Y = up, +Z = bow (forward), +yaw = counter-clockwise.
//   - With a camera at -Z looking toward +Z, screen-right in RH is -X and screen-left is +X.
//   - Bridge reflection F = diag(-1, 1, 1) flips X on positions/vectors and conjugates rotations:
//       M_rh = F * M_sim * F   (proper rotation, det == +1)
//       q_rh = (q_sim.x, -q_sim.y, -q_sim.z, q_sim.w)
//   - Row-vector Matrix4x4 convention matches System.Numerics and Fensalir PbrMeshPass (v_world = v_local * M).
public static class SimCoord
{
    public static Vector3 ToVector3(float3 v) => new(-v.x, v.y, v.z);

    public static Vector3 ToVector3(float2 planar, float y = 0f) => new(-planar.x, y, planar.y);

    public static float2 ToFloat2(Vector3 v) => new(-v.X, v.Z);

    public static float3 ToFloat3(Vector3 v) => new(-v.X, v.Y, v.Z);

    public static Vector2 SafeNormalize(float2 direction)
    {
        var lenSq = direction.x * direction.x + direction.y * direction.y;
        if (lenSq > 1e-12f && float.IsFinite(lenSq))
        {
            var inv = 1f / MathF.Sqrt(lenSq);
            return new Vector2(direction.x * inv, direction.y * inv);
        }
        return new Vector2(0f, 1f);
    }

    // Conjugates a Sim LH unit quaternion by F = diag(-1, 1, 1):
    //   (qx, qy, qz, qw) -> (qx, -qy, -qz, qw).
    public static Quaternion ToQuaternion(quaternion q) => new(q.x, -q.y, -q.z, q.w);

    // Builds an orthonormal RH row-vector world matrix (det(rot3x3) == +1) from a Sim position and planar heading:
    //   row 0 (port/+X)    = (fwd.y,  0, fwd.x)  == -ToVector3(starboard)
    //   row 1 (up/+Y)      = (0,      1, 0)
    //   row 2 (forward/+Z) = (-fwd.x, 0, fwd.y)  == ToVector3(fwd)
    //   row 3 (translation)= ToVector3(position)
    public static Matrix4x4 ToWorldMatrix(float3 position, float2 direction)
    {
        var fwd = SafeNormalize(direction);
        var pos = ToVector3(position);
        return new Matrix4x4(
            fwd.Y, 0f, fwd.X, 0f,
            0f, 1f, 0f, 0f,
            -fwd.X, 0f, fwd.Y, 0f,
            pos.X, pos.Y, pos.Z, 1f);
    }

    public static Matrix4x4 ToWorldMatrix(float3 position, quaternion rotation)
    {
        var q = ToQuaternion(rotation);
        var lenSq = q.LengthSquared();
        q = lenSq > 1e-12f && float.IsFinite(lenSq) ? Quaternion.Normalize(q) : Quaternion.Identity;
        var pos = ToVector3(position);
        var m = Matrix4x4.CreateFromQuaternion(q);
        m.Translation = pos;
        return m;
    }

    public static float RotationDeterminant3x3(in Matrix4x4 m) =>
        m.M11 * (m.M22 * m.M33 - m.M23 * m.M32) -
        m.M12 * (m.M21 * m.M33 - m.M23 * m.M31) +
        m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);

    public static bool IsFinite(Vector2 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y);

    public static bool IsFinite(Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static bool IsFinite(Quaternion q) =>
        float.IsFinite(q.X) && float.IsFinite(q.Y) && float.IsFinite(q.Z) && float.IsFinite(q.W);

    public static bool IsFinite(in Matrix4x4 m) =>
        float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) &&
        float.IsFinite(m.M31) && float.IsFinite(m.M32) && float.IsFinite(m.M33) && float.IsFinite(m.M34) &&
        float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
}
