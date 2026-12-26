using CFI.Application.Detection;

namespace CFI.Application.Tests;

public class SlidingVolumeWindowTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Merges_trades_of_one_second_and_skips_old_ones()
    {
        var window = new SlidingVolumeWindow();
        window.Add(Now.AddSeconds(-120), 1000m);
        window.Add(Now.AddSeconds(-10), 50m);
        window.Add(Now.AddSeconds(-10), 25m);

        var (count, volume, buckets) = window.GetStats(Now, seconds: 60);

        Assert.Equal(2, count);
        Assert.Equal(75m, volume);
        Assert.Equal(1, buckets);
    }
}
