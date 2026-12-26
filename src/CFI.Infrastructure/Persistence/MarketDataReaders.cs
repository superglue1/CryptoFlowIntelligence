using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CFI.Infrastructure.Persistence;

/// <summary>
/// EF Core реализация ILuxAlgoSignalReader.
/// </summary>
public sealed class EfLuxAlgoSignalReader : ILuxAlgoSignalReader
{
    private readonly CfiDbContext _db;

    public EfLuxAlgoSignalReader(CfiDbContext db)
    {
        _db = db;
    }

    public async Task<List<LuxAlgoSignal>> GetRecentSignalsAsync(
        string symbol, string tf, DateTime since, int limit, CancellationToken ct = default)
    {
        return await _db.Set<LuxAlgoSignal>()
            .Where(s => s.Symbol == symbol && s.Tf == tf && s.BarTime >= since)
            .OrderByDescending(s => s.BarTime)
            .Take(limit)
            .ToListAsync(ct);
    }
}

/// <summary>
/// EF Core реализация IBinanceFlowReader.
///
/// Окно [since, until]:
///   - until = null → читаем до "сейчас" (стандарт для real-time)
///   - until != null → читаем до указанного момента (для historical replay)
///
/// Если until > 1.5 часов от since — читаем из hourly_summaries (быстро).
/// Иначе из trades (свежие данные).
/// </summary>
public sealed class EfBinanceFlowReader : IBinanceFlowReader
{
    private const int EVT_WHALE_TRADE = 1;
    private const int EVT_TWAP_PATTERN = 10;
    private const int EVT_COORDINATED_FLOW = 11;
    private const int EVT_ACCUMULATION = 20;
    private const int EVT_DISTRIBUTION = 21;

    private readonly CfiDbContext _db;

    public EfBinanceFlowReader(CfiDbContext db)
    {
        _db = db;
    }

    public async Task<BinanceFlowSummary?> GetSummaryAsync(
        string symbol,
        DateTime since,
        DateTime? until = null,
        CancellationToken ct = default)
    {
        var symbolUpper = symbol.ToUpperInvariant();
        var binanceSymbol = symbolUpper.Replace(".P", "");

        // Эффективный конец окна: либо явный until, либо сейчас
        var effectiveUntil = until ?? DateTime.UtcNow;
        var windowHours = (effectiveUntil - since).TotalHours;

        decimal? spotNet = null, futNet = null;
        decimal? spotPrice = null, futPrice = null;

        // Решение: trades или hourly_summaries.
        // Trades используем для свежих окон (где hourly_summaries может ещё не быть)
        // Hourly_summaries для дальних окон — быстрее
        var useTrades = windowHours <= 1.5;

        if (useTrades)
        {
            var raw = await _db.Trades
                .Where(t => t.Symbol == binanceSymbol
                         && t.ExecutedAt > since
                         && t.ExecutedAt <= effectiveUntil)
                .GroupBy(t => t.Exchange)
                .Select(g => new
                {
                    Exchange = g.Key,
                    BuyVolume = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity),
                    SellVolume = g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity),
                    LastPrice = g.OrderByDescending(t => t.ExecutedAt).First().Price
                })
                .ToListAsync(ct);

