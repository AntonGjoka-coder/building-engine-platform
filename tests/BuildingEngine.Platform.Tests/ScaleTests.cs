using BuildingEngine.Platform.Plans;

namespace BuildingEngine.Platform.Tests;

public sealed class ScaleTests
{
    [Theory]
    [InlineData("1:100", 100)]
    [InlineData("1 : 50", 50)]
    [InlineData("1/200", 200)]
    [InlineData("20", 20)]
    public void Reads_scales(string text, int expected)
    {
        Assert.True(Scale.TryParse(text, out var scale));
        Assert.Equal(expected, scale.Denominator);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2:100")]
    [InlineData("1:0")]
    [InlineData("1:-5")]
    [InlineData("1:abc")]
    [InlineData("1:100000")]
    public void Refuses_what_is_not_a_scale(string? text)
    {
        Assert.False(Scale.TryParse(text, out _));
    }

    [Fact]
    public void A_point_at_1_100_is_3_53_cm()
    {
        Assert.Equal(0.035278, new Scale(100).MetersPerPoint, 6);
    }
}
