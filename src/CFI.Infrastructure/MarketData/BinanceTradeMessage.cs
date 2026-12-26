using System.Text.Json.Serialization;

namespace CFI.Infrastructure.MarketData;

/// <summary>
/// Raw WebSocket payload from Binance "@trade" stream.
/// Field names mirror Binance API spec.
/// </summary>
internal sealed class BinanceTradeMessage
{
    [JsonPropertyName("e")] public string EventType { get; set; } = "";
    [JsonPropertyName("E")] public long EventTimeMs { get; set; }
    [JsonPropertyName("s")] public string Symbol { get; set; } = "";
    [JsonPropertyName("t")] public long TradeId { get; set; }
    [JsonPropertyName("p")] public string Price { get; set; } = "";
    [JsonPropertyName("q")] public string Quantity { get; set; } = "";
    [JsonPropertyName("T")] public long TradeTimeMs { get; set; }

    /// <summary>True if buyer is the market maker -> this trade was a SELL by taker.</summary>
    [JsonPropertyName("m")] public bool IsBuyerMaker { get; set; }
}

/// <summary>Wrapper for combined stream payloads: { "stream": "...", "data": {...} }</summary>
internal sealed class BinanceCombinedStreamMessage
{
    [JsonPropertyName("stream")] public string Stream { get; set; } = "";
    [JsonPropertyName("data")] public BinanceTradeMessage Data { get; set; } = new();
}
