using System.Collections.Concurrent;
using System.Text.Json;
using CFI.Application.Abstractions;
using CFI.Application.DTOs;
using CFI.Domain.Enums;

namespace CFI.Application.Detection;

/// <summary>
/// Detects sudden bursts of trading activity per pair.
///
/// For each tick we compare the last 60 seconds of trade count against the
/// trailing baseline (60-1200 sec window, excluding the current minute).
/// A spike fires when:
///   - current_count is at least MinTradesInWindow (avoid noise on dead pairs)
///   - current_count / baseline_avg_per_minute > SpikeRatio
///   - we haven't fired for this pair in CooldownSeconds
///
/// State is kept per (Exchange, Symbol) in memory. Cold-start: detector won't fire
/// for a pair until ~2 minutes of data accumulated (baseline buckets fill up).
/// </summary>
public sealed class VolumeSpikeDetector : IEventDetector
{
    private const int CurrentWindowSeconds = 60;
    private const int BaselineWindowSeconds = 1200;   // 20 minutes
    private const int MinTradesInWindow = 200;        // ignore pairs with low activity
    private const decimal SpikeRatio = 3.0m;          // current must be 3x baseline rate
    private const int CooldownSeconds = 60;

    private readonly ConcurrentDictionary<string, SlidingVolumeWindow> _windows = new();
    private readonly ConcurrentDictionary<string, DateTime> _lastFiredAt = new();

    public string Name => "VolumeSpike";

    public IEnumerable<DetectedEvent> Inspect(TradeTick tick)
    {
        var key = $"{tick.Exchange}:{tick.Symbol}";

        // Update window state for this pair
        var window = _windows.GetOrAdd(key, _ => new SlidingVolumeWindow());
        window.Add(tick.ExecutedAt, tick.QuoteQuantity);

        var now = tick.ExecutedAt;

        // Cooldown check — don't fire repeatedly for the same spike
        if (_lastFiredAt.TryGetValue(key, out var lastFired) &&
            (now - lastFired).TotalSeconds < CooldownSeconds)
        {
            yield break;
        }

        // Current window stats (last 60s)
        var (currentCount, currentVolume, _) = window.GetStats(now, CurrentWindowSeconds);
        if (currentCount < MinTradesInWindow) yield break;

        // Baseline stats (last 1200s including the current 60s — we compute average, current is one minute of it)
        var (baselineCount, baselineVolume, baselineBuckets) = window.GetStats(now, BaselineWindowSeconds);

        // Need enough baseline coverage to be statistically meaningful (at least 5 minutes of buckets)
        if (baselineBuckets < 300) yield break;

        // Average count per 60-second window in the baseline
        var baselineAvgPerMinute = baselineCount * (decimal)CurrentWindowSeconds / baselineBuckets;
        if (baselineAvgPerMinute < 1) yield break;

        var ratio = currentCount / baselineAvgPerMinute;
        if (ratio < SpikeRatio) yield break;

        // Severity scaling
        var severity = ratio switch
        {
            >= 10m => EventSeverity.Critical,
            >= 6m => EventSeverity.High,
            _ => EventSeverity.Medium
        };

        // Mark cooldown
        _lastFiredAt[key] = now;

        var title = $"{tick.Symbol} volume spike: {currentCount} trades in 60s ({ratio:F1}x baseline)";

        var metadata = JsonSerializer.Serialize(new
        {
            current_count = currentCount,
            current_volume_usd = currentVolume,
            baseline_avg_count_per_minute = baselineAvgPerMinute,
            baseline_total_count = baselineCount,
            baseline_buckets = baselineBuckets,
            spike_ratio = ratio
        });

        yield return new DetectedEvent(
            Exchange: tick.Exchange,
            Symbol: tick.Symbol,
            Type: EventType.VolumeSpike,
            Severity: severity,
            Title: title,
            Price: tick.Price,
            NotionalUsd: currentVolume,
            MetadataJson: metadata,
            DetectedAt: now,
            TriggerExternalTradeId: tick.ExternalTradeId
        );
    }
}