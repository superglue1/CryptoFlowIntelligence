using System.Text.Json;
using Anthropic.SDK;
using Anthropic.SDK.Constants;
using Anthropic.SDK.Messaging;
using CFI.Application.Models;

namespace CFI.Application.Services;

/// <summary>
/// Service that wraps Claude API for CFI.
/// </summary>
public sealed class AIAnalysisService
{
    /// <summary>
    /// v4.0: тексты промптов живут в Resources/Prompts/*.md и собираются
    /// PromptLoader'ом под конкретную стратегию. Версия читается из первой
    /// строки файла и пишется в trade_recommendations.PromptVersion — без неё
    /// при replay невозможно отличить, каким промптом принято решение.
    ///
    /// Что изменилось против v3.7 (и почему):
    ///   - меню режимов, строка про всегда-null поля, правило «цель не ближе
    ///     1xATR», гипотетический план на SKIP и требование держать зону отката
    ///     между входом и стопом — УБРАНЫ;
    ///   - формула размещения стопа ВОЗВРАЩЕНА (была в v2.8), с явным указанием,
    ///     какую зону считать структурой инвалидации;
    ///   - каждая ветка видит ТОЛЬКО описание тех полей, которые ей реально
    ///     приходят в контексте.
    /// </summary>
    public static string PromptVersionFor(string strategyMode) =>
        PromptLoader.VersionFor(strategyMode);

    /// <summary>Стратегии свечного семейства. Ловим по вхождению "_Candle".</summary>
    public static bool IsCandleStrategy(string strategyMode) =>
        strategyMode.Contains("_Candle", StringComparison.Ordinal);

    private readonly AnthropicClient _client;

    public AIAnalysisService(string apiKey)
    {
        _client = new AnthropicClient(apiKey);
    }

