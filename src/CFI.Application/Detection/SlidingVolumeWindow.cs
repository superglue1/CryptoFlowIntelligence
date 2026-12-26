namespace CFI.Application.Detection;

/// <summary>
/// Per-pair sliding window of trade activity.
/// Maintains counters bucketed by 1-second windows for efficient stats over short and long periods.
///
/// Thread-safe via lock on internal state. Detectors call Add/GetStats from the hot path
/// (potentially concurrently if we ever parallelize), so locking matters.
/// </summary>
public sealed class SlidingVolumeWindow
{
    private const int BucketSeconds = 1;
    private const int MaxBuckets = 1200; // 20 minutes × 60 seconds

    private readonly object _lock = new();
    private readonly Queue<Bucket> _buckets = new();

    public void Add(DateTime executedAt, decimal quoteQuantity)
    {
        // Round timestamp down to the nearest BucketSeconds-second boundary
        var bucketTs = new DateTime(
            executedAt.Year, executedAt.Month, executedAt.Day,
            executedAt.Hour, executedAt.Minute, executedAt.Second,
            DateTimeKind.Utc);

        lock (_lock)
        {
            // Add to current or new bucket
            if (_buckets.Count > 0 && _buckets.Last().Timestamp == bucketTs)
            {
                var last = _buckets.Last();
                last.Count++;
                last.Volume += quoteQuantity;
            }
            else
            {
                _buckets.Enqueue(new Bucket
                {
                    Timestamp = bucketTs,
                    Count = 1,
                    Volume = quoteQuantity
                });
            }

            // Evict old buckets
            while (_buckets.Count > MaxBuckets)
            {
                _buckets.Dequeue();
            }
        }
    }

    /// <summary>
    /// Returns trade count and total volume across the last `seconds` seconds.
    /// </summary>
    public (long Count, decimal Volume, int BucketsObserved) GetStats(DateTime now, int seconds)
    {
        var cutoff = now.AddSeconds(-seconds);
        long count = 0;
        decimal volume = 0;
        int bucketsObserved = 0;

        lock (_lock)
        {
            foreach (var bucket in _buckets)
            {
                if (bucket.Timestamp < cutoff) continue;
                count += bucket.Count;
                volume += bucket.Volume;
                bucketsObserved++;
            }
        }

        return (count, volume, bucketsObserved);
    }

    private sealed class Bucket
    {
        public DateTime Timestamp { get; set; }
        public long Count { get; set; }
        public decimal Volume { get; set; }
    }
}