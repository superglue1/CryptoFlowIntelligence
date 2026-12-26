using System.Collections.Concurrent;
using System.Text.Json;
using CFI.Application.Abstractions;
using CFI.Application.DTOs;
using CFI.Domain.Enums;

namespace CFI.Application.Detection;

/// <summary>
/// Detects accumulation (smart-money buying near a local low) and
/// distribution (smart-money selling near a local high) patterns.
///
/// FIXED ARCHITECTURE:
///   - Every tick (any size) → check pattern, possibly emit signal
///   - Tick >= MinTradeSize → ALSO add to tracker
/// 
/// This way the detector evaluates the pattern on every price change,
/// not only when a large trade arrives. The pattern can fire from
/// accumulated history even when current trades are small.
/// </summary>
public sealed class AccumulationDistributionDetector : IEventDetector
{
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromMinutes(30);
    private const decimal MinTradeSize = 200_000m;
    private const decimal MinTotalNotional = 1_000_000m;
    private const int MinDominantTradeCount = 3;
    private const decimal MinBiasRatio = 2.5m;
    private const decimal MaxDistanceFromExtremePct = 0.3m;
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(15);
    private const decimal TargetMovePctMin = 0.4m;
    private const decimal TargetMovePctMax = 0.8m;

    private readonly ConcurrentDictionary<string, PriceLevelTracker> _trackers = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastFiredAt = new();

    public string Name => "AccumulationDistribution";

    public IEnumerable<DetectedEvent> Inspect(TradeTick tick)
    {
        var key = $"{tick.Exchange}:{tick.Symbol}";

        // Step 1: if this is a large trade, add it to tracker history
        if (tick.QuoteQuantity >= MinTradeSize)
        {
            var t = _trackers.GetOrAdd(key, _ => new PriceLevelTracker(RetentionWindow));
            t.Add(tick.ExecutedAt, tick.Price, tick.QuoteQuantity, tick.Side);
        }

        // Step 2: ALWAYS check pattern (small ticks too — they update current price)
        if (!_trackers.TryGetValue(key, out var tracker)) yield break;

        // Cooldown check
        if (_lastFiredAt.TryGetValue(key, out var lastFired) &&
            (tick.ExecutedAt - lastFired) < Cooldown)
        {
            yield break;
        }

        var snapshot = tracker.GetSnapshot();
        if (snapshot.Length < MinDominantTradeCount * 2) yield break;

        var buys = snapshot.Where(s => s.Side == TradeSide.Buy).ToArray();
        var sells = snapshot.Where(s => s.Side == TradeSide.Sell).ToArray();
        var buyVolume = buys.Sum(s => s.NotionalUsd);
        var sellVolume = sells.Sum(s => s.NotionalUsd);
        var localLow = snapshot.Min(s => s.Price);
		var localHigh = snapshot.Max(s => s.Price);
		var currentPrice = tick.Price;
		
		// Defensive checks: skip if any price is non-positive (corrupted/early data)
		if (localLow <= 0 || localHigh <= 0 || currentPrice <= 0) yield break;
		var range = localHigh - localLow;

// Skip if range too small (sideways) — no meaningful low/high to test
if (range / currentPrice < 0.001m) yield break;

        var accumulationSignal = TryDetectAccumulation(
            buys, sells, buyVolume, sellVolume, currentPrice, localLow, tick);
        if (accumulationSignal is not null)
        {
            _lastFiredAt[key] = tick.ExecutedAt;
            yield return accumulationSignal;
            yield break;
        }

        var distributionSignal = TryDetectDistribution(
            buys, sells, buyVolume, sellVolume, currentPrice, localHigh, tick);
        if (distributionSignal is not null)
        {
            _lastFiredAt[key] = tick.ExecutedAt;
            yield return distributionSignal;
        }
    }

