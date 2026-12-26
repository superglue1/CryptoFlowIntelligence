using CFI.Application.Abstractions;
using CFI.Workers.Channels;
using CFI.Workers.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CFI.Workers.Services;

/// <summary>
/// Stage 1 of the pipeline: pulls trades from ALL configured market data sources
/// in parallel and writes them to the shared trades channel.
///
/// We map each source by its ExchangeName to its symbol list:
///   - "binance"         → MarketData:Spot
///   - "binance_futures" → MarketData:Futures
/// 
/// Sources without a matching list are skipped with a warning.
/// </summary>
public sealed class MarketDataIngestionService : BackgroundService
{
    private readonly IEnumerable<IMarketDataSource> _dataSources;
    private readonly PipelineChannels _channels;
    private readonly MarketDataOptions _options;
    private readonly ILogger<MarketDataIngestionService> _logger;

    public MarketDataIngestionService(
        IEnumerable<IMarketDataSource> dataSources,
        PipelineChannels channels,
        IOptions<MarketDataOptions> options,
        ILogger<MarketDataIngestionService> logger)
    {
        _dataSources = dataSources;
        _channels = channels;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tasks = new List<Task>();

        foreach (var source in _dataSources)
        {
            var symbols = ResolveSymbols(source.ExchangeName);
            if (symbols.Length == 0)
            {
                _logger.LogWarning(
                    "No symbols configured for source {Exchange} — skipping. " +
                    "Add them under MarketData.{Section} in appsettings.json.",
                    source.ExchangeName, MapToConfigSection(source.ExchangeName));
                continue;
            }

            tasks.Add(RunSourceAsync(source, symbols, stoppingToken));
        }

        if (tasks.Count == 0)
        {
            _logger.LogError("No active market data sources — pipeline will produce no data");
            return;
        }

        try
        {
            // Run all sources concurrently. If one crashes, the whole pipeline stops
            // (we want this — silent partial failure would hide problems).
            await Task.WhenAll(tasks);
        }
        finally
        {
            _channels.RawTrades.Writer.TryComplete();
        }
    }

    private async Task RunSourceAsync(
        IMarketDataSource source,
        string[] symbols,
        CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Starting ingestion from {Exchange} for {Count} symbols: {Symbols}",
            source.ExchangeName, symbols.Length, string.Join(", ", symbols));

        try
        {
            await foreach (var tick in source.StreamTradesAsync(symbols, stoppingToken))
            {
                await _channels.RawTrades.Writer.WriteAsync(tick, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Ingestion from {Exchange} stopped", source.ExchangeName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ingestion from {Exchange} crashed", source.ExchangeName);
            throw;
        }
    }

    private string[] ResolveSymbols(string exchangeName) => exchangeName switch
    {
        "binance" => _options.Spot,
        "binance_futures" => _options.Futures,
        _ => Array.Empty<string>()
    };

    private static string MapToConfigSection(string exchangeName) => exchangeName switch
    {
        "binance" => "Spot",
        "binance_futures" => "Futures",
        _ => "Unknown"
    };
}