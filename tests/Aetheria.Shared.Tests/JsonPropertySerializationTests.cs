using CultMath;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

public sealed class JsonPropertySerializationTests
{
    [Fact]
    public void ExponentialLerp_MapsMinAndMaxPropertiesWithoutSwapping()
    {
        var lerp = new ExponentialLerp { Exponent = 2f, Minimum = 10f, Maximum = 50f };
        var json = JObject.Parse(JsonConvert.SerializeObject(lerp));

        Assert.Equal(2f, json["exponent"]!.Value<float>());
        Assert.Equal(10f, json["min"]!.Value<float>());
        Assert.Equal(50f, json["max"]!.Value<float>());

        var roundTripped = JsonConvert.DeserializeObject<ExponentialLerp>(json.ToString());
        Assert.NotNull(roundTripped);
        Assert.Equal(2f, roundTripped!.Exponent);
        Assert.Equal(10f, roundTripped.Minimum);
        Assert.Equal(50f, roundTripped.Maximum);
    }

    [Fact]
    public void OrbitData_UsesDistinctJsonPropertyForFixedPosition()
    {
        var resolver = new Newtonsoft.Json.Serialization.DefaultContractResolver();
        var contract = Assert.IsType<Newtonsoft.Json.Serialization.JsonObjectContract>(resolver.ResolveContract(typeof(OrbitData)));

        var phase = contract.Properties.GetClosestMatchProperty("phase");
        var fixedPosition = contract.Properties.GetClosestMatchProperty("fixedPosition");

        Assert.NotNull(phase);
        Assert.Equal(nameof(OrbitData.Phase), phase!.UnderlyingName);
        Assert.NotNull(fixedPosition);
        Assert.Equal(nameof(OrbitData.FixedPosition), fixedPosition!.UnderlyingName);
    }

    [Fact]
    public void Shape_SerializesCellsUnderCellsProperty()
    {
        var shape = new Shape(2, 1);
        shape[new int2(0, 0)] = true;
        shape[new int2(1, 0)] = false;

        var json = JObject.Parse(JsonConvert.SerializeObject(shape));

        Assert.NotNull(json["cells"]);
        Assert.Null(json["name"]);

        var roundTripped = JsonConvert.DeserializeObject<Shape>(json.ToString());
        Assert.NotNull(roundTripped);
        Assert.Equal(2, roundTripped!.Width);
        Assert.Equal(1, roundTripped.Height);
        Assert.True(roundTripped[new int2(0, 0)]);
        Assert.False(roundTripped[new int2(1, 0)]);
    }
}
