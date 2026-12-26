using System.Collections.Concurrent;
using System.Text.Json;
using CFI.Application.Abstractions;
using CFI.Application.DTOs;
using CFI.Domain.Enums;

namespace CFI.Application.Detection;

/// <summary>
/// Detects coordinated multi-asset flow: heavy whale activity in the same direction
/// across 3+ different pairs within a short window.
///
/// Example pattern: BTC sell, ETH sell, SOL sell, BNB sell — all within 5 seconds.
/// This is the "risk-off" signature of a large player de-risking across the portfolio.
/// </summary>
public sealed class CoordinatedFlowDetector : IEventDetector
{
    private const int WindowSeconds = 5;
    private const int MinDistinctSymbols = 3;
    private const decimal MinTotalNotional = 200_000m;
    private const int CooldownSeconds = 60;

    private readonly object _lock = new();
    private readonly Queue<EventSnapshot> _recent = new();

    private DateTime _lastFiredBuyAt = DateTime.MinValue;
    private DateTime _lastFiredSellAt = DateTime.MinValue;

    public string Name => "CoordinatedFlow";

    public IEnumerable<DetectedEvent> Inspect(TradeTick tick) => Enumerable.Empty<DetectedEvent>();

    public IEnumerable<DetectedEvent> InspectEvent(DetectedEvent evt)
    {
        if (evt.Type != EventType.WhaleTrade) yield break;
        var side = ExtractSide(evt);
        if (side is null) yield break;

        var now = evt.DetectedAt;
        EventSnapshot[] snapshot;

        lock (_lock)
        {
            _recent.Enqueue(new EventSnapshot(now, evt.Symbol, side.Value, evt.NotionalUsd));

            while (_recent.Count > 0 && (now - _recent.Peek().Timestamp).TotalSeconds > WindowSeconds)
                _recent.Dequeue();

            snapshot = _recent.ToArray();
        }

        // Filter by side and check
        var sameSide = snapshot.Where(s => s.Side == side.Value).ToArray();
        var distinctSymbols = sameSide.Select(s => s.Symbol).Distinct().ToArray();

        if (distinctSymbols.Length < MinDistinctSymbols) yield break;

        var totalNotional = sameSide.Sum(s => s.Notional);
        if (totalNotional < MinTotalNotional) yield break;

        // Per-side cooldown
        var lastFired = side == TradeSide.Buy ? _lastFiredBuyAt : _lastFiredSellAt;
        if ((now - lastFired).TotalSeconds < CooldownSeconds) yield break;
        if (side == TradeSide.Buy) _lastFiredBuyAt = now;
        else _lastFiredSellAt = now;

        // Group by symbol for the report
        var bySymbol = sameSide
            .GroupBy(s => s.Symbol)
            .Select(g => new { Symbol = g.Key, Count = g.Count(), Total = g.Sum(x => x.Notional) })
            .OrderByDescending(x => x.Total)
            .ToArray();

        var symbolList = string.Join(", ", bySymbol.Select(b => b.Symbol));
        var directionWord = side == TradeSide.Buy ? "BUY" : "SELL";
        var contextWord = side == TradeSide.Buy ? "risk-on / accumulation" : "risk-off / de-risking";

        var title =
            $"Coordinated {directionWord} across {distinctSymbols.Length} pairs " +
            $"({symbolList}) — total ${totalNotional:N0} in {WindowSeconds}s";

        var perSymbolDescription = string.Join("; ",
            bySymbol.Select(b => $"{b.Symbol} ${b.Total:N0} ({b.Count} trades)"));

        var explanation =
            $"Multiple whale-sized {side} orders hit different pairs within {WindowSeconds} seconds: " +
            $"{perSymbolDescription}. " +
            $"This is the signature of a {contextWord} move by a large player — " +
            $"reducing or building exposure across the portfolio simultaneously rather than on a single asset. " +
            $"In TradingView this typically looks like a small synchronous move on multiple charts, " +
            $"but the underlying flow is coordinated.";

        var metadata = JsonSerializer.Serialize(new
        {
            side = side.ToString(),
            distinct_symbols = distinctSymbols,
            symbol_count = distinctSymbols.Length,
            total_notional_usd = totalNotional,
            window_seconds = WindowSeconds,
            per_symbol = bySymbol.Select(b => new { symbol = b.Symbol, count = b.Count, total_usd = b.Total }),
            explanation
        });

        var severity = totalNotional switch
        {
            >= 1_000_000m => EventSeverity.Critical,
            >= 250_000m => EventSeverity.High,
            _ => EventSeverity.Medium
        };

        yield return new DetectedEvent(
            Exchange: evt.Exchange,
            Symbol: "MULTI",
            Type: EventType.CoordinatedFlow,
            Severity: severity,
            Title: title,
            Price: 0,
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
        catch { }
        return null;
    }

    private readonly record struct EventSnapshot(DateTime Timestamp, string Symbol, TradeSide Side, decimal Notional);
}