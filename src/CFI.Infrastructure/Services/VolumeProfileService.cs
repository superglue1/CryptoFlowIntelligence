using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CFI.Infrastructure.Services;

/// <summary>
/// Расчёт Volume Profile snapshot из БД.
///
/// Два источника:
///   1. trades (raw) — для коротких окон до ~36 часов. Точно по цене.
///   2. hourly_summaries — для длинных окон (7d, 30d). Раw trades за этот период
///      уже удалены TradesRetentionService (хранит только 48h).
///      Используем (MinPrice+MaxPrice)/2 как репрезентативную цену часа +
///      общий объём часа. Грубее, но достаточно для глобальных уровней.
/// </summary>
public sealed class VolumeProfileService : IVolumeProfileService
{
    private const int UseTradesThresholdHours = 36;

    private readonly CfiDbContext _db;

    public VolumeProfileService(CfiDbContext db)
    {
        _db = db;
    }

    public async Task<VolumeProfileSnapshot?> BuildAsync(
        string symbol,
        DateTime windowStart,
        DateTime windowEnd,
        decimal currentPrice,
        string windowLabel,
        int numBuckets = 50,
        decimal valueAreaPercent = 70m,
        CancellationToken ct = default)
    {
        var binanceSymbol = symbol.ToUpperInvariant().Replace(".P", "");
        var windowHours = (windowEnd - windowStart).TotalHours;
        var useTrades = windowHours <= UseTradesThresholdHours;

        // 1. Собираем (price, volume) пары из подходящего источника
        var pricePoints = useTrades
            ? await LoadFromTradesAsync(binanceSymbol, windowStart, windowEnd, ct)
            : await LoadFromHourlySummariesAsync(binanceSymbol, windowStart, windowEnd, ct);

        if (pricePoints.Count == 0)
            return null;

        // 2. Определяем диапазон цен
        var windowLow = pricePoints.Min(p => p.Price);
        var windowHigh = pricePoints.Max(p => p.Price);

        if (windowHigh <= windowLow)
            return null;

        // 3. Бакетируем
        var buckets = BucketizePricePoints(pricePoints, windowLow, windowHigh, numBuckets);

        if (buckets.Count == 0)
            return null;

        var totalVolume = buckets.Sum(b => b.Volume);
        if (totalVolume <= 0)
            return null;

        // 4. POC = бакет с максимальным объёмом
        var pocBucket = buckets.OrderByDescending(b => b.Volume).First();
        var poc = pocBucket.CenterPrice;

        // 5. Value Area = расширяемся от POC пока не накопим valueAreaPercent объёма
        var (vah, val) = CalculateValueArea(buckets, pocBucket.Index, totalVolume, valueAreaPercent);

        // 6. HVN — top-3 пика по объёму (кроме POC)
        var hvnLevels = buckets
            .Where(b => b.Index != pocBucket.Index)
            .OrderByDescending(b => b.Volume)
            .Take(3)
            .Select(b => new VolumeNode(
                PriceLevel: b.CenterPrice,
                VolumePercent: Math.Round(b.Volume / totalVolume * 100m, 2),
                DistanceFromPricePct: currentPrice > 0
                    ? Math.Round((b.CenterPrice - currentPrice) / currentPrice * 100m, 2)
                    : 0m
            ))
            .OrderByDescending(n => n.VolumePercent)
            .ToList();

        // 7. LVN — top-3 провала (минимальный объём, но не нулевые — пустые бакеты не интересны)
        //    Берём только из непустых бакетов (volume > 0).
        var lvnLevels = buckets
            .Where(b => b.Volume > 0 && b.Index != pocBucket.Index)
            .OrderBy(b => b.Volume)
            .Take(3)
            .Select(b => new VolumeNode(
                PriceLevel: b.CenterPrice,
                VolumePercent: Math.Round(b.Volume / totalVolume * 100m, 2),
                DistanceFromPricePct: currentPrice > 0
                    ? Math.Round((b.CenterPrice - currentPrice) / currentPrice * 100m, 2)
                    : 0m
            ))
            .OrderBy(n => n.VolumePercent)
            .ToList();

        // 8. PriceLocation — где сейчас цена относительно VA
        var priceLocation = ClassifyPriceLocation(currentPrice, poc, vah, val, windowLow, windowHigh);

        // 9. Percentile цены в диапазоне окна
        var pricePercentile = (windowHigh > windowLow)
            ? Math.Round((currentPrice - windowLow) / (windowHigh - windowLow) * 100m, 1)
            : 50m;

        return new VolumeProfileSnapshot(
            WindowLabel: windowLabel,
            WindowStart: windowStart,
            WindowEnd: windowEnd,
            WindowLow: windowLow,
            WindowHigh: windowHigh,
            Poc: poc,
            Vah: vah,
            Val: val,
            ValueAreaPercent: valueAreaPercent,
            HvnLevels: hvnLevels,
            LvnLevels: lvnLevels,
            PriceLocation: priceLocation,
            PricePercentile: pricePercentile,
            Source: useTrades ? "trades" : "hourly_summaries",
            SampleCount: pricePoints.Count
        );
    }

