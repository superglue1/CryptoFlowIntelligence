using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
var builder = WebApplication.CreateBuilder(args);

// Add EF Core — same connection string as Workers
builder.Services.AddDbContext<CfiDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Postgres")));

// CORS — allow dashboard to fetch from any origin in dev
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});
// AI Analysis service (Claude API)
var anthropicKey = builder.Configuration["Anthropic:ApiKey"]
    ?? throw new InvalidOperationException("Anthropic:ApiKey is not configured (set it via environment variables, see .env.example)");
builder.Services.AddSingleton<CFI.Application.Services.AIAnalysisService>(_ =>
    new CFI.Application.Services.AIAnalysisService(anthropicKey));
builder.Services.AddScoped<CFI.Infrastructure.Persistence.TradeRecommendationLogger>();
builder.Services.AddScoped<CFI.Application.Abstractions.ILuxAlgoSignalReader,
                          CFI.Infrastructure.Persistence.EfLuxAlgoSignalReader>();
builder.Services.AddScoped<CFI.Application.Abstractions.IBinanceFlowReader,
                          CFI.Infrastructure.Persistence.EfBinanceFlowReader>();
builder.Services.AddScoped<CFI.Application.Services.TradeMarketContextBuilder>();
builder.Services.AddScoped<CFI.Application.Abstractions.IMarketBriefService,
                          CFI.Infrastructure.Services.MarketBriefService>();
builder.Services.AddScoped<CFI.Infrastructure.Services.MarketBriefService>();

// V2 (май 2026): новые сервисы для расширенного контекста (VolumeProfile + TriggerCandleDetail).
// MarketBrief остаётся зарегистрированным для legacy endpoints (/market-brief в API),
// но из основного потока решений (TradeMarketContextBuilder) больше не вызывается.
builder.Services.AddScoped<CFI.Application.Abstractions.IVolumeProfileService,
                          CFI.Infrastructure.Services.VolumeProfileService>();
builder.Services.AddScoped<CFI.Application.Abstractions.ITriggerCandleDetailBuilder,
                          CFI.Infrastructure.Services.TriggerCandleDetailBuilder>();

// V2.1 (май 2026): Re-Entry Watcher для NoBrief стратегий.
// Scoped, дёргается из SignalRouter после каждого нового LuxAlgo сигнала.
builder.Services.AddScoped<CFI.Api.Services.ReEntryWatcherService>();

// V2.9 (июль 2026): Order Block Tracker — материализованное состояние блоков (order_blocks).
// Один класс реализует оба интерфейса: tracker (запись из SignalRouter) и store (чтение в ContextBuilder).
builder.Services.AddScoped<CFI.Infrastructure.Services.OrderBlockTrackerService>();
builder.Services.AddScoped<CFI.Application.Abstractions.IOrderBlockTracker>(
    sp => sp.GetRequiredService<CFI.Infrastructure.Services.OrderBlockTrackerService>());
builder.Services.AddScoped<CFI.Application.Abstractions.IOrderBlockStore>(
    sp => sp.GetRequiredService<CFI.Infrastructure.Services.OrderBlockTrackerService>());

// V3.1 (июль 2026): Pullback Watcher — сторожит зоны отката SKIP/WAIT решений
// по цене (поллинг раз в 60с) и запускает pullback re-eval при реакции в зоне.
builder.Services.AddHostedService<CFI.Api.Services.PullbackWatcherService>();

// V3.5: сверка структур с ценой — FVG из klines + инвалидация зомби-OB.
// Один класс: hosted-цикл и IImbalanceStore для контекст-билдера.
builder.Services.AddSingleton<CFI.Api.Services.StructureMaintenanceService>();
builder.Services.AddSingleton<CFI.Application.Abstractions.IImbalanceStore>(
    sp => sp.GetRequiredService<CFI.Api.Services.StructureMaintenanceService>());
builder.Services.AddHostedService(
    sp => sp.GetRequiredService<CFI.Api.Services.StructureMaintenanceService>());

// Цена напрямую с Binance (REST 1m свечи) — для re-entry (текущая цена на момент re-eval) вместо trades.
builder.Services.AddHttpClient<CFI.Application.Abstractions.IBinancePriceService,
                               CFI.Infrastructure.MarketData.BinancePriceService>();

// SignalRouter — автозапуск AI при получении нового LuxAlgo сигнала
builder.Services.AddSingleton<CFI.Application.Services.SignalRouterChannel>();
builder.Services.AddHostedService<CFI.Api.Services.SignalRouterService>();

