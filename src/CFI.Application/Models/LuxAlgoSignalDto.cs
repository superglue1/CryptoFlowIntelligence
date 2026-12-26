namespace CFI.Application.Models;

/// <summary>
/// Один LuxAlgo сигнал в формате готовом для AI prompt.
/// </summary>
public record LuxAlgoSignalDto(
    DateTime BarTime,
    string Tf,
    string Indicator,
    string EventType,
    decimal Price,
    decimal? LevelLow,
    decimal? LevelHigh,
    string? RawBracketContent,
    int MinutesAgo
);

/// <summary>
/// Агрегированное состояние одного индикатора на одном таймфрейме.
/// </summary>
public record IndicatorState(
    string Indicator,
    string Tf,
    LuxAlgoSignalDto? LastEvent,
    int EventsInLastHour,
    int EventsInLast4Hours,
    Dictionary<string, int> CountByEventType
);

/// <summary>
/// Активный структурный элемент (OB или FVG).
/// </summary>
public record ActiveStructuralElement(
    string Type,
    decimal Low,
    decimal High,
    DateTime CreatedAt,
    string State,
    int TestCount = 0,      // v2.9: число тестов блока (entered). 0 = свежий непротестированный
    int HoursInside = 0     // v2.9: сколько баров цена провела внутри блока (принятие)
);

/// <summary>
/// Детальная информация о крупной сделке для AI контекста.
/// </summary>
public record WhaleTradeDetail(
    int MinutesAgo,
    string Exchange,        // "binance" / "binance_futures"
    string Side,            // "Buy" / "Sell"
    decimal Price,
    decimal NotionalUsd,
    string Severity         // "Medium" / "High" / "Critical"
);

/// <summary>
/// Детальная информация о coordinated flow событии.
/// </summary>
public record CoordinatedFlowDetail(
    int MinutesAgo,
    string Direction,       // "BUY" / "SELL"
    int PairsCount,
    decimal TotalNotionalUsd,
    string Title            // "Coordinated SELL across 3 pairs (BTC, ETH, SOL) — total $518k"
);

/// <summary>
/// TWAP / iceberg паттерн.
/// </summary>
public record TwapPatternDetail(
    int MinutesAgo,
    string Direction,       // "buying" / "selling"
    decimal TotalNotionalUsd,
    string Title
);

/// <summary>
/// Smart money — Accumulation или Distribution сигнал.
/// </summary>
public record SmartMoneyDetail(
    int MinutesAgo,
    string Type,            // "Accumulation" / "Distribution"
    decimal Price,
    decimal NotionalUsd,
    string Title
);

/// <summary>
/// Сводка по Binance order flow + детали последних значимых событий.
///
/// Поля Recent* содержат конкретные события для AI контекста:
/// "за 8 минут назад был sell $1.2M на $80500" вместо "47 whale events".
/// Это позволяет AI оценивать grade точнее.
/// </summary>
public record BinanceFlowSummary(
    decimal? SpotNetFlowUsd,
    decimal? FuturesNetFlowUsd,
    decimal? SpotFuturesPremiumPct,
    int WhaleEvents1h,
    int CoordinatedEvents1h,
    int SmartMoneySignals1h,

    // Детали для AI решений (Шаг 8)
    List<WhaleTradeDetail> RecentLargeWhales,           // топ-10 крупнейших по notional за час
    List<CoordinatedFlowDetail> RecentCoordinatedFlow,  // последние 5 coordinated событий
    List<TwapPatternDetail> RecentTwapPatterns,         // последние 5 TWAP паттернов
    List<SmartMoneyDetail> RecentSmartMoney             // последние 3 smart money сигнала
);

/// <summary>
/// Один пик/провал волюм-профиля для AI контекста.
/// </summary>
public record VolumeNode(
    decimal PriceLevel,           // центр уровня
    decimal VolumePercent,        // % от общего объёма в окне (0-100)
    decimal DistanceFromPricePct  // отклонение от текущей цены: -2.3 (ниже) или +1.1 (выше)
);

/// <summary>
/// Volume Profile snapshot для одного окна.
///
/// POC = Point of Control = самый объёмный уровень.
/// VA  = Value Area = диапазон где сосредоточено ValueAreaPercent объёма (обычно 70%).
/// HVN = High Volume Node = пик гистограммы (магнит для цены).
/// LVN = Low Volume Node = провал гистограммы (тонкая ликвидность, цена пройдёт быстро).
///
/// PriceLocation:
///   "above_va"    — цена выше Value Area High (тонкая зона сверху, vacuum)
///   "at_vah"      — цена на VAH (сопротивление)
///   "in_va"       — цена внутри Value Area
///   "at_poc"      — цена на POC (равновесие)
///   "at_val"      — цена на VAL (поддержка)
///   "below_va"    — цена ниже Value Area Low (тонкая зона снизу, vacuum)
/// </summary>
public record VolumeProfileSnapshot(
    string WindowLabel,           // "24h" / "7d" / "30d"
    DateTime WindowStart,
    DateTime WindowEnd,
    decimal WindowLow,
    decimal WindowHigh,

    decimal Poc,                  // самый объёмный уровень
    decimal Vah,                  // Value Area High
    decimal Val,                  // Value Area Low
    decimal ValueAreaPercent,     // 70 (стандарт)

    List<VolumeNode> HvnLevels,   // top-3 пика после POC (без самого POC)
    List<VolumeNode> LvnLevels,   // top-3 провала (низкая активность)

    string PriceLocation,         // см. выше
    decimal PricePercentile,      // 0-100, где цена в диапазоне [WindowLow..WindowHigh]

    // Метаданные качества данных
    string Source,                // "trades" (raw, точный) | "hourly_summaries" (агрегаты, приближение)
    int SampleCount               // сколько источников использовано (trades или часов)
);

