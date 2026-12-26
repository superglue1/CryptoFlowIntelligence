using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Domain.Entities;

namespace CFI.Application.Services;

/// <summary>
/// Собирает TradeMarketContext для AI evaluator из БД.
///
/// ВЕРСИЯ 2 (май 2026) — изменения относительно V1:
///   - Flow окно расширено: B → 6h, C → 24h (вместо 1h/4h привязки к свече)
///   - Для 24h окна используется АГРЕГИРОВАННАЯ сводка (без списка из 50+ whale events)
///   - Добавлен TriggerCandleDetail (детально что было в триггерной свече)
///   - Добавлены VolumeProfile snapshots на 3 окна: 24h, 7d, 30d
///   - MarketBrief УБРАН из основного потока (поле остаётся в record как null)
///
/// Ключевая логика:
///   - LuxAlgo сигналы читаются за окно от current_time
///   - Flow читается за окно ДО МОМЕНТА ТРИГГЕРА (воспроизводимость для replay)
///   - Volume Profile считается на момент триггера (3 окна)
///
/// Стратегии:
///   A (Strict MTF)    → 1h+4h, flow 6h детально
///   B (1h Pure)       → 1h,    flow 6h детально, MarketBrief убран
///   C (4h Swing)      → 4h,    flow 24h агрегированно, MarketBrief убран
///   B_NoBrief / C_NoBrief → только LuxAlgo, БЕЗ flow/brief/VP (чистый тест)
/// </summary>
public sealed class TradeMarketContextBuilder
{
    private readonly ILuxAlgoSignalReader _signalReader;
    private readonly IBinanceFlowReader _flowReader;
    private readonly IVolumeProfileService _volumeProfileService;
    private readonly ITriggerCandleDetailBuilder _triggerCandleBuilder;
    private readonly IOrderBlockStore _orderBlockStore;
    private readonly IImbalanceStore _imbalanceStore; // v3.5

    public TradeMarketContextBuilder(
        ILuxAlgoSignalReader signalReader,
        IBinanceFlowReader flowReader,
        IVolumeProfileService volumeProfileService,
        ITriggerCandleDetailBuilder triggerCandleBuilder,
        IOrderBlockStore orderBlockStore,
        IImbalanceStore imbalanceStore /* v3.5 */)
    {
        _signalReader = signalReader;
        _flowReader = flowReader;
        _volumeProfileService = volumeProfileService;
        _triggerCandleBuilder = triggerCandleBuilder;
        _orderBlockStore = orderBlockStore;
        _imbalanceStore = imbalanceStore; // v3.5
    }

