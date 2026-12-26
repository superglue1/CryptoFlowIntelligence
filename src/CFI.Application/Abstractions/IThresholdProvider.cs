using CFI.Domain.Entities;

namespace CFI.Application.Abstractions;

/// <summary>
/// Provides current whale-detection thresholds per (Exchange, Symbol).
/// Implementations should cache values for hot-path performance.
/// </summary>
public interface IThresholdProvider
{
    /// <summary>
    /// Returns current thresholds for a pair, or null if none calculated yet
    /// (e.g., very first run before ThresholdCalculator has run).
    /// </summary>
    PairThresholds? GetThresholds(string exchange, string symbol);

    /// <summary>
    /// Force-refresh from the underlying store. Called by the calculator after writing new values.
    /// </summary>
    Task RefreshAsync(CancellationToken cancellationToken);
}