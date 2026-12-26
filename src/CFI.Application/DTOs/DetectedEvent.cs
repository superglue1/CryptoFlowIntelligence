using CFI.Domain.Enums;

namespace CFI.Application.DTOs;

/// <summary>
/// In-memory representation of a detected market event flowing through the pipeline.
/// Will be mapped to MarketEvent entity by the persistence stage.
/// </summary>
public sealed record DetectedEvent(
    string Exchange,
    string Symbol,
    EventType Type,
    EventSeverity Severity,
    string Title,
    decimal Price,
    decimal NotionalUsd,
    string MetadataJson,
    DateTime DetectedAt,
    string? TriggerExternalTradeId
);