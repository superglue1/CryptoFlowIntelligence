namespace CFI.Domain.Entities;

/// <summary>
/// Single LuxAlgo indicator event received via TradingView webhook.
/// Each row = one alert() invocation from S&O / PAC / OSC indicator on a specific timeframe.
/// Multiple events arrive per bar — confluence is computed by SignalEvaluator on top.
/// </summary>
public class LuxAlgoSignal
{
    public long Id { get; set; }

    /// <summary>Trading pair from TradingView, e.g. "BTCUSDT.P" (perpetual).</summary>
    public string Symbol { get; set; } = null!;

    /// <summary>Timeframe in minutes as TradingView passes it: "60" = 1h, "240" = 4h, "15" = 15m.</summary>
    public string Tf { get; set; } = null!;

    /// <summary>Source indicator: "SO" (Signals & Overlays), "PAC" (Price Action Concepts), "OSC" (Oscillator Matrix).</summary>
    public string Indicator { get; set; } = null!;

    /// <summary>
    /// Specific event identifier, e.g. "bullish_confirmation_plus", "bullish_choch_plus",
    /// "money_flow_cross_above_50", "smart_trail_flip_bullish".
    /// Stored as string (not enum) because the set is open and grows as we add new alerts.
    /// </summary>
    public string EventType { get; set; } = null!;

    /// <summary>Bar close time in UTC. Critical for deduplication and ordering.</summary>
    public DateTime BarTime { get; set; }

    /// <summary>Price at the moment the event fired (typically bar close).</summary>
    public decimal Price { get; set; }

    /// <summary>
    /// JSONB metadata specific to event type:
    /// - For OB events: { "ob_volume": 6714, "share_of_total_pct": 31, "buy_volume_pct": 65, ... }
    /// - For Smart Trail: { "level": 81780.5 }
    /// - For Money Flow: { "value": 45, "threshold": 50 }
    /// Empty {} when no extra context.
    /// </summary>
    public string MetadataJson { get; set; } = "{}";

    /// <summary>
    /// Original alert message text from LuxAlgo / TradingView, for debugging and audit trail.
    /// E.g. "BTCUSDT.P: Bullish+ Confirmation".
    /// </summary>
    public string? RawMessage { get; set; }

    /// <summary>When our backend received the webhook (server time).</summary>
    public DateTime ReceivedAt { get; set; }
}
