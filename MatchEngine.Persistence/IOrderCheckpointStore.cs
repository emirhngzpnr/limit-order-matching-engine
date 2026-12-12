namespace MatchEngine.Persistence;

// Optional capability: existing non-SQL stores retain the original append/replay contract.
public interface IOrderCheckpointStore : IOrderCommandStore
{
    Task<long> AppendSequencedAsync(OrderCommand command);
    Task SaveCheckpointAsync(OrderBookCheckpoint checkpoint);
    Task<IReadOnlyList<StoredOrderBookCheckpoint>> ReadCheckpointBatchAsync(long beforeId, int batchSize);
    Task<bool> IsCheckpointBoundarySafeAsync(long sequenceNumber);
}

public sealed record StoredOrderBookCheckpoint(long Id, long SequenceNumber, int FormatVersion,
    DateTimeOffset CreatedAtUtc, string PayloadJson, byte[] PayloadHash);
