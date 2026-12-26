using CFI.Application.Abstractions;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Workers.Services;

/// <summary>
/// Background service который симулирует exits для виртуальных позиций.
///
/// Раз в минуту:
///   1. Берёт все trade_recommendations со Status='Open'
///   2. Для каждой получает MIN/MAX цену BTC futures за последнюю минуту из trades
///   3. Проверяет события:
///      - SL hit → ClosedSl, PnlR = -1.0 (или меньше если PercentClosed > 0)
///      - TP1 hit → закрывает 50%, переносит SL на Entry (breakeven), PercentClosed=50
///      - TP2 hit → ClosedTp2, PnlR = (final realised)
///      - Breakeven hit (после TP1) → ClosedBreakeven
///
/// Использует MIN/MAX а не текущую цену чтобы видеть "проколы" внутри минуты.
///
/// БЕЗ Time stop — позиции держатся пока что-то не сработает.
/// </summary>
public sealed class PositionWatcherService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PositionWatcherService> _logger;

    public PositionWatcherService(
        IServiceScopeFactory scopeFactory,
        ILogger<PositionWatcherService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("PositionWatcherService started — мониторинг открытых позиций раз в минуту");

        // Стартовая задержка 30s чтобы дать другим сервисам запуститься
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckOpenPositionsAsync(stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PositionWatcher: ошибка цикла проверки");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task CheckOpenPositionsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();
        var priceService = scope.ServiceProvider.GetRequiredService<IBinancePriceService>();

        // Все открытые позиции
        var openPositions = await db.TradeRecommendations
            .Where(t => t.Status == "Open" && t.Decision == "ENTER")
            .ToListAsync(ct);

        if (openPositions.Count == 0) return;

        var now = DateTime.UtcNow;

        // Цена напрямую с Binance (REST, последние 3 одноминутные свечи), а не из таблицы trades.
        // 3 свечи — чтобы не пропустить фитиль, если цикл опоздал. high/low ловят внутриминутные проколы.
        var symbols = openPositions.Select(p => p.Symbol).Distinct().ToList();

        var priceMap = new Dictionary<string, PriceWindow>();
        foreach (var sym in symbols)
        {
            var pw = await priceService.GetRecentPriceWindowAsync(sym, 3, ct);
            if (pw is not null) priceMap[sym] = pw.Value;
        }

        foreach (var pos in openPositions)
        {
            PriceWindow pr;

            if (pos.PercentClosed > 0 && pos.Tp1HitAt is not null)
            {
                // ============================================================
                // V2.4 фикс ложного breakeven.
                // Свечу, в которой взят TP1, исключаем ЦЕЛИКОМ: её min/max
                // содержит движение ДО взятия TP1 (просадка под entry перед
                // выстрелом к TP1) → старый код ложно закрывал в breakeven.
                // Цена фикса: слепая зона ~1 мин после TP1 — приемлемо.
                // ============================================================
                var tp1At = pos.Tp1HitAt.Value;
                var firstSafeOpen = new DateTime(
                        tp1At.Year, tp1At.Month, tp1At.Day,
                        tp1At.Hour, tp1At.Minute, 0, DateTimeKind.Utc)
                    .AddMinutes(1);

                // Безопасная свеча ещё не пожила хотя бы полминуты — ждём следующий цикл
                if (now < firstSafeOpen.AddSeconds(30)) continue;

                var lookback = Math.Clamp(
                    (int)Math.Ceiling((now - firstSafeOpen).TotalMinutes), 1, 3);

                var pwPost = await priceService.GetRecentPriceWindowAsync(pos.Symbol, lookback, ct);
                if (pwPost is null) continue;
                pr = pwPost.Value;
            }
            else
            {
                // Обычный путь: позиция без частичного закрытия
                // (или legacy-позиция, закрывшая TP1 до миграции — Tp1HitAt=null,
                //  для неё остаётся старое поведение, доживает как есть)
                if (!priceMap.TryGetValue(pos.Symbol, out pr))
                {
                    // Цену не получили в этом цикле (сбой/таймаут) — позиция остаётся Open
                    continue;
                }
            }

            EvaluatePosition(pos, pr.Min, pr.Max, pr.Last, now);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Логика exit checks для одной позиции.
    /// Обновляет поля pos напрямую.
    /// </summary>
    private void EvaluatePosition(
        TradeRecommendation pos,
        decimal minPrice,
        decimal maxPrice,
        decimal lastPrice,
        DateTime now)
    {
        // Должны быть entry и SL чтобы что-то считать
        if (pos.Entry is null || pos.StopLoss is null) return;

        var entry = pos.Entry.Value;
        var sl = pos.StopLoss.Value;
        var tp1 = pos.Tp1;
        var tp2 = pos.Tp2;

        var isLong = pos.Direction == "LONG";
        var isShort = pos.Direction == "SHORT";
        if (!isLong && !isShort) return;

        // Размер риска в долларах (для расчёта R)
        var riskAbs = Math.Abs(entry - sl);
        if (riskAbs <= 0) return;

        // ========================================================
        // Обновляем MFE / MAE (для post-trade анализа)
        //
        // LONG:
        //   MFE = MAX price (лучшая цена в плюс)
        //   MAE = MIN price (худшая в минус)
        // SHORT:
        //   MFE = MIN price (лучшая в плюс — цена ниже)
        //   MAE = MAX price (худшая в минус — цена выше)
        // ========================================================
        if (isLong)
        {
            if (pos.MaxFavorablePrice is null || maxPrice > pos.MaxFavorablePrice)
                pos.MaxFavorablePrice = maxPrice;
            if (pos.MaxAdversePrice is null || minPrice < pos.MaxAdversePrice)
                pos.MaxAdversePrice = minPrice;
        }
        else // SHORT
        {
            if (pos.MaxFavorablePrice is null || minPrice < pos.MaxFavorablePrice)
                pos.MaxFavorablePrice = minPrice;
            if (pos.MaxAdversePrice is null || maxPrice > pos.MaxAdversePrice)
                pos.MaxAdversePrice = maxPrice;
        }

        // ========================================================
        // Уже частично закрыта (TP1 был) — текущий SL = breakeven (Entry)
        // ========================================================
        if (pos.PercentClosed > 0)
        {
            // Breakeven — это Entry
            var bePrice = entry;

            // SHORT: цена выросла выше Entry → breakeven hit
            // LONG:  цена упала ниже Entry → breakeven hit
            var beHit = isShort ? maxPrice >= bePrice : minPrice <= bePrice;

            if (beHit)
            {
                ClosePosition(pos, bePrice, "ClosedBreakeven", now, riskAbs);
                _logger.LogInformation(
                    "PositionWatcher: #{Id} {Strategy} {Dir} Breakeven hit @ {Price} (PnL: {Pnl:F2}R)",
                    pos.Id, pos.StrategyMode, pos.Direction, bePrice, pos.PnlR);
                return;
            }

            // TP2 hit?
            if (tp2 is not null)
            {
                var tp2Hit = isShort ? minPrice <= tp2.Value : maxPrice >= tp2.Value;
                if (tp2Hit)
                {
                    ClosePosition(pos, tp2.Value, "ClosedTp2", now, riskAbs);
                    _logger.LogInformation(
                        "PositionWatcher: #{Id} {Strategy} {Dir} TP2 hit @ {Price} (PnL: {Pnl:F2}R)",
                        pos.Id, pos.StrategyMode, pos.Direction, tp2.Value, pos.PnlR);
                    return;
                }
            }

            return;  // ничего не сработало в этой минуте
        }

        // ========================================================
        // Ещё ни одного TP не закрыто (PercentClosed = 0)
        // ========================================================

        // SL hit? (приоритет — стоп проверяем первым)
        var slHit = isShort ? maxPrice >= sl : minPrice <= sl;
        if (slHit)
        {
            ClosePosition(pos, sl, "ClosedSl", now, riskAbs);
            _logger.LogInformation(
                "PositionWatcher: #{Id} {Strategy} {Dir} STOP LOSS @ {Price} (PnL: {Pnl:F2}R)",
                pos.Id, pos.StrategyMode, pos.Direction, sl, pos.PnlR);
            return;
        }

        // TP1 hit?
        if (tp1 is not null)
        {
            var tp1Hit = isShort ? minPrice <= tp1.Value : maxPrice >= tp1.Value;
            if (tp1Hit)
            {
                // Закрываем 50%, переносим SL на breakeven
                pos.PercentClosed = 50m;

                // Считаем реализованный PnL на закрытой половине
                var moveAbs = Math.Abs(entry - tp1.Value);
                var realisedR = moveAbs / riskAbs * 0.5m;  // 50% позиции реализовали moveR

                pos.PnlR = realisedR;
                pos.Tp1HitAt = now;  // V2.4: с этого момента breakeven проверяем только по новым свечам
                //pos.StopLoss = entry;  // SL на breakeven

                _logger.LogInformation(
                    "PositionWatcher: #{Id} {Strategy} {Dir} TP1 hit @ {Price}, закрыто 50%, SL→breakeven (partial PnL: {Pnl:F2}R)",
                    pos.Id, pos.StrategyMode, pos.Direction, tp1.Value, realisedR);

                // НЕ закрываем — Status остаётся Open, ждём TP2 или breakeven hit
                return;
            }
        }
    }

    /// <summary>
    /// Закрывает позицию: считает финальный PnlR с учётом PercentClosed.
    /// </summary>
    private void ClosePosition(
        TradeRecommendation pos,
        decimal exitPrice,
        string status,
        DateTime now,
        decimal riskAbs)
    {
        var entry = pos.Entry!.Value;
        var isShort = pos.Direction == "SHORT";

        // Move на остатке позиции
        var moveAbs = isShort
            ? entry - exitPrice
            : exitPrice - entry;

        // PnL в R на оставшейся доле позиции
        var remainingFraction = (100m - pos.PercentClosed) / 100m;
        var remainingR = moveAbs / riskAbs * remainingFraction;

        // Финальный PnlR = что уже было реализовано + текущее закрытие
        var alreadyRealised = pos.PnlR ?? 0m;
        pos.PnlR = alreadyRealised + remainingR;

        pos.ExitPrice = exitPrice;
        pos.Status = status;
        pos.ClosedAt = now;
        pos.PercentClosed = 100m;
    }
}
