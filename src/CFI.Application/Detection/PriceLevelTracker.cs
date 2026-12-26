using CFI.Domain.Enums;

namespace CFI.Application.Detection;

/// <summary>
/// Per-pair sliding window of recent significant trades, used to detect
/// accumulation (buying near local low) and distribution (selling near local high).
///
/// Holds last N minutes of "interesting" trades (above a min size threshold)
/// for one symbol. Thread-safe.
/// </summary>
public sealed class PriceLevelTracker
{
    private readonly object _lock = new();
    private readonly LinkedList<TradeSnapshot> _trades = new();
    private readonly TimeSpan _retention;

    public PriceLevelTracker(TimeSpan retention)
    {
        _retention = retention;
    }

    public void Add(DateTime timestamp, decimal price, decimal notionalUsd, TradeSide side)
    {
        lock (_lock)
        {
            _trades.AddLast(new TradeSnapshot(timestamp, price, notionalUsd, side));

            // Evict old
            var cutoff = timestamp - _retention;
            while (_trades.First is { } first && first.Value.Timestamp < cutoff)
            {
                _trades.RemoveFirst();
            }
        }
    }

    /// <summary>
    /// Returns immutable snapshot of current state for analysis.
    /// </summary>
    public TradeSnapshot[] GetSnapshot()
    {
        lock (_lock)
        {
            return _trades.ToArray();
        }
    }

    public readonly record struct TradeSnapshot(
        DateTime Timestamp,
        decimal Price,
        decimal NotionalUsd,
        TradeSide Side);
}