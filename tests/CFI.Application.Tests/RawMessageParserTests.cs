using CFI.Application.Services;

namespace CFI.Application.Tests;

/// <summary>
/// The indicator glues two prices together without a separator, for example
/// "[60,758.359,830.266]" means 59830.266 and 60758.3.
/// </summary>
public class RawMessageParserTests
{
    public static IEnumerable<object[]> GluedLevels() => new[]
    {
        new object[] { "new bearish order block [60,758.359,830.266]", 60000m, 59830.266m, 60758.3m },
        new object[] { "new bullish order block [58,694.37157,758.6]", 58000m, 57758.6m, 58694.371m },
        new object[] { "within bullish block [80,850.080,920]", 80900m, 80850.0m, 80920m }
    };

    [Theory]
    [MemberData(nameof(GluedLevels))]
    public void Splits_glued_prices_near_the_reference_price(
        string message, decimal reference, decimal low, decimal high)
    {
        var levels = RawMessageParser.TryParseLevels(message, reference);

        Assert.NotNull(levels);
        Assert.True(Math.Abs(levels.Value.Low - low) < 1m, $"low = {levels.Value.Low}");
        Assert.True(Math.Abs(levels.Value.High - high) < 1m, $"high = {levels.Value.High}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bullish grab")]
    public void Returns_null_when_there_are_no_levels(string? message) =>
        Assert.Null(RawMessageParser.TryParseLevels(message, 60000m));

    [Fact]
    public void Rejects_levels_far_from_the_reference_price() =>
        Assert.Null(RawMessageParser.TryParseLevels("new bullish order block [60,758.359,830.266]", 1000m));

    [Fact]
    public void Removes_brackets_that_cannot_be_parsed() =>
        Assert.Equal("new bullish order block",
            RawMessageParser.NormalizeEventType("new bullish order block [60,758.359,830.266]", 1000m));
}
