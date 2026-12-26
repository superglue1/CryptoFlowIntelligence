using CFI.Domain.Enums;

namespace CFI.Domain.Entities;

/// <summary>
/// Single executed trade from any exchange.
/// One row per market trade — high write volume entity.
/// </summary>
public class Trade
{
    public long Id { get; set; }

    /// <summary>Source exchange identifier (e.g., "binance"). Future-proof for multi-exchange.</summary>
    public string Exchange { get; set; } = null!;

    /// <summary>Trading pair symbol, normalized to uppercase (e.g., "BTCUSDT").</summary>
    public string Symbol { get; set; } = null!;

    /// <summary>Exchange-specific trade ID (string for portability across exchanges).</summary>
    public string ExternalTradeId { get; set; } = null!;

    public decimal Price { get; set; }
    public decimal Quantity { get; set; }

    /// <summary>Quote currency notional = Price × Quantity. Cached to avoid recomputation in queries.</summary>
    public decimal QuoteQuantity { get; set; }

    public TradeSide Side { get; set; }

    /// <summary>Trade timestamp from exchange (NOT our ingestion time).</summary>
    public DateTime ExecutedAt { get; set; }

    /// <summary>When we received and persisted this trade. Used for ingestion latency monitoring.</summary>
    public DateTime IngestedAt { get; set; }
}
