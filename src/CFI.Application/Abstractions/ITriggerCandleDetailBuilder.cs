using CFI.Application.Models;
using CFI.Domain.Entities;

namespace CFI.Application.Abstractions;

/// <summary>
/// Собирает детальный разбор триггерной свечи: что произошло ВНУТРИ свечи
/// на которой сработал SO Confirmation+.
/// </summary>
public interface ITriggerCandleDetailBuilder
{
    Task<TriggerCandleDetail?> BuildAsync(
        LuxAlgoSignal triggerSignal,
        int candleHours,
        CancellationToken ct = default);
}
