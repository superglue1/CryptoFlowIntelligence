using CFI.Application.Abstractions;
using CFI.Application.DTOs;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using CFI.Workers.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Workers.Services;

/// <summary>
/// Reads trades from the channel and does two things:
///   1. Runs each trade through all registered detectors
///   2. For each detected event, also runs it through detectors' InspectEvent
///      (so meta-detectors can build patterns from base events)
///   3. Persists all trades to DB in batches; events go to Events channel for separate persistence
/// </summary>
public sealed class PersistenceWriter : BackgroundService
{
    private const int BatchSize = 200;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(500);

    private readonly PipelineChannels _channels;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly List<IEventDetector> _detectors;
    private readonly ILogger<PersistenceWriter> _logger;

    private long _eventsSinceLastReport;

    public PersistenceWriter(
        PipelineChannels channels,
        IServiceScopeFactory scopeFactory,
        IEnumerable<IEventDetector> detectors,
        ILogger<PersistenceWriter> logger)
    {
        _channels = channels;
        _scopeFactory = scopeFactory;
        _detectors = detectors.ToList();
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var detectorNames = string.Join(", ", _detectors.Select(d => d.Name));
        _logger.LogInformation(
            "PersistenceWriter started (batch={BatchSize}, flush={FlushMs}ms, detectors=[{Detectors}])",
            BatchSize, FlushInterval.TotalMilliseconds, detectorNames);

        var batch = new List<TradeTick>(BatchSize);
        var totalPersisted = 0L;
        var lastReportAt = DateTime.UtcNow;

        try
        {
            while (await _channels.RawTrades.Reader.WaitToReadAsync(stoppingToken))
            {
                var batchStartedAt = DateTime.UtcNow;

                while (batch.Count < BatchSize)
                {
                    var remainingTime = FlushInterval - (DateTime.UtcNow - batchStartedAt);
                    if (remainingTime <= TimeSpan.Zero) break;

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeoutCts.CancelAfter(remainingTime);

                    try
                    {
                        var tick = await _channels.RawTrades.Reader.ReadAsync(timeoutCts.Token);
                        batch.Add(tick);

                        // Stage 1: trade-level detectors
                        foreach (var detector in _detectors)
                        {
                            foreach (var evt in detector.Inspect(tick))
                            {
                                EmitEvent(evt);

                                // Stage 2: feed the new event back through meta-detectors
                                foreach (var metaDetector in _detectors)
                                {
                                    foreach (var metaEvt in metaDetector.InspectEvent(evt))
                                    {
                                        EmitEvent(metaEvt);
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                }

                if (batch.Count == 0) continue;

                await PersistTradesBatchAsync(batch, stoppingToken);
                totalPersisted += batch.Count;
                batch.Clear();

                if (DateTime.UtcNow - lastReportAt > TimeSpan.FromSeconds(10))
                {
                    _logger.LogInformation(
                        "Persisted {Trades} trades, detected {Events} events in last window",
                        totalPersisted, _eventsSinceLastReport);
                    totalPersisted = 0;
                    Interlocked.Exchange(ref _eventsSinceLastReport, 0);
                    lastReportAt = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("PersistenceWriter stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PersistenceWriter crashed");
            throw;
        }
        finally
        {
            if (batch.Count > 0)
            {
                try { await PersistTradesBatchAsync(batch, CancellationToken.None); }
                catch (Exception ex) { _logger.LogError(ex, "Final flush failed"); }
            }
            _channels.Events.Writer.TryComplete();
        }
    }

    private void EmitEvent(DetectedEvent evt)
    {
        if (_channels.Events.Writer.TryWrite(evt))
        {
            Interlocked.Increment(ref _eventsSinceLastReport);
        }
        else
        {
            _logger.LogWarning("Events channel full — dropping event");
        }
    }

    private async Task PersistTradesBatchAsync(List<TradeTick> batch, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var now = DateTime.UtcNow;
        var entities = batch.Select(t => new Trade
        {
            Exchange = t.Exchange,
            Symbol = t.Symbol,
            ExternalTradeId = t.ExternalTradeId,
            Price = t.Price,
            Quantity = t.Quantity,
            QuoteQuantity = t.QuoteQuantity,
            Side = t.Side,
            ExecutedAt = t.ExecutedAt,
            IngestedAt = now
        }).ToList();

        db.Trades.AddRange(entities);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            _logger.LogWarning("Duplicate trade(s) in batch of {Count} — falling back to per-row insert", batch.Count);
            await PersistOneByOneAsync(entities, ct);
        }
    }

    private async Task PersistOneByOneAsync(List<Trade> entities, CancellationToken ct)
    {
        foreach (var entity in entities)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();
            db.Trades.Add(entity);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex)) { }
        }
    }

    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        return ex.InnerException is Npgsql.PostgresException pg && pg.SqlState == "23505";
    }
}