    public async Task<TradeMarketContext> BuildAsync(
        LuxAlgoSignal triggerSignal,
        string strategyMode,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var symbol = triggerSignal.Symbol;

        // ----------------------------------------------------------------
        // 1. Какие ТФ читаем LuxAlgo события
        //    Re-entry стратегии (B_NoBrief_ReEntry, C_NoBrief_ReEntry) идентичны
        //    своим NoBrief родителям — те же ТФ, те же данные.
        // ----------------------------------------------------------------
        var tfsToRead = strategyMode switch
        {
            "A" => new[] { "60", "240" },
            "B" or "B_NoBrief" or "B_NoBrief_ReEntry" => new[] { "60" },
            // V3.2/3.3: свечное семейство. VP отключён глобально (см. useVp ниже).
            // Свечи прикрепляются отдельно, в SignalRouter через CandleContextAttacher.
            "B_Candle" or "B_Candle_Pullback" or "B_Candle_ReEntry" => new[] { "60" },
            "C_Candle" or "C_Candle_Pullback" or "C_Candle_ReEntry" => new[] { "240" },
            "E_Candle" or "E_Candle_Pullback" or "E_Candle_ReEntry" => new[] { "1D" },
            "C" or "C_NoBrief" or "C_NoBrief_ReEntry" => new[] { "240" },
            "E" or "E_NoBrief" or "E_NoBrief_ReEntry" => new[] { "1D" },
            "F" or "F_NoBrief" or "F_NoBrief_ReEntry" => new[] { "1W" },
            _   => new[] { triggerSignal.Tf }
        };

        // ----------------------------------------------------------------
        // 2. LuxAlgo сигналы по нужным ТФ. GetRecentSignalsAsync возвращает ВСЕ
        //    индикаторы (включая VP) — VP отделяем для отдельного поля ниже.
        // ----------------------------------------------------------------
        var rawByTf = new Dictionary<string, List<LuxAlgoSignal>>();
        foreach (var tf in tfsToRead.Distinct())
        {
            rawByTf[tf] = await _signalReader.GetRecentSignalsAsync(
                symbol, tf, SinceForTf(tf, now), LimitForTf(tf), ct);
        }

        List<LuxAlgoSignalDto> DtosFor(string tf) =>
            rawByTf.TryGetValue(tf, out var list)
                ? list.Where(s => s.Indicator != "VP").Select(s => ToDto(s, now)).ToList()
                : new List<LuxAlgoSignalDto>();

        var dto1h   = DtosFor("60");
        var dto4h   = DtosFor("240");
        var dtoDay  = DtosFor("1D");
        var dtoWeek = DtosFor("1W");
        var triggerDto = ToDto(triggerSignal, now);

        var states = BuildIndicatorStates(new[]
        {
            ("60", dto1h), ("240", dto4h), ("1D", dtoDay), ("1W", dtoWeek)
        });

        var allSignals = dto1h.Concat(dto4h).Concat(dtoDay).Concat(dtoWeek).ToList();
        // V2.9: OB — из материализованной таблицы order_blocks (настоящий CreatedAt,
        // TestCount/HoursInside, нет 6h-слепоты и воскресших mitigated-блоков).
        // Fallback на старую реконструкцию из ленты, если таблица ещё не забэкфилена.
        var activeOBs = await _orderBlockStore.GetActiveAsync(symbol, tfsToRead, 5, ct);
        if (activeOBs.Count == 0)
            activeOBs = ExtractActiveStructural(allSignals, "order block");
        // V3.5: FVG — из материализованной таблицы (границы посчитаны из klines).
        // Fallback на реконструкцию из ленты, пока таблица не забэкфилена.
        var activeFVGs = await _imbalanceStore.GetActiveAsync(symbol, tfsToRead, 5, ct);
        if (activeFVGs.Count == 0)
            activeFVGs = ExtractActiveStructural(allSignals, "imbalance");

        // ----------------------------------------------------------------
        // 3. Volume Profile (от pivot-anchored VP индикатора) — только для base
        //    стратегий, НЕ NoBrief. Это и есть A/B тест: NoBrief (только LuxAlgo)
        //    vs base (LuxAlgo + VP). Берём последний vp_state для символа на ТФ триггера.
        //
        //    Flow / TriggerCandle / старые VP-из-trades / Brief больше НЕ собираются
        //    (поток сделок отключён) — в контексте они null.
        // ----------------------------------------------------------------
        // VP отключён ТОЛЬКО для pullback и свечного семейства (по требованию).
        // Основные Brief-стратегии (B, C, E) VP получают, как и раньше — их не трогаем.
        // NoBrief по определению без VP. Итог:
        //   B / C / E                → VP есть (Brief, без изменений)
        //   *_NoBrief                → VP нет (как было)
        //   *_Pullback / *_Candle    → VP нет (новое)
        var useVp = !strategyMode.Contains("_NoBrief", StringComparison.Ordinal)
                 && !strategyMode.Contains("_Pullback", StringComparison.Ordinal)
                 && !strategyMode.Contains("_Candle", StringComparison.Ordinal);
        IndicatorVolumeProfile? vp = null;
        if (useVp)
        {
            if (!rawByTf.ContainsKey(triggerSignal.Tf))
            {
                rawByTf[triggerSignal.Tf] = await _signalReader.GetRecentSignalsAsync(
                    symbol, triggerSignal.Tf, SinceForTf(triggerSignal.Tf, now), LimitForTf(triggerSignal.Tf), ct);
            }
            vp = ExtractLatestVp(rawByTf, triggerSignal.Tf, now);
        }

        // ----------------------------------------------------------------
        // 4. v3.8: числовое состояние OSC. Берём ТФ триггера, если он реально
        //    прочитан; иначе первый ТФ ветки (случай A, где читаются оба).
        //    Идёт ВСЕМ веткам, включая NoBrief: это не внешние данные, а те же
        //    LuxAlgo-события, только числами вместо строк — A/B не ломается.
        //
        //    ОТДЕЛЬНЫЙ, БОЛЕЕ ГЛУБОКИЙ запрос. Общее окно ленты (6h на 1h) для
        //    Money Flow бесполезно: он двигается за СУТКИ, а не за часы. Замер
        //    на баре входа 31.07 08:00 — дельта за 6 баров −1.5 (видно «поток
        //    стоит»), за 12/24/48 баров стабильно ≈ −4.3 (видно падение,
        //    которое шло четвёртые сутки). За 72 бара знак переворачивается на
        //    +10.9: окно дотягивается до предыдущего цикла. Отсюда 48 баров.
        //
        //    Расширять ОБЩЕЕ окно нельзя: PAC сыплет within-события каждый бар,
        //    и лента забьётся мусором. Поэтому второй запрос, и только для OSC.
        // ----------------------------------------------------------------
        var oscTf = rawByTf.ContainsKey(triggerSignal.Tf) ? triggerSignal.Tf : tfsToRead[0];
        var oscRaw = await _signalReader.GetRecentSignalsAsync(
            symbol, oscTf, OscSinceForTf(oscTf, now), OscLimitForTf(oscTf), ct);
        var osc = ExtractOscillator(oscRaw, oscTf, now);

        // ----------------------------------------------------------------
        return new TradeMarketContext(
            Symbol: symbol,
            GeneratedAt: now,
            CurrentPrice: triggerSignal.Price,
            TriggerSignal: triggerDto,
            StrategyMode: strategyMode,
            RecentSignals1h: dto1h,
            RecentSignals4h: dto4h,
            RecentSignalsDaily: dtoDay,
            RecentSignalsWeekly: dtoWeek,
            IndicatorStates: states,
            ActiveOrderBlocks: activeOBs,
            ActiveFairValueGaps: activeFVGs,
            VolumeProfile: vp,
            BinanceFlow: null,
            AggregatedFlow: null,
            TriggerCandle: null,
            VolumeProfile24h: null,
            VolumeProfile7d: null,
            VolumeProfile30d: null,
            MarketBrief: null,
            Oscillator: osc
        );
    }

