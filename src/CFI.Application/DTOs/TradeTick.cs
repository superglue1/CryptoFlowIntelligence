using CFI.Domain.Enums;

namespace CFI.Application.DTOs;

/// <summary>
/// In-memory trade representation flowing through the pipeline.
/// Distinct from Trade entity - no Id, no IngestedAt set yet, no DB concerns.
/// Record struct for low GC pressure on hot path.
/// </summary>
public readonly record struct TradeTick(
    string Exchange,
    string Symbol,
    string ExternalTradeId,
    decimal Price,
    decimal Quantity,
    decimal QuoteQuantity,
    TradeSide Side,
    DateTime ExecutedAt
);
