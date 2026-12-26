using CFI.Application.Abstractions;
using CFI.Application.Models;

namespace CFI.Application.Services;

/// <summary>
/// v3.2: прикрепляет свечи ТФ триггера + ATR(14) к TradeMarketContext.
/// v3.7: считает структурные уровни — свинги и хай/лой прошлых суток.
///
/// Два входа:
///   AttachAsync           — свечи + ATR + уровни. Для семейства *_Candle.
///   AttachLevelsOnlyAsync — ТОЛЬКО ATR + уровни, БЕЗ массива свечей. Для B и C.
///
/// Почему второй вход отдаёт числа, а не свечи: у B и C не должно появиться
/// материала для свечного анализа, иначе A/B между «со свечами» и «без свечей»
/// перестанет быть чистым, а семейство *_Candle потеряет смысл. Уровень свинга —
/// такой же плоский якорь, как кромка OB: по нему нельзя прочитать ни паттерн,
/// ни дельту, ни фитиль. Ветки *_NoBrief не получают НИЧЕГО — они остаются
/// контрольной группой на голом LuxAlgo.
///
/// Логика намеренно дублирует ту, что живёт в PullbackWatcherService: тот контур
/// сейчас работает в проде на реальных деньгах, и трогать его ради DRY — плохая сделка.
/// Если B_Candle себя оправдает — объединим.
/// </summary>
public static class CandleContextAttacher
{
    private const int KlinesToFetch = 45;   // с запасом под ATR(14) + 30 свечей в контекст
    private const int CandlesInContext = 30;

    // v3.7: сколько свингов отдавать в каждую сторону. Два — чтобы модель могла
    // выбрать между тесной и дальней инвалидацией, но не утонуть в списке.
    private const int SwingsPerSide = 2;
    // Свинги ближе этой доли ATR друг к другу считаем одним и тем же экстремумом:
    // трёхбарный фрактал на 1h срабатывает часто, без прореживания в списке окажется шум.
    private const decimal SwingMinSeparationAtr = 0.5m;

    public static async Task<TradeMarketContext> AttachAsync(
        TradeMarketContext ctx,
        IBinancePriceService priceService,
        string symbol,
        string triggerTf,
        CancellationToken ct = default)
    {
        var interval = TfToInterval(triggerTf);

        var klines = await priceService.GetKlinesAsync(symbol, interval, KlinesToFetch, ct);

        // Свечи не пришли — не падаем, просто отдаём контекст как есть.
        // AI увидит RecentCandles=null и отработает по остальным данным.
        if (klines is not { Count: > 15 }) return ctx;

        // ПОСЛЕДНИЙ элемент klines — ФОРМИРУЮЩИЙСЯ бар, его отбрасываем.
        // Без этого модель получала бар возрастом в минуту и опиралась на него
        // как на улику: rec 308 — «формирующаяся 16:00 (V всего 118, D -42) не
        // даёт продолжения вниз», rec 310 — «последний бар 16:00 пустой».
        // В PullbackWatcherService и StructureMaintenanceService это отброшено
        // ещё в v3.4, сюда правка тогда не доехала.
        var candles = klines
            .Take(klines.Count - 1)
            .TakeLast(CandlesInContext)
            .Select(k => new CandleDto(
                T: k.OpenTimeUtc.ToString("MM-dd HH:mm"),
                O: k.Open,
                H: k.High,
                L: k.Low,
                C: k.Close,
                V: Math.Round(k.Volume, 1),
                D: Math.Round(k.Delta, 1)))
            .ToList();

        var atr = ComputeAtr14(klines);
        var (swingHighs, swingLows) = ComputeSwings(klines, ctx.CurrentPrice, atr);
        var (pdh, pdl) = await GetPrevDayAsync(priceService, symbol, ct);

        return ctx with
        {
            RecentCandles = candles,
            Atr14 = atr,
            SwingHighs = swingHighs,
            SwingLows = swingLows,
            PrevDayHigh = pdh,
            PrevDayLow = pdl
        };
    }

    /// <summary>
    /// v3.7: только уровни и ATR, без массива свечей. Для B и C.
    /// Ветки *_NoBrief сюда не попадают — фильтрация на стороне вызывающего.
    /// </summary>
    public static async Task<TradeMarketContext> AttachLevelsOnlyAsync(
        TradeMarketContext ctx,
        IBinancePriceService priceService,
        string symbol,
        string triggerTf,
        CancellationToken ct = default)
    {
        var interval = TfToInterval(triggerTf);
        var klines = await priceService.GetKlinesAsync(symbol, interval, KlinesToFetch, ct);

        // Не пришли — отдаём контекст как есть, поля останутся null.
        if (klines is not { Count: > 15 }) return ctx;

        var atr = ComputeAtr14(klines);
        var (swingHighs, swingLows) = ComputeSwings(klines, ctx.CurrentPrice, atr);
        var (pdh, pdl) = await GetPrevDayAsync(priceService, symbol, ct);

        return ctx with
        {
            Atr14 = atr,
            SwingHighs = swingHighs,
            SwingLows = swingLows,
            PrevDayHigh = pdh,
            PrevDayLow = pdl
        };
    }

