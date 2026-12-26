using CFI.Application.DTOs;

namespace CFI.Application.Abstractions;

/// <summary>
/// Abstraction over a real-time market data source (Binance, Coinbase, Kraken, ...).
/// Implementations handle their own connection lifecycle, reconnects, and parsing.
/// </summary>
public interface IMarketDataSource
{
    /// <summary>Identifier for source attribution in events (e.g., "binance").</summary>
    string ExchangeName { get; }

    /// <summary>
    /// Streams trades from the configured symbols until cancelled.
    /// Implementation MUST handle reconnects internally and continue yielding.
    /// </summary>
    /// <param name="symbols">Trading pairs to subscribe to (e.g., ["BTCUSDT", "ETHUSDT"]).</param>
    IAsyncEnumerable<TradeTick> StreamTradesAsync(
        IReadOnlyList<string> symbols,
        CancellationToken cancellationToken);
}
