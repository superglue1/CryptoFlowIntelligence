using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Workers.Services;

/// <summary>
/// Фоновый сервис: раз в день чистит events старше 7 дней.
///
/// Почему 7 дней:
///   - AI evaluator смотрит окно максимум 24 часа для whale/coordinated/smart-money counts
///   - 7 дней даёт запас на debug/recovery если что-то пошло не так
///   - Позволяет ручной анализ "что было неделю назад"
///
/// При темпе ~35 events/сек = 3 млн строк/день стабильно сохраняем
/// около 20 млн событий в БД (~10 GB). Без этого сервиса БД растёт бесконтрольно.
///
/// Удаление идёт ПОРЦИЯМИ по 500к строк чтобы не блокировать таблицу надолго.
/// </summary>
public sealed class EventsRetentionService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromDays(7);
    private const int BatchSize = 500_000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EventsRetentionService> _logger;

    public EventsRetentionService(
        IServiceScopeFactory scopeFactory,
        ILogger<EventsRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Стартовая задержка 15 минут чтобы не конкурировать с TradesRetention
        // (тот стартует через 10 минут)
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
        }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Events retention failed; will retry next cycle");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var cutoff = DateTime.UtcNow - RetentionWindow;

        _logger.LogInformation(
            "Starting events retention cleanup: deleting events older than {Cutoff} UTC",
            cutoff);

        var totalDeleted = 0;
        var batch = 0;

        while (!ct.IsCancellationRequested)
        {
            var deleted = await db.Database.ExecuteSqlInterpolatedAsync($@"
                DELETE FROM events
                WHERE ctid IN (
                    SELECT ctid FROM events
                    WHERE ""DetectedAt"" < {cutoff}
                    LIMIT {BatchSize}
                )", ct);

            if (deleted == 0) break;

            totalDeleted += deleted;
            batch++;

            _logger.LogInformation(
                "Events retention batch {Batch}: deleted {Count} events (total: {Total})",
                batch, deleted, totalDeleted);

            // Пауза между батчами
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        _logger.LogInformation(
            "Events retention complete: {Total} rows deleted in {Batches} batches",
            totalDeleted, batch);
    }
}
