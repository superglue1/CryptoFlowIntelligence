using CFI.Domain.Enums;

namespace CFI.Domain.Entities;

/// <summary>
/// A detected anomaly event. Lower volume than Trade, higher value per row.
/// </summary>
public class MarketEvent
{
    public long Id { get; set; }
    public string Exchange { get; set; } = null!;
    public string Symbol { get; set; } = null!;
    public EventType Type { get; set; }
    public EventSeverity Severity { get; set; }

    /// <summary>Free-form event description for UI display.</summary>
    public string Title { get; set; } = null!;

    /// <summary>Trigger price at moment of detection.</summary>
    public decimal Price { get; set; }

    /// <summary>Notional USD value of the trigger.</summary>
    public decimal NotionalUsd { get; set; }

    /// <summary>JSON metadata specific to event type. Stored as jsonb in Postgres.</summary>
    public string MetadataJson { get; set; } = "{}";

    public DateTime DetectedAt { get; set; }

    /// <summary>FK to triggering Trade (nullable - volume spikes aggregate multiple trades).</summary>
    public long? TriggerTradeId { get; set; }
}
