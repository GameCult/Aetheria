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
                Assert.Equal(FlowField.Global(settings, pos, scrollFromClass), FlowField.Global(parameters, pos, scrollFromStruct));
                var downhill = new float2(-pos.x, -pos.z);
                Assert.Equal(FlowField.Slope(settings, downhill), FlowField.Slope(parameters, downhill));
                Assert.Equal(FlowField.At(settings, pos, scrollFromClass, downhill), FlowField.At(parameters, pos, scrollFromStruct, downhill));
            }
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
