namespace CFI.Domain.Entities;

/// <summary>
/// Часовая агрегация trades по (HourBucket, Exchange, Symbol).
/// Заменяет необходимость хранить миллионы сырых trades для расчёта net flow на дальних окнах.
///
/// HourBucket — это начало часа в UTC (минуты/секунды обнуляются).
/// Например 2026-05-12 13:00:00+00 = все trades с 13:00:00 до 13:59:59.
///
/// Запись создаётся HourlyAggregatorService раз в час за **прошлый** час.
/// После этого исходные trades можно удалить (см. TradesRetentionService).
/// </summary>
public class HourlySummary
{
    public long Id { get; set; }

    /// <summary>Начало часа (UTC), к которому относится сводка.</summary>
    public DateTime HourBucket { get; set; }

    public string Exchange { get; set; } = null!;
    public string Symbol { get; set; } = null!;

    /// <summary>Сумма QuoteQuantity (USD) сделок с Side=Buy.</summary>
    public decimal BuyVolumeUsd { get; set; }

    /// <summary>Сумма QuoteQuantity (USD) сделок с Side=Sell.</summary>
    public decimal SellVolumeUsd { get; set; }

    /// <summary>BuyVolume - SellVolume.</summary>
    public decimal NetFlowUsd { get; set; }

    /// <summary>Общее число сделок в часе.</summary>
    public int TradeCount { get; set; }

    /// <summary>Цена последней сделки в часе. Используется для контекста и premium расчётов.</summary>
    public decimal LastPrice { get; set; }

    /// <summary>Максимальная цена в часе.</summary>
    public decimal MaxPrice { get; set; }

    /// <summary>Минимальная цена в часе.</summary>
    public decimal MinPrice { get; set; }

    /// <summary>Когда эта сводка была рассчитана.</summary>
    public DateTime CalculatedAt { get; set; }
}
