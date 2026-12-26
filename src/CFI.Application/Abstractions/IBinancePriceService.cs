namespace CFI.Application.Abstractions;

/// <summary>
/// Цена BTC/ETH напрямую с Binance Futures (REST, 1-минутные свечи).
/// Используется PositionWatcher (симуляция выходов) и Re-Entry (текущая цена на момент re-eval).
/// Заменяет чтение цены из таблицы trades — больше непрерывный ингест не нужен.
/// </summary>
public interface IBinancePriceService
{
    /// <summary>
    /// Возвращает Min/Max/Last по последним <paramref name="minutes"/> одноминутным свечам
    /// фьючерса. Min = минимум low, Max = максимум high, Last = close самой свежей свечи.
    /// null если запрос не удался или данных нет — вызывающий просто пропускает цикл.
    /// </summary>
    Task<PriceWindow?> GetRecentPriceWindowAsync(string symbol, int minutes, CancellationToken ct = default);

    /// <summary>
    /// v3.0: свечи произвольного ТФ для AI-контекста (RecentCandles + ATR).
    /// interval — в нотации Binance: "1h", "4h", "1d", "1w".
    /// Последняя свеча может быть ещё формирующейся (текущий бар).
    /// null при сбое запроса — вызывающий работает без свечей (не критично).
    /// </summary>
    Task<List<Kline>?> GetKlinesAsync(string symbol, string interval, int limit, CancellationToken ct = default);
}

/// <summary>Одна свеча Binance klines.</summary>
public readonly record struct Kline(
    DateTime OpenTimeUtc, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume,
    // v3.3: дельта бара = takerBuyVolume*2 − Volume (агрессия покупателей минус продавцов).
    // Дефолт 0 — старые вызовы new Kline(...) без дельты продолжают компилироваться и
    // работают как раньше (дельта им не нужна). Заполняется только в GetKlinesAsync.
    decimal Delta = 0m);

/// <summary>Окно цены за последние N минут.</summary>
public readonly record struct PriceWindow(decimal Min, decimal Max, decimal Last);
