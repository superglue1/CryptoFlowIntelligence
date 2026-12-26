using CFI.Application.Services;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Api.Services;

/// <summary>
/// Background service который слушает канал новых LuxAlgo сигналов и автоматически
/// запускает обработку:
///
///   1. SO Confirmation/Confirmation+ → AI evaluator для Strategies A/B/C
///   2. BACKTESTER buy/sell → детерминированная Strategy D (реверсивная, без AI)
///
/// Маршрутизация AI (SO):
///   - tf="60"  → Strategy A + Strategy B (параллельно)
///   - tf="240" → Strategy C
///
/// Маршрутизация Strategy D (BACKTESTER):
///   - "buy"  → закрыть SHORT (если есть открытый), открыть LONG
///   - "sell" → закрыть LONG (если есть открытый), открыть SHORT
///   - Без AI вызова
///   - Без SL/TP — реверсивная логика, выход только при противоположном сигнале
/// </summary>
public sealed class SignalRouterService : BackgroundService
{
    /// <summary>
    /// Задержка перед запуском AI после получения SO Confirmation+.
    /// Даёт LuxAlgo время прислать остальные сигналы той же свечи
    /// (PAC CHoCH+, OB, OSC confluence — обычно прилетают в течение 1-5 секунд).
    /// AI получает полный контекст вместо устаревшего.
    /// </summary>
    private static readonly TimeSpan AiTriggerDelay = TimeSpan.FromSeconds(30);

    private readonly SignalRouterChannel _channel;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SignalRouterService> _logger;