    private DetectedEvent? TryDetectAccumulation(
        PriceLevelTracker.TradeSnapshot[] buys,
        PriceLevelTracker.TradeSnapshot[] sells,
        decimal buyVolume,
        decimal sellVolume,
        decimal currentPrice,
        decimal localLow,
        TradeTick tick)
    {
        if (buys.Length < MinDominantTradeCount) return null;
        if (buyVolume < MinTotalNotional) return null;
        if (sellVolume > 0 && buyVolume / sellVolume < MinBiasRatio) return null;
        if (sellVolume == 0 && buyVolume < MinTotalNotional) return null;

        var distanceFromLowPct = (currentPrice - localLow) / localLow * 100m;
        if (distanceFromLowPct > MaxDistanceFromExtremePct) return null;

        var avgBuySize = buyVolume / buys.Length;
        var targetMin = currentPrice * (1 + TargetMovePctMin / 100m);
        var targetMax = currentPrice * (1 + TargetMovePctMax / 100m);

        var exchangeShort = tick.Exchange == "binance_futures" ? "FUT" : "SPOT";
        var biasRatio = sellVolume > 0 ? buyVolume / sellVolume : 999m;

        var title =
            $"🟢 ACCUMULATION {exchangeShort} {tick.Symbol}: " +
            $"${buyVolume:N0} accumulated near ${localLow:N2}";

        var explanation =
            $"Smart-money accumulation detected on {tick.Symbol} ({exchangeShort}). " +
            $"{buys.Length} large buy orders averaging ${avgBuySize:N0} pushed ${buyVolume:N0} into the asset " +
            $"while only ${sellVolume:N0} was sold ({biasRatio:F1}x buy bias). " +
            $"Price is currently within {distanceFromLowPct:F2}% of the local low at ${localLow:N2}, " +
            $"suggesting buyers are absorbing supply at this level. " +
            $"This is the typical signature of a large player building a position before a markup phase. " +
            $"Conservative target zone: ${targetMin:N2} to ${targetMax:N2} (+{TargetMovePctMin:F1}% to +{TargetMovePctMax:F1}%).";

        var metadata = JsonSerializer.Serialize(new
        {
            buy_count = buys.Length,
            sell_count = sells.Length,
            buy_volume_usd = buyVolume,
            sell_volume_usd = sellVolume,
            buy_bias_ratio = biasRatio,
            avg_buy_size_usd = avgBuySize,
            local_low = localLow,
            current_price = currentPrice,
            distance_from_low_pct = distanceFromLowPct,
            target_min = targetMin,
            target_max = targetMax,
            window_minutes = RetentionWindow.TotalMinutes,
            explanation
        });

        var severity = buyVolume switch
        {
            >= 5_000_000m => EventSeverity.Critical,
            >= 2_500_000m => EventSeverity.High,
            _ => EventSeverity.Medium
        };

        return new DetectedEvent(
            Exchange: tick.Exchange,
            Symbol: tick.Symbol,
            Type: EventType.AccumulationSignal,
            Severity: severity,
            Title: title,
            Price: currentPrice,
            NotionalUsd: buyVolume,
            MetadataJson: metadata,
            DetectedAt: tick.ExecutedAt,
            TriggerExternalTradeId: tick.ExternalTradeId
        );
    }

    private DetectedEvent? TryDetectDistribution(
        PriceLevelTracker.TradeSnapshot[] buys,
        PriceLevelTracker.TradeSnapshot[] sells,
        decimal buyVolume,
        decimal sellVolume,
        decimal currentPrice,
        decimal localHigh,
        TradeTick tick)
    {
        if (sells.Length < MinDominantTradeCount) return null;
        if (sellVolume < MinTotalNotional) return null;
        if (buyVolume > 0 && sellVolume / buyVolume < MinBiasRatio) return null;
        if (buyVolume == 0 && sellVolume < MinTotalNotional) return null;

        var distanceFromHighPct = (localHigh - currentPrice) / localHigh * 100m;
        if (distanceFromHighPct > MaxDistanceFromExtremePct) return null;

        var avgSellSize = sellVolume / sells.Length;
        var targetMin = currentPrice * (1 - TargetMovePctMax / 100m);
        var targetMax = currentPrice * (1 - TargetMovePctMin / 100m);

        var exchangeShort = tick.Exchange == "binance_futures" ? "FUT" : "SPOT";
        var biasRatio = buyVolume > 0 ? sellVolume / buyVolume : 999m;

        var title =
            $"🔴 DISTRIBUTION {exchangeShort} {tick.Symbol}: " +
            $"${sellVolume:N0} distributed near ${localHigh:N2}";

        var explanation =
            $"Smart-money distribution detected on {tick.Symbol} ({exchangeShort}). " +
            $"{sells.Length} large sell orders averaging ${avgSellSize:N0} unloaded ${sellVolume:N0} from the asset " +
            $"while only ${buyVolume:N0} was bought ({biasRatio:F1}x sell bias). " +
            $"Price is currently within {distanceFromHighPct:F2}% of the local high at ${localHigh:N2}, " +
            $"suggesting sellers are unloading supply at this level. " +
            $"This is the typical signature of a large player exiting a position before a markdown phase. " +
            $"Conservative target zone: ${targetMin:N2} to ${targetMax:N2} ({-TargetMovePctMax:F1}% to {-TargetMovePctMin:F1}%).";

        var metadata = JsonSerializer.Serialize(new
        {
            sell_count = sells.Length,
            buy_count = buys.Length,
            sell_volume_usd = sellVolume,
            buy_volume_usd = buyVolume,
            sell_bias_ratio = biasRatio,
            avg_sell_size_usd = avgSellSize,
            local_high = localHigh,
            current_price = currentPrice,
            distance_from_high_pct = distanceFromHighPct,
            target_min = targetMin,
            target_max = targetMax,
            window_minutes = RetentionWindow.TotalMinutes,
            explanation
        });

        var severity = sellVolume switch
        {
            >= 5_000_000m => EventSeverity.Critical,
            >= 2_500_000m => EventSeverity.High,
            _ => EventSeverity.Medium
        };

        return new DetectedEvent(
            Exchange: tick.Exchange,
            Symbol: tick.Symbol,
            Type: EventType.DistributionSignal,
            Severity: severity,
            Title: title,
            Price: currentPrice,
            NotionalUsd: sellVolume,
            MetadataJson: metadata,
            DetectedAt: tick.ExecutedAt,
            TriggerExternalTradeId: tick.ExternalTradeId
        );
    }
}