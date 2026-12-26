using CFI.Application.Abstractions;
using CFI.Application.Detection;
using CFI.Infrastructure.MarketData;
using CFI.Infrastructure.Persistence;
using CFI.Workers.Services;
using Microsoft.EntityFrameworkCore;
using Serilog;

var builder = Host.CreateApplicationBuilder(args);

// Bind strongly-typed configuration sections
builder.Services.Configure<CFI.Workers.Configuration.MarketDataOptions>(
    builder.Configuration.GetSection(CFI.Workers.Configuration.MarketDataOptions.SectionName));

// Serilog
builder.Services.AddSerilog((services, lc) => lc
    .ReadFrom.Configuration(builder.Configuration)
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    .Enrich.FromLogContext());

// EF Core
builder.Services.AddDbContext<CfiDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("Postgres"),
        npgsql => npgsql.MigrationsAssembly("CFI.Workers")));

// Market data sources — registered as separate singletons of the same interface.
// MarketDataIngestionService will pull all of them via IEnumerable<IMarketDataSource>.
builder.Services.AddSingleton<IMarketDataSource, BinanceMarketDataSource>();
builder.Services.AddSingleton<IMarketDataSource, BinanceFuturesMarketDataSource>();

// Цена напрямую с Binance (REST 1m свечи) — для PositionWatcher вместо чтения из trades.
builder.Services.AddHttpClient<CFI.Application.Abstractions.IBinancePriceService,
                               CFI.Infrastructure.MarketData.BinancePriceService>();

// Pipeline channels
builder.Services.AddSingleton<CFI.Workers.Channels.PipelineChannels>();

// Threshold provider (singleton, in-memory cache)
builder.Services.AddSingleton<IThresholdProvider, CachedThresholdProvider>();

// Event detectors — every IEventDetector registered here is automatically
// picked up by PersistenceWriter via constructor injection of IEnumerable<IEventDetector>
// Base detectors (operate on trades)
builder.Services.AddSingleton<IEventDetector, WhaleTradeDetector>();
builder.Services.AddSingleton<IEventDetector, VolumeSpikeDetector>();

// Meta detectors (operate on events from base detectors)
builder.Services.AddSingleton<IEventDetector, TwapPatternDetector>();
builder.Services.AddSingleton<IEventDetector, CoordinatedFlowDetector>();

// Smart-money pattern detectors (price-aware, stateful)
builder.Services.AddSingleton<IEventDetector, AccumulationDistributionDetector>();

// Background services
// ─────────────────────────────────────────────────────────────────────────────
// Шаг 3: firehose отключён. Непрерывный ингест всех сделок, детекторы, запись в
// trades/events, агрегатор и ретеншены больше не запускаются — БД не раздувается.
// PositionWatcher берёт цену напрямую с Binance (шаг 2), поэтому trades ему не нужен.
// Регистрации источников/детекторов/каналов оставлены выше как есть, но не работают,
// т.к. не запущен ни один потребитель (PersistenceWriter отключён).
// Чтобы вернуть мониторинг потока — просто раскомментируй нужные строки.
// ─────────────────────────────────────────────────────────────────────────────
// builder.Services.AddHostedService<MarketDataIngestionService>();
// builder.Services.AddHostedService<PersistenceWriter>();
// builder.Services.AddHostedService<EventPersistenceWriter>();
// builder.Services.AddHostedService<ThresholdCalculator>();
// builder.Services.AddHostedService<CFI.Workers.Services.HourlyAggregatorService>();
// builder.Services.AddHostedService<CFI.Workers.Services.EventsRetentionService>();
// builder.Services.AddHostedService<CFI.Workers.Services.TradesRetentionService>();
builder.Services.AddHostedService<CFI.Workers.Services.PositionWatcherService>();

var host = builder.Build();
await host.RunAsync();