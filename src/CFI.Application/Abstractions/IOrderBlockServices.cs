using CFI.Application.Models;
using CFI.Domain.Entities;

namespace CFI.Application.Abstractions;

/// <summary>
/// Инкрементальное ведение жизненного цикла order-блоков.
/// Вызывается из SignalRouterService на каждый входящий PAC-сигнал.
/// </summary>
public interface IOrderBlockTracker
{
    /// <summary>Применить одно LuxAlgo-событие к состоянию блоков. Идемпотентно к не-блочным событиям.</summary>
    Task ApplyAsync(LuxAlgoSignal signal, CancellationToken ct = default);

    /// <summary>
    /// Полная пересборка состояния из luxalgo_signals (бэкфилл).
    /// Удаляет все строки order_blocks по символу и реплеит историю.
    /// Возвращает число живых блоков после пересборки.
    /// </summary>
    Task<int> RebuildAsync(string? symbol = null, CancellationToken ct = default);
}

/// <summary>
/// Чтение активных блоков для AI-контекста.
/// </summary>
public interface IOrderBlockStore
{
    /// <summary>
    /// Активные (active/breaker) блоки по символу и списку ТФ,
    /// максимум maxPerDirection на направление, свежие первыми.
    /// </summary>
    Task<List<ActiveStructuralElement>> GetActiveAsync(
        string symbol, IReadOnlyCollection<string> tfs,
        int maxPerDirection = 5, CancellationToken ct = default);
}
