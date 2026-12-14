using System;
using System.Collections.Generic;
using CultMath;
using Xunit;
using static CultMath.math;
using float2 = CultMath.float2;
using Random = CultMath.Random;

public sealed class SampleEliminationTests
{
    [Theory]
    [InlineData(-1e-8f, 1.0f, 1.0f)]
    [InlineData(1e-8f, -1.0f, 1.0f)]
    [InlineData(-1e-5f, 1000.0f, 1000.0f)]
    public void ZeroStraddlingPairsWithinRadiusAreVisited(float nearZero, float far, float dMax)
    {
        var a = float2(nearZero, 0f);
        var b = float2(far, 0f);
        var c = float2(0f, nearZero);
        var d = float2(0f, far);
        var isolated = float2(5f * dMax, 5f * dMax);
        var input = new[] { a, b, c, d, isolated };
        var output = new float2[2];
        var visited = new HashSet<(float2, float2)>();

        WeightedSampleElimination.Eliminate(
            input,
            output,
            (p0, p1, d2, dmax, density) =>
            {
                visited.Add((p0, p1));
                return d2 == 0f ? 1f : max(0f, 1f - sqrt(d2) / dmax);
            },
            _ => 1f,
            dMax);

        Assert.Contains((a, b), visited);
        Assert.Contains((b, a), visited);
        Assert.Contains((c, d), visited);
        Assert.Contains((d, c), visited);
        Assert.DoesNotContain((a, isolated), visited);
        Assert.DoesNotContain((isolated, a), visited);
    }

    [Fact]
    public void EliminateMatchesBruteForceRadiusNeighborsAcrossNegativeAndPositiveCells()
    {
        var rng = new Random(1337u);
        var input = new float2[128];
        for (int i = 0; i < input.Length; i++)
            input[i] = rng.NextFloat2(float2(-2f, -2f), float2(2f, 2f));

        const float dMax = 0.5f;
        float dMax2 = dMax * dMax;
        var seenByPoint = new Dictionary<float2, HashSet<float2>>();
        var output = new float2[24];

        WeightedSampleElimination.Eliminate(
            input,
            output,
            (p0, p1, d2, dmax, density) =>
            {
                if (!seenByPoint.TryGetValue(p0, out var set))
                {
                    set = new HashSet<float2>();
                    seenByPoint[p0] = set;
                }
                set.Add(p1);
                return pow(1f - sqrt(d2) / dmax, 5f + 6f * density);
            },
            _ => 1f,
            dMax);

        foreach (var p in input)
        {
            var expected = new HashSet<float2>();
            foreach (var q in input)
            {
                if (lengthsq(q - p) <= dMax2)
                    expected.Add(q);
            }
            Assert.Equal(expected, seenByPoint[p]);
        }
    }

    [Fact]
    public void GeneratePointsReturnsEmptyInBoundedTimeOnZeroOrNanDensityEnvelopeOrNonPositiveCount()
    {
        var rng = new Random(42u);
        Assert.Empty(WeightedSampleElimination.GeneratePoints(10, ref rng, density: _ => 0f));
        Assert.Empty(WeightedSampleElimination.GeneratePoints(10, ref rng, density: _ => float.NaN));
        Assert.Empty(WeightedSampleElimination.GeneratePoints(10, ref rng, envelope: _ => 0f));
        Assert.Empty(WeightedSampleElimination.GeneratePoints(0, ref rng));
        Assert.Empty(WeightedSampleElimination.GeneratePoints(-5, ref rng));
    }
}