/// <summary>
/// Детальный разбор триггерной свечи (1h или 4h):
/// что произошло ВНУТРИ свечи на которой случился SO Confirmation+.
/// </summary>
public record TriggerCandleDetail(
    DateTime BarStart,
    DateTime BarEnd,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,

    // Flow за свечу
    int TotalTrades,
    decimal BuyVolumeUsd,
    decimal SellVolumeUsd,
    decimal NetFlowUsd,

    // События LuxAlgo в этой свече (PAC OB / FVG / OSC reversal / и т.д.)
    List<LuxAlgoSignalDto> EventsInBar,

    // Whale активность в этой свече
    List<WhaleTradeDetail> WhalesInBar,

    // Поведение цены — простая классификация по форме свечи
    // "bullish_engulf" / "bearish_engulf" / "doji" /
    // "long_upper_wick" / "long_lower_wick" / "narrow_range" / "wide_range_bullish" / "wide_range_bearish" / "normal"
    string PriceShape
);

/// <summary>
/// Агрегированная сводка flow для длинных окон (24h / 6h без детального списка whale events).
/// Используется для Strategy C (24h окно) — детали whales суммируются, чтобы не утопить AI в списке из ~50+ событий.
/// </summary>
public record AggregatedFlowSummary(
    DateTime WindowStart,
    DateTime WindowEnd,
    int WindowHours,

    // Общий net flow
    decimal? SpotNetFlowUsd,
    decimal? FuturesNetFlowUsd,
    decimal? CombinedNetFlowUsd,

    // Whale events — только агрегаты, не списки
    int WhaleBuyCount,
    int WhaleSellCount,
    decimal WhaleBuyVolumeUsd,
    decimal WhaleSellVolumeUsd,

    // Top-5 крупнейших whales за всё окно (детально)
    List<WhaleTradeDetail> TopWhales,

    // Coordinated flow — направление и количество
    int CoordinatedBuyEvents,
    int CoordinatedSellEvents,

    // TWAP — общий bias
    string TwapBias,              // "buying_dominant" / "selling_dominant" / "mixed" / "none"

    // Premium
    decimal? SpotFuturesPremiumPct,
    decimal? PremiumChangeOverWindow,  // изменение премии за период
    decimal? PremiumAtWindowStart,
    decimal? PremiumAtWindowEnd
);

/// <summary>
/// Полный контекст рынка для AI trade decision.
///
/// MarketBrief оставлен в record как nullable для обратной совместимости со старыми записями
/// в trade_recommendations. В новом потоке не передаётся (null).
/// </summary>
public record TradeMarketContext(
    string Symbol,
    DateTime GeneratedAt,
    decimal? CurrentPrice,
    LuxAlgoSignalDto TriggerSignal,
    string StrategyMode,
    List<LuxAlgoSignalDto> RecentSignals1h,
    List<LuxAlgoSignalDto> RecentSignals4h,
    List<LuxAlgoSignalDto> RecentSignalsDaily,             // 1D сигналы (для E)
    List<LuxAlgoSignalDto> RecentSignalsWeekly,            // 1W сигналы (для F)
    List<IndicatorState> IndicatorStates,
    List<ActiveStructuralElement> ActiveOrderBlocks,
    List<ActiveStructuralElement> ActiveFairValueGaps,
    IndicatorVolumeProfile? VolumeProfile,                 // POC/VAH/VAL от pivot-anchored VP индикатора (base стратегии)
    BinanceFlowSummary? BinanceFlow,                       // legacy: null (поток сделок отключён)
    AggregatedFlowSummary? AggregatedFlow,                 // legacy: null
    TriggerCandleDetail? TriggerCandle,                    // legacy: null
    VolumeProfileSnapshot? VolumeProfile24h,               // legacy: null
    VolumeProfileSnapshot? VolumeProfile7d,                // legacy: null
    VolumeProfileSnapshot? VolumeProfile30d,               // legacy: null
    CFI.Application.Services.AIAnalysisResult? MarketBrief,// legacy: null
    List<CandleDto>? RecentCandles = null,                 // v3.0: последние ~30 свечей ТФ триггера (OHLCV)
    decimal? Atr14 = null,                                 // v3.0: ATR(14) по закрытым свечам ТФ триггера

    // v3.7: структурные уровни, посчитанные по клайнам ТФ триггера.
    // Это ПЛОСКИЕ ЧИСЛА, а не свечи: список баров сюда не попадает, поэтому
    // ветки без свечей (B / C) не превращаются в свечные — они лишь получают
    // якоря того же рода, что кромки OB и FVG.
    // Свинг = трёхбарный фрактал (бар, чей экстремум выше/ниже обоих соседей),
    // подтверждается закрытием следующего бара и не перерисовывается.
    List<decimal>? SwingHighs = null,                      // 2 ближайших сверху, по возрастанию
    List<decimal>? SwingLows = null,                       // 2 ближайших снизу, по убыванию
    decimal? PrevDayHigh = null,                           // хай предыдущих суток (1d клайн)
    decimal? PrevDayLow = null,                            // лой предыдущих суток

    // v3.8: числовое состояние осциллятора. До 27.07.2026 metadata у OSC-алертов
    // была пустой, и в контекст уходили ТОЛЬКО строки событий — по ним нельзя
    // отличить поток, падающий четвёртые сутки, от стоящего на месте. Живой
    // пример: 27–31.07 на 4h Money Flow монотонно шёл 50.5 → 43.4 (25 баров)
    // против растущей цены, а в ленте все 25 баров выглядели как weak/weak.
    OscillatorState? Oscillator = null
);

