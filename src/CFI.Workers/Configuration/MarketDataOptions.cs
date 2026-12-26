namespace CFI.Workers.Configuration;

/// <summary>
/// Bound from the "MarketData" section of appsettings.json.
/// Supports configuring multiple data sources independently.
/// </summary>
public sealed class MarketDataOptions
{
    public const string SectionName = "MarketData";

    /// <summary>Symbols for Binance Spot.</summary>
    public string[] Spot { get; set; } = Array.Empty<string>();

    /// <summary>Symbols for Binance Futures (perpetuals).</summary>
    public string[] Futures { get; set; } = Array.Empty<string>();
}