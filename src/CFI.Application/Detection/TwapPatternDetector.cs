using System.Collections.Concurrent;
using System.Text.Json;
using CFI.Application.Abstractions;
using CFI.Application.DTOs;
using CFI.Domain.Enums;

namespace CFI.Application.Detection;

/// <summary>
/// Detects TWAP / iceberg execution patterns: multiple whale trades of similar size,
/// same direction, on the same pair, within a short window.
///
/// Heuristic: if we see 5+ whale trades of the same Symbol+Side within 10 seconds
/// where size variance is small (max/min ratio &lt; 1.5) — emit TwapPattern event.
///
/// This catches the classic "execution algo" footprint visible in our 09:07:02 example
/// where 14 trades of $1,627 hit the tape one after another.
/// </summary>
public sealed class TwapPatternDetector : IEventDetector
{
    private const int WindowSeconds = 10;
    private const int MinTradeCount = 5;
    private const decimal MaxSizeRatio = 1.5m;
	private const decimal MinTotalNotional = 100_000m;
    private const int CooldownSeconds = 30;

    // Per-pair recent whale-events (only WhaleTrade type contributes here)
    private readonly ConcurrentDictionary<string, Queue<WhaleSnapshot>> _recent = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastFiredAt = new();

    public string Name => "TwapPattern";

    public IEnumerable<DetectedEvent> Inspect(TradeTick tick) => Enumerable.Empty<DetectedEvent>();

    public IEnumerable<DetectedEvent> InspectEvent(DetectedEvent evt)
    {
        // We only care about WhaleTrade events as building blocks
        if (evt.Type != EventType.WhaleTrade) yield break;

        // Extract the trade side from metadata
        TradeSide? side = ExtractSide(evt);
        if (side is null) yield break;

        var key = $"{evt.Exchange}:{evt.Symbol}:{side}";
        var queue = _recent.GetOrAdd(key, _ => new Queue<WhaleSnapshot>());
        var now = evt.DetectedAt;

        lock (queue)
        {
            queue.Enqueue(new WhaleSnapshot(now, evt.NotionalUsd, evt.Price));
            // Drop entries older than the window
            while (queue.Count > 0 && (now - queue.Peek().Timestamp).TotalSeconds > WindowSeconds)
                queue.Dequeue();

            if (queue.Count < MinTradeCount) yield break;
        }

        // Cooldown
        if (_lastFiredAt.TryGetValue(key, out var lastFired) &&
            (now - lastFired).TotalSeconds < CooldownSeconds) yield break;

        // Snapshot the queue to evaluate without holding the lock
        WhaleSnapshot[] snapshot;
        lock (queue) { snapshot = queue.ToArray(); }

        var sizes = snapshot.Select(s => s.Notional).ToArray();
        var min = sizes.Min();
        var max = sizes.Max();
        if (min <= 0) yield break;
        var ratio = max / min;

        // If sizes are too varied, this is NOT a TWAP/iceberg — likely just heavy random flow
        if (ratio > MaxSizeRatio) yield break;

        _lastFiredAt[key] = now;

        var totalNotional = sizes.Sum();
		// Skip patterns below significant size — algorithmic but not institutional
        if (totalNotional < MinTotalNotional)
        {
            // Note: we still update _lastFiredAt above to avoid re-checking same window
            yield break;
        }
        var avgSize = totalNotional / sizes.Length;
        var firstPrice = snapshot.First().Price;
        var lastPrice = snapshot.Last().Price;
        var priceMove = lastPrice - firstPrice;
        var priceMovePct = firstPrice != 0 ? (priceMove / firstPrice) * 100 : 0;

        var directionWord = side == TradeSide.Buy ? "buying" : "selling";

        var exchangeShort = evt.Exchange == "binance_futures" ? "FUT" : "SPOT";
		var title =
		    $"{exchangeShort} {evt.Symbol} TWAP/iceberg {directionWord}: {snapshot.Length} trades of ~${avgSize:N0} " +
			$"in {WindowSeconds}s (total ${totalNotional:N0}, price {priceMove:+0.00;-0.00})";

        var explanation =
            $"Detected an algorithmic execution pattern: {snapshot.Length} {side} orders of similar size " +
            $"(~${avgSize:N0}) on {evt.Symbol} within {WindowSeconds} seconds. " +
            $"This is the typical footprint of a TWAP/VWAP bot slicing a larger order to avoid moving the market. " +
            $"Total notional: ${totalNotional:N0}. Price moved {priceMovePct:F3}% during execution.";

        var metadata = JsonSerializer.Serialize(new
        {
            side = side.ToString(),
            trade_count = snapshot.Length,
            avg_size_usd = avgSize,
            total_notional_usd = totalNotional,
            min_size_usd = min,
            max_size_usd = max,
            size_ratio = ratio,
            window_seconds = WindowSeconds,
            first_price = firstPrice,
            last_price = lastPrice,
            price_move_pct = priceMovePct,
            explanation
        });

        // Severity scales with notional
        var severity = totalNotional switch
        {
            >= 500_000m => EventSeverity.Critical,
            >= 100_000m => EventSeverity.High,
            _ => EventSeverity.Medium
        };

        yield return new DetectedEvent(
            Exchange: evt.Exchange,
            Symbol: evt.Symbol,
            Type: EventType.TwapPattern,
            Severity: severity,
            Title: title,
            Price: lastPrice,
            NotionalUsd: totalNotional,
            MetadataJson: metadata,
            DetectedAt: now,
            TriggerExternalTradeId: null
        );
    }

    private static TradeSide? ExtractSide(DetectedEvent evt)
    {
        try
        {
            using var doc = JsonDocument.Parse(evt.MetadataJson);
            if (doc.RootElement.TryGetProperty("side", out var sideEl))
            {
                var s = sideEl.GetString();
                if (s == "Buy") return TradeSide.Buy;
                if (s == "Sell") return TradeSide.Sell;
            }
        }
        catch { /* swallow — bad metadata = skip */ }
        return null;
    }

    private readonly record struct WhaleSnapshot(DateTime Timestamp, decimal Notional, decimal Price);
}