    private static string TfToInterval(string triggerTf) => triggerTf switch
    {
        "240" => "4h",
        "1D"  => "1d",
        "1W"  => "1w",
        _     => "1h"
    };

    /// <summary>
    /// Свинги трёхбарным фракталом: бар, чей хай выше обоих соседей (или лой ниже).
    /// Считаем по ЗАКРЫТЫМ барам — последний элемент klines ещё формируется, его
    /// сосед справа не существует, и экстремум по нему подтвердить нельзя.
    ///
    /// Возвращаем по SwingsPerSide ближайших к текущей цене с каждой стороны:
    /// сверху — по возрастанию (первый = ближайший), снизу — по убыванию.
    /// Слишком близкие друг к другу отбрасываем (см. SwingMinSeparationAtr).
    /// </summary>
    private static (List<decimal>? Highs, List<decimal>? Lows) ComputeSwings(
        List<Kline> klines, decimal? currentPrice, decimal? atr)
    {
        if (currentPrice is not { } price || klines.Count < 5) return (null, null);

        // -1 отбрасывает формирующийся бар, i идёт до Count-2, чтобы у бара был сосед справа
        var closed = klines.Take(klines.Count - 1).ToList();
        if (closed.Count < 3) return (null, null);

        var highs = new List<decimal>();
        var lows = new List<decimal>();
        for (var i = 1; i < closed.Count - 1; i++)
        {
            if (closed[i].High > closed[i - 1].High && closed[i].High > closed[i + 1].High)
                highs.Add(closed[i].High);
            if (closed[i].Low < closed[i - 1].Low && closed[i].Low < closed[i + 1].Low)
                lows.Add(closed[i].Low);
        }

        var minGap = atr is { } a && a > 0 ? a * SwingMinSeparationAtr : 0m;

        var aboveList = Thin(highs.Where(h => h > price).OrderBy(h => h), minGap);
        var belowList = Thin(lows.Where(l => l < price).OrderByDescending(l => l), minGap);

        return (aboveList.Count > 0 ? aboveList : null,
                belowList.Count > 0 ? belowList : null);
    }

    /// <summary>
    /// Прореживание кластеров. Вход отсортирован по удалению от цены, поэтому каждый
    /// следующий элемент ЭКСТРЕМАЛЬНЕЕ предыдущего (для лоёв — ниже, для хаёв — выше).
    ///
    /// Если два свинга ближе minGap друг к другу — это один и тот же экстремум,
    /// размазанный по двум барам, и оставлять надо КРАЙНИЙ, а не ближний: инвалидация
    /// наступает при пробое крайнего. Пример: лои 64670 и 64636 стоят в 34 пунктах при
    /// ATR 310; ближний 64670 снимается шумом, а идею ломает только уход под 64636.
    /// Поэтому в кластере последний найденный ЗАМЕЩАЕТ предыдущий, а не отбрасывается.
    /// </summary>
    private static List<decimal> Thin(IEnumerable<decimal> ordered, decimal minGap)
    {
        var result = new List<decimal>(SwingsPerSide);
        foreach (var v in ordered)
        {
            if (result.Count > 0 && Math.Abs(v - result[^1]) < minGap)
            {
                result[^1] = v;   // тот же кластер — держим крайний
                continue;
            }
            if (result.Count >= SwingsPerSide) break;
            result.Add(v);
        }
        return result;
    }

    /// <summary>
    /// Хай/лой ПРЕДЫДУЩИХ суток. Берём два дневных бара: последний — сегодняшний,
    /// ещё формирующийся; нужен предпоследний.
    /// </summary>
    private static async Task<(decimal? High, decimal? Low)> GetPrevDayAsync(
        IBinancePriceService priceService, string symbol, CancellationToken ct)
    {
        var daily = await priceService.GetKlinesAsync(symbol, "1d", 2, ct);
        if (daily is not { Count: 2 }) return (null, null);
        return (daily[0].High, daily[0].Low);
    }

    /// <summary>
    /// ATR(14) по ЗАКРЫТЫМ свечам. Последний элемент klines — текущий,
    /// ещё формирующийся бар; включать его в ATR нельзя.
    /// </summary>
    private static decimal? ComputeAtr14(List<Kline> klines)
    {
        var closed = klines.Take(klines.Count - 1).ToList();
        if (closed.Count < 15) return null;

        var trueRanges = new List<decimal>(closed.Count - 1);
        for (var i = 1; i < closed.Count; i++)
        {
            var prevClose = closed[i - 1].Close;
            var tr = Math.Max(
                closed[i].High - closed[i].Low,
                Math.Max(
                    Math.Abs(closed[i].High - prevClose),
                    Math.Abs(closed[i].Low - prevClose)));
            trueRanges.Add(tr);
        }

        return Math.Round(trueRanges.TakeLast(14).Average(), 2);
    }
}