    // ====================================================================
    // LEGACY: Market Brief — как было
    // ====================================================================
    public async Task<AIAnalysisResult> AnalyzeAsync(MarketContext ctx, CancellationToken ct = default)
    {
        var systemPrompt = BuildMarketBriefSystemPrompt();
        var userPrompt = BuildUserPrompt(ctx);

        var parameters = new MessageParameters
        {
            Model = AnthropicModels.Claude45Haiku,
            MaxTokens = 1024,
            Temperature = 0.3m,
            System = new List<SystemMessage> { new SystemMessage(systemPrompt) },
            Messages = new List<Message> { new Message(RoleType.User, userPrompt) }
        };

        var response = await _client.Messages.GetClaudeMessageAsync(parameters, ctx: ct);
        var text = response.Message?.ToString() ?? "";

        var jsonStart = text.IndexOf('{');
        var jsonEnd = text.LastIndexOf('}');
        if (jsonStart < 0 || jsonEnd <= jsonStart)
        {
            return new AIAnalysisResult(
                "Не удалось получить структурированный ответ.", "—", text, "—",
                DateTime.UtcNow, response.Usage?.InputTokens ?? 0, response.Usage?.OutputTokens ?? 0);
        }

        var json = text.Substring(jsonStart, jsonEnd - jsonStart + 1);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new AIAnalysisResult(
                Summary: root.TryGetProperty("summary", out var s) ? s.GetString() ?? "" : "",
                KeyLevels: root.TryGetProperty("key_levels", out var k) ? k.GetString() ?? "" : "",
                Interpretation: root.TryGetProperty("interpretation", out var i) ? i.GetString() ?? "" : "",
                Risks: root.TryGetProperty("risks", out var r) ? r.GetString() ?? "" : "",
                GeneratedAt: DateTime.UtcNow,
                InputTokens: response.Usage?.InputTokens ?? 0,
                OutputTokens: response.Usage?.OutputTokens ?? 0
            );
        }
        catch (JsonException)
        {
            return new AIAnalysisResult(
                "Ответ модели не является валидным JSON.", "—", text, "—",
                DateTime.UtcNow, response.Usage?.InputTokens ?? 0, response.Usage?.OutputTokens ?? 0);
        }
    }

    // ====================================================================
    // SESSION 2: Trade Decision
    // ====================================================================
    public async Task<TradeDecisionResult> EvaluateTradeAsync(
        TradeEvaluationRequest request, CancellationToken ct = default)
    {
        // v4.0. ПОРЯДОК ВАЖЕН и изменён против v3.7.
        // Было: [инструкции] + [reference, кэш]. Кэш работал только потому, что
        // инструкции у всех стратегий были байт-в-байт одинаковые. С раздельными
        // промптами такой префикс расходится, и каждый из 3-4 вызовов одного
        // триггера платил бы за создание кэша (~12k токенов) заново.
        // Стало: [reference, кэш] + [промпт стратегии]. Reference инвариантен
        // всегда -> кэш общий; специфика идёт ПОСЛЕ него, поэтому её правила
        // имеют приоритет над общими (как раньше addendum).
        var prompt = PromptLoader.For(request.StrategyMode);

        var systemMessages = new List<SystemMessage>
        {
            new SystemMessage(LuxAlgoReferenceLoader.GetReferenceDocument())
            {
                CacheControl = new CacheControl { Type = CacheControlType.ephemeral }
            },
            new SystemMessage(prompt.Text)
        };

        var parameters = new MessageParameters
        {
            Model = "claude-opus-4-8",
            MaxTokens = 2048,
            System = systemMessages,
            Messages = new List<Message>
            {
                new Message(RoleType.User, BuildTradeEvaluationUserPrompt(request))
            }
        };

        var response = await _client.Messages.GetClaudeMessageAsync(parameters, ctx: ct);
        var text = response.Message?.ToString() ?? "";

        return TradeDecisionResult.ParseFromResponse(
            text,
            response.Usage?.InputTokens ?? 0,
            response.Usage?.OutputTokens ?? 0,
            response.Usage?.CacheReadInputTokens ?? 0,
            response.Usage?.CacheCreationInputTokens ?? 0
        );
    }

    // ====================================================================
    // SYSTEM PROMPTS
    // ====================================================================

    private string BuildMarketBriefSystemPrompt() =>
        """
        Ты — аналитик ордер-флоу для криптовалютных рынков. На вход получаешь
        структурированные данные из системы реального времени, отслеживающей
        Binance Spot и Futures: smart-money сигналы, Coordinated Flow events,
        TWAP-паттерны, Whale events, Net Flow, Spot vs Futures Premium.

        Дай связный, ЧЕСТНЫЙ анализ на русском языке. Не предсказывай движение
        цены — указывай уровни и баланс сил. Не приукрашивай.

        ВАЖНО: ответь СТРОГО в формате JSON:
        {
          "summary": "1-2 предложения о состоянии рынка",
          "key_levels": "ключевые уровни, маркированный список",
          "interpretation": "что произошло за период, какие силы преобладали",
          "risks": "что может пойти не так"
        }

        Только JSON, без текста до или после.
        """;

    private string BuildUserPrompt(MarketContext ctx)
    {
        var json = JsonSerializer.Serialize(ctx, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        return $"Проанализируй ситуацию по {ctx.Symbol} за последние {ctx.WindowHours} час(ов).\n\nДанные:\n{json}";
    }

    private string BuildTradeEvaluationUserPrompt(TradeEvaluationRequest req)
    {
        if (req.RichContext is not null)
        {
            var ctxJson = JsonSerializer.Serialize(req.RichContext, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            return $$"""
                Strategy mode: {{req.StrategyMode}}
                Trigger: {{req.TriggerDescription}}

                TradeMarketContext:
                {{ctxJson}}

                Analyze and issue the decision.
                """;
        }

        var legacyJson = req.LegacyContext is not null
            ? JsonSerializer.Serialize(req.LegacyContext, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            })
            : "{}";

        return $$"""
            Strategy mode: {{req.StrategyMode}}
            Trigger: {{req.TriggerDescription}}

            Legacy MarketContext:
            {{legacyJson}}

            Analyze and issue the decision.
            """;
    }
}

// =========================================================================
// LEGACY TYPES (как было)
// =========================================================================

public record MarketContext(
    string Symbol, int WindowHours, DateTime GeneratedAt,
    List<SignalSummary> SmartMoneySignals,
    List<EventSummary> CoordinatedEvents,
    List<EventSummary> TwapEvents,
    List<EventSummary> WhaleCriticalEvents,
    NetFlowSummary? SpotNetFlow,
    NetFlowSummary? FuturesNetFlow,
    PremiumSummary? Premium,
    decimal? CurrentPrice
);

public record SignalSummary(DateTime At, string Exchange, string Type, decimal Price,
    decimal NotionalUsd, decimal? TargetMin, decimal? TargetMax, decimal? BiasRatio);

public record EventSummary(DateTime At, string Exchange, string Symbol, string Type,
    string Title, decimal NotionalUsd);

