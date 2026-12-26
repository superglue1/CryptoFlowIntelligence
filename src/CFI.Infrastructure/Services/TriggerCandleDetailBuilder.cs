using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CFI.Infrastructure.Services;

/// <summary>
/// Собирает TriggerCandleDetail из БД:
///   - OHLC внутри окна свечи (по raw trades если есть, иначе из hourly_summary)
///   - Buy/Sell volume в свече
///   - События LuxAlgo с BarTime == BarStart этой свечи
///   - Whale events за окно свечи
///   - Классификация формы свечи
/// </summary>
public sealed class TriggerCandleDetailBuilder : ITriggerCandleDetailBuilder
{
    private const int EVT_WHALE_TRADE = 1;

    private readonly CfiDbContext _db;

    public TriggerCandleDetailBuilder(CfiDbContext db)
    {
        _db = db;
    }

    public async Task<TriggerCandleDetail?> BuildAsync(
        LuxAlgoSignal triggerSignal,
        int candleHours,
        CancellationToken ct = default)
    {
        var barStart = triggerSignal.BarTime;
        var barEnd = barStart.AddHours(candleHours);
        var binanceSymbol = triggerSignal.Symbol.ToUpperInvariant().Replace(".P", "");

        // 1. OHLC + volume из raw trades
        var ohlc = await TryLoadOhlcFromTradesAsync(binanceSymbol, barStart, barEnd, ct);
        if (ohlc is null)
        {
            // Fallback на hourly_summaries (если для 1h окна) — для 4h тут мерджить пришлось бы, но раз
            // raw trades нет — значит ретеншн уже всё удалил, и для 4h окна детальной свечи нет.
            ohlc = await TryLoadOhlcFromHourlySummariesAsync(binanceSymbol, barStart, barEnd, ct);
            if (ohlc is null)
                return null;
        }

        // 2. События LuxAlgo с BarTime == barStart на этом таймфрейме
        var tf = candleHours == 4 ? "240" : "60";
        var eventsInBar = await _db.LuxAlgoSignals
            .Where(s => s.Symbol == triggerSignal.Symbol
                     && s.Tf == tf
                     && s.BarTime == barStart)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var eventDtos = eventsInBar.Select(s => ToDto(s, now)).ToList();

        // 3. Whale events за окно свечи
        var whales = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && (int)e.Type == EVT_WHALE_TRADE
                     && (int)e.Severity >= 3
                     && e.DetectedAt >= barStart
                     && e.DetectedAt <= barEnd)
            .OrderByDescending(e => e.NotionalUsd)
            .Take(5)
            .Select(e => new { e.DetectedAt, e.Exchange, e.Title, e.Price, e.NotionalUsd, e.Severity })
            .ToListAsync(ct);

        var whalesInBar = whales.Select(e => new WhaleTradeDetail(
            MinutesAgo: (int)(barEnd - e.DetectedAt).TotalMinutes,
            Exchange: e.Exchange,
            Side: ExtractSideFromTitle(e.Title),
            Price: e.Price,
            NotionalUsd: e.NotionalUsd,
            Severity: e.Severity.ToString()
        )).ToList();

        // 4. Классификация формы свечи
        var priceShape = ClassifyCandleShape(ohlc.Open, ohlc.High, ohlc.Low, ohlc.Close);

