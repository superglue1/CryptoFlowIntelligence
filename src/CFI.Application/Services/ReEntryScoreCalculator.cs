using CFI.Domain.Entities;

namespace CFI.Application.Services;

/// <summary>
/// Подсчёт score для re-entry watcher по таблице весов.
///
/// V2.1 (24 мая 2026): переписана логика матчинга под РЕАЛЬНЫЕ форматы LuxAlgo
/// которые приходят в webhook (а не формальные названия из reference).
///
/// Реальные форматы (выяснены через SELECT DISTINCT EventType FROM luxalgo_signals):
///   PAC:
///     "new bullish/bearish order block [low,high]"           — новый OB
///     "bullish/bearish order block mitigated [low,high]"     — OB снят
///     "bullish/bearish block entered [low,high]"             — цена вошла в OB
///     "within bullish/bearish block [low,high]"              — цена внутри OB
///     "bullish/bearish imbalance entered"                    — цена вошла в FVG
///     "within bullish/bearish imbalance"                     — цена внутри FVG
///     "bullish/bearish imbalance exited block [low,high]"    — цена вышла из FVG
///     "bullish/bearish imbalance mitigated"                  — FVG отработан
///     "bullish new imbalance" / "bearish new imbalance"      — новый FVG
///     "internal bullish/bearish choch+ formed"               — CHoCH+
///     "bullish/bearish grab"                                 — liquidity grab
///     "price broke up-trendline" / "price broke down-trendline" — trendline break
///     "equal highs formed" / "equal lows formed"             — формирование EQH/EQL (БЕЗ направления входа)
///     "ascending/descending triangle pattern detected"       — паттерны (нейтрально)
///     "descending broadening wedge pattern detected"
///     "double bottom pattern detected" / "h&amp;s pattern detected"
///
///   OSC:
///     "strong/weak bullish/bearish confluence"
///     "bullish/bearish overflow"
///     "bullish/bearish reversal" / "bullish/bearish reversal +"
///     "bullish/bearish divergence"
///     "hyper wave oscillator upward/downward signal"
///
/// В публичной версии все веса равны 1: реальная таблица весов — часть торговой
/// стратегии и в репозиторий не входит.
/// </summary>
public static class ReEntryScoreCalculator
{
    public const int DefaultThreshold = 3;

    /// <summary>Демо-вес: реальные значения в публичную версию не входят.</summary>
    private const int DemoWeight = 1;

    public enum Direction
    {
        Bullish,
        Bearish
    }

    /// <summary>
    /// Определить направление по EventType исходного триггера.
    /// "bullish confirmation" / "bullish confirmation+" → Bullish
    /// "bearish confirmation" / "bearish confirmation+" → Bearish
    /// </summary>
    public static Direction? DirectionFromTriggerEventType(string triggerEventType)
    {
        if (string.IsNullOrEmpty(triggerEventType)) return null;
        var lower = triggerEventType.ToLowerInvariant();
        if (lower.Contains("bullish")) return Direction.Bullish;
        if (lower.Contains("bearish")) return Direction.Bearish;
        return null;
    }

    /// <summary>
    /// Считает общий score для списка событий по направлению.
    /// </summary>
    public static int Calculate(IEnumerable<LuxAlgoSignal> events, Direction direction)
    {
        var total = 0;
        foreach (var ev in events)
        {
            total += WeightOf(ev, direction);
        }
        return total;
    }

    /// <summary>
    /// Возвращает breakdown — список событий и их веса.
    /// Полезно для логов и для передачи AI в reasoning контекст.
    /// </summary>
    public static List<(LuxAlgoSignal Signal, int Weight)> CalculateBreakdown(
        IEnumerable<LuxAlgoSignal> events, Direction direction)
    {
        var result = new List<(LuxAlgoSignal, int)>();
        foreach (var ev in events)
        {
            var w = WeightOf(ev, direction);
            if (w > 0)
            {
                result.Add((ev, w));
            }
        }
        return result;
    }

