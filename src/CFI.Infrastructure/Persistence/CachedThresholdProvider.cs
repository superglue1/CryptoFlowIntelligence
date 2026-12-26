using System.Collections.Concurrent;
using CFI.Application.Abstractions;
using CFI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CFI.Infrastructure.Persistence;

/// <summary>
/// In-memory cache of pair thresholds, backed by the pair_thresholds table.
/// Detectors call GetThresholds on the hot path — must be lock-free and fast.
///
/// Cache is populated on first access and refreshed explicitly when
/// ThresholdCalculator finishes a recalc.
/// </summary>
public sealed class CachedThresholdProvider : IThresholdProvider
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CachedThresholdProvider> _logger;

    // Key: "{exchange}:{symbol}", Value: latest thresholds
    private readonly ConcurrentDictionary<string, PairThresholds> _cache = new();

    private int _initialLoadDone; // 0 = not yet, 1 = done

    public CachedThresholdProvider(
        IServiceScopeFactory scopeFactory,
        ILogger<CachedThresholdProvider> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public PairThresholds? GetThresholds(string exchange, string symbol)
    {
        // Lazy first-time load. Subsequent calls hit only the dictionary.
        if (Interlocked.CompareExchange(ref _initialLoadDone, 1, 0) == 0)
        {
            // Sync block here is intentional — happens at most once per process.
            // Detectors won't call this until they're actually receiving trades,
            // by which point background services have started.
            try { RefreshAsync(CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { _logger.LogError(ex, "Initial threshold load failed"); }
        }

        var key = MakeKey(exchange, symbol);
        return _cache.TryGetValue(key, out var thresholds) ? thresholds : null;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var all = await db.PairThresholds.AsNoTracking().ToListAsync(cancellationToken);

        foreach (var t in all)
        {
            _cache[MakeKey(t.Exchange, t.Symbol)] = t;
        }

        _logger.LogInformation("Threshold cache refreshed: {Count} pairs", all.Count);
    }

    private static string MakeKey(string exchange, string symbol)
        => $"{exchange}:{symbol}";
}