    // ====================================================================
    // Источники данных
    // ====================================================================

    /// <summary>
    /// Загружаем (price, volume) пары из таблицы trades.
    /// Берём только binance_futures (потому что мы торгуем фьючерсами).
    /// Группируем на стороне БД через raw SQL — это надёжнее чем LINQ для агрегации
    /// миллионов trades.
    /// </summary>
    private async Task<List<PriceVolumePoint>> LoadFromTradesAsync(
        string binanceSymbol, DateTime windowStart, DateTime windowEnd, CancellationToken ct)
    {
        // Postgres ROUND(numeric) => bigint. Группируем по округлённой до целого цене.
        var conn = _db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT ROUND(""Price"")::numeric AS bucket, SUM(""QuoteQuantity"")::numeric AS volume
                FROM trades
                WHERE ""Symbol"" = @symbol
                  AND ""Exchange"" = 'binance_futures'
                  AND ""ExecutedAt"" >= @windowStart
                  AND ""ExecutedAt"" <= @windowEnd
                  AND ""Price"" > 0
                GROUP BY ROUND(""Price"")
            ";
            var pSym = cmd.CreateParameter(); pSym.ParameterName = "symbol"; pSym.Value = binanceSymbol;
            var pStart = cmd.CreateParameter(); pStart.ParameterName = "windowStart"; pStart.Value = windowStart;
            var pEnd = cmd.CreateParameter(); pEnd.ParameterName = "windowEnd"; pEnd.Value = windowEnd;
            cmd.Parameters.Add(pSym);
            cmd.Parameters.Add(pStart);
            cmd.Parameters.Add(pEnd);

            var result = new List<PriceVolumePoint>();
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                result.Add(new PriceVolumePoint
                {
                    Price = reader.GetDecimal(0),
                    Volume = reader.GetDecimal(1)
                });
            }
            return result;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    /// <summary>
    /// Загружаем (price, volume) пары из hourly_summaries.
    /// Для каждого часа берём среднюю между Min и Max + общий объём (Buy + Sell).
    /// Агрегация на сервере через SQL — надёжнее чем LINQ для длинных окон (30d).
    /// </summary>
    private async Task<List<PriceVolumePoint>> LoadFromHourlySummariesAsync(
        string binanceSymbol, DateTime windowStart, DateTime windowEnd, CancellationToken ct)
    {
        var conn = _db.Database.GetDbConnection();
        await conn.OpenAsync(ct);
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT
                    ROUND(((""MinPrice"" + ""MaxPrice"") / 2.0))::numeric AS bucket,
                    SUM(""BuyVolumeUsd"" + ""SellVolumeUsd"")::numeric AS volume
                FROM hourly_summaries
                WHERE ""Symbol"" = @symbol
                  AND ""Exchange"" = 'binance_futures'
                  AND ""HourBucket"" >= @windowStart
                  AND ""HourBucket"" <= @windowEnd
                  AND ""MaxPrice"" > 0
                GROUP BY ROUND(((""MinPrice"" + ""MaxPrice"") / 2.0))
            ";
            var pSym = cmd.CreateParameter(); pSym.ParameterName = "symbol"; pSym.Value = binanceSymbol;
            var pStart = cmd.CreateParameter(); pStart.ParameterName = "windowStart"; pStart.Value = windowStart;
            var pEnd = cmd.CreateParameter(); pEnd.ParameterName = "windowEnd"; pEnd.Value = windowEnd;
            cmd.Parameters.Add(pSym);
            cmd.Parameters.Add(pStart);
            cmd.Parameters.Add(pEnd);

            var result = new List<PriceVolumePoint>();
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                result.Add(new PriceVolumePoint
                {
                    Price = reader.GetDecimal(0),
                    Volume = reader.GetDecimal(1)
                });
            }
            return result;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    // ====================================================================
    // Бакетирование и расчёты
    // ====================================================================