    /// <summary>
    /// Возвращает вес конкретного события для конкретного направления.
    /// 0 если событие неподходящее или направления не совпадают.
    /// </summary>
    public static int WeightOf(LuxAlgoSignal signal, Direction direction)
    {
        var et = signal.EventType?.ToLowerInvariant() ?? "";
        var ind = signal.Indicator ?? "";

        var dirWord = direction == Direction.Bullish ? "bullish" : "bearish";
        var oppDirWord = direction == Direction.Bullish ? "bearish" : "bullish";

        // -------- PAC events --------
        if (ind == "PAC")
        {
            // Internal CHoCH+ в направлении
            // Реальный формат: "internal bullish choch+ formed" / "internal bearish choch+ formed"
            if (et.Contains("internal") && et.Contains(dirWord) && et.Contains("choch+"))
            {
                return DemoWeight;
            }

            // New Order Block в направлении
            // Реальный формат: "new bullish order block [...]" / "new bearish order block [...]"
            if (et.Contains("new") && et.Contains(dirWord) && et.Contains("order block"))
            {
                return DemoWeight;
            }

            // Liquidity Grab в направлении
            // Реальный формат: "bullish grab" / "bearish grab" (БЕЗ слова "liquidity")
            if (et.Contains(dirWord) && et.Contains("grab"))
            {
                return DemoWeight;
            }

            // Противоположный Order Block MITIGATED
            // Реальный формат: "bullish order block mitigated [...]" / "bearish order block mitigated [...]"
            // (для bullish сделки = снятие bearish OB снизу, для bearish = снятие bullish OB сверху)
            if (et.Contains(oppDirWord) && et.Contains("mitigated") && et.Contains("order block"))
            {
                return DemoWeight;
            }

            // Trendline broke в направлении
            // Реальный формат: "price broke up-trendline" / "price broke down-trendline"
            // up-trendline broke = bearish сигнал (восходящая сломалась)
            // down-trendline broke = bullish сигнал (нисходящая сломалась)
            if (et.Contains("broke") && et.Contains("trendline"))
            {
                if (direction == Direction.Bullish && et.Contains("down-trendline")) return DemoWeight;
                if (direction == Direction.Bearish && et.Contains("up-trendline")) return DemoWeight;
            }

            // OB entered/within в направлении
            // Реальные форматы:
            //   "bullish/bearish block entered [...]"
            //   "within bullish/bearish block [...]"
            // (короткий формат от LuxAlgo, БЕЗ слова "order")
            // Исключаем "broadening" чтобы не задеть паттерны типа "descending broadening wedge"
            var isBlockEvent = (et.Contains("block entered") || et.Contains("within " + dirWord + " block"))
                               && !et.Contains("broadening");
            if (et.Contains(dirWord) && isBlockEvent)
            {
                return DemoWeight;
            }

            // FVG (imbalance) entered/within в направлении
            // Реальные форматы:
            //   "bullish/bearish imbalance entered"
            //   "within bullish/bearish imbalance"
            if (et.Contains(dirWord) && et.Contains("imbalance")
                && (et.Contains("entered") || et.Contains("within")))
            {
                return DemoWeight;
            }
        }

        // -------- OSC events --------
        if (ind == "OSC")
        {
            // Strong confluence в направлении
            // Реальный формат: "strong bullish confluence" / "strong bearish confluence"
            if (et.Contains("strong") && et.Contains(dirWord) && et.Contains("confluence"))
            {
                return DemoWeight;
            }

            // Reversal+ в направлении
            // Реальный формат: "bullish reversal +" (с пробелом перед "+")
            // ВНИМАНИЕ: НЕ матчить обычный "bullish reversal" без "+"
            if (et.Contains(dirWord) && et.Contains("reversal") && et.Contains("+"))
            {
                return DemoWeight;
            }

            // Overflow в ПРОТИВОПОЛОЖНУЮ сторону (trend exhaustion)
            // Реальный формат: "bullish overflow" / "bearish overflow"
            // Логика: мы bullish, и есть bearish overflow → downtrend выдыхается → подтверждение разворота вверх
            if (et.Contains(oppDirWord) && et.Contains("overflow"))
            {
                return DemoWeight;
            }
        }

        // Всё остальное — 0 (HWO Signal, паттерны, weak confluence, equal highs/lows, divergence без reversal+, и т.д.)
        return 0;
    }
}
