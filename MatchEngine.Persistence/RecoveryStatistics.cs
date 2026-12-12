namespace MatchEngine.Persistence;

public sealed record RecoveryStatistics(string Mode, long CheckpointSequenceNumber,
    long CommandsReplayed, int RejectedCheckpoints, TimeSpan Duration);

public sealed record RecoveredOrderBook(OrderBook Book, long LastAppliedSequenceNumber,
    RecoveryStatistics Statistics);