        return new TriggerCandleDetail(
            BarStart: barStart,
            BarEnd: barEnd,
            Open: ohlc.Open,
            High: ohlc.High,
            Low: ohlc.Low,
            Close: ohlc.Close,
            TotalTrades: ohlc.TotalTrades,
            BuyVolumeUsd: ohlc.BuyVolumeUsd,
            SellVolumeUsd: ohlc.SellVolumeUsd,
            NetFlowUsd: ohlc.BuyVolumeUsd - ohlc.SellVolumeUsd,
            EventsInBar: eventDtos,
            WhalesInBar: whalesInBar,
            PriceShape: priceShape
        );
    }

    // ====================================================================
    // Источники OHLC
    // ====================================================================

    private sealed class OhlcResult
    {
        public decimal Open { get; set; }
        public decimal High { get; set; }
        public decimal Low { get; set; }
        public decimal Close { get; set; }
        public int TotalTrades { get; set; }
        public decimal BuyVolumeUsd { get; set; }
        public decimal SellVolumeUsd { get; set; }
    }

    private async Task<OhlcResult?> TryLoadOhlcFromTradesAsync(
        string binanceSymbol, DateTime barStart, DateTime barEnd, CancellationToken ct)
    {
        var first = await _db.Trades
            .Where(t => t.Symbol == binanceSymbol
                     && t.Exchange == "binance_futures"
                     && t.ExecutedAt >= barStart
                     && t.ExecutedAt < barEnd
                     && t.Price > 0)
            .OrderBy(t => t.ExecutedAt)
            .Select(t => t.Price)
            .FirstOrDefaultAsync(ct);

        if (first == 0m) return null;

        var last = await _db.Trades
            .Where(t => t.Symbol == binanceSymbol
                     && t.Exchange == "binance_futures"
                     && t.ExecutedAt >= barStart
                     && t.ExecutedAt < barEnd
                     && t.Price > 0)
            .OrderByDescending(t => t.ExecutedAt)
            .Select(t => t.Price)
            .FirstOrDefaultAsync(ct);

        var stats = await _db.Trades
            .Where(t => t.Symbol == binanceSymbol
                     && t.Exchange == "binance_futures"
                     && t.ExecutedAt >= barStart
                     && t.ExecutedAt < barEnd
                     && t.Price > 0)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                High = g.Max(t => t.Price),
                Low = g.Min(t => t.Price),
                Count = g.Count(),
                BuyVol = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity),
                SellVol = g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity)
            })
            .FirstOrDefaultAsync(ct);

        if (stats is null) return null;

        return new OhlcResult
        {
            Open = first,
            High = stats.High,
            Low = stats.Low,
            Close = last,
            TotalTrades = stats.Count,
            BuyVolumeUsd = stats.BuyVol,
            SellVolumeUsd = stats.SellVol
        };
    }

    private async Task<OhlcResult?> TryLoadOhlcFromHourlySummariesAsync(
        string binanceSymbol, DateTime barStart, DateTime barEnd, CancellationToken ct)
    {
        var hours = await _db.HourlySummaries
            .Where(h => h.Symbol == binanceSymbol
                     && h.Exchange == "binance_futures"
                     && h.HourBucket >= barStart
                     && h.HourBucket < barEnd
                     && h.MaxPrice > 0)
            .OrderBy(h => h.HourBucket)
            .ToListAsync(ct);

        if (hours.Count == 0) return null;

        return new OhlcResult
        {
            // Грубое приближение Open/Close: LastPrice предыдущего часа неизвестен, поэтому Open ≈ MinPrice первого часа
            Open = hours.First().MinPrice,
            High = hours.Max(h => h.MaxPrice),
            Low = hours.Min(h => h.MinPrice),
            Close = hours.Last().LastPrice,
            TotalTrades = hours.Sum(h => h.TradeCount),
            BuyVolumeUsd = hours.Sum(h => h.BuyVolumeUsd),
            SellVolumeUsd = hours.Sum(h => h.SellVolumeUsd)
        };
    }

    // ====================================================================
    // Helpers
    // ====================================================================

    private static string ClassifyCandleShape(decimal open, decimal high, decimal low, decimal close)
    {
        var range = high - low;
        if (range <= 0) return "narrow_range";

        var body = Math.Abs(close - open);
        var bodyPct = body / range;
        var upperWick = high - Math.Max(open, close);
        var lowerWick = Math.Min(open, close) - low;
        var upperWickPct = upperWick / range;
        var lowerWickPct = lowerWick / range;

        // Долгие фитили (50%+ диапазона)
        if (upperWickPct >= 0.5m && bodyPct < 0.3m) return "long_upper_wick";
        if (lowerWickPct >= 0.5m && bodyPct < 0.3m) return "long_lower_wick";

        // Doji
        if (bodyPct < 0.1m) return "doji";

        // Широкий диапазон с большим телом
        if (bodyPct >= 0.7m)
        {
            return close > open ? "wide_range_bullish" : "wide_range_bearish";
        }

        // Engulfing условия упрощены — мы не знаем предыдущей свечи здесь
        return close > open ? "bullish_normal" : "bearish_normal";
    }

    private static string ExtractSideFromTitle(string title)
    {
        if (title.Contains(" Sell ", StringComparison.OrdinalIgnoreCase)) return "Sell";
        if (title.Contains(" Buy ", StringComparison.OrdinalIgnoreCase)) return "Buy";
        return "Unknown";
    }

    private static LuxAlgoSignalDto ToDto(LuxAlgoSignal s, DateTime now)
    {
        var levels = CFI.Application.Services.RawMessageParser.TryParseLevels(s.EventType, s.Price);
        var rawBrackets = CFI.Application.Services.RawMessageParser.ExtractRawBracketContent(s.EventType);
        var minutesAgo = (int)(now - s.BarTime).TotalMinutes;

        return new LuxAlgoSignalDto(
            BarTime: s.BarTime,
            Tf: s.Tf,
            Indicator: s.Indicator,
            EventType: CFI.Application.Services.RawMessageParser.NormalizeEventType(s.EventType, s.Price),
            Price: s.Price,
            LevelLow: levels?.Low,
            LevelHigh: levels?.High,
            RawBracketContent: rawBrackets,
            MinutesAgo: minutesAgo
        );
    }
}
