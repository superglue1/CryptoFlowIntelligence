namespace CFI.Domain.Entities;

/// <summary>
/// Материализованное состояние одного LuxAlgo order-блока.
///
/// Зачем: раньше ActiveOrderBlocks реконструировались из потока событий
/// в окне lookback (6h/24h) группировкой по ТОЧНОМУ кортежу (Low, High).
/// Это давало три известных бага:
///   1) mitigated-событие с чуть другими границами не гасило блок → "воскресшие" блоки;
///   2) блок старше окна исчезал из контекста, хотя реально активен → слепота AI;
///   3) CreatedAt = самое раннее событие В ОКНЕ, а не реальное рождение блока
///      → AI считал 46-часовой блок "свежесозданным".
///
/// Теперь состояние ведётся инкрементально при приёме каждого сигнала,
/// матчинг блоков — по перекрытию диапазонов (не по точному равенству).
/// </summary>
public class OrderBlock
{
    public long Id { get; set; }

    public string Symbol { get; set; } = null!;

    /// <summary>ТФ в минутах как у LuxAlgo: "60", "240", "1D".</summary>
    public string Tf { get; set; } = null!;

    /// <summary>"bullish" | "bearish".</summary>
    public string Direction { get; set; } = null!;

    public decimal Low { get; set; }
    public decimal High { get; set; }

    /// <summary>active | mitigated | exited | breaker.</summary>
    public string State { get; set; } = "active";

    /// <summary>Число событий "entered" — реальные тесты блока. within-спам сюда не считается.</summary>
    public int TestCount { get; set; }

    /// <summary>Число within-баров — сколько времени цена провела внутри (принятие).</summary>
    public int HoursInside { get; set; }

    /// <summary>BarTime события "new ... order block" — НАСТОЯЩАЯ дата рождения.</summary>
    public DateTime CreatedAt { get; set; }

    public DateTime LastEventAt { get; set; }

    public DateTime? MitigatedAt { get; set; }

    /// <summary>luxalgo_signals.Id породившего события — для аудита.</summary>
    public long? SourceSignalId { get; set; }
}
