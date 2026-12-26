using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Workers.Services;

/// <summary>
/// Фоновый сервис: раз в день чистит trades старше 48 часов.
///
/// Почему 48 часов:
///   - HourlyAggregator уже записал часовые сводки → история net flow сохранена
///   - ThresholdCalculator пересчитывает раз в 6 часов и берёт окно 7 дней,
///     но 48 часов всё ещё даёт ему достаточно сэмплов для адаптивных порогов
///     (миллионы trades на BTC за 48 часов)
///   - 48 часов оставляет окно для recent endpoints (/api/netflow?windowHours=24
///     может попадать на границу часа — лучше иметь запас)
///
/// Удаление идёт ПОРЦИЯМИ по 500к строк чтобы не блокировать таблицу надолго.
/// </summary>
public sealed class TradesRetentionService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RetentionWindow = TimeSpan.FromHours(48);
    private const int BatchSize = 500_000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TradesRetentionService> _logger;

    public TradesRetentionService(
        IServiceScopeFactory scopeFactory,
        ILogger<TradesRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Стартовая задержка 10 минут после запуска — чтобы Workers успел
        // стабилизироваться и HourlyAggregator не конкурировал за БД-локи
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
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
                _logger.LogError(ex, "Trades retention failed; will retry next cycle");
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
            "Starting trades retention cleanup: deleting trades older than {Cutoff} UTC",
            cutoff);

        var totalDeleted = 0;
        var batch = 0;

        while (!ct.IsCancellationRequested)
        {
            // Удаление порцией через сырой SQL — намного быстрее чем через EF tracking
            var deleted = await db.Database.ExecuteSqlInterpolatedAsync($@"
                DELETE FROM trades
                WHERE ctid IN (
                    SELECT ctid FROM trades
                    WHERE ""ExecutedAt"" < {cutoff}
                    LIMIT {BatchSize}
                )", ct);

            if (deleted == 0) break;

            totalDeleted += deleted;
            batch++;

            _logger.LogInformation(
                "Retention batch {Batch}: deleted {Count} trades (total: {Total})",
                batch, deleted, totalDeleted);

            // Маленькая пауза между батчами чтобы дать другим операциям дышать
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        _logger.LogInformation(
            "Trades retention complete: {Total} rows deleted in {Batches} batches",
            totalDeleted, batch);
    }
}
