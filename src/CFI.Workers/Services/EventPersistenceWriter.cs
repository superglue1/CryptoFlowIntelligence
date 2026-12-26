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
/// Reads detected events from the events channel and persists them in batches.
///
/// Events arrive much less frequently than trades (perhaps a few per minute vs
/// hundreds of trades per second), so batches are smaller and time-bounded
/// to avoid waiting too long with a single event.
/// </summary>
public sealed class EventPersistenceWriter : BackgroundService
{
    private const int BatchSize = 50;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);

    private readonly PipelineChannels _channels;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EventPersistenceWriter> _logger;

    public EventPersistenceWriter(
        PipelineChannels channels,
        IServiceScopeFactory scopeFactory,
        ILogger<EventPersistenceWriter> logger)
    {
        _channels = channels;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("EventPersistenceWriter started");

        var batch = new List<DetectedEvent>(BatchSize);
        var totalSaved = 0L;
        var lastReportAt = DateTime.UtcNow;

        try
        {
            while (await _channels.Events.Reader.WaitToReadAsync(stoppingToken))
            {
                var batchStartedAt = DateTime.UtcNow;

                while (batch.Count < BatchSize)
                {
                    var remaining = FlushInterval - (DateTime.UtcNow - batchStartedAt);
                    if (remaining <= TimeSpan.Zero) break;

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeoutCts.CancelAfter(remaining);

                    try
                    {
                        var evt = await _channels.Events.Reader.ReadAsync(timeoutCts.Token);
                        batch.Add(evt);
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                }

                if (batch.Count == 0) continue;

                await PersistAsync(batch, stoppingToken);
                totalSaved += batch.Count;

                // Log each batch since events are interesting on their own
                foreach (var e in batch)
                {
                    _logger.LogInformation(
                        "[{Severity}] {Type} {Title}",
                        e.Severity, e.Type, e.Title);
                }

                batch.Clear();

                if (DateTime.UtcNow - lastReportAt > TimeSpan.FromMinutes(1))
                {
                    _logger.LogInformation("Events saved in last minute: {Count}", totalSaved);
                    totalSaved = 0;
                    lastReportAt = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("EventPersistenceWriter stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "EventPersistenceWriter crashed");
            throw;
        }
        finally
        {
            if (batch.Count > 0)
            {
                try { await PersistAsync(batch, CancellationToken.None); }
                catch (Exception ex) { _logger.LogError(ex, "Final event flush failed"); }
            }
        }
    }

    private async Task PersistAsync(List<DetectedEvent> batch, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var entities = batch.Select(e => new MarketEvent
        {
            Exchange = e.Exchange,
            Symbol = e.Symbol,
            Type = e.Type,
            Severity = e.Severity,
            Title = e.Title,
            Price = e.Price,
            NotionalUsd = e.NotionalUsd,
            MetadataJson = e.MetadataJson,
            DetectedAt = e.DetectedAt,
            // Note: we deliberately leave TriggerTradeId null for now.
            // Resolving the FK would require an extra DB lookup per event,
            // which isn't worth it on the hot path. The ExternalTradeId is in metadata
            // if anyone needs to find the source trade later.
            TriggerTradeId = null
        }).ToList();

        db.Events.AddRange(entities);
        await db.SaveChangesAsync(ct);
    }
}