using CFI.Application.Abstractions;
using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Infrastructure.Persistence;

/// <summary>
/// Background service that periodically recalculates per-pair whale thresholds
/// based on percentiles of QuoteQuantity in recent trade history.
///
/// Two-tier strategy:
///   1. STANDARD — pairs with sufficient long-window history (7 days, 1000+ trades)
///      get full statistical thresholds. This is the preferred mode.
///   2. COLD-START — pairs added recently (e.g., new exchange source) that have
///      enough recent samples (5000+) but not enough days. They get thresholds
///      based on whatever history they have. These thresholds get replaced by
///      standard ones once the pair accumulates a full lookback window.
/// </summary>
public sealed class ThresholdCalculator : BackgroundService
{
    private static readonly TimeSpan CalculationInterval = TimeSpan.FromHours(6);
    private const int LookbackHours = 168; // 7 days for standard calc

    // Minimum trades for STANDARD thresholds (over the full lookback window)
    private const int MinSampleSizeStandard = 1000;

    // Minimum trades for COLD-START thresholds (no time bound — uses whatever's there)
    // Higher bar than standard because we have less time-diversity in the sample.
    private const int MinSampleSizeColdStart = 5000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IThresholdProvider _provider;
    private readonly ILogger<ThresholdCalculator> _logger;

    public ThresholdCalculator(
        IServiceScopeFactory scopeFactory,
        IThresholdProvider provider,
        ILogger<ThresholdCalculator> logger)
    {
        _scopeFactory = scopeFactory;
        _provider = provider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Threshold calculation failed; will retry next cycle");
            }

            try { await Task.Delay(CalculationInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        _logger.LogInformation("Starting threshold recalculation");

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        // Tier 1: standard thresholds from full lookback window
        var standard = await db.Database
            .SqlQuery<ThresholdRow>($@"
                SELECT 
                    ""Exchange"" AS ""Exchange"",
                    ""Symbol"" AS ""Symbol"",
                    COUNT(*)::bigint AS ""SampleSize"",
                    percentile_cont(0.95) WITHIN GROUP (ORDER BY ""QuoteQuantity"")::numeric AS ""WhaleLowUsd"",
                    percentile_cont(0.99) WITHIN GROUP (ORDER BY ""QuoteQuantity"")::numeric AS ""WhaleMediumUsd"",
                    percentile_cont(0.999) WITHIN GROUP (ORDER BY ""QuoteQuantity"")::numeric AS ""WhaleCriticalUsd""
                FROM trades
                WHERE ""ExecutedAt"" > NOW() - make_interval(hours => {LookbackHours})
                GROUP BY ""Exchange"", ""Symbol""
                HAVING COUNT(*) >= {MinSampleSizeStandard}
            ")
            .ToListAsync(ct);

        // Tier 2: cold-start thresholds for pairs not covered by tier 1
        // (we'll filter those out after the query — simpler than complex SQL)
        var coldStart = await db.Database
            .SqlQuery<ThresholdRow>($@"
                SELECT 
                    ""Exchange"" AS ""Exchange"",
                    ""Symbol"" AS ""Symbol"",
                    COUNT(*)::bigint AS ""SampleSize"",
                    percentile_cont(0.95) WITHIN GROUP (ORDER BY ""QuoteQuantity"")::numeric AS ""WhaleLowUsd"",
                    percentile_cont(0.99) WITHIN GROUP (ORDER BY ""QuoteQuantity"")::numeric AS ""WhaleMediumUsd"",
                    percentile_cont(0.999) WITHIN GROUP (ORDER BY ""QuoteQuantity"")::numeric AS ""WhaleCriticalUsd""
                FROM trades
                GROUP BY ""Exchange"", ""Symbol""
                HAVING COUNT(*) >= {MinSampleSizeColdStart}
            ")
            .ToListAsync(ct);

        // Combine: standard takes priority, cold-start fills in the gaps
        var standardKeys = standard.Select(r => $"{r.Exchange}:{r.Symbol}").ToHashSet();
        var coldStartOnly = coldStart
            .Where(r => !standardKeys.Contains($"{r.Exchange}:{r.Symbol}"))
            .ToList();

        var allRows = standard.Concat(coldStartOnly).ToList();

        if (allRows.Count == 0)
        {
            _logger.LogWarning("No pairs with sufficient sample size — thresholds not updated");
            return;
        }

        var now = DateTime.UtcNow;

        foreach (var row in allRows)
        {
            var isColdStart = !standardKeys.Contains($"{row.Exchange}:{row.Symbol}");

            var existing = await db.PairThresholds
                .FirstOrDefaultAsync(t => t.Exchange == row.Exchange && t.Symbol == row.Symbol, ct);

            if (existing is null)
            {
                db.PairThresholds.Add(new PairThresholds
                {
                    Exchange = row.Exchange,
                    Symbol = row.Symbol,
                    WhaleLowUsd = row.WhaleLowUsd,
                    WhaleMediumUsd = row.WhaleMediumUsd,
                    WhaleCriticalUsd = row.WhaleCriticalUsd,
                    SampleSize = row.SampleSize,
                    WindowHours = LookbackHours,
                    CalculatedAt = now
                });
            }
            else
            {
                existing.WhaleLowUsd = row.WhaleLowUsd;
                existing.WhaleMediumUsd = row.WhaleMediumUsd;
                existing.WhaleCriticalUsd = row.WhaleCriticalUsd;
                existing.SampleSize = row.SampleSize;
                existing.WindowHours = LookbackHours;
                existing.CalculatedAt = now;
            }

            _logger.LogInformation(
                "{Mode} {Exchange}:{Symbol} thresholds: Low=${Low:N0} Medium=${Medium:N0} Critical=${Critical:N0} (n={N})",
                isColdStart ? "[cold-start]" : "[standard]",
                row.Exchange, row.Symbol,
                row.WhaleLowUsd, row.WhaleMediumUsd, row.WhaleCriticalUsd, row.SampleSize);
        }

        await db.SaveChangesAsync(ct);
        await _provider.RefreshAsync(ct);

        _logger.LogInformation(
            "Threshold recalculation complete: {Total} pairs updated ({Standard} standard, {ColdStart} cold-start)",
            allRows.Count, standard.Count, coldStartOnly.Count);
    }

    private sealed record ThresholdRow
    {
        public string Exchange { get; init; } = "";
        public string Symbol { get; init; } = "";
        public long SampleSize { get; init; }
        public decimal WhaleLowUsd { get; init; }
        public decimal WhaleMediumUsd { get; init; }
        public decimal WhaleCriticalUsd { get; init; }
    }
}