/* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at https://mozilla.org/MPL/2.0/. */

using System.Numerics;
using Aetheria.Client.Session;
using CultMath;

namespace Aetheria.Client.Tests;

public sealed class SimCoordTests
{
    [Fact]
    public void ToVector3_FlipsXOnly()
    {
        var sim = new float3(3.5f, 7.25f, -12.0f);
        var rh = SimCoord.ToVector3(sim);
        Assert.Equal(-3.5f, rh.X, 4);
        Assert.Equal(7.25f, rh.Y, 4);
        Assert.Equal(-12.0f, rh.Z, 4);

        var back = SimCoord.ToFloat3(rh);
        Assert.Equal(sim.x, back.x, 4);
        Assert.Equal(sim.y, back.y, 4);
        Assert.Equal(sim.z, back.z, 4);
    }

    [Fact]
    public void ToQuaternion_ConjugatesByReflectionF()
    {
        var q = new quaternion(0.1f, 0.2f, 0.3f, 0.92736185f);
        var rh = SimCoord.ToQuaternion(q);
        Assert.Equal(0.1f, rh.X, 5);
        Assert.Equal(-0.2f, rh.Y, 5);
        Assert.Equal(-0.3f, rh.Z, 5);
        Assert.Equal(0.92736185f, rh.W, 5);
    }

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(1f, 0f)]
    [InlineData(-1f, 0f)]
    [InlineData(0.6f, 0.8f)]
    [InlineData(-0.7071f, -0.7071f)]
    public void ToWorldMatrix_Direction_IsOrthonormalProperRotation(float dx, float dz)
    {
        var pos = new float3(10f, -2f, 25f);
        var m = SimCoord.ToWorldMatrix(pos, new float2(dx, dz));

        Assert.True(SimCoord.IsFinite(m));
        Assert.Equal(1.0f, SimCoord.RotationDeterminant3x3(m), 4);

        var rowX = new Vector3(m.M11, m.M12, m.M13);
        var rowY = new Vector3(m.M21, m.M22, m.M23);
        var rowZ = new Vector3(m.M31, m.M32, m.M33);
        Assert.Equal(1f, rowX.Length(), 4);
        Assert.Equal(1f, rowY.Length(), 4);
        Assert.Equal(1f, rowZ.Length(), 4);
        Assert.Equal(0f, Vector3.Dot(rowX, rowY), 4);
        Assert.Equal(0f, Vector3.Dot(rowY, rowZ), 4);
        Assert.Equal(0f, Vector3.Dot(rowX, rowZ), 4);

        // Translation matches flipped X.
        Assert.Equal(-10f, m.M41, 4);
        Assert.Equal(-2f, m.M42, 4);
        Assert.Equal(25f, m.M43, 4);
    }

    [Fact]
    public void ToWorldMatrix_Quaternion_IsProperRotationAndFinite()
    {
        var half = 0.75f * 0.5f;
        var rot = new quaternion(0f, MathF.Sin(half), 0f, MathF.Cos(half));
        var m = SimCoord.ToWorldMatrix(new float3(4f, 1f, -6f), rot);
        Assert.True(SimCoord.IsFinite(m));
        Assert.Equal(1.0f, SimCoord.RotationDeterminant3x3(m), 4);
        Assert.Equal(-4f, m.Translation.X, 4);
        Assert.Equal(1f, m.Translation.Y, 4);
        Assert.Equal(-6f, m.Translation.Z, 4);
    }

    [Fact]
    public void IsFinite_RejectsNaNAndInfinity()
    {
        Assert.False(SimCoord.IsFinite(new Vector3(float.NaN, 0f, 0f)));
        Assert.False(SimCoord.IsFinite(new Vector3(0f, float.PositiveInfinity, 0f)));
        var bad = Matrix4x4.Identity;
        bad.M42 = float.NegativeInfinity;
        Assert.False(SimCoord.IsFinite(bad));
    }
}
