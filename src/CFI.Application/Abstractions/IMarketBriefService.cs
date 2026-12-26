using CFI.Application.Services;

namespace CFI.Application.Abstractions;

/// <summary>
/// Источник Market Brief анализа ордер-флоу.
/// Реализация в CFI.Infrastructure (MarketBriefService) собирает данные из БД
/// и вызывает Claude AI для генерации анализа.
/// </summary>
public interface IMarketBriefService
{
    /// <summary>
    /// Сгенерировать Market Brief для символа за окно X часов до текущего момента.
    /// Используется на странице /api/ai-analysis где нужна актуальная картина.
    /// </summary>
    Task<AIAnalysisResult> GetBriefAsync(
        string symbol,
        int windowHours,
        CancellationToken ct = default);

    /// <summary>
    /// Сгенерировать Market Brief за ТОЧНОЕ окно [from .. to].
    /// Используется для trade decision: окно = триггерная свеча
    /// (BarTime → BarTime + 1h для 1h, или BarTime + 4h для 4h).
    ///
    /// Это даёт AI видеть flow и whale activity ВНУТРИ свечи которая
    /// сформировала триггер, а не "последний X часов от текущего момента".
    /// </summary>
    Task<AIAnalysisResult> GetBriefForWindowAsync(
        string symbol,
        DateTime from,
        DateTime to,
        CancellationToken ct = default);
}