// LuxAlgo webhook secret — used to authenticate incoming TradingView webhook requests
var luxAlgoSecret = builder.Configuration["LuxAlgo:WebhookSecret"]
    ?? throw new InvalidOperationException("LuxAlgo:WebhookSecret is not configured (set it via environment variables, see .env.example)");

// In-memory cache for AI analysis results (5 min TTL per symbol+window)
builder.Services.AddMemoryCache();
var app = builder.Build();

app.UseCors();

// Serve static files from wwwroot — that's where index.html lives
app.UseDefaultFiles();
app.UseStaticFiles();

// ===== API ENDPOINTS =====

// GET /api/events/recent?limit=50&minSeverity=1&minNotional=0
// Returns latest N events. minSeverity filters by severity (1-4).
// minNotional filters by absolute USD size — useful to suppress small whale events
// on cheap pairs (e.g., BNB $6k pings) that are technically Critical for that pair
// but not interesting from a portfolio standpoint.
// Meta-events (TwapPattern=10, CoordinatedFlow=11, Accumulation=20, Distribution=21)
// are always included regardless of severity or notional, because they're inherently significant.

// V2.9: одноразовый бэкфилл order_blocks из всей истории luxalgo_signals.
// Идемпотентен (delete + replay) — можно дёргать повторно.
// curl -X POST "http://localhost:5138/admin/order-blocks/rebuild"
app.MapPost("/admin/order-blocks/rebuild", async (
    CFI.Application.Abstractions.IOrderBlockTracker tracker,
    string? symbol,
    CancellationToken ct) =>
{
    var alive = await tracker.RebuildAsync(symbol, ct);
    return Results.Ok(new { alive });
});

app.MapGet("/api/events/recent", async (CfiDbContext db, int limit = 50, int minSeverity = 1, decimal minNotional = 0) =>
{
    var metaTypes = new[] { 10, 11, 20, 21 };

    var events = await db.Events
        .Where(e => 
            metaTypes.Contains((int)e.Type) ||  // always include meta
            ((int)e.Severity >= minSeverity && e.NotionalUsd >= minNotional))
        .OrderByDescending(e => e.DetectedAt)
        .Take(Math.Clamp(limit, 1, 500))
        .Select(e => new
        {
            id = e.Id,
            exchange = e.Exchange,
            symbol = e.Symbol,
            type = (int)e.Type,
            typeName = e.Type.ToString(),
            severity = (int)e.Severity,
            severityName = e.Severity.ToString(),
            title = e.Title,
            price = e.Price,
            notionalUsd = e.NotionalUsd,
            metadataJson = e.MetadataJson,
            detectedAt = e.DetectedAt
        })
        .ToListAsync();

    return Results.Ok(events);
});

// GET /api/events/signals?limit=20
// Returns only Accumulation/Distribution signals — the flagship feature.
app.MapGet("/api/events/signals", async (CfiDbContext db, int limit = 20) =>
{
    var signals = await db.Events
        .Where(e => (int)e.Type == 20 || (int)e.Type == 21)
        .OrderByDescending(e => e.DetectedAt)
        .Take(Math.Clamp(limit, 1, 100))
        .Select(e => new
        {
            id = e.Id,
            exchange = e.Exchange,
            symbol = e.Symbol,
            type = (int)e.Type,
            typeName = e.Type.ToString(),
            severity = (int)e.Severity,
            severityName = e.Severity.ToString(),
            title = e.Title,
            price = e.Price,
            notionalUsd = e.NotionalUsd,
            metadataJson = e.MetadataJson,
            detectedAt = e.DetectedAt
        })
        .ToListAsync();

    return Results.Ok(signals);
});

// GET /api/summary?windowHours=1
// Pair-by-pair summary of activity over a rolling time window.
app.MapGet("/api/summary", async (CfiDbContext db, int windowHours = 1) =>
{
    var hours = Math.Clamp(windowHours, 1, 24);
    var since = DateTime.UtcNow.AddHours(-hours);

    var pairStats = await db.Trades
        .Where(t => t.ExecutedAt > since)
        .GroupBy(t => new { t.Exchange, t.Symbol })
        .Select(g => new
        {
            exchange = g.Key.Exchange,
            symbol = g.Key.Symbol,
            tradeCount = g.Count(),
            buyVolume = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity),
            sellVolume = g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity),
            lastPrice = g.OrderByDescending(t => t.ExecutedAt).First().Price
        })
        .ToListAsync();

    var enriched = pairStats.Select(p => new
    {
        p.exchange,
        p.symbol,
        p.tradeCount,
        buyVolume = p.buyVolume,
        sellVolume = p.sellVolume,
        totalVolume = p.buyVolume + p.sellVolume,
        buyPct = p.buyVolume + p.sellVolume > 0
            ? Math.Round((double)(p.buyVolume / (p.buyVolume + p.sellVolume)) * 100, 1)
            : 50.0,
        p.lastPrice
    }).OrderByDescending(p => p.totalVolume).ToList();

    return Results.Ok(new { windowHours = hours, pairs = enriched });
});

