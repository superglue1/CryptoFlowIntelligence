using System.Text.Json;
using CFI.Application.Abstractions;
using CFI.Application.DTOs;
using CFI.Domain.Enums;

namespace CFI.Application.Detection;

/// <summary>
/// Detects single trades exceeding the adaptive whale thresholds for their pair.
/// Severity is determined by which threshold tier was breached:
///   QuoteQuantity > Critical → EventSeverity.Critical
///   QuoteQuantity > Medium   → EventSeverity.High
///   QuoteQuantity > Low      → EventSeverity.Medium
///   below Low                → no event
///
/// If no thresholds are configured for the pair yet (e.g., new pair, or initial run),
/// we emit nothing — we'd rather miss events than fire on bogus thresholds.
/// </summary>
public sealed class WhaleTradeDetector : IEventDetector
{
    private readonly IThresholdProvider _thresholdProvider;

    public string Name => "WhaleTrade";

    public WhaleTradeDetector(IThresholdProvider thresholdProvider)
    {
        _thresholdProvider = thresholdProvider;
    }

    public IEnumerable<DetectedEvent> Inspect(TradeTick tick)
    {
        var thresholds = _thresholdProvider.GetThresholds(tick.Exchange, tick.Symbol);
        if (thresholds is null) yield break;

        EventSeverity? severity = tick.QuoteQuantity switch
        {
            var q when q >= thresholds.WhaleCriticalUsd => EventSeverity.Critical,
            var q when q >= thresholds.WhaleMediumUsd => EventSeverity.High,
            var q when q >= thresholds.WhaleLowUsd => EventSeverity.Medium,
            _ => null
        };

        if (severity is null) yield break;

        var exchangeShort = tick.Exchange == "binance_futures" ? "FUT" : "SPOT";
var title = $"{exchangeShort} {tick.Symbol} {tick.Side} ${tick.QuoteQuantity:N0} @ ${tick.Price:N2}";

        var metadata = JsonSerializer.Serialize(new
        {
            quote_quantity = tick.QuoteQuantity,
            quantity = tick.Quantity,
            side = tick.Side.ToString(),
            threshold_low = thresholds.WhaleLowUsd,
            threshold_medium = thresholds.WhaleMediumUsd,
            threshold_critical = thresholds.WhaleCriticalUsd
        });

        yield return new DetectedEvent(
            Exchange: tick.Exchange,
            Symbol: tick.Symbol,
            Type: EventType.WhaleTrade,
            Severity: severity.Value,
            Title: title,
            Price: tick.Price,
            NotionalUsd: tick.QuoteQuantity,
            MetadataJson: metadata,
            DetectedAt: DateTime.UtcNow,
            TriggerExternalTradeId: tick.ExternalTradeId
        );
    }
}