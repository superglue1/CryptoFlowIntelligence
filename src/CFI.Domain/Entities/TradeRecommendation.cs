namespace CFI.Domain.Entities;

/// <summary>
/// Запись о торговой рекомендации от AI evaluator.
/// Используется для:
///   - Накопления истории решений (что AI решал и когда)
///   - Симуляции exits (PositionWatcher проверяет SL/TP против текущей цены)
///   - Расчёта PnL по виртуальным сделкам
///   - Сравнения 4 стратегий (A/B/C/D) на одинаковых триггерах
///   - Будущего обучения системы на накопленной статистике
///
/// Цикл жизни:
///   Open → закрытие по SL/TP/Time Stop/Manual → Closed
///   SKIP/WAIT записи сразу со статусом ClosedNoTrade
/// </summary>
public class TradeRecommendation
{
    public long Id { get; set; }

    // ---- Откуда: триггер и стратегия ----

    /// <summary>FK на luxalgo_signals.Id который породил это решение.</summary>
    public long TriggerSignalId { get; set; }

    /// <summary>"A" / "B" / "C" / "D". A — real trade, B/C/D — virtual.</summary>
    public string StrategyMode { get; set; } = null!;

    /// <summary>Символ из триггера (например "BTCUSDT.P").</summary>
    public string Symbol { get; set; } = null!;

    /// <summary>Таймфрейм триггера: "60" / "240".</summary>
    public string TriggerTf { get; set; } = null!;

    /// <summary>Тип события из LuxAlgo: "bullish confirmation+" и т.п.</summary>
    public string TriggerEventType { get; set; } = null!;

    // ---- Решение AI ----

    /// <summary>"ENTER" / "SKIP" / "WAIT".</summary>
    public string Decision { get; set; } = null!;

    /// <summary>"LONG" / "SHORT" / null.</summary>
    public string? Direction { get; set; }

    /// <summary>"A+" / "A" / "B" / "C" / null.</summary>
    public string? Grade { get; set; }

    public decimal? Entry { get; set; }
    public decimal? StopLoss { get; set; }
    public decimal? Tp1 { get; set; }
    public decimal? Tp2 { get; set; }

    public string? TrailRule { get; set; }
    public int? TimeStopHours { get; set; }

    /// <summary>JSON массив строк invalidation rules.</summary>
    public string InvalidationRulesJson { get; set; } = "[]";

    /// <summary>Обоснование решения от AI (на русском).</summary>
    public string Reasoning { get; set; } = "";

    // ---- Технические данные о вызове ----

    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int CacheReadTokens { get; set; }
    public int CacheCreationTokens { get; set; }

    /// <summary>Когда AI ответил. UTC.</summary>
    public DateTime CreatedAt { get; set; }

    // ---- Симуляция исполнения (заполняется PositionWatcher позже) ----

    /// <summary>
    /// "Open" — позиция активна, watcher следит за SL/TP
    /// "ClosedTp1" — закрыта на TP1
    /// "ClosedTp2" — закрыта на TP2
    /// "ClosedSl" — выбита по SL
    /// "ClosedTimeStop" — закрыта по time stop
    /// "ClosedManual" — закрыта вручную
    /// "ClosedNoTrade" — решение SKIP/WAIT, позиции не было
    /// </summary>
    public string Status { get; set; } = "Open";

    /// <summary>Цена закрытия. null если ещё Open или ClosedNoTrade.</summary>
    public decimal? ExitPrice { get; set; }

    /// <summary>PnL в R (риск-единицах). +2.0 = заработал 2 риска. -1.0 = выбит по SL.</summary>
    public decimal? PnlR { get; set; }

    /// <summary>Когда позиция закрылась. UTC.</summary>
    public DateTime? ClosedAt { get; set; }

    /// <summary>Сколько процентов позиции уже закрыто (для частичных TP).</summary>
    public decimal PercentClosed { get; set; }

    // ---- Post-trade analytics (MFE / MAE tracking) ----

    /// <summary>
    /// Максимальная цена в благоприятную сторону за время удержания позиции.
    /// LONG: max(price) — лучшая цена.
    /// SHORT: min(price) — лучшая цена.
    /// Используется для расчёта Maximum Favorable Excursion (MFE).
    /// </summary>
    public decimal? MaxFavorablePrice { get; set; }

    /// <summary>
    /// Максимальная цена в неблагоприятную сторону за время удержания позиции.
    /// LONG: min(price) — худшая цена.
    /// SHORT: max(price) — худшая цена.
    /// Используется для расчёта Maximum Adverse Excursion (MAE).
    /// </summary>
    public decimal? MaxAdversePrice { get; set; }

    // ---- Re-Entry Watcher (V2.1, май 2026) ----

    /// <summary>
    /// True если эта запись была создана повторным анализом (re-evaluation)
    /// предыдущего SKIP-решения. Используется для отдельной статистики ReEntry стратегий.
    /// </summary>
    public bool IsReEvaluation { get; set; }

    /// <summary>
    /// Если IsReEvaluation = true, ссылается на Id "родительского" SKIP-решения,
    /// которое инициировало это пересмотр.
    /// </summary>
    public long? ParentTradeId { get; set; }

    /// <summary>
    /// True если для этой SKIP-записи уже была произведена re-evaluation
    /// (или окно наблюдения закрылось приходом нового SO).
    /// Защита от повторных пересмотров одной и той же SKIP-записи.
    /// </summary>
    public bool HasBeenReEvaluated { get; set; }

    /// <summary>
    /// Накопленный score для re-evaluation на момент её запуска.
    /// null если re-evaluation так и не была запущена (HasBeenReEvaluated может быть true
    /// просто потому что пришёл новый SO — тогда тут будет реальный score, что был на тот момент).
    /// </summary>
    public int? ReEvaluationScore { get; set; }

    // ================= v3.1: Pullback Watcher =================

    /// <summary>Нижняя граница зоны отката из решения AI (pullback_zone.low). null = зоны нет.</summary>
    public decimal? PullbackZoneLow { get; set; }

    /// <summary>Верхняя граница зоны отката (pullback_zone.high).</summary>
    public decimal? PullbackZoneHigh { get; set; }

    /// <summary>none | armed | evaluated | zone_failed | expired.</summary>
    public string PullbackState { get; set; } = "none";

    /// <summary>Когда цена впервые коснулась зоны отката.</summary>
    public DateTime? PullbackTouchedAt { get; set; }

    // ---- Replay / Prompt backtest (V2.4, июнь 2026) ----

    /// <summary>
    /// Сериализованный TradeMarketContext, который был отправлен AI в момент решения.
    /// Позволяет офлайн прогонять новые версии промпта по старым ситуациям
    /// и сравнивать с фактическими исходами (PnlR / MFE / MAE).
    /// </summary>
    public string? ContextJson { get; set; }

    /// <summary>
    /// Версия промпта (AIAnalysisService.PromptVersion), которой принималось решение.
    /// Инкрементируется вручную при любом изменении инструкций или reference-дока.
    /// </summary>
    public string? PromptVersion { get; set; }

    // ---- Фикс ложного breakeven (V2.4) ----

    /// <summary>
    /// Момент фиксации TP1 (UTC). После TP1 PositionWatcher проверяет breakeven
    /// только по свечам, открывшимся ПОСЛЕ этого момента — иначе просадка,
    /// случившаяся ДО взятия TP1 в той же свече, ложно закрывает позицию в ноль.
    /// </summary>
    public DateTime? Tp1HitAt { get; set; }
}