// GET /api/stats?windowHours=1
// Top-level stats for header bar over a configurable window.
app.MapGet("/api/stats", async (CfiDbContext db, int windowHours = 1) =>
{
    var hours = Math.Clamp(windowHours, 1, 24);
    var since = DateTime.UtcNow.AddHours(-hours);
    var last10min = DateTime.UtcNow.AddMinutes(-10);

    var tradesInWindow = await db.Trades.CountAsync(t => t.ExecutedAt > since);
    var eventsInWindow = await db.Events.CountAsync(e => e.DetectedAt > since);
    var eventsLast10min = await db.Events.CountAsync(e => e.DetectedAt > last10min);
    var signalsInWindow = await db.Events.CountAsync(e =>
        e.DetectedAt > since && ((int)e.Type == 20 || (int)e.Type == 21));

    return Results.Ok(new
    {
        windowHours = hours,
        tradesInWindow,
        eventsInWindow,
        eventsLast10min,
        signalsInWindow,
        serverTime = DateTime.UtcNow
    });
});

// GET /api/market-state
// Spot vs Futures premium для BTC/ETH/SOL.
app.MapGet("/api/market-state", async (CfiDbContext db) =>
{
    var pairedSymbols = new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT" };
    var since = DateTime.UtcNow.AddMinutes(-5);

    var latest = await db.Trades
        .Where(t => t.ExecutedAt > since && pairedSymbols.Contains(t.Symbol))
        .GroupBy(t => new { t.Exchange, t.Symbol })
        .Select(g => new
        {
            g.Key.Exchange,
            g.Key.Symbol,
            LastPrice = g.OrderByDescending(t => t.ExecutedAt).First().Price,
            LastTime = g.Max(t => t.ExecutedAt)
        })
        .ToListAsync();

    var result = new List<object>();
    foreach (var symbol in pairedSymbols)
    {
        var spot = latest.FirstOrDefault(x => x.Symbol == symbol && x.Exchange == "binance");
        var fut = latest.FirstOrDefault(x => x.Symbol == symbol && x.Exchange == "binance_futures");
        if (spot is null || fut is null) continue;

        var premiumUsd = spot.LastPrice - fut.LastPrice;
        var premiumPct = fut.LastPrice != 0 ? (premiumUsd / fut.LastPrice) * 100m : 0;

        result.Add(new
        {
            symbol,
            spotPrice = spot.LastPrice,
            futuresPrice = fut.LastPrice,
            premiumUsd,
            premiumPct,
            lastUpdated = (spot.LastTime > fut.LastTime ? spot.LastTime : fut.LastTime)
        });
    }

    return Results.Ok(result);
});
// GET /api/netflow?windowHours=4
// Aggregate buy vs sell volume for the major pairs (BTC/ETH/SOL × SPOT/FUT).
// Pure fact-based view: shows where the money went over the chosen window.
app.MapGet("/api/netflow", async (CfiDbContext db, int windowHours = 4) =>
{
    var hours = Math.Clamp(windowHours, 1, 24);
    var since = DateTime.UtcNow.AddHours(-hours);
    var pairs = new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT" };

    var rows = await db.Trades
        .Where(t => t.ExecutedAt > since && pairs.Contains(t.Symbol))
        .GroupBy(t => new { t.Exchange, t.Symbol })
        .Select(g => new
        {
            exchange = g.Key.Exchange,
            symbol = g.Key.Symbol,
            buyVolume = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity),
            sellVolume = g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity),
            tradeCount = g.Count(),
            lastPrice = g.OrderByDescending(t => t.ExecutedAt).First().Price
        })
        .ToListAsync();

    var enriched = rows.Select(r => new
    {
        r.exchange,
        r.symbol,
        r.buyVolume,
        r.sellVolume,
        netFlow = r.buyVolume - r.sellVolume,
        totalVolume = r.buyVolume + r.sellVolume,
        netFlowPct = r.buyVolume + r.sellVolume > 0
            ? Math.Round((double)((r.buyVolume - r.sellVolume) / (r.buyVolume + r.sellVolume)) * 100, 2)
            : 0,
        r.tradeCount,
        r.lastPrice
    }).ToList();

    return Results.Ok(new { windowHours = hours, rows = enriched });
});
// GET /api/ai-analysis?symbol=BTCUSDT&windowHours=1
// Collects market context for the symbol over the period and runs Claude analysis.
// Cached 5 minutes per (symbol, windowHours) to avoid burning API tokens.
app.MapGet("/api/ai-analysis", async (
    CfiDbContext db,
    Microsoft.Extensions.Caching.Memory.IMemoryCache cache,
    CFI.Application.Services.AIAnalysisService aiService,
    string symbol = "BTCUSDT",
    int windowHours = 1) =>
{
    var symbolUpper = symbol.ToUpperInvariant();
    var hours = Math.Clamp(windowHours, 1, 24);
    var cacheKey = $"ai:{symbolUpper}:{hours}";

    if (cache.TryGetValue(cacheKey, out object? cachedResult) && cachedResult is not null)
    {
        return Results.Ok(cachedResult);
    }

    var since = DateTime.UtcNow.AddHours(-hours);

    // Collect smart-money signals for this symbol
    var smartMoneyEvents = await db.Events
        .Where(e => e.Symbol == symbolUpper
            && ((int)e.Type == 20 || (int)e.Type == 21)
            && e.DetectedAt > since)
        .OrderByDescending(e => e.DetectedAt)
        .Take(20)
        .ToListAsync();

    var smartMoneySignals = smartMoneyEvents.Select(e =>
    {
        decimal? targetMin = null, targetMax = null, biasRatio = null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(e.MetadataJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("target_min", out var tMin)) targetMin = tMin.GetDecimal();
            if (root.TryGetProperty("target_max", out var tMax)) targetMax = tMax.GetDecimal();
            if (root.TryGetProperty("buy_bias_ratio", out var bb)) biasRatio = bb.GetDecimal();
            else if (root.TryGetProperty("sell_bias_ratio", out var sb)) biasRatio = sb.GetDecimal();
        }
        catch { }
        return new CFI.Application.Services.SignalSummary(
            At: e.DetectedAt,
            Exchange: e.Exchange,
            Type: (int)e.Type == 20 ? "Accumulation" : "Distribution",
            Price: e.Price,
            NotionalUsd: e.NotionalUsd,
            TargetMin: targetMin,
            TargetMax: targetMax,
            BiasRatio: biasRatio
        );
    }).ToList();

    // Coordinated events that include this symbol
    var coordinatedEvents = await db.Events
        .Where(e => (int)e.Type == 11 && e.DetectedAt > since && e.Title.Contains(symbolUpper))
        .OrderByDescending(e => e.DetectedAt)
        .Take(10)
        .Select(e => new CFI.Application.Services.EventSummary(
            e.DetectedAt, e.Exchange, e.Symbol, "Coordinated", e.Title, e.NotionalUsd))
        .ToListAsync();

    // TWAP events for this symbol
    var twapEvents = await db.Events
        .Where(e => (int)e.Type == 10 && e.Symbol == symbolUpper && e.DetectedAt > since)
        .OrderByDescending(e => e.DetectedAt)
        .Take(10)
        .Select(e => new CFI.Application.Services.EventSummary(
            e.DetectedAt, e.Exchange, e.Symbol, "TWAP", e.Title, e.NotionalUsd))
        .ToListAsync();

    // Critical whale events for this symbol (severity 4)
    var whaleEvents = await db.Events
        .Where(e => (int)e.Type == 1 && e.Symbol == symbolUpper
            && (int)e.Severity >= 4 && e.DetectedAt > since)
        .OrderByDescending(e => e.DetectedAt)
        .Take(15)
        .Select(e => new CFI.Application.Services.EventSummary(
            e.DetectedAt, e.Exchange, e.Symbol, "Whale", e.Title, e.NotionalUsd))
        .ToListAsync();

    // Net flow for this symbol on SPOT and FUT
    var netFlowRaw = await db.Trades
        .Where(t => t.Symbol == symbolUpper && t.ExecutedAt > since)
        .GroupBy(t => t.Exchange)
        .Select(g => new
        {
            Exchange = g.Key,
            BuyVolume = g.Where(t => (int)t.Side == 1).Sum(t => t.QuoteQuantity),
            SellVolume = g.Where(t => (int)t.Side == 2).Sum(t => t.QuoteQuantity),
            TradeCount = g.Count(),
            LastPrice = g.OrderByDescending(t => t.ExecutedAt).First().Price
        })
        .ToListAsync();

    CFI.Application.Services.NetFlowSummary? spotNet = null, futNet = null;
    decimal? currentPrice = null;
    foreach (var nf in netFlowRaw)
    {
        var net = nf.BuyVolume - nf.SellVolume;
        var total = nf.BuyVolume + nf.SellVolume;
        var pct = total > 0 ? (net / total) * 100m : 0m;
        var summary = new CFI.Application.Services.NetFlowSummary(
            nf.BuyVolume, nf.SellVolume, net, pct, nf.TradeCount);
        if (nf.Exchange == "binance") spotNet = summary;
        else if (nf.Exchange == "binance_futures") { futNet = summary; currentPrice = nf.LastPrice; }
        currentPrice ??= nf.LastPrice;
    }

    // Premium calculation
    CFI.Application.Services.PremiumSummary? premium = null;
    if (spotNet != null && futNet != null)
    {
        var spotPriceQuery = await db.Trades
            .Where(t => t.Exchange == "binance" && t.Symbol == symbolUpper && t.ExecutedAt > since)
            .OrderByDescending(t => t.ExecutedAt)
            .Select(t => t.Price)
            .FirstOrDefaultAsync();
        var futPriceQuery = await db.Trades
            .Where(t => t.Exchange == "binance_futures" && t.Symbol == symbolUpper && t.ExecutedAt > since)
            .OrderByDescending(t => t.ExecutedAt)
            .Select(t => t.Price)
            .FirstOrDefaultAsync();
        if (spotPriceQuery > 0 && futPriceQuery > 0)
        {
            var pct = ((spotPriceQuery - futPriceQuery) / futPriceQuery) * 100m;
            premium = new CFI.Application.Services.PremiumSummary(spotPriceQuery, futPriceQuery, pct);
        }
    }

    // Build context and call Claude
    var ctx = new CFI.Application.Services.MarketContext(
        Symbol: symbolUpper,
        WindowHours: hours,
        GeneratedAt: DateTime.UtcNow,
        SmartMoneySignals: smartMoneySignals,
        CoordinatedEvents: coordinatedEvents,
        TwapEvents: twapEvents,
        WhaleCriticalEvents: whaleEvents,
        SpotNetFlow: spotNet,
        FuturesNetFlow: futNet,
        Premium: premium,
        CurrentPrice: currentPrice
    );

    try
    {
        var result = await aiService.AnalyzeAsync(ctx);
        var response = new
        {
            symbol = symbolUpper,
            windowHours = hours,
            generatedAt = result.GeneratedAt,
            summary = result.Summary,
            keyLevels = result.KeyLevels,
            interpretation = result.Interpretation,
            risks = result.Risks,
            tokensUsed = new { input = result.InputTokens, output = result.OutputTokens },
            dataPoints = new
            {
                smartMoneySignals = smartMoneySignals.Count,
                coordinated = coordinatedEvents.Count,
                twap = twapEvents.Count,
                whale = whaleEvents.Count
            }
        };
        cache.Set(cacheKey, (object)response, TimeSpan.FromMinutes(5));
        return Results.Ok(response);
    }
    catch (Exception ex)
    {
        return Results.Problem(
            title: "AI analysis failed",
            detail: ex.Message,
            statusCode: 500);
    }
});