public record NetFlowSummary(decimal BuyVolumeUsd, decimal SellVolumeUsd,
    decimal NetFlowUsd, decimal NetFlowPct, int TradeCount);

public record PremiumSummary(decimal SpotPrice, decimal FuturesPrice, decimal PremiumPct);

public record AIAnalysisResult(string Summary, string KeyLevels, string Interpretation,
    string Risks, DateTime GeneratedAt, int InputTokens, int OutputTokens);

// =========================================================================
// TRADE EVALUATION TYPES (Session 2)
// =========================================================================

public record TradeEvaluationRequest(
    string StrategyMode,
    string TriggerDescription,
    TradeMarketContext? RichContext = null,
    MarketContext? LegacyContext = null
);

public record TradeDecisionResult(
    string Decision,
    string? Direction,
    string? Grade,
    decimal? Entry,
    decimal? StopLoss,
    decimal? Tp1,
    decimal? Tp2,
    string? TrailRule,
    int? TimeStopHours,
    List<string> InvalidationRules,
    string Reasoning,
    string RawResponse,
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheCreationTokens,
    decimal? PullbackZoneLow = null,   // v3.1: числовая зона отката из pullback_zone
    decimal? PullbackZoneHigh = null
)
{
    private static decimal? ReadZone(System.Text.Json.JsonElement root, string edge)
    {
        if (!root.TryGetProperty("pullback_zone", out var z) || z.ValueKind != JsonValueKind.Object)
            return null;
        return z.TryGetProperty(edge, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDecimal() : null;
    }

    public static TradeDecisionResult ParseFromResponse(
        string text, int inputTokens, int outputTokens,
        int cacheReadTokens, int cacheCreationTokens)
    {
        var jsonStart = text.IndexOf('{');
        var jsonEnd = text.LastIndexOf('}');

        if (jsonStart < 0 || jsonEnd <= jsonStart)
        {
            return new TradeDecisionResult(
                "SKIP", null, null, null, null, null, null, null, null,
                new List<string>(),
                "AI не вернул структурированный JSON. Сырой текст: " + text,
                text, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens);
        }

        var json = text.Substring(jsonStart, jsonEnd - jsonStart + 1);

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            return new TradeDecisionResult(
                Decision: root.TryGetProperty("decision", out var d) ? d.GetString() ?? "SKIP" : "SKIP",
                Direction: root.TryGetProperty("direction", out var dir) && dir.ValueKind != JsonValueKind.Null ? dir.GetString() : null,
                Grade: root.TryGetProperty("grade", out var g) && g.ValueKind != JsonValueKind.Null ? g.GetString() : null,
                Entry: root.TryGetProperty("entry", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetDecimal() : null,
                StopLoss: root.TryGetProperty("stop_loss", out var sl) && sl.ValueKind == JsonValueKind.Number ? sl.GetDecimal() : null,
                Tp1: root.TryGetProperty("tp1", out var t1) && t1.ValueKind == JsonValueKind.Number ? t1.GetDecimal() : null,
                Tp2: root.TryGetProperty("tp2", out var t2) && t2.ValueKind == JsonValueKind.Number ? t2.GetDecimal() : null,
                TrailRule: root.TryGetProperty("trail_rule", out var tr) && tr.ValueKind != JsonValueKind.Null ? tr.GetString() : null,
                TimeStopHours: root.TryGetProperty("time_stop_hours", out var ts) && ts.ValueKind == JsonValueKind.Number ? ts.GetInt32() : null,
                InvalidationRules: root.TryGetProperty("invalidation_rules", out var ir) && ir.ValueKind == JsonValueKind.Array
                    ? ir.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : new List<string>(),
                Reasoning: root.TryGetProperty("reasoning", out var r) ? r.GetString() ?? "" : "",
                RawResponse: text,
                InputTokens: inputTokens, OutputTokens: outputTokens,
                CacheReadTokens: cacheReadTokens, CacheCreationTokens: cacheCreationTokens,
                PullbackZoneLow: ReadZone(root, "low"),
                PullbackZoneHigh: ReadZone(root, "high")
            );
        }
        catch (JsonException ex)
        {
            return new TradeDecisionResult(
                "SKIP", null, null, null, null, null, null, null, null,
                new List<string>(),
                $"JSON parse error: {ex.Message}. Сырой текст: {text}",
                text, inputTokens, outputTokens, cacheReadTokens, cacheCreationTokens);
        }
    }
}
