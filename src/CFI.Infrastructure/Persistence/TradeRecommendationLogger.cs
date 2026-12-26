using System.Text.Json;
using CFI.Domain.Entities;
using CFI.Application.Services;

namespace CFI.Infrastructure.Persistence;

/// <summary>
/// Сохраняет AI торговые решения в таблицу trade_recommendations.
/// Вызывается после каждого EvaluateTradeAsync, в т.ч. для SKIP/WAIT
/// (так мы видим почему AI отказался — полезно для калибровки).
/// </summary>
public sealed class TradeRecommendationLogger
{
    private readonly CfiDbContext _db;

    public TradeRecommendationLogger(CfiDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Записывает решение AI. Возвращает Id созданной записи.
    /// </summary>
    public async Task<long> LogAsync(
        long triggerSignalId,
        string strategyMode,
        string symbol,
        string triggerTf,
        string triggerEventType,
        TradeDecisionResult result,
        string? contextJson = null,
        string? promptVersion = null,
        CancellationToken ct = default)
    {
        var status = DetermineInitialStatus(result.Decision);

        var rec = new TradeRecommendation
        {
            TriggerSignalId = triggerSignalId,
            StrategyMode = strategyMode,
            Symbol = symbol,
            TriggerTf = triggerTf,
            TriggerEventType = triggerEventType,

            Decision = result.Decision,
            Direction = result.Direction,
            Grade = result.Grade,
            Entry = result.Entry,
            StopLoss = result.StopLoss,
            Tp1 = result.Tp1,
            Tp2 = result.Tp2,
            TrailRule = result.TrailRule,
            TimeStopHours = result.TimeStopHours,
            InvalidationRulesJson = JsonSerializer.Serialize(result.InvalidationRules),
            Reasoning = result.Reasoning,
            PullbackZoneLow = result.PullbackZoneLow,   // v3.1
            PullbackZoneHigh = result.PullbackZoneHigh, // v3.1

            InputTokens = result.InputTokens,
            OutputTokens = result.OutputTokens,
            CacheReadTokens = result.CacheReadTokens,
            CacheCreationTokens = result.CacheCreationTokens,

            CreatedAt = DateTime.UtcNow,
            Status = status,
            PercentClosed = status == "ClosedNoTrade" ? 100m : 0m,

            // Replay (V2.4)
            ContextJson = contextJson,
            PromptVersion = promptVersion
        };

        _db.TradeRecommendations.Add(rec);
        await _db.SaveChangesAsync(ct);

        return rec.Id;
    }

    /// <summary>
    /// Записывает решение AI от re-evaluation. Аналогично LogAsync, но
    /// устанавливает IsReEvaluation=true, ParentTradeId, ReEvaluationScore.
    /// </summary>
    public async Task<long> LogReEvaluationAsync(
        long triggerSignalId,
        string strategyMode,
        string symbol,
        string triggerTf,
        string triggerEventType,
        TradeDecisionResult result,
        long parentTradeId,
        int reEvaluationScore,
        string? contextJson = null,
        string? promptVersion = null,
        CancellationToken ct = default)
    {
        var status = DetermineInitialStatus(result.Decision);

        var rec = new TradeRecommendation
        {
            TriggerSignalId = triggerSignalId,
            StrategyMode = strategyMode,
            Symbol = symbol,
            TriggerTf = triggerTf,
            TriggerEventType = triggerEventType,

            Decision = result.Decision,
            Direction = result.Direction,
            Grade = result.Grade,
            Entry = result.Entry,
            StopLoss = result.StopLoss,
            Tp1 = result.Tp1,
            Tp2 = result.Tp2,
            TrailRule = result.TrailRule,
            TimeStopHours = result.TimeStopHours,
            InvalidationRulesJson = JsonSerializer.Serialize(result.InvalidationRules),
            Reasoning = result.Reasoning,
            PullbackZoneLow = result.PullbackZoneLow,   // v3.1
            PullbackZoneHigh = result.PullbackZoneHigh, // v3.1

            InputTokens = result.InputTokens,
            OutputTokens = result.OutputTokens,
            CacheReadTokens = result.CacheReadTokens,
            CacheCreationTokens = result.CacheCreationTokens,

            CreatedAt = DateTime.UtcNow,
            Status = status,
            PercentClosed = status == "ClosedNoTrade" ? 100m : 0m,

            // Re-eval поля
            IsReEvaluation = true,
            ParentTradeId = parentTradeId,
            ReEvaluationScore = reEvaluationScore,

            // Replay (V2.4)
            ContextJson = contextJson,
            PromptVersion = promptVersion
        };

        _db.TradeRecommendations.Add(rec);
        await _db.SaveChangesAsync(ct);

        return rec.Id;
    }

    private static string DetermineInitialStatus(string decision) => decision switch
    {
        "ENTER" => "Open",
        "SKIP" => "ClosedNoTrade",
        "WAIT" => "ClosedNoTrade",
        _ => "ClosedNoTrade"
    };
}
