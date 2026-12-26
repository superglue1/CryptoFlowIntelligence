using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using CFI.Application.Abstractions;
using CFI.Application.DTOs;
using CFI.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace CFI.Infrastructure.MarketData;

/// <summary>
/// Binance USD-M Futures (perpetual contracts) WebSocket consumer.
/// Same message format as Spot but a different endpoint and ExchangeName.
/// 
/// Useful additions vs Spot:
///   - Futures lead price discovery — moves often happen here first
///   - Higher leverage = larger and faster flows
///   - Liquidation cascades visible (markets move very fast on these)
/// </summary>
public sealed class BinanceFuturesMarketDataSource : IMarketDataSource
{
    private const string BaseWsUrl = "wss://fstream.binance.com/stream";
    private static readonly TimeSpan InitialReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(60);

    private readonly ILogger<BinanceFuturesMarketDataSource> _logger;

    public string ExchangeName => "binance_futures";

    public BinanceFuturesMarketDataSource(ILogger<BinanceFuturesMarketDataSource> logger)
    {
        _logger = logger;
    }

    public async IAsyncEnumerable<TradeTick> StreamTradesAsync(
        IReadOnlyList<string> symbols,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (symbols is null || symbols.Count == 0)
            throw new ArgumentException("At least one symbol required.", nameof(symbols));

        var streamUrl = BuildStreamUrl(symbols);
        var reconnectDelay = InitialReconnectDelay;

        while (!cancellationToken.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            var connectedSuccessfully = false;

            try
            {
                _logger.LogInformation("Connecting to Binance Futures WS for {SymbolCount} symbols", symbols.Count);
                await ws.ConnectAsync(new Uri(streamUrl), cancellationToken);
                connectedSuccessfully = true;
                reconnectDelay = InitialReconnectDelay;
                _logger.LogInformation("Binance Futures WS connected");
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Binance Futures WS connect failed, retrying in {Delay}", reconnectDelay);
            }

            if (connectedSuccessfully)
            {
                await foreach (var tick in ReadFromSocketAsync(ws, cancellationToken))
                {
                    yield return tick;
                }
            }

            if (cancellationToken.IsCancellationRequested) yield break;

            try { await Task.Delay(reconnectDelay, cancellationToken); }
            catch (OperationCanceledException) { yield break; }

            reconnectDelay = TimeSpan.FromMilliseconds(
                Math.Min(reconnectDelay.TotalMilliseconds * 2, MaxReconnectDelay.TotalMilliseconds));
        }
    }

    private async IAsyncEnumerable<TradeTick> ReadFromSocketAsync(
        ClientWebSocket ws,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var messageBuilder = new StringBuilder();

        while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            WebSocketReceiveResult? result = null;
            messageBuilder.Clear();

            try
            {
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger.LogWarning("Binance Futures WS closed by server: {Status} {Description}",
                            result.CloseStatus, result.CloseStatusDescription);
                        yield break;
                    }

                    messageBuilder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
                while (!result.EndOfMessage);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            catch (WebSocketException ex)
            {
                _logger.LogWarning(ex, "Binance Futures WS read error");
                yield break;
            }

            var json = messageBuilder.ToString();
            TradeTick? tick = TryParseTrade(json);
            if (tick.HasValue)
                yield return tick.Value;
        }
    }

    private TradeTick? TryParseTrade(string json)
    {
        try
        {
            var combined = JsonSerializer.Deserialize<BinanceCombinedStreamMessage>(json);
            if (combined?.Data is null || combined.Data.EventType != "trade")
                return null;

            var d = combined.Data;
            var price = decimal.Parse(d.Price, System.Globalization.CultureInfo.InvariantCulture);
            var qty = decimal.Parse(d.Quantity, System.Globalization.CultureInfo.InvariantCulture);

            // Binance иногда присылает служебные сделки с нулевой ценой или объёмом
            if (price == 0m || qty == 0m)
                return null;

            return new TradeTick(
                Exchange: ExchangeName,
                Symbol: d.Symbol,
                ExternalTradeId: d.TradeId.ToString(),
                Price: price,
                Quantity: qty,
                QuoteQuantity: price * qty,
                Side: d.IsBuyerMaker ? TradeSide.Sell : TradeSide.Buy,
                ExecutedAt: DateTimeOffset.FromUnixTimeMilliseconds(d.TradeTimeMs).UtcDateTime
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to parse Binance Futures trade message: {Json}", json);
            return null;
        }
    }

    private static string BuildStreamUrl(IReadOnlyList<string> symbols)
    {
        var streams = string.Join("/", symbols.Select(s => $"{s.ToLowerInvariant()}@trade"));
        return $"{BaseWsUrl}?streams={streams}";
    }
}