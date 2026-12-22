using System.Runtime.CompilerServices;
using CultMath;
using Xunit;
using float2 = CultMath.float2;
using float3 = CultMath.float3;

public sealed class FlowFieldBurstStructTests
{
    private static int SizeOfUnmanaged<T>() where T : unmanaged => Unsafe.SizeOf<T>();

    private static readonly float3[] Probes =
    {
        new float3(0f, 0f, 0f),
        new float3(37.5f, -22f, -80.25f),
        new float3(-410f, -30f, 125f),
        new float3(1234f, 50f, 987f),
        new float3(-2501f, -15f, -3333f)
    };

    private static void AssertFinite(float3 v)
    {
        Assert.True(float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z), $"Expected finite float3, got {v}");
    }

    [Fact]
    public void FlowParametersIsUnmanagedAndBitExactWithFlowSettings()
    {
        Assert.Equal(6 * sizeof(float), SizeOfUnmanaged<FlowField.FlowParameters>());

        var settings = new FlowSettings
        {
            GlobalScale = 512f,
            GlobalAmplitude = 15f,
            GlobalScrollSpeed = 0.025f,
            Period = 8f,
            SlopeAmplitude = 1.5f,
            SwirlAmplitude = 2.25f
        };
        var parameters = FlowField.FlowParameters.From(settings);

        foreach (var time in new[] { 0.0, 3.25, 40.01, 86400.3 })
        {
            var scrollFromClass = FlowField.Scroll(settings, time);
            var scrollFromStruct = FlowField.Scroll(parameters, time);
            Assert.Equal(scrollFromClass, scrollFromStruct);

            foreach (var pos in Probes)
            {
                var gClass = FlowField.Global(settings, pos, scrollFromClass);
                var gStruct = FlowField.Global(parameters, pos, scrollFromStruct);
                AssertFinite(gClass);
                AssertFinite(gStruct);
                Assert.Equal(gClass, gStruct);

                var downhill = new float2(-pos.x, -pos.z);
                var sClass = FlowField.Slope(settings, downhill);
                var sStruct = FlowField.Slope(parameters, downhill);
                AssertFinite(sClass);
                AssertFinite(sStruct);
                Assert.Equal(sClass, sStruct);

                var aClass = FlowField.At(settings, pos, scrollFromClass, downhill);
                var aStruct = FlowField.At(parameters, pos, scrollFromStruct, downhill);
                AssertFinite(aClass);
                AssertFinite(aStruct);
                Assert.Equal(aClass, aStruct);
            }
        }
    }

    [Fact]
    public void GlobalZeroLatticePointsAndZeroScaleReturnFiniteZero()
    {
        var parameters = new FlowField.FlowParameters(
            globalScale: 512f,
            globalAmplitude: 15f,
            globalScrollSpeed: 0.025f,
            period: 8f,
            slopeAmplitude: 0f,
            swirlAmplitude: 0f);

        var t0Scroll = FlowField.Scroll(parameters, 0.0);
        var atOrigin = FlowField.Global(parameters, new float3(0f, 0f, 0f), t0Scroll);
        AssertFinite(atOrigin);
        Assert.Equal(float3.zero, atOrigin);

        var atScaleX = FlowField.Global(parameters, new float3(512f, 0f, 0f), t0Scroll);
        AssertFinite(atScaleX);
        Assert.Equal(float3.zero, atScaleX);

        var t5Scroll = FlowField.Scroll(parameters, 5.0);
        var atScrolledZero = FlowField.Global(parameters, new float3(0f, 64f, 0f), t5Scroll);
        AssertFinite(atScrolledZero);
        Assert.Equal(float3.zero, atScrolledZero);

        var zeroScale = new FlowField.FlowParameters(
            globalScale: 0f,
            globalAmplitude: 15f,
            globalScrollSpeed: 0.025f,
            period: 8f,
            slopeAmplitude: 0f,
            swirlAmplitude: 0f);
        var negScale = new FlowField.FlowParameters(
            globalScale: -10f,
            globalAmplitude: 15f,
            globalScrollSpeed: 0.025f,
            period: 8f,
            slopeAmplitude: 0f,
            swirlAmplitude: 0f);

        foreach (var pos in Probes)
        {
            var gZero = FlowField.Global(zeroScale, pos, new float2(0.25f, 0.75f));
            AssertFinite(gZero);
            Assert.Equal(float3.zero, gZero);

            var gNeg = FlowField.Global(negScale, pos, new float2(0.25f, 0.75f));
            AssertFinite(gNeg);
            Assert.Equal(float3.zero, gNeg);
        }
    }

    [Fact]
    public void NullOrDefaultFlowParametersProducesZeroFlow()
    {
        var fromNull = FlowField.FlowParameters.From(null);
        Assert.Equal(default(FlowField.FlowParameters), fromNull);
        foreach (var pos in Probes)
        {
            Assert.Equal(float3.zero, FlowField.Global(fromNull, pos, new float2(0.25f, 0.75f)));
            Assert.Equal(float3.zero, FlowField.Slope(fromNull, new float2(1f, -2f)));
        }
    }
}
