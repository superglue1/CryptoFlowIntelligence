using CFI.Application.Abstractions;
using CFI.Application.Services;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CFI.Infrastructure.Services;

/// <summary>
/// Собирает Market Brief анализ ордер-флоу для символа.
/// Внутри:
///   1. Собирает MarketContext из БД (smart money, coordinated, twap, whale, net flow, premium)
///   2. Вызывает AIAnalysisService.AnalyzeAsync (Haiku)
///
/// Два режима работы:
///   - GetBriefAsync / GenerateAsync: окно = последние X часов от NOW (endpoint /api/ai-analysis)
///   - GetBriefForWindowAsync: ТОЧНОЕ окно [from..to] (trade decision — окно триггерной свечи)
/// </summary>
public sealed class MarketBriefService : IMarketBriefService
{
    private readonly CfiDbContext _db;
    private readonly AIAnalysisService _aiService;

    public MarketBriefService(CfiDbContext db, AIAnalysisService aiService)
    {
        _db = db;
        _aiService = aiService;
    }

    public async Task<AIAnalysisResult> GetBriefAsync(
        string symbol, int windowHours, CancellationToken ct = default)
    {
        var full = await GenerateAsync(symbol, windowHours, ct);
        return full.Analysis;
    }

    /// <summary>
    /// Market Brief для точного окна — используется в trade decision.
    /// Окно = время триггерной свечи от LuxAlgo.
    /// </summary>
    public async Task<AIAnalysisResult> GetBriefForWindowAsync(
        string symbol, DateTime from, DateTime to, CancellationToken ct = default)
    {
        var symbolUpper = symbol.ToUpperInvariant();
        var windowHours = Math.Max(1, (int)Math.Ceiling((to - from).TotalHours));

        var ctx = await CollectMarketContextAsync(symbolUpper, from, to, windowHours, ct);
        return await _aiService.AnalyzeAsync(ctx, ct);
    }

    public async Task<MarketBriefResult> GenerateAsync(
        string symbol, int windowHours, CancellationToken ct = default)
    {
        var symbolUpper = symbol.ToUpperInvariant();
        var hours = Math.Clamp(windowHours, 1, 24);
        var to = DateTime.UtcNow;
        var from = to.AddHours(-hours);

        var ctx = await CollectMarketContextAsync(symbolUpper, from, to, hours, ct);
        var aiResult = await _aiService.AnalyzeAsync(ctx, ct);

        return new MarketBriefResult(
            Symbol: symbolUpper,
            WindowHours: hours,
            Context: ctx,
            Analysis: aiResult,
            DataPoints: new MarketBriefDataPoints(
                SmartMoneySignals: ctx.SmartMoneySignals.Count,
                Coordinated: ctx.CoordinatedEvents.Count,
                Twap: ctx.TwapEvents.Count,
                Whale: ctx.WhaleCriticalEvents.Count
            )
        );
    }

    /// <summary>
    /// Общий сбор MarketContext из БД по ЯВНОМУ окну [from..to].
    /// </summary>
    private async Task<MarketContext> CollectMarketContextAsync(
        string symbolUpper, DateTime from, DateTime to, int windowHours, CancellationToken ct)
    {
        // Smart money signals
        var smartMoneyEvents = await _db.Events
            .Where(e => e.Symbol == symbolUpper
                && ((int)e.Type == 20 || (int)e.Type == 21)
                && e.DetectedAt >= from && e.DetectedAt <= to)
            .OrderByDescending(e => e.DetectedAt)
            .Take(20)
            .ToListAsync(ct);

        var smartMoneySignals = smartMoneyEvents.Select(e =>
        {
            decimal? targetMin = null, targetMax = null, biasRatio = null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(e.MetadataJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("target_min", out var tMin)) targetMin = tMin.GetDecimal();
                if (root.TryGetProperty("target_max", out var tMax)) targetMax = tMax.GetDecimal();
                if (root.TryGetProperty("buy_bias_ratio", out var bb)) biasRatio = bb.GetDecimal();
                else if (root.TryGetProperty("sell_bias_ratio", out var sb)) biasRatio = sb.GetDecimal();
            }
            catch { }
            return new SignalSummary(
                At: e.DetectedAt,
                Exchange: e.Exchange,
                Type: (int)e.Type == 20 ? "Accumulation" : "Distribution",
                Price: e.Price,
                NotionalUsd: e.NotionalUsd,
                TargetMin: targetMin,
                TargetMax: targetMax,
                BiasRatio: biasRatio
            );
        }).ToList();

