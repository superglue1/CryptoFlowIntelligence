using CFI.Application.Models;
using CFI.Domain.Entities;

namespace CFI.Application.Abstractions;

/// <summary>
/// Читалка LuxAlgo сигналов из БД.
/// </summary>
public interface ILuxAlgoSignalReader
{
    Task<List<LuxAlgoSignal>> GetRecentSignalsAsync(
        string symbol,
        string tf,
        DateTime since,
        int limit,
        CancellationToken ct = default);
}

/// <summary>
/// Читалка Binance order flow сводки.
/// Окно фильтрации: [since, until]. until=null означает "до текущего момента".
/// Привязка к моменту триггера позволяет получать воспроизводимые решения
/// при historical replay.
/// </summary>
public interface IBinanceFlowReader
{
    /// <summary>
    /// Детальная сводка (с топ-10 whales, top-5 coordinated, top-5 TWAP).
    /// Используется для коротких окон (6h для B). На больших окнах список whales может стать неуправляемым.
    /// </summary>
    Task<BinanceFlowSummary?> GetSummaryAsync(
        string symbol,
        DateTime since,
        DateTime? until = null,
        CancellationToken ct = default);

    /// <summary>
    /// Агрегированная сводка для длинных окон (24h окно для C).
    /// Whale events не в виде списка из ~50+ строк, а как счётчики + top-5 крупнейших.
    /// + дельта премии за период.
    /// </summary>
    Task<AggregatedFlowSummary?> GetAggregatedSummaryAsync(
        string symbol,
        DateTime since,
        DateTime until,
        CancellationToken ct = default);
}