    private static DateTime SinceForTf(string tf, DateTime now) => tf switch
    {
        "60"  => now.AddHours(-6),
        "240" => now.AddHours(-24),
        "1D"  => now.AddDays(-30),
        "1W"  => now.AddDays(-180),
        _     => now.AddDays(-7)
    };

    /// <summary>
    /// Окно для ЧИСЕЛ осциллятора — глубже общей ленты (см. комментарий в BuildAsync).
    /// 1h — 48 баров, 4h — 30 баров (5 суток), 1D — 30 баров как было.
    /// </summary>
    private static DateTime OscSinceForTf(string tf, DateTime now) => tf switch
    {
        "60"  => now.AddHours(-48),
        "240" => now.AddHours(-120),
        "1D"  => now.AddDays(-30),
        "1W"  => now.AddDays(-180),
        _     => now.AddDays(-7)
    };

    /// <summary>
    /// Лимит строк для глубокого чтения OSC. На баре несколько событий OSC
    /// (confluence, reversal, HWO), поэтому строк примерно вчетверо больше баров.
    /// </summary>
    private static int OscLimitForTf(string tf) => tf switch
    {
        "60"  => 250,
        "240" => 160,
        "1D"  => 160,
        "1W"  => 160,
        _     => 120
    };

    private static int LimitForTf(string tf) => tf switch
    {
        "60"  => 50,
        "240" => 30,
        "1D"  => 40,
        "1W"  => 40,
        _     => 30
    };