    private static List<Bucket> BucketizePricePoints(
        List<PriceVolumePoint> points, decimal low, decimal high, int numBuckets)
    {
        var width = (high - low) / numBuckets;
        if (width <= 0)
            return new List<Bucket>();

        var buckets = new Bucket[numBuckets];
        for (var i = 0; i < numBuckets; i++)
        {
            var bucketLow = low + width * i;
            var bucketHigh = bucketLow + width;
            buckets[i] = new Bucket
            {
                Index = i,
                Low = bucketLow,
                High = bucketHigh,
                CenterPrice = (bucketLow + bucketHigh) / 2m,
                Volume = 0m
            };
        }

        foreach (var p in points)
        {
            // К какому бакету относится цена
            var idx = (int)Math.Floor((double)((p.Price - low) / width));
            if (idx < 0) idx = 0;
            if (idx >= numBuckets) idx = numBuckets - 1;

            buckets[idx].Volume += p.Volume;
        }

        return buckets.ToList();
    }

    private static (decimal Vah, decimal Val) CalculateValueArea(
        List<Bucket> buckets, int pocIndex, decimal totalVolume, decimal valueAreaPercent)
    {
        var targetVolume = totalVolume * valueAreaPercent / 100m;
        var pocBucket = buckets[pocIndex];

        var accumulated = pocBucket.Volume;
        var lowIdx = pocIndex;
        var highIdx = pocIndex;

        // Расширяемся от POC попеременно вверх/вниз, выбирая сторону с большим объёмом
        while (accumulated < targetVolume)
        {
            var canGoUp = highIdx < buckets.Count - 1;
            var canGoDown = lowIdx > 0;

            if (!canGoUp && !canGoDown) break;

            decimal upVol = canGoUp ? buckets[highIdx + 1].Volume : 0m;
            decimal downVol = canGoDown ? buckets[lowIdx - 1].Volume : 0m;

            // Идём в сторону большего объёма; если равно — вверх
            if (canGoUp && (!canGoDown || upVol >= downVol))
            {
                highIdx++;
                accumulated += upVol;
            }
            else
            {
                lowIdx--;
                accumulated += downVol;
            }
        }

        var vah = buckets[highIdx].High;
        var val = buckets[lowIdx].Low;
        return (vah, val);
    }

    private static string ClassifyPriceLocation(
        decimal currentPrice, decimal poc, decimal vah, decimal val,
        decimal windowLow, decimal windowHigh)
    {
        // Порог для "на уровне" — 0.3% от текущей цены
        var tolerance = currentPrice * 0.003m;

        if (currentPrice > windowHigh) return "above_window";
        if (currentPrice < windowLow) return "below_window";
        if (Math.Abs(currentPrice - poc) <= tolerance) return "at_poc";
        if (Math.Abs(currentPrice - vah) <= tolerance) return "at_vah";
        if (Math.Abs(currentPrice - val) <= tolerance) return "at_val";
        if (currentPrice > vah) return "above_va";
        if (currentPrice < val) return "below_va";
        return "in_va";
    }

    // ====================================================================
    // Внутренние типы
    // ====================================================================

    private sealed class PriceVolumePoint
    {
        public decimal Price { get; set; }
        public decimal Volume { get; set; }
    }

    private sealed class Bucket
    {
        public int Index { get; set; }
        public decimal Low { get; set; }
        public decimal High { get; set; }
        public decimal CenterPrice { get; set; }
        public decimal Volume { get; set; }
    }
}
