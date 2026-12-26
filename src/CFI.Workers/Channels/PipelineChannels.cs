using System.Threading.Channels;
using CFI.Application.DTOs;

namespace CFI.Workers.Channels;

/// <summary>
/// In-process channels connecting pipeline stages.
/// Single instance shared across all BackgroundServices via DI as singleton.
/// </summary>
public sealed class PipelineChannels
{
    /// <summary>
    /// Trades flowing from market data ingestion to persistence and detection.
    /// </summary>
    public Channel<TradeTick> RawTrades { get; } = Channel.CreateBounded<TradeTick>(
        new BoundedChannelOptions(capacity: 50_000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true
        });

    /// <summary>
    /// Detected events flowing from detection to persistence.
    /// Events are much rarer than trades — smaller buffer is fine.
    /// </summary>
    public Channel<DetectedEvent> Events { get; } = Channel.CreateBounded<DetectedEvent>(
        new BoundedChannelOptions(capacity: 10_000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
}