    public SignalRouterService(
        SignalRouterChannel channel,
        IServiceScopeFactory scopeFactory,
        ILogger<SignalRouterService> logger)
    {
        _channel = channel;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SignalRouterService started — слушаю канал LuxAlgo сигналов");

        try
        {
            await foreach (var signalId in _channel.ReadAllAsync(stoppingToken))
            {
                await ProcessSignalAsync(signalId, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SignalRouterService crashed unexpectedly");
        }
    }

    private async Task ProcessSignalAsync(long signalId, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

            var signal = await db.LuxAlgoSignals.FirstOrDefaultAsync(s => s.Id == signalId, ct);
            if (signal is null)
            {
                _logger.LogWarning("SignalRouter: signal {Id} not found in DB", signalId);
                return;
            }

            // V2.9: Order Block Tracker — инкрементально ведём состояние блоков в order_blocks.
            // ДО ReEntryWatcher и до HandleSoSignalAsync — чтобы контекст любого AI-вызова,
            // порождённого этим же сигналом, уже видел обновлённое состояние блоков.
            if (signal.Indicator == "PAC")
            {
                var obTracker = scope.ServiceProvider
                    .GetRequiredService<CFI.Application.Abstractions.IOrderBlockTracker>();
                await obTracker.ApplyAsync(signal, ct);
            }

            // Re-Entry Watcher (V2.1): на ВСЕ LuxAlgo сигналы (SO/PAC/OSC) — оценить
            // открытые SKIP и при необходимости запустить AI re-evaluation.
            // Это происходит ДО основной обработки SO, чтобы старые SKIP успели
            // закрыться до создания новых (CloseStaleSkipsOnNewSoAsync).
            // VP — это состояние (POC/VAH/VAL), не триггер — в re-entry не участвует.
            if (signal.Indicator != "BACKTESTER" && signal.Indicator != "VP")
            {
                var reEntryWatcher = scope.ServiceProvider.GetRequiredService<ReEntryWatcherService>();
                await reEntryWatcher.OnNewLuxAlgoSignalAsync(signal, ct);
            }

            // Основная маршрутизация
            if (signal.Indicator == "SO")
            {
                await HandleSoSignalAsync(signal, ct);
            }
            else if (signal.Indicator == "BACKTESTER")
            {
                await HandleBacktesterSignalAsync(signal, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SignalRouter: ошибка обработки signal {Id}", signalId);
        }
    }

    // ====================================================================
    // SO Confirmation/+ → Strategies A/B/C через AI
    // ====================================================================
    private Task HandleSoSignalAsync(LuxAlgoSignal signal, CancellationToken ct)
    {
        if (!signal.EventType.Contains("confirmation", StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;
        if (signal.EventType.Contains("exit", StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;

        // V3.2: confirmation на 1h дополнительно уходит в B_Candle — третий параллельный
        // прогон ТОГО ЖЕ триггера, но со свечами в контексте и с addendum-промптом
        // (ранние развороты + проверка геометрии). B и B_NoBrief получают его как и
        // раньше, поэтому A/B честный: один сигнал — три решения.
        //
        // V3.7: ограничение «только голый confirmation» СНЯТО для 1h и 4h.
        // Причина — 24.07: bearish confirmation+ на 64975, B и B_NoBrief отказались,
        // сославшись на три strong bullish confluence подряд (07:00–09:00). При этом
        // цена в те же часы шла ВНИЗ 65470→65274→65088, а бар 07:00 дал отказ от 65780
        // на тройном объёме (V 12855, верхний фитиль 310, дельта −161) с четырьмя
        // lower-close подряд следом. Candle-аддендум прямо запрещает считать встречный
        // OSC дисквалификатором, и свечи этот отказ показывали — но ветка не
        // запускалась, потому что триггер был с плюсом. Дальше ушли на 63666.
        // Дневку не трогаем: там своя частота и отдельная цена вызова.
        var isPlus = signal.EventType.Contains('+');

        // Маршрутизация:
        //   1h trigger → B + B_NoBrief + B_Candle
        //   4h trigger → C + C_NoBrief + C_Candle
        //   1D trigger → E + E_NoBrief (+ E_Candle, только если триггер без «+»)
        var strategies = signal.Tf switch
        {
            // V2.3: A временно отключена из-за Tier 1 rate limit
            "60"  => new[] { /*"A",*/ "B", "B_NoBrief", "B_Candle" },
            "240" => new[] { "C", "C_NoBrief", "C_Candle" },   // v3.3: свечи на 4h
            "1D" => isPlus
                ? new[] { "E", "E_NoBrief" }
                : new[] { "E", "E_NoBrief", "E_Candle" },   // v3.3: свечи на дневке (кейс 2 июля)
            "1W" => new[] { "F", "F_NoBrief" },             // недельный — Candle не заводим
            _ => Array.Empty<string>()
        };

        if (strategies.Length == 0)
        {
            _logger.LogInformation(
                "SignalRouter: SO signal {Id} tf={Tf} не маршрутизируем",
                signal.Id, signal.Tf);
            return Task.CompletedTask;
        }

        _logger.LogInformation(
            "SignalRouter: получен SO signal {Id} ({Symbol} {Tf} {Event}) — запуск AI [{Strategies}] через {Delay}с",
            signal.Id, signal.Symbol, signal.Tf, signal.EventType,
            string.Join(",", strategies), AiTriggerDelay.TotalSeconds);

        // Fire-and-forget с задержкой: SignalRouter сразу обрабатывает следующий сигнал из очереди,
        // а AI вызывается через AiTriggerDelay секунд (чтобы прилетели остальные алерты той же свечи).
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(AiTriggerDelay, ct);

                _logger.LogInformation(
                    "SignalRouter: запускаю AI стратегии [{Strategies}] для signal {Id}",
                    string.Join(",", strategies), signal.Id);

                var tasks = strategies.Select(strategy =>
                    RunAiStrategyAsync(signal.Id, strategy, ct)).ToArray();
                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException) { /* отмена сервиса — нормально */ }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SignalRouter: ошибка в delayed AI запуске для signal {Id}", signal.Id);
            }
        }, ct);

        return Task.CompletedTask;
    }

    private async Task RunAiStrategyAsync(long signalId, string strategyMode, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();
        var ctxBuilder = scope.ServiceProvider.GetRequiredService<TradeMarketContextBuilder>();
        var aiService = scope.ServiceProvider.GetRequiredService<AIAnalysisService>();
        var logger = scope.ServiceProvider.GetRequiredService<TradeRecommendationLogger>();

        try
        {
            var signal = await db.LuxAlgoSignals.FirstOrDefaultAsync(s => s.Id == signalId, ct);
            if (signal is null) return;

            var ctx = await ctxBuilder.BuildAsync(signal, strategyMode, ct);

            // V3.2: свечи ТФ триггера + ATR — ТОЛЬКО для B_Candle. Остальные стратегии
            // контекст получают прежний, байт-в-байт (иначе A/B теряет смысл).
            if (AIAnalysisService.IsCandleStrategy(strategyMode))
            {
                var priceService = scope.ServiceProvider
                    .GetRequiredService<CFI.Application.Abstractions.IBinancePriceService>();
                ctx = await CandleContextAttacher.AttachAsync(
                    ctx, priceService, signal.Symbol, signal.Tf, ct);
            }
            // V3.7: B и C получают структурные уровни (свинги + хай/лой прошлых суток)
            // БЕЗ массива свечей. Причина — вход упирался в отсутствие якоря: стоп
            // и цели приходилось привязывать к кромкам зон, а когда зон рядом не было,
            // числа брались с потолка. Свинг — такой же плоский уровень, как кромка OB,
            // прочитать по нему паттерн или дельту нельзя, поэтому свечная доктрина
            // в этих ветках не заводится.
            // Список стратегий задан ЯВНО: *_NoBrief остаются контрольной группой на
            // голом LuxAlgo, E и F не трогаем.
            else if (strategyMode is "B" or "C")
            {
                var priceService = scope.ServiceProvider
                    .GetRequiredService<CFI.Application.Abstractions.IBinancePriceService>();
                ctx = await CandleContextAttacher.AttachLevelsOnlyAsync(
                    ctx, priceService, signal.Symbol, signal.Tf, ct);
            }

            var triggerDesc = $"{signal.Symbol} SO {signal.EventType} on {signal.Tf}m @ {signal.Price} " +
                             $"(bar_time: {signal.BarTime:yyyy-MM-dd HH:mm} UTC)";

            var request = new TradeEvaluationRequest(
                StrategyMode: strategyMode,
                TriggerDescription: triggerDesc,
                RichContext: ctx
            );

            var result = await aiService.EvaluateTradeAsync(request, ct);

            // Replay (V2.4): сохраняем ВЕСЬ request (StrategyMode + TriggerDescription +
            // RichContext) — ровно то, что видел AI. Replay = десериализация
            // TradeEvaluationRequest + повторный EvaluateTradeAsync с новым промптом.
            var ctxJson = System.Text.Json.JsonSerializer.Serialize(request);

            var recId = await logger.LogAsync(
                triggerSignalId: signal.Id,
                strategyMode: strategyMode,
                symbol: signal.Symbol,
                triggerTf: signal.Tf,
                triggerEventType: signal.EventType,
                result: result,
                contextJson: ctxJson,
                promptVersion: AIAnalysisService.PromptVersionFor(strategyMode),
                ct: ct);

            _logger.LogInformation(
                "SignalRouter [{Strategy}]: signal {SigId} → recommendation {RecId} decision={Decision} grade={Grade}",
                strategyMode, signal.Id, recId, result.Decision, result.Grade ?? "-");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "SignalRouter [{Strategy}]: ошибка для signal {SigId}",
                strategyMode, signalId);
        }
    }

    // ====================================================================
    // BACKTESTER → Strategy D (детерминированная, реверсивная)
    // ====================================================================
    private async Task HandleBacktesterSignalAsync(LuxAlgoSignal signal, CancellationToken ct)
    {
        var action = signal.EventType.Trim().ToLowerInvariant();
        string newDirection;
        string opposite;

        if (action == "buy")
        {
            newDirection = "LONG";
            opposite = "SHORT";
        }
        else if (action == "sell")
        {
            newDirection = "SHORT";
            opposite = "LONG";
        }
        else
        {
            _logger.LogWarning(
                "SignalRouter [D]: signal {Id} EventType='{Event}' не buy/sell — пропускаю",
                signal.Id, signal.EventType);
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        try
        {
            // 1. Закрыть предыдущую открытую позицию противоположного направления
            var openOpposite = await db.TradeRecommendations
                .Where(t => t.StrategyMode == "D"
                         && t.Symbol == signal.Symbol
                         && t.Status == "Open"
                         && t.Direction == opposite)
                .FirstOrDefaultAsync(ct);

            if (openOpposite is not null)
            {
                openOpposite.Status = "ClosedReverse";
                openOpposite.ExitPrice = signal.Price;
                openOpposite.ClosedAt = DateTime.UtcNow;
                openOpposite.PercentClosed = 100m;

                // PnL в процентах (без SL не можем посчитать R, используем %)
                if (openOpposite.Entry is not null && openOpposite.Entry > 0)
                {
                    var moveAbs = openOpposite.Direction == "SHORT"
                        ? openOpposite.Entry.Value - signal.Price
                        : signal.Price - openOpposite.Entry.Value;

                    openOpposite.PnlR = moveAbs / openOpposite.Entry.Value * 100m;
                }

                _logger.LogInformation(
                    "SignalRouter [D]: закрываю #{Id} {Dir} entry={Entry} exit={Exit} pnl%={Pnl:F2}",
                    openOpposite.Id, openOpposite.Direction,
                    openOpposite.Entry, signal.Price, openOpposite.PnlR);
            }

            // 2. Открыть новую позицию
            var newRec = new TradeRecommendation
            {
                TriggerSignalId = signal.Id,
                StrategyMode = "D",
                Symbol = signal.Symbol,
                TriggerTf = signal.Tf,
                TriggerEventType = signal.EventType,
                Decision = "ENTER",
                Direction = newDirection,
                Grade = null,
                Entry = signal.Price,
                StopLoss = null,
                Tp1 = null,
                Tp2 = null,
                TrailRule = null,
                TimeStopHours = null,
                InvalidationRulesJson = "[]",
                Reasoning = $"Strategy D (LuxAlgo Backtester): {action.ToUpperInvariant()} signal " +
                            $"(new_overflow + smart_trail + hyperwave confluence). Реверсивный exit.",
                InputTokens = 0,
                OutputTokens = 0,
                CacheReadTokens = 0,
                CacheCreationTokens = 0,
                CreatedAt = DateTime.UtcNow,
                Status = "Open",
                PercentClosed = 0m
            };

            db.TradeRecommendations.Add(newRec);
            await db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "SignalRouter [D]: открыта новая позиция #{Id} {Dir} @ {Price}",
                newRec.Id, newDirection, signal.Price);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SignalRouter [D]: ошибка обработки signal {Id}", signal.Id);
        }
    }
}
