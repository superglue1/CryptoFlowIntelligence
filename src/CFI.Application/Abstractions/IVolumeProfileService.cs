using CFI.Application.Models;

namespace CFI.Application.Abstractions;

/// <summary>
/// Считает Volume Profile snapshot для заданного окна.
///
/// Источники данных в зависимости от длины окна:
///   - до 36 часов → raw trades (точно по цене)
///   - больше 36 часов → hourly_summaries (грубее, но trades уже могут быть удалены retention)
/// </summary>
public interface IVolumeProfileService
{
    /// <summary>
    /// Построить volume profile snapshot.
    /// </summary>
    /// <param name="symbol">"BTCUSDT" (без .P)</param>
    /// <param name="windowStart">Начало окна (UTC)</param>
    /// <param name="windowEnd">Конец окна (UTC, обычно "сейчас" или время триггера)</param>
    /// <param name="currentPrice">Текущая цена для расчёта PriceLocation/PercentileInRange</param>
    /// <param name="windowLabel">Метка окна для AI: "24h" / "7d" / "30d"</param>
    /// <param name="numBuckets">Количество ценовых корзин (default 50)</param>
    /// <param name="valueAreaPercent">Процент объёма в Value Area (default 70)</param>
    /// <returns>Snapshot или null если данных недостаточно.</returns>
    Task<VolumeProfileSnapshot?> BuildAsync(
        string symbol,
        DateTime windowStart,
        DateTime windowEnd,
        decimal currentPrice,
        string windowLabel,
        int numBuckets = 50,
        decimal valueAreaPercent = 70m,
        CancellationToken ct = default);
}
