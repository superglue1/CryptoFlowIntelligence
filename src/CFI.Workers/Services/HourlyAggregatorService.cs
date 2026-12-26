using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Workers.Services;

/// <summary>
/// Фоновый сервис: раз в час считает агрегаты trades за **прошлый** полный час
/// и пишет одну строку на (час, exchange, symbol) в hourly_summaries.
///
/// Логика:
///   - В первый запуск ждёт до следующей "круглой" минуты (HH:01:00),
///     чтобы агрегировать ПОЛНОСТЬЮ закрытый час
///   - Дальше работает раз в час
///   - Если запись на этот час уже есть (например после рестарта) — пропускает
///
/// После того как сводка записана, исходные trades за этот час больше
/// не нужны для расчёта net flow на дальних окнах (>1 час).
/// </summary>
public sealed class HourlyAggregatorService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HourlyAggregatorService> _logger;

    public HourlyAggregatorService(
        IServiceScopeFactory scopeFactory,
        ILogger<HourlyAggregatorService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Ждём до начала следующего часа + 1 минуты буфера чтобы агрегировать
        // ТОЛЬКО полностью закрытый час (без частичных данных текущего часа)
        var now = DateTime.UtcNow;
        var nextRun = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc)
                          .AddHours(1).AddMinutes(1);
        var initialDelay = nextRun - now;

        _logger.LogInformation(
            "HourlyAggregatorService started. First run at {NextRun} UTC (in {Delay})",
            nextRun, initialDelay);

        try
        {
            await Task.Delay(initialDelay, stoppingToken);
        }
        catch (OperationCanceledException) { return; }

        // Сразу при первом запуске пробуем агрегировать прошедшие часы
        // если в БД есть пропуски (например после простоя)
        await BackfillMissingHoursAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await AggregatePreviousHourAsync(stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Hourly aggregation failed; will retry next cycle");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// При первом запуске после простоя — заполняет недостающие часовые сводки
    /// за последние 48 часов из всех trades что есть в БД.
    /// </summary>
    private async Task BackfillMissingHoursAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var lookbackStart = DateTime.UtcNow.AddHours(-48);
        var currentHourStart = TruncateToHour(DateTime.UtcNow);

        // Найти час самой старой trade в БД (если есть)
        var oldestTrade = await db.Trades
            .Where(t => t.ExecutedAt >= lookbackStart)
            .OrderBy(t => t.ExecutedAt)
            .Select(t => (DateTime?)t.ExecutedAt)
            .FirstOrDefaultAsync(ct);

        if (oldestTrade is null)
        {
            _logger.LogInformation("Backfill: no trades to aggregate");
            return;
        }

        var backfillStart = TruncateToHour(oldestTrade.Value);
        var hoursCount = (int)(currentHourStart - backfillStart).TotalHours;

        if (hoursCount <= 0)
        {
            _logger.LogInformation("Backfill: nothing to backfill (oldest trade is in current hour)");
            return;
        }

        _logger.LogInformation(
            "Backfill: aggregating {Hours} historical hours from {Start} to {End}",
            hoursCount, backfillStart, currentHourStart);

        for (var hour = backfillStart; hour < currentHourStart; hour = hour.AddHours(1))
        {
            await AggregateOneHourAsync(db, hour, ct);
        }

        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Backfill complete");
    }

    /// <summary>
    /// Стандартная работа: агрегировать прошедший час (час назад от текущего).
    /// </summary>
    private async Task AggregatePreviousHourAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var hourBucket = TruncateToHour(DateTime.UtcNow).AddHours(-1);

        var inserted = await AggregateOneHourAsync(db, hourBucket, ct);
        await db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Hourly aggregation for {Hour}: {Inserted} summaries written",
            hourBucket, inserted);
    }

    /// <summary>
    /// Считает сводку для одного часа. Возвращает число записанных строк.
    /// Идемпотентно: если на этот час уже есть запись для (exchange, symbol) — пропускает.
    /// </summary>
    private async Task<int> AggregateOneHourAsync(CfiDbContext db, DateTime hourBucket, CancellationToken ct)
    {
        var hourEnd = hourBucket.AddHours(1);

        // Какие (exchange, symbol) уже есть в hourly_summaries за этот час
        var existing = await db.HourlySummaries
            .Where(h => h.HourBucket == hourBucket)
            .Select(h => new { h.Exchange, h.Symbol })
            .ToListAsync(ct);

        var existingSet = existing.Select(e => (e.Exchange, e.Symbol)).ToHashSet();

        // Группировка trades за этот час
        var aggregates = await db.Trades
            .Where(t => t.ExecutedAt >= hourBucket && t.ExecutedAt < hourEnd)
            .GroupBy(t => new { t.Exchange, t.Symbol })
            .Select(g => new
            {
                g.Key.Exchange,
                g.Key.Symbol,
                BuyVolume = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity),
                SellVolume = g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity),
                TradeCount = g.Count(),
                LastPrice = g.OrderByDescending(t => t.ExecutedAt).First().Price,
                MaxPrice = g.Max(t => t.Price),
                MinPrice = g.Min(t => t.Price)
            })
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        var inserted = 0;

        foreach (var agg in aggregates)
        {
            if (existingSet.Contains((agg.Exchange, agg.Symbol)))
                continue;

            db.HourlySummaries.Add(new HourlySummary
            {
                HourBucket = hourBucket,
                Exchange = agg.Exchange,
                Symbol = agg.Symbol,
                BuyVolumeUsd = agg.BuyVolume,
                SellVolumeUsd = agg.SellVolume,
                NetFlowUsd = agg.BuyVolume - agg.SellVolume,
                TradeCount = agg.TradeCount,
                LastPrice = agg.LastPrice,
                MaxPrice = agg.MaxPrice,
                MinPrice = agg.MinPrice,
                CalculatedAt = now
            });

            inserted++;
        }

        return inserted;
    }

    private static DateTime TruncateToHour(DateTime dt)
    {
        return new DateTime(dt.Year, dt.Month, dt.Day, dt.Hour, 0, 0, DateTimeKind.Utc);
    }
}
