using System.Diagnostics;
using MatchEngine.Persistence.Diagnostics;
using MatchEngine.Persistence.Serialization;

namespace MatchEngine.Persistence;

public class OrderBookRecovery(IOrderCommandStore store)
{
    public async Task<OrderBook> RestoreAsync(int batchSize = 1000) =>
        (await RestoreStateAsync(batchSize)).Book;

    public async Task<RecoveredOrderBook> RestoreStateAsync(int batchSize = 1000, bool useCheckpoints = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
        var book = new OrderBook();
        long lastSequence = 0;
        long checkpointSequence = 0;
        long replayed = 0;
        var rejected = 0;
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        var mode = "full";
        using var activity = PersistenceMetrics.Activities.StartActivity("recovery");
        try
        {
            if (useCheckpoints && store is IOrderCheckpointStore checkpoints)
            {
                var beforeId = long.MaxValue;
                var found = false;
                while (!found)
                {
                    // A payload contains the entire book; do not prefetch many large payloads.
                    var candidates = await checkpoints.ReadCheckpointBatchAsync(beforeId, 1);
                    if (candidates.Count == 0) break;
                    foreach (var candidate in candidates)
                    {
                        if (candidate.Id <= 0 || candidate.Id >= beforeId)
                            throw new InvalidOperationException("Checkpoint pagination did not advance.");
                        beforeId = candidate.Id;
                        if (!OrderBookCheckpointSerializer.TryDeserialize(candidate, out var checkpoint)
                            || !await checkpoints.IsCheckpointBoundarySafeAsync(candidate.SequenceNumber))
                        {
                            rejected++;
                            continue;
                        }
                        book = OrderBook.RestoreCheckpoint(checkpoint!);
                        lastSequence = checkpointSequence = checkpoint!.LastAppliedSequenceNumber;
                        mode = "checkpoint";
                        found = true;
                        break;
                    }
                }
            }
            while (true)
            {
                var batch = await store.ReadBatchAsync(lastSequence, batchSize);
                if (batch.Count == 0) break;
                foreach (var item in batch)
                {
                    if (item.SequenceNumber <= lastSequence)
                        throw new InvalidOperationException("Journal sequence numbers must increase strictly.");
                    SubmitOrderResult? replayResult;
                    try { replayResult = OrderReplay.ApplyCommand(book, item.Command); }
                    catch (ArgumentException exception)
                    {
                        throw new InvalidOperationException(
                            $"Journal command at sequence {item.SequenceNumber} failed domain validation.", exception);
                    }
                    if (item.Command is SubmitOrderCommand { IdempotencyKey: Guid key } submit)
                    {
                        if (item.Result is not null)
                        {
                            if (item.Result.OrderId != submit.OrderId)
                                throw new InvalidOperationException("Saved result does not match its command's order ID.");
                        }
                        else
                        {
                            if (store is not IIdempotentOrderCommandStore idempotentStore || replayResult is null)
                                throw new InvalidOperationException("Recovery requires idempotent result persistence.");
                            await idempotentStore.SaveSubmitResultAsync(key, replayResult);
                        }
                    }
                    // Advance only after application and required result persistence succeed.
                    lastSequence = item.SequenceNumber;
                    replayed++;
                }
            }
            outcome = "success";
            return new RecoveredOrderBook(book, lastSequence, new RecoveryStatistics(
                mode, checkpointSequence, replayed, rejected, Stopwatch.GetElapsedTime(started)));
        }
        finally
        {
            activity?.SetTag("recovery.mode", mode);
            activity?.SetTag("recovery.commands", replayed);
            PersistenceMetrics.CompleteActivity(activity, outcome);
            PersistenceMetrics.RecordRecovery(mode, outcome, Stopwatch.GetElapsedTime(started));
        }
    }
}