    /// <summary>
    /// Последнее vp_state для ТФ из прочитанных сигналов → IndicatorVolumeProfile.
    /// null если VP по этому ТФ не приходит (например на 1D/1W, если алерт не повешен).
    /// </summary>
    private static IndicatorVolumeProfile? ExtractLatestVp(
        Dictionary<string, List<LuxAlgoSignal>> rawByTf, string tf, DateTime now)
    {
        if (!rawByTf.TryGetValue(tf, out var list)) return null;

        var latest = list
            .Where(s => s.Indicator == "VP")
            .OrderByDescending(s => s.BarTime)
            .FirstOrDefault();
        if (latest is null) return null;

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(latest.MetadataJson);
            var root = doc.RootElement;

            decimal Get(string name) =>
                root.TryGetProperty(name, out var el) && el.TryGetDecimal(out var d) ? d : 0m;

            return new IndicatorVolumeProfile(
                Tf: tf,
                Poc: Get("poc"),
                Vah: Get("vah"),
                Val: Get("val"),
                ProfileHigh: Get("profile_high"),
                ProfileLow: Get("profile_low"),
                BarTime: latest.BarTime,
                MinutesAgo: Math.Max(0, (int)(now - latest.ReceivedAt).TotalMinutes)
            );
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// v3.8: числовое состояние осциллятора из metadata OSC-событий.
    ///
    /// На одном баре OSC даёт несколько событий (confluence, reversal, HWO...)
    /// с ОДИНАКОВОЙ metadata — поэтому группируем по BarTime и берём по одному.
    ///
    /// MoneyFlowThen — самый старый бар В ОКНЕ (см. OscSinceForTf), BarsBack
    /// говорит, за сколько баров реально посчитана дельта.
    ///
    /// LastOverflow / LastOverflowBarsAgo смотрят по ВСЕМУ окну, а не по
    /// текущему бару: кластер overflow 29–30.07 держался 14 баров и при старом
    /// окне в 6 часов не был виден вообще — ни числами, ни строками.
    ///
    /// null, если чисел нет: у событий до 27.07.2026 metadata пустая.
    /// </summary>
    private static OscillatorState? ExtractOscillator(
        List<LuxAlgoSignal> signals, string tf, DateTime now)
    {
        var bars = signals
            .Where(s => s.Indicator == "OSC" && !string.IsNullOrWhiteSpace(s.MetadataJson))
            .GroupBy(s => s.BarTime)
            .Select(g => g.OrderByDescending(s => s.Id).First())
            .OrderBy(s => s.BarTime)
            .ToList();
        if (bars.Count == 0) return null;

        static decimal? Num(System.Text.Json.JsonElement root, string name) =>
            root.TryGetProperty(name, out var el)
            && el.ValueKind == System.Text.Json.JsonValueKind.Number
            && el.TryGetDecimal(out var d) ? d : null;

        static (decimal Mf, decimal Hw, decimal Hws, decimal Bull, decimal Bear)? Parse(LuxAlgoSignal s)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(s.MetadataJson);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object) return null;

                var mf = Num(root, "moneyflow");
                if (mf is null) return null;   // metadata без чисел — бар непригоден

                return (mf.Value,
                        Num(root, "hyperwave") ?? 0m,
                        Num(root, "hyperwave_signal") ?? 0m,
                        Num(root, "bull_overflow") ?? 50m,
                        Num(root, "bear_overflow") ?? 50m);
            }
            catch
            {
                return null;
            }
        }

        var parsed = bars
            .Select(s => (Signal: s, Data: Parse(s)))
            .Where(x => x.Data.HasValue)
            .Select(x => (x.Signal, Data: x.Data!.Value))
            .ToList();
        if (parsed.Count == 0) return null;

        var last = parsed[^1];
        var first = parsed[0];

        static string? Side(decimal bull, decimal bear)
        {
            if (Math.Abs(bull - 50m) > 0.0001m) return "bullish";
            if (Math.Abs(bear - 50m) > 0.0001m) return "bearish";
            return null;
        }

        var overflow = Side(last.Data.Bull, last.Data.Bear);
        decimal? depth = overflow switch
        {
            "bullish" => Math.Round(last.Data.Bull - 50m, 2),
            "bearish" => Math.Round(50m - last.Data.Bear, 2),
            _ => null
        };

        // Последний overflow В ОКНЕ, даже если сейчас его нет: кластер мог
        // отгореть сутки назад, и это по-прежнему улика об истощении движения.
        string? lastOverflow = overflow;
        int? lastOverflowBarsAgo = overflow is null ? null : 0;
        if (overflow is null)
        {
            for (var k = parsed.Count - 1; k >= 0; k--)
            {
                var side = Side(parsed[k].Data.Bull, parsed[k].Data.Bear);
                if (side is null) continue;
                lastOverflow = side;
                lastOverflowBarsAgo = parsed.Count - 1 - k;
                break;
            }
        }

        // Дельта считается от ОКРУГЛЁННЫХ значений, а не от сырых: иначе в
        // контексте 46.6 − 40.8 давало бы 5.7, и три числа не сходились бы
        // между собой — модель начнёт сомневаться в данных вместо чтения.
        var mfNow = Math.Round(last.Data.Mf, 1);
        var mfThen = Math.Round(first.Data.Mf, 1);

        return new OscillatorState(
            Tf: tf,
            MoneyFlow: mfNow,
            MoneyFlowThen: mfThen,
            MoneyFlowDelta: mfNow - mfThen,
            BarsBack: parsed.Count - 1,
            HyperWave: Math.Round(last.Data.Hw, 1),
            HyperWaveSignal: Math.Round(last.Data.Hws, 1),
            Overflow: overflow,
            OverflowDepth: depth,
            LastOverflow: lastOverflow,
            LastOverflowBarsAgo: lastOverflowBarsAgo,
            BarTime: last.Signal.BarTime,
            MinutesAgo: Math.Max(0, (int)(now - last.Signal.ReceivedAt).TotalMinutes)
        );
    }

    // ====================================================================
    // Helpers (без изменений по сравнению с V1)
    // ====================================================================

    private static LuxAlgoSignalDto ToDto(LuxAlgoSignal s, DateTime now)
    {
        var levels = RawMessageParser.TryParseLevels(s.EventType, s.Price);
        var rawBrackets = RawMessageParser.ExtractRawBracketContent(s.EventType);
        // BarTime из TradingView — время ОТКРЫТИЯ бара ({time} в алерте), а сам
        // алерт приходит на его ЗАКРЫТИИ. Считая возраст от открытия, мы старили
        // КАЖДОЕ событие ровно на длину его бара: свежайший 4h-триггер подавался
        // как «240 минут назад», 1D — как «1440 минут назад». Вся логика промпта
        // про свежесть баров и затухание импульса работала на этих цифрах
        // (rec 313: «Свежий 4h bearish confirmation+ ... (240 мин назад)» —
        // модель написала «свежий» и тут же «240 минут», потому что данные
        // противоречили сами себе). Считаем от ЗАКРЫТИЯ бара.
        // Возраст СОБЫТИЯ считается от ReceivedAt — фактического времени прихода
        // вебхука, а не от BarTime. BarTime это время ОТКРЫТИЯ бара, и по нему
        // момент события не восстановить: замер по 7 дням живого потока показал,
        // что S&O и OSC приходят на закрытии бара, VP — на открытии, а PAC как
        // придётся (42% его событий прилетают до закрытия). Любое правило вида
        // «прибавить длину бара» ошибается на части потока; ReceivedAt точен
        // всегда и не требует знать, какой индикатор как настроен.
        var minutesAgo = Math.Max(0, (int)(now - s.ReceivedAt).TotalMinutes);

        return new LuxAlgoSignalDto(
            BarTime: s.BarTime,
            Tf: s.Tf,
            Indicator: s.Indicator,
            EventType: RawMessageParser.NormalizeEventType(s.EventType, s.Price),
            Price: s.Price,
            LevelLow: levels?.Low,
            LevelHigh: levels?.High,
            RawBracketContent: rawBrackets,
            MinutesAgo: minutesAgo
        );
    }

    private static List<IndicatorState> BuildIndicatorStates(
        IEnumerable<(string Tf, List<LuxAlgoSignalDto> Signals)> tfGroups)
    {
        var result = new List<IndicatorState>();

        foreach (var (tf, signals) in tfGroups)
        {
            if (signals.Count == 0) continue;

            foreach (var indicator in new[] { "SO", "PAC", "OSC" })
            {
                var subset = signals
                    .Where(s => s.Indicator == indicator)
                    .OrderByDescending(s => s.BarTime)
                    .ToList();

                if (subset.Count == 0) continue;

                var byType = subset
                    .GroupBy(s => s.EventType)
                    .ToDictionary(g => g.Key, g => g.Count());

                result.Add(new IndicatorState(
                    Indicator: indicator,
                    Tf: tf,
                    LastEvent: subset.First(),
                    EventsInLastHour: subset.Count(s => s.MinutesAgo <= 60),
                    EventsInLast4Hours: subset.Count(s => s.MinutesAgo <= 240),
                    CountByEventType: byType
                ));
            }
        }

        return result;
    }

    /// <summary>
    /// Извлекает активные структурные элементы (OB или FVG) из всех LuxAlgo сигналов.
    ///
    /// typeKeyword:
    ///   "order block" / "block"   → ищет все OB-события (включая короткий формат LuxAlgo "block entered")
    ///   "imbalance"               → ищет все FVG-события (LuxAlgo использует слово "imbalance", не "fair value gap")
    ///
    /// Возвращает максимум 5 активных (не mitigated) элементов в каждом направлении.
    /// </summary>
    private static List<ActiveStructuralElement> ExtractActiveStructural(
        List<LuxAlgoSignalDto> allSignals, string typeKeyword)
    {
        // LuxAlgo шлёт OB-события в двух форматах:
        //   - полный:  "new bullish order block [...]", "bullish order block mitigated [...]"
        //   - короткий: "bullish block entered [...]", "within bullish block [...]"
        // Поэтому для OB матчим ИЛИ "order block", ИЛИ просто "block" (но без "broadening" чтобы не задеть паттерны типа "descending broadening wedge").
        bool IsOrderBlockEvent(string eventType)
        {
            var et = eventType.ToLowerInvariant();
            if (et.Contains("order block")) return true;
            // Короткий формат: " block " с пробелом или " block [" с уровнями
            if ((et.Contains(" block ") || et.Contains(" block[") || et.EndsWith(" block")
                 || et.Contains("block entered") || et.Contains("within bullish block") || et.Contains("within bearish block"))
                && !et.Contains("broadening")) return true;
            return false;
        }

        bool IsImbalanceEvent(string eventType)
        {
            var et = eventType.ToLowerInvariant();
            return et.Contains("imbalance");
        }

        Func<string, bool> matcher = typeKeyword.Contains("imbalance", StringComparison.OrdinalIgnoreCase)
            ? (Func<string, bool>)IsImbalanceEvent
            : IsOrderBlockEvent;

        var withLevels = allSignals
            .Where(s => matcher(s.EventType)
                     && s.LevelLow.HasValue && s.LevelHigh.HasValue)
            .ToList();

        if (withLevels.Count == 0) return new List<ActiveStructuralElement>();

        var result = new List<ActiveStructuralElement>();

        foreach (var direction in new[] { "bullish", "bearish" })
        {
            var elements = withLevels
                .Where(s => s.EventType.Contains(direction, StringComparison.OrdinalIgnoreCase))
                .GroupBy(s => (Low: s.LevelLow!.Value, High: s.LevelHigh!.Value))
                .Select(g =>
                {
                    var state = DetermineState(g.ToList());
                    return new ActiveStructuralElement(
                        Type: $"{direction}_{(typeKeyword.Contains("imbalance", StringComparison.OrdinalIgnoreCase) ? "fvg" : "ob")}",
                        Low: g.Key.Low,
                        High: g.Key.High,
                        CreatedAt: g.OrderBy(x => x.BarTime).First().BarTime,
                        State: state
                    );
                })
                .Where(e => e.State != "mitigated" && e.State != "exited")
                .OrderByDescending(e => e.CreatedAt)
                .Take(5);

            result.AddRange(elements);
        }

        return result;
    }

    private static string DetermineState(List<LuxAlgoSignalDto> events)
    {
        var latest = events.OrderByDescending(e => e.BarTime).First();
        var et = latest.EventType.ToLowerInvariant();
        if (et.Contains("mitigated")) return "mitigated";
        if (et.Contains("exited")) return "exited";       // V2.1: формат LuxAlgo "imbalance exited block [...]"
        if (et.Contains("breaker")) return "breaker";
        if (et.Contains("within")) return "within";
        if (et.Contains("entered")) return "entered";
        return "new";
    }
}
