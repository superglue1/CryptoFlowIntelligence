using CFI.Application.DTOs;

namespace CFI.Application.Abstractions;

/// <summary>
/// A single event detector. Receives each TradeTick (and optionally each detected event)
/// and emits zero or more new events.
///
/// Detectors should be stateless or hold only in-memory state — they're called
/// on the hot path and can't block on DB.
/// </summary>
public interface IEventDetector
{
    /// <summary>Human-readable name for logs and metrics.</summary>
    string Name { get; }

    /// <summary>
    /// Inspect a trade and return any events it triggered.
    /// Most calls return empty (no detection).
    /// </summary>
    IEnumerable<DetectedEvent> Inspect(TradeTick tick);

    /// <summary>
    /// Inspect an event emitted by another detector. Allows meta-detectors to
    /// build patterns out of base events. Default: no-op.
    /// </summary>
    IEnumerable<DetectedEvent> InspectEvent(DetectedEvent evt) => Enumerable.Empty<DetectedEvent>();
}