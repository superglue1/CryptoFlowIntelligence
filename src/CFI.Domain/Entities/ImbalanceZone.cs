namespace CFI.Domain.Entities;

/// <summary>
/// v3.5: материализованная FVG-зона (imbalance), вычисленная НАМИ из klines Binance,
/// а не из событий LuxAlgo. Причина: события PAC по имбалансам не несут границ
/// (metadata = {}), а сами зоны PAC убирает с графика молча. Единственный способ
/// иметь достоверный список живых FVG — считать их детерминированно из свечей.
///
/// Определение (классическое, трёхсвечное):
///   bullish FVG: low(c3) > high(c1) → зона [high(c1) .. low(c3)]
///   bearish FVG: high(c3) < low(c1) → зона [high(c3) .. low(c1)]
/// CreatedAt = OpenTime средней свечи (c2) — так же якорит PAC.
///
/// Жизненный цикл (Mitigation Method = "Цена закрытия", как в настройках PAC у нас):
///   active    → тестируется (TestCount++), пока цена заходит в зону телом/фитилём
///   mitigated → закрытие бара ЗА дальней кромкой: для bullish close &lt; Low,
///               для bearish close &gt; High. Зона считается заполненной и мёртвой.
/// </summary>
public class ImbalanceZone
{
    public long Id { get; set; }

    /// <summary>"BTCUSDT.P" — в нотации LuxAlgo/webhook, как в остальных таблицах.</summary>
    public string Symbol { get; set; } = null!;

    /// <summary>"60" | "240" | "1D".</summary>
    public string Tf { get; set; } = null!;

    /// <summary>"bullish" | "bearish".</summary>
    public string Direction { get; set; } = null!;

    public decimal Low { get; set; }
    public decimal High { get; set; }

    /// <summary>"active" | "mitigated".</summary>
    public string State { get; set; } = "active";

    /// <summary>Сколько закрытых баров заходили в зону после её рождения.</summary>
    public int TestCount { get; set; }

    /// <summary>OpenTime средней свечи формации (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Время последнего события жизненного цикла (bar OpenTime, UTC).</summary>
    public DateTime LastEventAt { get; set; }

    public DateTime? MitigatedAt { get; set; }
}
