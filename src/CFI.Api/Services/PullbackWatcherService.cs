using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Application.Services;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Api.Services;

/// <summary>
/// Pullback Watcher (v3.1, июль 2026).
///
/// Проблема, которую решает: AI при SKIP указывает зону отката («вход станет
/// привлекательным от 64110-64185»), но никто её не сторожит — ReEntryWatcher
/// триггерится от НОВЫХ СОБЫТИЙ LuxAlgo, а не от цены. Если цена молча приходит
/// в зону — вход пропадает.
///
/// Лесенка состояний (по PullbackState родительской рекомендации):
///   none        → цена коснулась зоны                     → armed
///   armed       → (a) ЗАКРЫЛСЯ 1h-бар внутри зоны, ИЛИ
///                 (b) цена вышла из зоны в сторону сетапа  → AI pullback re-eval → evaluated
///   none/armed  → 1h-закрытие ЗА дальней стороной зоны    → zone_failed (без вызова AI)
///   любое       → зона старше TTL (48ч для 1h / 96ч для 4h) → expired
///
/// Ключевое отличие промпта от ReEntry: переоценка — это СВЕРКА ФАКТА С ПЛАНОМ,
/// а не оценка рынка заново. Bearish-события, возникшие ПО ХОДУ движения в зону
/// отката лонга — ожидаемое следствие самого отката, а не аргумент против сетапа.
/// Против сетапа играют только структурные сломы.
///
/// Свечи (RecentCandles/Atr14) подаются ТОЛЬКО в этот контекст — основной контур
/// оценки триггеров работает без свечей (осознанное решение владельца системы).
///
/// Созданные рекомендации получают StrategyMode = parent + "_Pullback"
/// (например B_NoBrief_Pullback). Пока эта пара не добавлена в settings.json
/// десктопа — решения только логируются и НЕ торгуются (безопасный запуск).
/// </summary>
public sealed class PullbackWatcherService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Сколько pullback-переоценок максимум на одну рекомендацию.
    /// 2 = «вход в зону» + «подтверждённый отбой». Первый выстрел раньше сжигался
    /// на входе в зону (AI честно отвечал «реакции ещё нет»), и на сам отбой,
    /// которого требуют условия валидности, спрашивать было уже некого.
    /// </summary>
    private const int MaxPullbackReEvals = 2;

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<PullbackWatcherService> _logger;

    public PullbackWatcherService(
        IServiceProvider serviceProvider,
        ILogger<PullbackWatcherService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("PullbackWatcher started — слежу за зонами отката SKIP/WAIT решений");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PullbackWatcher: ошибка тика");
            }

            try { await Task.Delay(PollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        // ВАЖНО: фильтра по HasBeenReEvaluated здесь БОЛЬШЕ НЕТ, и это не упущение.
        // Флаг общий на два независимых контура и означает для них разное:
        //   ReEntryWatcher.CloseStaleSkipsOnNewSoAsync ставит его ВСЕМ открытым
        //   SKIP по *_NoBrief этого ТФ при каждом новом SO Confirmation — для него
        //   это «запись закрыта, событийная переоценка окончена».
        //   Pullback читал его как «за записью больше не следим» и выбрасывал
        //   кандидата из наблюдения.
        // Живой случай (rec 321, 25.07): зона 64113.4-64266.9, в 18:00 бар закрылся
        // на 64391.4 — условие выстрела выполнено; в 19:00 пришёл новый SO, ReEntry
        // проставил флаг, и переоценка не состоялась вообще. Сетап отработал ровно
        // как модель предсказала, а спросить её не успели.
        // Плюс асимметрия: под нож попадают только *_NoBrief, у B и *_Candle
        // наблюдение живёт до TTL — то есть A/B сравнивал ветки с разным режимом
        // дожития.
        // У пулбека есть СВОЁ состояние (PullbackState) и свой лимит переоценок,
        // чужой флаг ему не нужен.
        var candidates = await db.Set<TradeRecommendation>()
            .Where(t => (t.Decision == "SKIP" || t.Decision == "WAIT")
                     && t.PullbackZoneLow != null
                     && t.PullbackZoneHigh != null
                     && (t.PullbackState == "none"
                      || t.PullbackState == "armed"      // легаси v3.x
                      || t.PullbackState == "a_armed"
                      || t.PullbackState == "b_broken")
                     && !t.IsReEvaluation
                     && (t.TriggerTf == "60" || t.TriggerTf == "240" || t.TriggerTf == "1D"))
            .ToListAsync(ct);

        if (candidates.Count == 0) return;

        // Сколько pullback-переоценок уже сделано по каждому кандидату.
        // Считаем детей по ParentTradeId и только с суффиксом _Pullback — чтобы
        // не смешивать с событийными переоценками ReEntryWatcher.
        var candidateIds = candidates.Select(c => c.Id).ToList();
        var reEvalCounts = await db.Set<TradeRecommendation>()
            .Where(t => t.ParentTradeId != null
                     && candidateIds.Contains(t.ParentTradeId.Value)
                     && t.StrategyMode.EndsWith("_Pullback"))
            .GroupBy(t => t.ParentTradeId!.Value)
            .Select(g => new { ParentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ParentId, x => x.Count, ct);

        var priceService = scope.ServiceProvider.GetRequiredService<IBinancePriceService>();
        var now = DateTime.UtcNow;
        var dirty = false;

        foreach (var group in candidates.GroupBy(c => c.Symbol))
        {
            var pw = await priceService.GetRecentPriceWindowAsync(group.Key, 1, ct);
            if (pw?.Last is not > 0) continue;
            var price = pw.Value.Last;

            // Активные зоны символа — для калитки «не спрашивать внутри встречной зоны».
            var opposingZones = await db.Set<OrderBlock>()
                .Where(b => b.Symbol == group.Key && (b.State == "active" || b.State == "breaker"))
                .Select(b => new { b.Direction, b.Tf, b.Low, b.High })
                .ToListAsync(ct);

            foreach (var rec in group)
            {
                // Последний ЗАКРЫТЫЙ бар РОДНОГО ТФ сетапа (1h→1h, 4h→4h, 1D→1d).
                // Последний элемент klines — формирующийся, берём предпоследний.
                // Так проверка отбоя/провала зоны идёт по ТФ самого сетапа,
                // а не по хардкоду 1h (это чинит вход на недосформированном баре).
                var barInterval = TfToInterval(rec.TriggerTf);
                var kl = await priceService.GetKlinesAsync(group.Key, barInterval, 3, ct);
                Kline? lastClosed = kl is { Count: >= 2 } ? kl[^2] : null;
                var ttlHours = rec.TriggerTf switch { "1D" => 240, "240" => 96, _ => 48 };
                if (now - rec.CreatedAt > TimeSpan.FromHours(ttlHours))
                {
                    rec.PullbackState = "expired";
                    dirty = true;
                    continue;
                }

                // v4.0: направление берём из РЕШЕНИЯ модели, а не из типа триггера.
                // Модель регулярно фейдит триггер (bullish confirmation -> SHORT).
                // Со старым выводом весь автомат зеркалился: «дальняя кромка»
                // считалась не с той стороны, отбой ловился наоборот.
                // TriggerEventType остаётся фоллбэком для старых записей.
                var isLong = !string.IsNullOrWhiteSpace(rec.Direction)
                    ? string.Equals(rec.Direction, "LONG", StringComparison.OrdinalIgnoreCase)
                    : rec.TriggerEventType.Contains("bullish", StringComparison.OrdinalIgnoreCase);

                var lo = rec.PullbackZoneLow!.Value;
                var hi = rec.PullbackZoneHigh!.Value;
                if (lo > hi) (lo, hi) = (hi, lo);

                // Всё считается ТОЛЬКО по закрытому бару родного ТФ.
                //   closedWithTrade    — закрытие за ближней кромкой В СТОРОНУ сделки
                //                        (шорт: ниже lo; лонг: выше hi)
                //   closedAgainstTrade — закрытие за дальней кромкой ПРОТИВ сделки
                //   barTouchedZone     — диапазон бара пересёк зону
                var closedWithTrade = lastClosed is { } cw &&
                    (isLong ? cw.Close > hi : cw.Close < lo);
                var closedAgainstTrade = lastClosed is { } ca &&
                    (isLong ? ca.Close < lo : ca.Close > hi);
                var barTouchedZone = lastClosed is { } bt && bt.Low <= hi && bt.High >= lo;

                // Бар несёт НОВУЮ информацию только если ЗАКРЫЛСЯ ПОСЛЕ создания
                // рекомендации: триггерный бар модель уже видела, когда выдавала SKIP.
                var tfMinutes = TfMinutes(rec.TriggerTf);
                var barIsNew = lastClosed is { } nb &&
                    nb.OpenTimeUtc.AddMinutes(tfMinutes) > rec.CreatedAt;

                // КАЛИТКА. Пока закрытие бара находится ВНУТРИ активной ВСТРЕЧНОЙ
                // зоны, рынок вердикта не вынес: зона либо удержит, либо сломается,
                // и модель может ответить только «ещё рано» (rec 318 — шорт внутри
                // живого bullish OB 63736-64560, запрос сгорел впустую).
                var opposingDir = isLong ? "bearish" : "bullish";
                var insideOpposing = lastClosed is { } io && opposingZones.Any(z =>
                    z.Direction == opposingDir && z.Tf == rec.TriggerTf &&
                    io.Close >= z.Low && io.Close <= z.High);

                // СЦЕНАРИЙ. Определяется положением зоны относительно цены.
                //   A — зона на стороне ОТКАТА (для шорта выше, для лонга ниже):
                //       ретест сопротивления/поддержки, торгуем ОТБОЙ от неё.
                //   B — зона на ВСТРЕЧНОЙ стороне: отскок от неё сигналом НЕ является,
                //       ждём ПРОБОЯ и возврата к пробитому уровню (breaker).
                var zoneMid = (lo + hi) / 2m;
                var scenarioA = isLong ? zoneMid < price : zoneMid > price;

                switch (rec.PullbackState)
                {
                    case "none":
                        if (scenarioA)
                        {
                            // Зона на стороне отката. Взвод по касанию.
                            if (closedAgainstTrade)
                            {
                                rec.PullbackState = "zone_failed";
                                dirty = true;
                                _logger.LogInformation(
                                    "PullbackWatcher: rec {Id} зона [{Lo}-{Hi}] принята закрытием {Close} — zone_failed",
                                    rec.Id, lo, hi, lastClosed!.Value.Close);
                            }
                            else if (barIsNew && barTouchedZone)
                            {
                                rec.PullbackState = "a_armed";
                                rec.PullbackTouchedAt = lastClosed!.Value.OpenTimeUtc;
                                dirty = true;
                                _logger.LogInformation(
                                    "PullbackWatcher: rec {Id} — сценарий A, касание зоны [{Lo}-{Hi}] " +
                                    "баром (low {Low}, high {High}), armed",
                                    rec.Id, lo, hi, lastClosed!.Value.Low, lastClosed!.Value.High);
                            }
                        }
                        else
                        {
                            // Зона встречная. Отскок от неё ИГНОРИРУЕМ полностью —
                            // это зона просто отрабатывает. Ждём слома.
                            if (barIsNew && closedWithTrade)
                            {
                                rec.PullbackState = "b_broken";
                                rec.PullbackTouchedAt = lastClosed!.Value.OpenTimeUtc;
                                dirty = true;
                                _logger.LogInformation(
                                    "PullbackWatcher: rec {Id} — сценарий B, зона [{Lo}-{Hi}] ПРОБИТА " +
                                    "закрытием {Close}, жду возврата к уровню",
                                    rec.Id, lo, hi, lastClosed!.Value.Close);
                            }
                        }
                        break;

                    case "armed":     // легаси-значение из v3.x — читаем как a_armed
                    case "a_armed":
                    case "b_broken":
                        if (closedAgainstTrade)
                        {
                            rec.PullbackState = "zone_failed";
                            dirty = true;
                            _logger.LogInformation(
                                "PullbackWatcher: rec {Id} зона [{Lo}-{Hi}] провалена закрытием {Close} — zone_failed",
                                rec.Id, lo, hi, lastClosed!.Value.Close);
                        }
                        else if (insideOpposing)
                        {
                            // Ждём молча: вердикта нет.
                        }
                        else
                        {
                            var doneEvals = reEvalCounts.TryGetValue(rec.Id, out var dc) ? dc : 0;
                            var touched = rec.PullbackTouchedAt ?? now;

                            // Бар — улика, только если он НЕ старше касания. Первая
                            // оценка: допуск в один бар (взвод мог случиться по фитилю
                            // того же бара — это и есть свеча отбоя). Повторная: строго
                            // новее прошлой оценки, иначе один бар дёргал бы AI
                            // каждые 60 секунд до конца часа.
                            var minOpen = doneEvals > 0 ? touched : touched.AddMinutes(-tfMinutes);
                            Kline? freshBar = (barIsNew && lastClosed is { } fb && fb.OpenTimeUtc >= minOpen)
                                ? lastClosed : null;

                            // ВЫСТРЕЛ. Закрытие внутри зоны событием НЕ является —
                            // в v3.x оно стреляло и жгло запросы (rec 316, 318).
                            //   A: отбой — бар коснулся зоны и закрылся обратно наружу
                            //      в сторону сделки. Касание уже подтверждено взводом.
                            //   B: ретест — бар должен ВЕРНУТЬСЯ к пробитому уровню
                            //      (коснуться его) и снова закрыться за ним.
                            var isB = rec.PullbackState == "b_broken";
                            var shouldEval = freshBar is not null && closedWithTrade
                                          && (!isB || barTouchedZone);

                            if (shouldEval)
                            {
                                var trigger = isB
                                    ? "ретест пробитого уровня с закрытием за ним"
                                    : "отбой от зоны с закрытием наружу";
                                _logger.LogInformation(
                                    "PullbackWatcher: rec {Id} — {Trigger} (переоценка {N} из {Max}), запускаю pullback re-eval",
                                    rec.Id, trigger, doneEvals + 1, MaxPullbackReEvals);
                                try
                                {
                                    var decision = await RunPullbackReEvalAsync(rec, price, trigger, scope, ct);
                                    if (decision is null)
                                    {
                                        rec.PullbackState = "evaluated";
                                        rec.HasBeenReEvaluated = true;
                                    }
                                    else if (decision == "ENTER" || doneEvals + 1 >= MaxPullbackReEvals)
                                    {
                                        rec.PullbackState = "evaluated";
                                        rec.HasBeenReEvaluated = true;
                                    }
                                    else
                                    {
                                        rec.PullbackTouchedAt = freshBar!.Value.OpenTimeUtc.AddMinutes(tfMinutes);
                                        _logger.LogInformation(
                                            "PullbackWatcher: rec {Id} — decision={Decision}, остаюсь в {State}",
                                            rec.Id, decision, rec.PullbackState);
                                    }
                                    dirty = true;
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogError(ex,
                                        "PullbackWatcher: re-eval упал для rec {Id} — попробую на следующем тике", rec.Id);
                                }
                            }
                        }
                        break;
                }
            }
        }

        if (dirty) await db.SaveChangesAsync(ct);
    }

    // ====================================================================
    // AI pullback re-evaluation
    // ====================================================================
    /// <returns>Decision созданной переоценки ("ENTER"/"SKIP"/"WAIT"), либо null —
    /// если переоценку сделать не удалось по невосстановимой причине.</returns>
    private async Task<string?> RunPullbackReEvalAsync(
        TradeRecommendation parent, decimal currentPrice, string fireReason,
        IServiceScope scope, CancellationToken ct)
    {
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();
        var ctxBuilder = scope.ServiceProvider.GetRequiredService<TradeMarketContextBuilder>();
        var aiService = scope.ServiceProvider.GetRequiredService<AIAnalysisService>();
        var logger = scope.ServiceProvider.GetRequiredService<TradeRecommendationLogger>();
        var priceService = scope.ServiceProvider.GetRequiredService<IBinancePriceService>();

        var originalTrigger = await db.LuxAlgoSignals
            .FirstOrDefaultAsync(s => s.Id == parent.TriggerSignalId, ct);
        if (originalTrigger is null)
        {
            _logger.LogWarning("PullbackWatcher: не найден исходный сигнал {Id} для rec {Rec}",
                parent.TriggerSignalId, parent.Id);
            return null;
        }

        var strategyMode = parent.StrategyMode + "_Pullback";

        var ctx = await ctxBuilder.BuildAsync(originalTrigger, strategyMode, ct);

        // Свечи + ATR — ТОЛЬКО здесь (в основном контуре свечей нет, это осознанно).
        var interval = TfToInterval(parent.TriggerTf);          // вкл. дневку (1D→1d)
        var klines = await priceService.GetKlinesAsync(parent.Symbol, interval, 45, ct);
        List<CandleDto>? candles = null;
        decimal? atr14 = null;
        if (klines is { Count: > 15 })
        {
            // ТОЛЬКО ЗАКРЫТЫЕ бары: последний элемент — формирующийся, выкидываем.
            // Иначе AI «читает» недосформированную свечу и достраивает паттерн,
            // которого ещё нет (галлюцинация hammer на SOL 230).
            var closed = klines.Take(klines.Count - 1).ToList();
            atr14 = ComputeAtr14(klines);
            candles = closed.TakeLast(30)
                .Select(k => new CandleDto(k.OpenTimeUtc.ToString("MM-dd HH:mm"),
                                           k.Open, k.High, k.Low, k.Close,
                                           Math.Round(k.Volume, 1),
                                           D: Math.Round(k.Delta, 1)))   // дельта в pullback
                .ToList();
        }

        ctx = ctx with
        {
            CurrentPrice = currentPrice,
            RecentCandles = candles,
            Atr14 = atr14
        };

        var request = new TradeEvaluationRequest(
            StrategyMode: strategyMode,
            TriggerDescription: BuildPullbackDescription(parent, originalTrigger, currentPrice, fireReason, atr14),
            RichContext: ctx);

        var result = await aiService.EvaluateTradeAsync(request, ct);

        // Дрифт-штамп entry к живой цене (как в ReEntry)
        if (result.Decision == "ENTER" && result.Entry is not null)
        {
            var drift = Math.Abs(result.Entry.Value - currentPrice);
            if (drift > currentPrice * 0.001m)
                result = result with { Entry = currentPrice };
        }

        var newId = await logger.LogReEvaluationAsync(
            triggerSignalId: originalTrigger.Id,
            strategyMode: strategyMode,
            symbol: parent.Symbol,
            triggerTf: parent.TriggerTf,
            triggerEventType: parent.TriggerEventType,
            result: result,
            parentTradeId: parent.Id,
            reEvaluationScore: 0, // 0 = pullback (по цене), не событийный score
            contextJson: System.Text.Json.JsonSerializer.Serialize(request),
            promptVersion: AIAnalysisService.PromptVersionFor(strategyMode));

        _logger.LogInformation(
            "PullbackWatcher: создана {Strategy} #{NewId} (parent SKIP #{ParentId}): decision={Decision} grade={Grade}",
            strategyMode, newId, parent.Id, result.Decision, result.Grade);

        return result.Decision;
    }

    /// <summary>
    /// v4.0: доктрина переоценки (три вопроса, правило про осциллятор, требования
    /// к стопу и grade) переехала в Resources/Prompts/pullback.md и приходит
    /// системным сообщением. Здесь остаётся ТОЛЬКО конкретика этого вызова —
    /// то, что меняется от случая к случаю и в файл попасть не может.
    /// </summary>
    private static string BuildPullbackDescription(
        TradeRecommendation parent, LuxAlgoSignal originalTrigger,
        decimal currentPrice, string fireReason, decimal? atr14)
    {
        var sb = new System.Text.StringBuilder();

        sb.AppendLine("PULLBACK RE-EVALUATION: цена достигла зоны отката, которую ты сам указал.");
        sb.AppendLine();
        sb.AppendLine($"Исходный триггер: {originalTrigger.Symbol} {originalTrigger.Indicator} " +
                      $"{originalTrigger.EventType} на {originalTrigger.Tf} @ {originalTrigger.Price}");
        sb.AppendLine($"Исходное решение: {parent.Decision} {parent.Direction} от " +
                      $"{parent.CreatedAt:yyyy-MM-dd HH:mm} UTC " +
                      $"({(int)(DateTime.UtcNow - parent.CreatedAt).TotalMinutes} минут назад)");
        sb.AppendLine($"Указанная тобой зона отката: [{parent.PullbackZoneLow} - {parent.PullbackZoneHigh}]");
        if (parent.PullbackTouchedAt is { } t)
            sb.AppendLine($"Цена коснулась зоны: {t:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine($"Причина текущего вызова: {fireReason}");
        sb.AppendLine($"ТЕКУЩАЯ рыночная цена СЕЙЧАС: {currentPrice}");
        if (atr14 is not null)
            sb.AppendLine($"Atr14 текущего ТФ: {atr14}");
        sb.AppendLine();
        sb.AppendLine("Reasoning исходного решения (твой собственный тезис):");
        sb.AppendLine(parent.Reasoning);

        return sb.ToString();
    }

    /// <summary>ATR(14) по закрытым свечам (последняя — формирующаяся, исключается).</summary>
    // ТФ сетапа → интервал klines Binance. Единая точка правды для pullback.
    private static string TfToInterval(string tf) => tf switch
    {
        "240" => "4h",
        "1D"  => "1d",
        "1W"  => "1w",
        _     => "1h"
    };

    // Длина бара ТФ в минутах — для окна свежести «бар закрылся в зоне».
    private static int TfMinutes(string tf) => tf switch
    {
        "240" => 240,
        "1D"  => 1440,
        "1W"  => 10080,
        _     => 60
    };

    private static decimal? ComputeAtr14(List<Kline> klines)
    {
        var closed = klines.Count >= 2 ? klines.Take(klines.Count - 1).ToList() : klines;
        if (closed.Count < 15) return null;
        decimal sum = 0;
        for (var i = closed.Count - 14; i < closed.Count; i++)
        {
            var prev = closed[i - 1].Close;
            var tr = Math.Max(closed[i].High - closed[i].Low,
                     Math.Max(Math.Abs(closed[i].High - prev), Math.Abs(closed[i].Low - prev)));
            sum += tr;
        }
        return Math.Round(sum / 14m, 2);
    }
}
