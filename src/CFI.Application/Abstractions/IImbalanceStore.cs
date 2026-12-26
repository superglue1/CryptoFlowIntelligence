using CFI.Application.Models;

namespace CFI.Application.Abstractions;

/// <summary>
/// v3.5: чтение живых FVG-зон для AI-контекста (симметрично IOrderBlockStore).
/// Реализуется StructureMaintenanceService-ом через таблицу imbalances.
/// </summary>
public interface IImbalanceStore
{
    /// <summary>
    /// Живые FVG по символу на указанных ТФ, максимум maxPerDirection на направление,
    /// свежие первыми. Type у элементов: "bullish_fvg" / "bearish_fvg".
    /// </summary>
    Task<List<ActiveStructuralElement>> GetActiveAsync(
        string symbol, IReadOnlyCollection<string> tfs,
        int maxPerDirection = 5, CancellationToken ct = default);
}