// =====================================================================
// LUXALGO WEBHOOK
// POST /webhook/luxalgo
// Receives LuxAlgo indicator events from TradingView webhooks.
// Single endpoint handles all events from all 3 indicators (S&O / PAC / OSC) on all timeframes.
// Deduplicates by (symbol, tf, indicator, event_type, bar_time) via unique index.
//
// IMPORTANT: TradingView sends Content-Type: text/plain (not configurable).
// We accept the body as raw stream and parse JSON ourselves to bypass model binding.
// Also strips outer { } that LuxAlgo wraps around its replacement values like {ticker}->{BTCUSDT.P}.
// =====================================================================
app.MapPost("/webhook/luxalgo", async (
    Microsoft.AspNetCore.Http.HttpRequest request,
    CfiDbContext db,
    CFI.Application.Services.SignalRouterChannel signalChannel,
    Microsoft.Extensions.Logging.ILogger<Program> logger) =>
{
    // ----- 1. Read body as raw text -----
    string rawBody;
    using (var reader = new System.IO.StreamReader(request.Body, System.Text.Encoding.UTF8))
    {
        rawBody = await reader.ReadToEndAsync();
    }

    if (string.IsNullOrWhiteSpace(rawBody))
    {
        return Results.BadRequest(new { error = "Empty request body" });
    }

    // ----- 2. Sanitize LuxAlgo placeholder wrapping -----
    // LuxAlgo wraps replaced values in extra {}: {ticker} => {BTCUSDT.P}, {time} => {17781...}
    // This breaks JSON. Detect and strip these wrappers within string and number values.
    // Pattern: "field": "{value}"  -> "field": "value"
    // Pattern: "field": {value}     -> "field": value
    rawBody = System.Text.RegularExpressions.Regex.Replace(
        rawBody, @":\s*""\{([^{}""]*)\}""", @": ""$1""");
    rawBody = System.Text.RegularExpressions.Regex.Replace(
        rawBody, @":\s*\{(\d+\.?\d*)\}", @": $1");

    // ----- 3. Parse JSON manually -----
    LuxAlgoWebhookPayload? payload;
    try
    {
        payload = System.Text.Json.JsonSerializer.Deserialize<LuxAlgoWebhookPayload>(
            rawBody,
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
    }
    catch (System.Text.Json.JsonException ex)
    {
        logger.LogWarning("LuxAlgo webhook: invalid JSON. Body={Body} Error={Error}", rawBody, ex.Message);
        return Results.BadRequest(new { error = $"Invalid JSON: {ex.Message}" });
    }

    if (payload is null)
    {
        return Results.BadRequest(new { error = "Could not parse payload" });
    }

    // ----- 4. Authenticate -----
    if (string.IsNullOrEmpty(payload.Secret) || payload.Secret != luxAlgoSecret)
    {
        logger.LogWarning("LuxAlgo webhook: invalid or missing secret from request");
        return Results.Unauthorized();
    }

    // ----- 5. Validate required fields -----
    if (string.IsNullOrWhiteSpace(payload.Symbol)
        || string.IsNullOrWhiteSpace(payload.Tf)
        || string.IsNullOrWhiteSpace(payload.Indicator)
        || string.IsNullOrWhiteSpace(payload.EventType))
    {
        logger.LogWarning("LuxAlgo webhook: missing fields. Body={Body}", rawBody);
        return Results.BadRequest(new { error = "Missing required fields: symbol, tf, indicator, event_type" });
    }

    // Whitelist of supported indicators — protects from typos in alert templates
    var supportedIndicators = new HashSet<string> { "SO", "PAC", "OSC", "BACKTESTER", "VP" };
    var indicatorUpper = payload.Indicator.ToUpperInvariant();
    if (!supportedIndicators.Contains(indicatorUpper))
    {
        return Results.BadRequest(new { error = $"Unknown indicator '{payload.Indicator}'. Expected one of: SO, PAC, OSC, BACKTESTER" });
    }

    // ----- 5b. Detect unsubstituted placeholders -----
    // If TradingView/LuxAlgo did not replace a placeholder, the value will start with '{' or contain literal "interval", "comment", etc.
    // We refuse to store such garbage instead of polluting the database.
    if (LooksLikeUnsubstitutedPlaceholder(payload.Tf))
    {
        logger.LogWarning("LuxAlgo webhook: tf placeholder not substituted. tf='{Tf}' indicator={Indicator}", payload.Tf, indicatorUpper);
        return Results.BadRequest(new { error = $"tf placeholder not substituted (got '{payload.Tf}'). Check alert template in indicator settings." });
    }
    if (LooksLikeUnsubstitutedPlaceholder(payload.EventType))
    {
        logger.LogWarning("LuxAlgo webhook: event_type placeholder not substituted. event_type='{EventType}' indicator={Indicator}", payload.EventType, indicatorUpper);
        return Results.BadRequest(new { error = $"event_type placeholder not substituted (got '{payload.EventType}'). Check alert template." });
    }

    // Normalize tf — TradingView sends "1", "5", "60", "240", "1D", "1W", "1M".
    // We strip braces if any survived sanitization (defense in depth).
    var tfNormalized = payload.Tf.Trim().Trim('{', '}');
    if (tfNormalized.Length > 8)
    {
        logger.LogWarning("LuxAlgo webhook: tf too long after normalization. tf='{Tf}'", tfNormalized);
        return Results.BadRequest(new { error = $"tf '{tfNormalized}' exceeds 8 chars" });
    }

    // ----- 6. Parse bar_time -----
    // TradingView sends {{time}} as ISO 8601 string OR Unix milliseconds.
    // We accept both formats for robustness.
    if (!TryParseBarTime(payload.BarTime, out var barTime))
    {
        return Results.BadRequest(new { error = $"Invalid bar_time format: '{payload.BarTime}'. Expected ISO 8601 or Unix ms." });
    }

    // ----- 7. Build entity -----
    var metadataJson = payload.Metadata is null
        ? "{}"
        : System.Text.Json.JsonSerializer.Serialize(payload.Metadata);

    // RawMessage truncated to 512 chars to fit column constraint
    string? rawMessage = payload.AlertMessage;
    if (rawMessage is { Length: > 512 })
    {
        rawMessage = rawMessage[..512];
    }

    var signal = new CFI.Domain.Entities.LuxAlgoSignal
    {
        Symbol = payload.Symbol.ToUpperInvariant(),
        Tf = tfNormalized,
        Indicator = indicatorUpper,
        EventType = payload.EventType.ToLowerInvariant(),
        BarTime = barTime,
        Price = payload.Price,
        MetadataJson = metadataJson,
        RawMessage = rawMessage,
        ReceivedAt = DateTime.UtcNow
    };

    // ----- 8. Save with dedupe handling -----
    db.LuxAlgoSignals.Add(signal);
    try
    {
        await db.SaveChangesAsync();
    }
    catch (DbUpdateException ex) when (IsUniqueViolation(ex))
    {
        // Duplicate event for the same bar — TradingView sometimes resends alerts.
        // This is expected; not an error from our side.
        logger.LogInformation(
            "LuxAlgo webhook: duplicate signal ignored {Symbol} {Tf} {Indicator} {Event} @ {BarTime}",
            signal.Symbol, signal.Tf, signal.Indicator, signal.EventType, signal.BarTime);
        return Results.Ok(new { status = "duplicate_ignored" });
    }

    logger.LogInformation(
        "LuxAlgo webhook: stored {Symbol} {Tf} {Indicator} {Event} @ {BarTime} price={Price}",
        signal.Symbol, signal.Tf, signal.Indicator, signal.EventType, signal.BarTime, signal.Price);

    // Публикуем в канал — SignalRouterService подхватит и запустит AI если это
    // SO Confirmation/+ на нужном TF. Не блокируем webhook ответ.
    await signalChannel.PublishAsync(signal.Id);

    return Results.Ok(new { status = "stored", id = signal.Id });
});

// =====================================================================
// RECOMMENDATIONS ENDPOINTS — статистика AI решений
// =====================================================================

// GET /api/recommendations?strategy=A&status=Open&limit=50
// Список AI решений с фильтрами
app.MapGet("/api/recommendations", async (
    CfiDbContext db,
    string? strategy = null,
    string? status = null,
    int limit = 50) =>
{
    var query = db.TradeRecommendations.AsQueryable();

    if (!string.IsNullOrEmpty(strategy))
        query = query.Where(t => t.StrategyMode == strategy);

    if (!string.IsNullOrEmpty(status))
        query = query.Where(t => t.Status == status);

    var rows = await query
        .OrderByDescending(t => t.CreatedAt)
        .Take(Math.Clamp(limit, 1, 500))
        .Select(t => new
        {
            id = t.Id,
            strategy = t.StrategyMode,
            symbol = t.Symbol,
            triggerTf = t.TriggerTf,
            triggerEventType = t.TriggerEventType,
            decision = t.Decision,
            direction = t.Direction,
            grade = t.Grade,
            entry = t.Entry,
            stopLoss = t.StopLoss,
            tp1 = t.Tp1,
            tp2 = t.Tp2,
            status = t.Status,
            exitPrice = t.ExitPrice,
            pnlR = t.PnlR,
            percentClosed = t.PercentClosed,
            maxFavorablePrice = t.MaxFavorablePrice,
            maxAdversePrice = t.MaxAdversePrice,
            createdAt = t.CreatedAt,
            closedAt = t.ClosedAt,
            reasoning = t.Reasoning
        })
        .ToListAsync();

    return Results.Ok(new { count = rows.Count, items = rows });
});

// GET /api/recommendations/stats
// Сводная статистика по всем стратегиям
app.MapGet("/api/recommendations/stats", async (CfiDbContext db) =>
{
    // Группировка по (стратегия, символ) — BTC и ETH считаются раздельно
    var raw = await db.TradeRecommendations
        .GroupBy(t => new { t.StrategyMode, t.Symbol })
        .Select(g => new
        {
            Strategy = g.Key.StrategyMode,
            Symbol = g.Key.Symbol,
            Total = g.Count(),
            Enters = g.Count(t => t.Decision == "ENTER"),
            Skips = g.Count(t => t.Decision == "SKIP"),
            Waits = g.Count(t => t.Decision == "WAIT"),
            Open = g.Count(t => t.Status == "Open"),
            ClosedTp1 = g.Count(t => t.Status == "ClosedTp1"),
            ClosedTp2 = g.Count(t => t.Status == "ClosedTp2"),
            ClosedSl = g.Count(t => t.Status == "ClosedSl"),
            ClosedBreakeven = g.Count(t => t.Status == "ClosedBreakeven"),
            // Win = Tp1 или Tp2 закрытие
            Wins = g.Count(t => t.Status == "ClosedTp2" || t.Status == "ClosedTp1"),
            // Loss = SL
            Losses = g.Count(t => t.Status == "ClosedSl"),
            // Сумма PnL по всем закрытым с PnlR
            TotalPnlR = g.Where(t => t.PnlR != null).Sum(t => t.PnlR ?? 0),
            // Среднее PnL по закрытым
            ClosedCount = g.Count(t => t.PnlR != null),
        })
        .OrderBy(s => s.Strategy).ThenBy(s => s.Symbol)
        .ToListAsync();

    var stats = raw.Select(s => new
    {
        strategy = s.Strategy,
        symbol = s.Symbol,
        total = s.Total,
        enters = s.Enters,
        skips = s.Skips,
        waits = s.Waits,
        open = s.Open,
        wins = s.Wins,
        losses = s.Losses,
        breakeven = s.ClosedBreakeven,
        winRate = s.Wins + s.Losses > 0
            ? Math.Round((double)s.Wins / (s.Wins + s.Losses) * 100, 1)
            : 0d,
        totalPnlR = Math.Round((double)s.TotalPnlR, 2),
        avgPnlR = s.ClosedCount > 0
            ? Math.Round((double)s.TotalPnlR / s.ClosedCount, 2)
            : 0d,
        closedTp1 = s.ClosedTp1,
        closedTp2 = s.ClosedTp2,
        closedSl = s.ClosedSl,
        closedBreakeven = s.ClosedBreakeven
    });

    return Results.Ok(new { strategies = stats });
});

app.Run();

// =====================================================================
// HELPERS for LuxAlgo webhook
// =====================================================================

static bool TryParseBarTime(string? input, out DateTime result)
{
    result = default;
    if (string.IsNullOrWhiteSpace(input)) return false;

    // Try ISO 8601 first ("2026-05-07T11:00:00Z")
    if (DateTime.TryParse(input, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out result))
    {
        return true;
    }

    // Try Unix milliseconds ("1715078400000")
    if (long.TryParse(input, out var unixMs))
    {
        try
        {
            result = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime;
            return true;
        }
        catch { return false; }
    }

    return false;
}

static bool IsUniqueViolation(DbUpdateException ex)
{
    // Postgres unique violation = SQLSTATE 23505
    var inner = ex.InnerException;
    return inner is Npgsql.PostgresException pg && pg.SqlState == "23505";
}

/// <summary>
/// Detects values that look like un-substituted TradingView/LuxAlgo placeholders.
/// Examples that should be rejected:
///   "{interval}", "{{interval}}", "{comment}", "{{strategy.order.alert_message}}",
///   "interval", "comment", "tf"
/// Real values that should pass:
///   "60", "240", "1D", "Bullish Confirmation", "Bearish CHoCH+", "Liquidity Grab"
/// </summary>
static bool LooksLikeUnsubstitutedPlaceholder(string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return true;

    var trimmed = value.Trim().Trim('{', '}').Trim();

    // Anything still containing braces is suspicious
    if (trimmed.Contains('{') || trimmed.Contains('}')) return true;

    // Known un-substituted placeholder names that match exactly after stripping braces
    var knownBadValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "interval", "comment", "tf", "ticker", "time", "close", "price", "signal", "event", "alert",
        "strategy.order.alert_message", "alert_message"
    };
    if (knownBadValues.Contains(trimmed)) return true;

    return false;
}

// =====================================================================
// DTO for parsing LuxAlgo webhook payload
// =====================================================================

public sealed record LuxAlgoWebhookPayload(
    [property: System.Text.Json.Serialization.JsonPropertyName("symbol")]        string? Symbol,
    [property: System.Text.Json.Serialization.JsonPropertyName("tf")]            string? Tf,
    [property: System.Text.Json.Serialization.JsonPropertyName("indicator")]     string? Indicator,
    [property: System.Text.Json.Serialization.JsonPropertyName("event_type")]    string? EventType,
    [property: System.Text.Json.Serialization.JsonPropertyName("bar_time")]      string? BarTime,
    [property: System.Text.Json.Serialization.JsonPropertyName("price")]         decimal Price,
    [property: System.Text.Json.Serialization.JsonPropertyName("metadata")]      System.Text.Json.JsonElement? Metadata,
    [property: System.Text.Json.Serialization.JsonPropertyName("alert_message")] string? AlertMessage,
    [property: System.Text.Json.Serialization.JsonPropertyName("secret")]        string? Secret
);