/// <summary>
/// v3.8: числовое состояние OSC на ТФ ветки, из metadata последнего OSC-события.
///
/// Overflow. Поля bull_overflow / bear_overflow равны РОВНО 50, когда overflow
/// не активен, и отклоняются от 50, когда активен: bull_overflow = moneyflow − 10,
/// bear_overflow = moneyflow + 10. Смещение на 10 постоянно (проверено на 15
/// срабатываниях, совпадение до десятого знака) — это способ ОТРИСОВКИ, чтобы
/// светлая волна легла рядом с полтинником, а не признак фиксированного порога.
///
/// ВАЖНО: граница 60/40 — условие НЕОБХОДИМОЕ, но не достаточное. Замер по 213
/// барам: за границей 48 баров, из них 11 БЕЗ overflow (23%). Гасит второе
/// условие — по доке «excessive liquidity relative to a trend length».
/// Поэтому Overflow берётся ИЗ ПОЛЕЙ; вычисление из moneyflow сравнением с 60/40
/// дало бы ~23% ложных срабатываний.
///
/// Money Flow Thresholds (белая и синяя линии на графике) к overflow отношения
/// НЕ имеют: линии гуляют примерно от 30 до 68, а все срабатывания сидят узкой
/// полосой сразу за 60/40.
/// </summary>
public record OscillatorState(
    string Tf,
    decimal MoneyFlow,            // текущее значение, 50 = середина
    decimal MoneyFlowThen,        // значение на самом старом баре окна
    decimal MoneyFlowDelta,       // MoneyFlow − MoneyFlowThen (знак = направление потока)
    int BarsBack,                 // сколько баров между Then и текущим
    decimal HyperWave,
    decimal HyperWaveSignal,      // сигнальная линия; HyperWave выше неё = бычья сторона
    string? Overflow,             // "bullish" | "bearish" | null — состояние ТЕКУЩЕГО бара
    decimal? OverflowDepth,       // насколько поток перебрал 60/40; null если Overflow null
    string? LastOverflow,         // последний overflow В ОКНЕ, даже если сейчас его нет
    int? LastOverflowBarsAgo,     // 0 = прямо сейчас; null = в окне не было ни одного
    DateTime BarTime,
    int MinutesAgo
);

/// <summary>
/// v3.0: одна свеча ТФ триггера для AI-контекста.
/// T — время открытия бара UTC ("MM-dd HH:mm"), O/H/L/C — цены, V — объём.
/// Последняя свеча списка может быть ещё ФОРМИРУЮЩЕЙСЯ (текущий бар).
/// </summary>
public record CandleDto(
    string T,
    decimal O,
    decimal H,
    decimal L,
    decimal C,
    decimal V,
    decimal? D = null   // v3.3: дельта бара (агрессия покупателей − продавцов). null = не подана.
);

/// <summary>
/// Состояние Volume Profile от pivot-anchored VP индикатора (приходит через webhook,
/// indicator="VP", event_type="vp_state"). Хранится в luxalgo_signals, metadata содержит
/// poc/vah/val/profile_high/profile_low. Подтягивается для base стратегий (не NoBrief).
/// </summary>
public record IndicatorVolumeProfile(
    string Tf,
    decimal Poc,
    decimal Vah,
    decimal Val,
    decimal ProfileHigh,
    decimal ProfileLow,
    DateTime BarTime,
    int MinutesAgo
);
