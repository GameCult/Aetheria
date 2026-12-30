/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using CultMath;
using Godot;

namespace Aetheria.Client.Session;

// Single owner of LH Sim (CultMath float2/float3/quaternion) <-> RH Godot/glTF (Vector3/Basis/Quaternion) transforms.
// Coordinate contract:
//   - Sim is LEFT-handed Y-up:  +X = starboard (right), +Y = up, +Z = bow (forward), +yaw = clockwise.
//   - Godot/glTF is RIGHT-handed Y-up: +X = port (left), +Y = up, +Z = bow (forward), +yaw = counter-clockwise.
//   - With a camera at -Z looking toward +Z, screen-right in Godot is -X and screen-left is +X.
//   - Bridge reflection F = diag(-1, 1, 1) flips X on positions/vectors and conjugates rotations:
//       M_godot = F * M_sim * F   (proper rotation, det == +1)
//       q_godot = (q_sim.x, -q_sim.y, -q_sim.z, q_sim.w)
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
            var inv = 1f / Mathf.Sqrt(lenSq);
            return new Vector2(direction.x * inv, direction.y * inv);
        }
        return new Vector2(0f, 1f);
    }

    // Builds an orthonormal RH Basis (det == +1) from a Sim planar heading:
    //   column X (port)    = (fwd.y,  0, fwd.x)  == -ToVector3(starboard)
    //   column Y (up)      = (0,      1, 0)
    //   column Z (forward) = (-fwd.x, 0, fwd.y)  == ToVector3(fwd)
    public static Basis ToBasis(float2 direction)
    {
        var fwd2 = SafeNormalize(direction);
        var godotFwd = new Vector3(-fwd2.X, 0f, fwd2.Y);
        var godotUp = Vector3.Up;
        var godotPort = new Vector3(fwd2.Y, 0f, fwd2.X);
        return new Basis(godotPort, godotUp, godotFwd);
    }

    // Conjugates a Sim LH unit quaternion by F = diag(-1, 1, 1):
    //   (qx, qy, qz, qw) -> (qx, -qy, -qz, qw).
    public static Quaternion ToQuaternion(quaternion q) => new(q.x, -q.y, -q.z, q.w);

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