        // Coordinated
        var coordinatedEvents = await _db.Events
            .Where(e => (int)e.Type == 11
                && e.DetectedAt >= from && e.DetectedAt <= to
                && e.Title.Contains(symbolUpper))
            .OrderByDescending(e => e.DetectedAt)
            .Take(10)
            .Select(e => new EventSummary(
                e.DetectedAt, e.Exchange, e.Symbol, "Coordinated", e.Title, e.NotionalUsd))
            .ToListAsync(ct);

        // TWAP
        var twapEvents = await _db.Events
            .Where(e => (int)e.Type == 10 && e.Symbol == symbolUpper
                && e.DetectedAt >= from && e.DetectedAt <= to)
            .OrderByDescending(e => e.DetectedAt)
            .Take(10)
            .Select(e => new EventSummary(
                e.DetectedAt, e.Exchange, e.Symbol, "TWAP", e.Title, e.NotionalUsd))
            .ToListAsync(ct);

        // Whale critical
        var whaleEvents = await _db.Events
            .Where(e => (int)e.Type == 1 && e.Symbol == symbolUpper
                && (int)e.Severity >= 4
                && e.DetectedAt >= from && e.DetectedAt <= to)
            .OrderByDescending(e => e.DetectedAt)
            .Take(15)
            .Select(e => new EventSummary(
                e.DetectedAt, e.Exchange, e.Symbol, "Whale", e.Title, e.NotionalUsd))
            .ToListAsync(ct);

        // Net flow
        var netFlowRaw = await _db.Trades
            .Where(t => t.Symbol == symbolUpper
                && t.ExecutedAt >= from && t.ExecutedAt <= to)
            .GroupBy(t => t.Exchange)
            .Select(g => new
            {
                Exchange = g.Key,
                BuyVolume = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity),
                SellVolume = g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity),
                TradeCount = g.Count(),
                LastPrice = g.OrderByDescending(t => t.ExecutedAt).First().Price
            })
            .ToListAsync(ct);

        NetFlowSummary? spotNet = null, futNet = null;
        decimal? currentPrice = null;
        foreach (var nf in netFlowRaw)
        {
            var net = nf.BuyVolume - nf.SellVolume;
            var total = nf.BuyVolume + nf.SellVolume;
            var pct = total > 0 ? (net / total) * 100m : 0m;
            var summary = new NetFlowSummary(
                nf.BuyVolume, nf.SellVolume, net, pct, nf.TradeCount);
            if (nf.Exchange == "binance") spotNet = summary;
            else if (nf.Exchange == "binance_futures") { futNet = summary; currentPrice = nf.LastPrice; }
            currentPrice ??= nf.LastPrice;
        }

        // Premium
        PremiumSummary? premium = null;
        if (spotNet != null && futNet != null)
        {
            var spotPriceQuery = await _db.Trades
                .Where(t => t.Exchange == "binance" && t.Symbol == symbolUpper
                    && t.ExecutedAt >= from && t.ExecutedAt <= to)
                .OrderByDescending(t => t.ExecutedAt)
                .Select(t => t.Price)
                .FirstOrDefaultAsync(ct);
            var futPriceQuery = await _db.Trades
                .Where(t => t.Exchange == "binance_futures" && t.Symbol == symbolUpper
                    && t.ExecutedAt >= from && t.ExecutedAt <= to)
                .OrderByDescending(t => t.ExecutedAt)
                .Select(t => t.Price)
                .FirstOrDefaultAsync(ct);
            if (spotPriceQuery > 0 && futPriceQuery > 0)
            {
                var pct = ((spotPriceQuery - futPriceQuery) / futPriceQuery) * 100m;
                premium = new PremiumSummary(spotPriceQuery, futPriceQuery, pct);
            }
        }

        return new MarketContext(
            Symbol: symbolUpper,
            WindowHours: windowHours,
            GeneratedAt: DateTime.UtcNow,
            SmartMoneySignals: smartMoneySignals,
            CoordinatedEvents: coordinatedEvents,
            TwapEvents: twapEvents,
            WhaleCriticalEvents: whaleEvents,
            SpotNetFlow: spotNet,
            FuturesNetFlow: futNet,
            Premium: premium,
            CurrentPrice: currentPrice
        );
    }
}

public record MarketBriefResult(
    string Symbol,
    int WindowHours,
    MarketContext Context,
    AIAnalysisResult Analysis,
    MarketBriefDataPoints DataPoints
);

public record MarketBriefDataPoints(
    int SmartMoneySignals,
    int Coordinated,
    int Twap,
    int Whale
);
