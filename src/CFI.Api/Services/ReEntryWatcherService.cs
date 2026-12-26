using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Application.Services;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CFI.Api.Services;

/// <summary>
/// Re-Entry Watcher (V2.1, май 2026).
///
/// Логика:
///   1. SignalRouter после ЛЮБОГО нового LuxAlgo сигнала дёргает OnNewLuxAlgoSignalAsync
///   2. Watcher ищет открытые SKIP записи от B_NoBrief / C_NoBrief соответствующего ТФ
///   3. Для каждой открытой SKIP считает score по таблице весов (ReEntryScoreCalculator)
///   4. Если score >= порога (DefaultThreshold) — запускает AI re-evaluation как новую стратегию
///      B_NoBrief_ReEntry или C_NoBrief_ReEntry
///   5. Помечает parent SKIP как HasBeenReEvaluated = true
///
/// Что считается "открытой SKIP записью":
///   - StrategyMode IN ('B_NoBrief', 'C_NoBrief')
///   - Decision = 'SKIP'
///   - HasBeenReEvaluated = false
///   - С момента создания НЕ пришёл новый SO Confirmation на том же ТФ
///     (если пришёл — старый SKIP помечается как HasBeenReEvaluated без AI вызова)
///
/// Когда вызывается ReEntryWatcher НА события SO Confirmation/+:
///   В дополнение к проверке наблюдений, СНАЧАЛА закрываются (HasBeenReEvaluated=true)
///   все открытые SKIP от соответствующей стратегии — потому что новый SO стартует новый цикл.
/// </summary>
public sealed class ReEntryWatcherService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ReEntryWatcherService> _logger;

    public ReEntryWatcherService(
        IServiceProvider serviceProvider,
        ILogger<ReEntryWatcherService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    /// <summary>
    /// Главная точка входа. SignalRouter дёргает этот метод после успешного
    /// сохранения каждого нового LuxAlgo сигнала.
    ///
    /// Логика:
    ///   - SO Confirmation/+ → только закрываем старые SKIP (новый цикл начался,
    ///     этим SO уже занимается основной поток через HandleSoSignalAsync)
    ///   - PAC / OSC события → подсчитываем score для открытых SKIP, при достижении
    ///     порога запускаем AI re-evaluation
    /// </summary>
    public async Task OnNewLuxAlgoSignalAsync(LuxAlgoSignal newSignal, CancellationToken ct)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

            if (IsSoConfirmation(newSignal))
            {
                // SO Confirmation → закрываем устаревшие SKIP. Score НЕ считаем,
                // потому что этим SO займётся основной поток (HandleSoSignalAsync)
                // через 30 секунд и создаст новые SKIP.
                await CloseStaleSkipsOnNewSoAsync(db, newSignal, ct);
            }
            else
            {
                // PAC / OSC / другие сигналы → считаем score открытых SKIP
                await EvaluateOpenSkipsAsync(db, newSignal, scope, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReEntryWatcher: ошибка обработки signal {Id}", newSignal.Id);
        }
    }

    // ====================================================================
    // 1. Закрываем устаревшие SKIP при приходе нового SO Confirmation
    // ====================================================================
    private async Task CloseStaleSkipsOnNewSoAsync(
        CfiDbContext db, LuxAlgoSignal newSoSignal, CancellationToken ct)
    {
        // Определяем какие стратегии закрывать (только NoBrief, соответствующие ТФ)
        var strategyToClose = newSoSignal.Tf switch
        {
            "60"  => "B_NoBrief",
            "240" => "C_NoBrief",
            "1D"  => "E_NoBrief",
            "1W"  => "F_NoBrief",
            _     => null
        };

        if (strategyToClose is null) return;

        var staleSkips = await db.Set<TradeRecommendation>()
            .Where(t => t.StrategyMode == strategyToClose
                     && t.Symbol == newSoSignal.Symbol
                     && t.Decision == "SKIP"
                     && !t.HasBeenReEvaluated)
            .ToListAsync(ct);

        if (staleSkips.Count == 0) return;

        foreach (var skip in staleSkips)
        {
            skip.HasBeenReEvaluated = true;
            // ReEvaluationScore оставляем null если так и не дотянул до порога —
            // это маркер "наблюдение закрыто новым SO без re-eval"
        }

        await db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "ReEntryWatcher: новый SO {Id} ({Tf}) закрыл {Count} устаревших SKIP стратегии {Strategy}",
            newSoSignal.Id, newSoSignal.Tf, staleSkips.Count, strategyToClose);
    }

    // ====================================================================
    // 2. Проверка score для всех открытых SKIP
    // ====================================================================
    private async Task EvaluateOpenSkipsAsync(
        CfiDbContext db, LuxAlgoSignal newSignal, IServiceScope scope, CancellationToken ct)
    {
        // Ищем все ещё открытые SKIP от NoBrief соответствующего ТФ
        // (для 1h наблюдаем B_NoBrief, для 4h — C_NoBrief)
        var strategiesToCheck = new List<string>();
        if (newSignal.Tf == "60") strategiesToCheck.Add("B_NoBrief");
        if (newSignal.Tf == "240") strategiesToCheck.Add("C_NoBrief");
        if (newSignal.Tf == "1D") strategiesToCheck.Add("E_NoBrief");
        if (newSignal.Tf == "1W") strategiesToCheck.Add("F_NoBrief");

        // Также можем проверять и сигналы PAC/OSC которые приходят без указания ТФ
        // (LuxAlgo PAC/OSC обычно тоже на конкретном ТФ — поле Tf).
        if (strategiesToCheck.Count == 0)
        {
            return;
        }

        var openSkips = await db.Set<TradeRecommendation>()
            .Where(t => strategiesToCheck.Contains(t.StrategyMode)
                     && t.Symbol == newSignal.Symbol
                     && t.Decision == "SKIP"
                     && !t.HasBeenReEvaluated)
            .ToListAsync(ct);

        if (openSkips.Count == 0) return;

        foreach (var skip in openSkips)
        {
            await TryReEvaluateAsync(db, skip, newSignal, scope, ct);
        }
    }

    // ====================================================================
    // 3. Расчёт score для одной SKIP записи + запуск AI если порог достигнут
    // ====================================================================
    private async Task TryReEvaluateAsync(
        CfiDbContext db,
        TradeRecommendation skip,
        LuxAlgoSignal latestSignal,
        IServiceScope scope,
        CancellationToken ct)
    {
        var direction = ReEntryScoreCalculator.DirectionFromTriggerEventType(skip.TriggerEventType);
        if (direction is null)
        {
            _logger.LogWarning(
                "ReEntryWatcher: SKIP {Id} имеет нераспознаваемое направление в EventType '{EventType}' — пропускаем",
                skip.Id, skip.TriggerEventType);
            return;
        }

        // Берём все LuxAlgo события которые пришли:
        //   - от того же Symbol что и parent SKIP
        //   - того же ТФ
        //   - с момента BarTime parent SKIP'а (исключая саму триггерную свечу)
        // Это правильная привязка к времени — берём БД-факты не зависящие от текущего момента.
        var parentSignal = await db.LuxAlgoSignals
            .FirstOrDefaultAsync(s => s.Id == skip.TriggerSignalId, ct);
        if (parentSignal is null)
        {
            _logger.LogWarning(
                "ReEntryWatcher: SKIP {Id} ссылается на несуществующий signal {SigId} — пропускаем",
                skip.Id, skip.TriggerSignalId);
            return;
        }

        var since = parentSignal.BarTime;

        var accumulatedEvents = await db.LuxAlgoSignals
            .Where(s => s.Symbol == skip.Symbol
                     && s.Tf == skip.TriggerTf
                     && s.Indicator != "VP"          // VP — состояние, не событие; в score/re-eval не участвует
                     && s.BarTime > since
                     && s.Id != skip.TriggerSignalId)
            .OrderBy(s => s.BarTime)
            .ToListAsync(ct);

        var score = ReEntryScoreCalculator.Calculate(accumulatedEvents, direction.Value);

        _logger.LogInformation(
            "ReEntryWatcher: SKIP {Id} ({Strategy} {Direction} от {Bar}) — текущий score {Score} по {Count} событиям",
            skip.Id, skip.StrategyMode, direction, since, score, accumulatedEvents.Count);

        if (score < ReEntryScoreCalculator.DefaultThreshold)
        {
            // Порог не достигнут — продолжаем наблюдение
            return;
        }

        // Порог достигнут — запускаем re-eval
        _logger.LogInformation(
            "ReEntryWatcher: SKIP {Id} достиг score {Score} >= {Threshold} — запускаем AI re-eval",
            skip.Id, score, ReEntryScoreCalculator.DefaultThreshold);

        try
        {
            await RunAiReEvaluationAsync(skip, parentSignal, accumulatedEvents, score, scope, ct);

            // Помечаем как обработанную (даже если AI решил SKIP — повторно не пересматриваем)
            skip.HasBeenReEvaluated = true;
            skip.ReEvaluationScore = score;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ReEntryWatcher: AI re-eval упал для SKIP {Id}", skip.Id);
            // НЕ помечаем как HasBeenReEvaluated, чтобы при следующем сигнале попробовать снова
        }
    }

    // ====================================================================
    // 4. AI re-evaluation
    // ====================================================================
    private async Task RunAiReEvaluationAsync(
        TradeRecommendation parentSkip,
        LuxAlgoSignal originalTrigger,
        List<LuxAlgoSignal> accumulatedEvents,
        int score,
        IServiceScope scope,
        CancellationToken ct)
    {
        var ctxBuilder = scope.ServiceProvider.GetRequiredService<TradeMarketContextBuilder>();
        var aiService = scope.ServiceProvider.GetRequiredService<AIAnalysisService>();
        var logger = scope.ServiceProvider.GetRequiredService<CFI.Infrastructure.Persistence.TradeRecommendationLogger>();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        // ТЕКУЩАЯ рыночная цена на момент re-eval (не цена старого триггера!).
        // Re-eval происходит спустя время после триггера — entry должен считаться от "сейчас".
        // Берём напрямую с Binance (REST, последняя 1m свеча), а не из таблицы trades.
        var priceService = scope.ServiceProvider.GetRequiredService<IBinancePriceService>();
        var pw = await priceService.GetRecentPriceWindowAsync(originalTrigger.Symbol, 1, ct);
        var currentPrice = pw?.Last;

        // Re-eval использует ту же стратегию что и parent, но с суффиксом _ReEntry
        var reEntryStrategyMode = parentSkip.StrategyMode + "_ReEntry";
        //   "B_NoBrief" → "B_NoBrief_ReEntry"
        //   "C_NoBrief" → "C_NoBrief_ReEntry"

        // Контекст собираем как для обычной NoBrief стратегии
        // (TradeMarketContextBuilder поймёт суффикс _ReEntry по новой логике — см. шаг с правкой)
        var ctx = await ctxBuilder.BuildAsync(originalTrigger, reEntryStrategyMode, ct);

        // v3.6 fix: candle-семейство получает addendum («у тебя есть RecentCandles»)
        // по вхождению "_Candle" в StrategyMode — значит свечи ОБЯЗАНЫ быть в контексте.
        // Раньше ReEntry их не прикреплял (в отличие от SignalRouter и PullbackWatcher),
        // и B_Candle_ReEntry работал с RecentCandles=null при промпте, требующем свечи.
        if (AIAnalysisService.IsCandleStrategy(reEntryStrategyMode))
        {
            ctx = await CandleContextAttacher.AttachAsync(
                ctx, priceService, originalTrigger.Symbol, originalTrigger.Tf, ct);
        }

        // Формируем описание триггера для AI с указанием что это re-eval
        var breakdown = ReEntryScoreCalculator.CalculateBreakdown(
            accumulatedEvents,
            ReEntryScoreCalculator.DirectionFromTriggerEventType(parentSkip.TriggerEventType)!.Value);

        var triggerDesc = BuildReEvalTriggerDescription(parentSkip, originalTrigger, breakdown, score, currentPrice);

        var request = new TradeEvaluationRequest(
            StrategyMode: reEntryStrategyMode,
            TriggerDescription: triggerDesc,
            RichContext: ctx);

        var result = await aiService.EvaluateTradeAsync(request, ct);

        // Страховка: для ENTER entry должен быть привязан к ТЕКУЩЕЙ цене, а не к цене
        // старого триггера. Если AI вернул entry, отличающийся от текущей цены заметно
        // (он не видит точную текущую цену), переопределяем на реальную рыночную.
        if (result.Decision == "ENTER" && currentPrice is > 0 && result.Entry is not null)
        {
            var drift = Math.Abs(result.Entry.Value - currentPrice.Value);
            // допускаем небольшое расхождение; если AI промахнулся существенно — штампуем текущую
            if (drift > currentPrice.Value * 0.001m)  // > 0.1%
            {
                _logger.LogInformation(
                    "ReEntryWatcher: entry от AI {AiEntry} заменён на текущую рыночную {Market} (re-eval SKIP #{Id})",
                    result.Entry, currentPrice, parentSkip.Id);
                result = result with { Entry = currentPrice.Value };
            }
        }

        // Логируем решение.
        // Replay (V2.4): сохраняем весь request — для re-eval это критично,
        // т.к. TriggerDescription содержит score breakdown и текущую цену,
        // которые из других полей не восстановить.
        var newRecommendationId = await logger.LogReEvaluationAsync(
            triggerSignalId: originalTrigger.Id,
            strategyMode: reEntryStrategyMode,
            symbol: originalTrigger.Symbol,
            triggerTf: originalTrigger.Tf,
            triggerEventType: originalTrigger.EventType,
            result: result,
            parentTradeId: parentSkip.Id,
            reEvaluationScore: score,
            contextJson: System.Text.Json.JsonSerializer.Serialize(request),
            promptVersion: AIAnalysisService.PromptVersionFor(reEntryStrategyMode));

        _logger.LogInformation(
            "ReEntryWatcher: AI re-eval создал {Strategy} #{NewId} (parent SKIP #{ParentId}, score {Score}): decision={Decision} grade={Grade}",
            reEntryStrategyMode, newRecommendationId, parentSkip.Id, score,
            result.Decision, result.Grade);
    }

    private static string BuildReEvalTriggerDescription(
        TradeRecommendation parentSkip,
        LuxAlgoSignal originalTrigger,
        List<(LuxAlgoSignal Signal, int Weight)> breakdown,
        int totalScore,
        decimal? currentPrice)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("RE-EVALUATION после ранее принятого SKIP-решения.");
        sb.AppendLine();
        sb.AppendLine($"Исходный триггер: {originalTrigger.Symbol} {originalTrigger.Indicator} " +
                      $"{originalTrigger.EventType} на {originalTrigger.Tf}m @ {originalTrigger.Price}");
        sb.AppendLine($"BarTime исходного триггера: {originalTrigger.BarTime:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine($"Минут с момента исходного триггера: {(int)(DateTime.UtcNow - originalTrigger.BarTime).TotalMinutes}");
        if (currentPrice is > 0)
        {
            sb.AppendLine($"ТЕКУЩАЯ рыночная цена СЕЙЧАС: {currentPrice}");
        }
        sb.AppendLine();
        sb.AppendLine("Reasoning исходного SKIP (твоё предыдущее решение):");
        sb.AppendLine(parentSkip.Reasoning);
        sb.AppendLine();
        sb.AppendLine($"С момента SKIP накопилось событий со score {totalScore} (порог {ReEntryScoreCalculator.DefaultThreshold}):");
        foreach (var (sig, w) in breakdown.OrderByDescending(x => x.Weight))
        {
            sb.AppendLine($"  [+{w}] {sig.Indicator} {sig.EventType} @ {sig.BarTime:HH:mm} (price {sig.Price})");
        }
        sb.AppendLine();
        sb.AppendLine("Задача: с учётом изменившейся ситуации, переоценить — стоит ли войти СЕЙЧАС.");
        sb.AppendLine();
        sb.AppendLine("СНАЧАЛА определи ТИП сетапа — это меняет требования к входу:");
        sb.AppendLine("  ТИП 1 — РАЗВОРОТНЫЙ вход: цена развернулась, есть разворотные триггеры (Confirmation+, internal/swing CHoCH+, liquidity grab, reversal+). Для него требуется сильный разворотный триггер — без него SKIP.");
        sb.AppendLine("  ТИП 2 — ПРОБОЙНЫЙ вход (breakout): цена СЛОМАЛА структуру и идёт дальше в сторону слома. Признаки слома:");
        sb.AppendLine("    • противоположный OB MITIGATED (пробита поддержка для шорта / сопротивление для лонга);");
        sb.AppendLine("    • цена закрылась ЗА границей OB/FVG/swing-уровня;");
        sb.AppendLine("    • новый OB образовался в сторону движения и его граница пробита.");
        sb.AppendLine("    Для ПРОБОЯ разворотные триггеры (CHoCH+, reversal+, Confirmation+) НЕ требуются — сам слом уровня и есть сигнал. Вход по направлению пробоя, стоп ЗА сломанным уровнем, цель — следующий структурный уровень по ходу.");
        sb.AppendLine("    НЕ путай пробой с 'поздним входом в рейндж': если ключевой уровень сломан и цена ушла за него — это breakout, а не консолидация. Слабое по $ движение на сломе ещё не значит 'вялый рейндж' — на старте импульса так бывает (смотри Volume Sentiment / Volatility если доступны).");
        sb.AppendLine();
        sb.AppendLine("ВАЖНО: если ENTER — entry ставь от ТЕКУЩЕЙ рыночной цены (вход происходит сейчас, не по цене старого триггера).");
        sb.AppendLine("Цели (TP1/TP2) и стоп ставь ОТ СТРУКТУРЫ, а не от желаемого R/R:");
        sb.AppendLine("  - TP1/TP2 — к ближайшим реальным уровням по ходу движения (PDH/PDL, swing high/low, граница OB/FVG, HVN/POC, круглые психологические уровни). Не растягивай цель в пустоту ради красивого R/R и не подгоняй её под N×риск.");
        sb.AppendLine("  - StopLoss — за структурой, которая инвалидирует идею (под/над OB, swing, граница блока). Не поджимай стоп искусственно ближе только чтобы улучшить R/R.");
        sb.AppendLine("  - Затем посчитай R/R от текущей цены до этих структурных целей. R/R здесь — ФИЛЬТР ВХОДА, а не инструмент постановки целей: если до ближайшей разумной цели остаётся слишком мало места (вход поздний, R/R мусорный) — это аргумент за SKIP, а не повод тянуть TP дальше.");
        sb.AppendLine("Логика 'поздний вход хуже' применяется к ТИПУ 1 (разворот). Для ТИПА 2 (пробой) важнее, что уровень только что сломан и движение в начале — это не считается 'поздним' автоматически.");
        sb.AppendLine("Если ENTER — поставь grade максимум B (поздний вход всегда хуже раннего).");
        sb.AppendLine("Если ситуация всё ещё не подходит ИЛИ R/R от текущей цены мусорный — SKIP допустим и предпочтителен.");

        return sb.ToString();
    }

    private static bool IsSoConfirmation(LuxAlgoSignal signal)
    {
        if (signal.Indicator != "SO") return false;
        var et = signal.EventType?.ToLowerInvariant() ?? "";
        if (!et.Contains("confirmation")) return false;
        if (et.Contains("exit")) return false;
        return true;
    }
}
