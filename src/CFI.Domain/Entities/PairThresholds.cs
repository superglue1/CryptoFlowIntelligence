namespace CFI.Domain.Entities;

/// <summary>
/// Adaptive thresholds for whale-trade detection per (Exchange, Symbol).
/// Recalculated periodically from recent trade history.
/// One row per pair — updated in place via UPSERT, not append-only.
/// </summary>
public class PairThresholds
{
    public long Id { get; set; }

    public string Exchange { get; set; } = null!;
    public string Symbol { get; set; } = null!;

    /// <summary>p95 of QuoteQuantity — "noticeable" trade size (low severity whale).</summary>
    public decimal WhaleLowUsd { get; set; }

    /// <summary>p99 of QuoteQuantity — "real whale" threshold (medium severity).</summary>
    public decimal WhaleMediumUsd { get; set; }

    /// <summary>p999 of QuoteQuantity — extreme outlier (high/critical severity).</summary>
    public decimal WhaleCriticalUsd { get; set; }

    /// <summary>Number of trades used to compute these percentiles. Quality indicator.</summary>
    public long SampleSize { get; set; }

    /// <summary>Time window (in hours) used for the calculation.</summary>
    public int WindowHours { get; set; }

    /// <summary>When this threshold row was last (re)calculated.</summary>
    public DateTime CalculatedAt { get; set; }
}