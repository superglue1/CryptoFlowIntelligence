namespace CFI.Domain.Enums;

public enum EventType
{
    WhaleTrade = 1,
    VolumeSpike = 2,
    PriceAnomaly = 3,
    TwapPattern = 10,
    CoordinatedFlow = 11,
    WhaleCluster = 12,
    AccumulationSignal = 20,
    DistributionSignal = 21
}