            foreach (var nf in raw)
            {
                var net = nf.BuyVolume - nf.SellVolume;
                if (nf.Exchange == "binance") { spotNet = net; spotPrice = nf.LastPrice; }
                else if (nf.Exchange == "binance_futures") { futNet = net; futPrice = nf.LastPrice; }
            }
        }
        else
        {
            // Hourly_summaries для дальних окон
            var agg = await _db.HourlySummaries
                .Where(h => h.Symbol == binanceSymbol
                         && h.HourBucket >= since
                         && h.HourBucket < effectiveUntil)
                .GroupBy(h => h.Exchange)
                .Select(g => new
                {
                    Exchange = g.Key,
                    NetFlow = g.Sum(h => h.NetFlowUsd),
                    LastPrice = g.OrderByDescending(h => h.HourBucket).First().LastPrice
                })
                .ToListAsync(ct);

            foreach (var nf in agg)
            {
                if (nf.Exchange == "binance") { spotNet = nf.NetFlow; spotPrice = nf.LastPrice; }
                else if (nf.Exchange == "binance_futures") { futNet = nf.NetFlow; futPrice = nf.LastPrice; }
            }

            // Дополним свежим (если until = сейчас и окно не покрывает текущий час)
            if (until is null)
            {
                var now = DateTime.UtcNow;
                var currentHourStart = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
                if (since < currentHourStart)
                {
                    var cur = await _db.Trades
                        .Where(t => t.Symbol == binanceSymbol && t.ExecutedAt >= currentHourStart)
                        .GroupBy(t => t.Exchange)
                        .Select(g => new
                        {
                            Exchange = g.Key,
                            Net = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity)
                                - g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity)
                        })
                        .ToListAsync(ct);

                    foreach (var nf in cur)
                    {
                        if (nf.Exchange == "binance") spotNet = (spotNet ?? 0) + nf.Net;
                        else if (nf.Exchange == "binance_futures") futNet = (futNet ?? 0) + nf.Net;
                    }
                }
            }
        }

        decimal? premiumPct = null;
        if (spotPrice.HasValue && futPrice.HasValue && futPrice.Value > 0)
        {
            premiumPct = ((spotPrice.Value - futPrice.Value) / futPrice.Value) * 100m;
        }

        // ---- Counters (теперь тоже с until) ----
        var whaleCount = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && (int)e.Type == EVT_WHALE_TRADE
                     && (int)e.Severity >= 3
                     && e.DetectedAt > since
                     && e.DetectedAt <= effectiveUntil)
            .CountAsync(ct);

        var coordinatedCount = await _db.Events
            .Where(e => (int)e.Type == EVT_COORDINATED_FLOW
                     && e.DetectedAt > since
                     && e.DetectedAt <= effectiveUntil
                     && e.Title.Contains(binanceSymbol))
            .CountAsync(ct);

        var smartMoneyCount = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && ((int)e.Type == EVT_ACCUMULATION || (int)e.Type == EVT_DISTRIBUTION)
                     && e.DetectedAt > since
                     && e.DetectedAt <= effectiveUntil)
            .CountAsync(ct);

        // ---- ДЕТАЛИ (Шаг 8) — все с until ----

        var largeWhalesRaw = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && (int)e.Type == EVT_WHALE_TRADE
                     && e.DetectedAt > since
                     && e.DetectedAt <= effectiveUntil)
            .OrderByDescending(e => e.NotionalUsd)
            .Take(10)
            .Select(e => new { e.DetectedAt, e.Exchange, e.Title, e.Price, e.NotionalUsd, e.Severity })
            .ToListAsync(ct);

        var recentLargeWhales = largeWhalesRaw.Select(e => new WhaleTradeDetail(
            MinutesAgo: (int)(effectiveUntil - e.DetectedAt).TotalMinutes,
            Exchange: e.Exchange,
            Side: ExtractSideFromTitle(e.Title),
            Price: e.Price,
            NotionalUsd: e.NotionalUsd,
            Severity: e.Severity.ToString()
        )).ToList();

        var coordinatedRaw = await _db.Events
            .Where(e => (int)e.Type == EVT_COORDINATED_FLOW
                     && e.DetectedAt > since
                     && e.DetectedAt <= effectiveUntil
                     && e.Title.Contains(binanceSymbol))
            .OrderByDescending(e => e.DetectedAt)
            .Take(5)
            .Select(e => new { e.DetectedAt, e.Title, e.NotionalUsd })
            .ToListAsync(ct);

        var recentCoordinated = coordinatedRaw.Select(e => new CoordinatedFlowDetail(
            MinutesAgo: (int)(effectiveUntil - e.DetectedAt).TotalMinutes,
            Direction: ExtractCoordinatedDirection(e.Title),
            PairsCount: ExtractPairsCount(e.Title),
            TotalNotionalUsd: e.NotionalUsd,
            Title: e.Title
        )).ToList();

        var twapRaw = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && (int)e.Type == EVT_TWAP_PATTERN
                     && e.DetectedAt > since
                     && e.DetectedAt <= effectiveUntil)
            .OrderByDescending(e => e.DetectedAt)
            .Take(5)
            .Select(e => new { e.DetectedAt, e.Title, e.NotionalUsd })
            .ToListAsync(ct);

        var recentTwap = twapRaw.Select(e => new TwapPatternDetail(
            MinutesAgo: (int)(effectiveUntil - e.DetectedAt).TotalMinutes,
            Direction: ExtractTwapDirection(e.Title),
            TotalNotionalUsd: e.NotionalUsd,
            Title: e.Title
        )).ToList();

        var smRaw = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && ((int)e.Type == EVT_ACCUMULATION || (int)e.Type == EVT_DISTRIBUTION)
                     && e.DetectedAt > since
                     && e.DetectedAt <= effectiveUntil)
            .OrderByDescending(e => e.DetectedAt)
            .Take(3)
            .Select(e => new { e.DetectedAt, e.Type, e.Title, e.Price, e.NotionalUsd })
            .ToListAsync(ct);

        var recentSmartMoney = smRaw.Select(e => new SmartMoneyDetail(
            MinutesAgo: (int)(effectiveUntil - e.DetectedAt).TotalMinutes,
            Type: (int)e.Type == EVT_ACCUMULATION ? "Accumulation" : "Distribution",
            Price: e.Price,
            NotionalUsd: e.NotionalUsd,
            Title: e.Title
        )).ToList();

        return new BinanceFlowSummary(
            SpotNetFlowUsd: spotNet,
            FuturesNetFlowUsd: futNet,
            SpotFuturesPremiumPct: premiumPct,
            WhaleEvents1h: whaleCount,
            CoordinatedEvents1h: coordinatedCount,
            SmartMoneySignals1h: smartMoneyCount,
            RecentLargeWhales: recentLargeWhales,
            RecentCoordinatedFlow: recentCoordinated,
            RecentTwapPatterns: recentTwap,
            RecentSmartMoney: recentSmartMoney
        );
    }

    private static string ExtractSideFromTitle(string title)
    {
        if (title.Contains(" Sell ", StringComparison.OrdinalIgnoreCase)) return "Sell";
        if (title.Contains(" Buy ", StringComparison.OrdinalIgnoreCase)) return "Buy";
        return "Unknown";
    }

    private static string ExtractCoordinatedDirection(string title)
    {
        if (title.Contains("Coordinated SELL", StringComparison.OrdinalIgnoreCase)) return "SELL";
        if (title.Contains("Coordinated BUY", StringComparison.OrdinalIgnoreCase)) return "BUY";
        return "Unknown";
    }

    private static int ExtractPairsCount(string title)
    {
        var match = System.Text.RegularExpressions.Regex.Match(title, @"across (\d+) pairs");
        return match.Success ? int.Parse(match.Groups[1].Value) : 0;
    }

    private static string ExtractTwapDirection(string title)
    {
        if (title.Contains("buying", StringComparison.OrdinalIgnoreCase)) return "buying";
        if (title.Contains("selling", StringComparison.OrdinalIgnoreCase)) return "selling";
        return "unknown";
    }

    // ====================================================================
    // АГРЕГИРОВАННАЯ сводка для длинных окон (24h окно для C)
    // ====================================================================
    public async Task<AggregatedFlowSummary?> GetAggregatedSummaryAsync(
        string symbol,
        DateTime since,
        DateTime until,
        CancellationToken ct = default)
    {
        var symbolUpper = symbol.ToUpperInvariant();
        var binanceSymbol = symbolUpper.Replace(".P", "");
        var windowHours = (int)Math.Round((until - since).TotalHours);

        // 1. Net flow — для длинных окон через hourly_summaries
        var hourly = await _db.HourlySummaries
            .Where(h => h.Symbol == binanceSymbol
                     && h.HourBucket >= since
                     && h.HourBucket < until)
            .GroupBy(h => h.Exchange)
            .Select(g => new
            {
                Exchange = g.Key,
                NetFlow = g.Sum(h => h.NetFlowUsd),
                FirstPrice = g.OrderBy(h => h.HourBucket).First().LastPrice,
                LastPrice = g.OrderByDescending(h => h.HourBucket).First().LastPrice
            })
            .ToListAsync(ct);

        decimal? spotNet = null, futNet = null;
        decimal? spotPriceStart = null, futPriceStart = null;
        decimal? spotPriceEnd = null, futPriceEnd = null;

        foreach (var h in hourly)
        {
            if (h.Exchange == "binance")
            {
                spotNet = h.NetFlow;
                spotPriceStart = h.FirstPrice;
                spotPriceEnd = h.LastPrice;
            }
            else if (h.Exchange == "binance_futures")
            {
                futNet = h.NetFlow;
                futPriceStart = h.FirstPrice;
                futPriceEnd = h.LastPrice;
            }
        }

        var combined = (spotNet ?? 0m) + (futNet ?? 0m);

        // 2. Whale events — счётчики + объёмы
        var whaleStats = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && (int)e.Type == EVT_WHALE_TRADE
                     && (int)e.Severity >= 3
                     && e.DetectedAt >= since
                     && e.DetectedAt <= until)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                BuyCount = g.Count(e => e.Title.Contains(" Buy ")),
                SellCount = g.Count(e => e.Title.Contains(" Sell ")),
                BuyVol = g.Where(e => e.Title.Contains(" Buy ")).Sum(e => e.NotionalUsd),
                SellVol = g.Where(e => e.Title.Contains(" Sell ")).Sum(e => e.NotionalUsd),
            })
            .FirstOrDefaultAsync(ct);

        var topWhalesRaw = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && (int)e.Type == EVT_WHALE_TRADE
                     && e.DetectedAt >= since
                     && e.DetectedAt <= until)
            .OrderByDescending(e => e.NotionalUsd)
            .Take(5)
            .Select(e => new { e.DetectedAt, e.Exchange, e.Title, e.Price, e.NotionalUsd, e.Severity })
            .ToListAsync(ct);

        var topWhales = topWhalesRaw.Select(e => new WhaleTradeDetail(
            MinutesAgo: (int)(until - e.DetectedAt).TotalMinutes,
            Exchange: e.Exchange,
            Side: ExtractSideFromTitle(e.Title),
            Price: e.Price,
            NotionalUsd: e.NotionalUsd,
            Severity: e.Severity.ToString()
        )).ToList();

        // 3. Coordinated flow — счётчики по направлению
        var coordinated = await _db.Events
            .Where(e => (int)e.Type == EVT_COORDINATED_FLOW
                     && e.DetectedAt >= since
                     && e.DetectedAt <= until
                     && e.Title.Contains(binanceSymbol))
            .GroupBy(_ => 1)
            .Select(g => new
            {
                BuyCount = g.Count(e => e.Title.Contains("Coordinated BUY")),
                SellCount = g.Count(e => e.Title.Contains("Coordinated SELL"))
            })
            .FirstOrDefaultAsync(ct);

        // 4. TWAP bias
        var twapStats = await _db.Events
            .Where(e => e.Symbol == binanceSymbol
                     && (int)e.Type == EVT_TWAP_PATTERN
                     && e.DetectedAt >= since
                     && e.DetectedAt <= until)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                BuyCount = g.Count(e => e.Title.Contains("buying", StringComparison.OrdinalIgnoreCase)),
                SellCount = g.Count(e => e.Title.Contains("selling", StringComparison.OrdinalIgnoreCase))
            })
            .FirstOrDefaultAsync(ct);

        string twapBias = "none";
        if (twapStats != null && (twapStats.BuyCount + twapStats.SellCount) > 0)
        {
            if (twapStats.BuyCount > twapStats.SellCount * 2) twapBias = "buying_dominant";
            else if (twapStats.SellCount > twapStats.BuyCount * 2) twapBias = "selling_dominant";
            else twapBias = "mixed";
        }

        // 5. Premium
        decimal? premiumStart = null, premiumEnd = null, premiumDelta = null;
        if (spotPriceStart.HasValue && futPriceStart.HasValue && futPriceStart.Value > 0)
            premiumStart = (spotPriceStart.Value - futPriceStart.Value) / futPriceStart.Value * 100m;
        if (spotPriceEnd.HasValue && futPriceEnd.HasValue && futPriceEnd.Value > 0)
            premiumEnd = (spotPriceEnd.Value - futPriceEnd.Value) / futPriceEnd.Value * 100m;
        if (premiumStart.HasValue && premiumEnd.HasValue)
            premiumDelta = premiumEnd.Value - premiumStart.Value;

        return new AggregatedFlowSummary(
            WindowStart: since,
            WindowEnd: until,
            WindowHours: windowHours,
            SpotNetFlowUsd: spotNet,
            FuturesNetFlowUsd: futNet,
            CombinedNetFlowUsd: combined,
            WhaleBuyCount: whaleStats?.BuyCount ?? 0,
            WhaleSellCount: whaleStats?.SellCount ?? 0,
            WhaleBuyVolumeUsd: whaleStats?.BuyVol ?? 0m,
            WhaleSellVolumeUsd: whaleStats?.SellVol ?? 0m,
            TopWhales: topWhales,
            CoordinatedBuyEvents: coordinated?.BuyCount ?? 0,
            CoordinatedSellEvents: coordinated?.SellCount ?? 0,
            TwapBias: twapBias,
            SpotFuturesPremiumPct: premiumEnd,
            PremiumChangeOverWindow: premiumDelta,
            PremiumAtWindowStart: premiumStart,
            PremiumAtWindowEnd: premiumEnd
        );
    }
}
