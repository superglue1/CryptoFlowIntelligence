using CFI.Application.Services;
using CFI.Domain.Entities;
using static CFI.Application.Services.ReEntryScoreCalculator;

namespace CFI.Application.Tests;

public class ReEntryScoreCalculatorTests
{
    private static LuxAlgoSignal Signal(string indicator, string eventType) => new()
    {
        Symbol = "BTCUSDT",
        Tf = "60",
        Indicator = indicator,
        EventType = eventType
    };

    [Fact]
    public void Counts_events_in_the_trade_direction()
    {
        var events = new[]
        {
            Signal("PAC", "new bullish order block [1,2]"),
            Signal("PAC", "bullish grab"),
            Signal("OSC", "strong bullish confluence")
        };

        Assert.Equal(3, Calculate(events, Direction.Bullish));
        Assert.Equal(0, Calculate(events, Direction.Bearish));
    }

    [Theory]
    [InlineData("OSC", "weak bullish confluence")]
    [InlineData("OSC", "bullish reversal")]
    [InlineData("PAC", "descending broadening wedge pattern detected")]
    public void Ignores_noise(string indicator, string eventType) =>
        Assert.Equal(0, WeightOf(Signal(indicator, eventType), Direction.Bullish));

    [Theory]
    [InlineData("bullish confirmation+", Direction.Bullish)]
    [InlineData("Bearish Confirmation", Direction.Bearish)]
    public void Reads_direction_from_the_trigger(string trigger, Direction expected) =>
        Assert.Equal(expected, DirectionFromTriggerEventType(trigger));
}
