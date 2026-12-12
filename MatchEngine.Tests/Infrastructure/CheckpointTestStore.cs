using MatchEngine.Persistence;
using MatchEngine.Persistence.Serialization;

namespace MatchEngine.Tests.Infrastructure;

internal sealed class CheckpointTestStore : IIdempotentOrderCommandStore, IOrderCheckpointStore
{
    public List<StoredOrderCommand> Commands { get; } = [];
    public List<StoredOrderBookCheckpoint> Checkpoints { get; } = [];
    public List<long> ReadCursors { get; } = [];
    public bool FailResult { get; set; }
    public bool FailCheckpoint { get; set; }
    public bool FailCheckpointRead { get; set; }
    public bool GateCheckpoint { get; set; }
    public TaskCompletionSource CheckpointStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ContinueCheckpoint { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task AppendAsync(OrderCommand command) => AppendSequencedAsync(command);
    public Task<long> AppendSequencedAsync(OrderCommand command)
    {
        var sequence = Commands.Count == 0 ? 3 : Commands[^1].SequenceNumber + 3;
        Commands.Add(new StoredOrderCommand(sequence, command));
        return Task.FromResult(sequence);
    }
    public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long afterSequenceNumber, int batchSize)
    {
        ReadCursors.Add(afterSequenceNumber);
        return Task.FromResult<IReadOnlyList<StoredOrderCommand>>(Commands
            .Where(row => row.SequenceNumber > afterSequenceNumber).Take(batchSize).ToArray());
    }
    public Task<SubmitOrderCommand?> FindSubmitByIdempotencyKeyAsync(Guid key) => Task.FromResult(
        Commands.Select(row => row.Command).OfType<SubmitOrderCommand>().SingleOrDefault(cmd => cmd.IdempotencyKey == key));
    public Task<SubmitOrderResult?> FindSubmitResultByIdempotencyKeyAsync(Guid key) => Task.FromResult(
        Commands.SingleOrDefault(row => row.Command is SubmitOrderCommand cmd && cmd.IdempotencyKey == key)?.Result);
    public Task SaveSubmitResultAsync(Guid key, SubmitOrderResult result)
    {
        if (FailResult) throw new IOException("Test result write failure.");
        var index = Commands.FindIndex(row => row.Command is SubmitOrderCommand cmd && cmd.IdempotencyKey == key);
        Commands[index] = Commands[index] with { Result = result };
        return Task.CompletedTask;
    }
    public async Task SaveCheckpointAsync(OrderBookCheckpoint checkpoint)
    {
        if (FailCheckpoint) throw new IOException("Test checkpoint failure.");
        if (!await IsCheckpointBoundarySafeAsync(checkpoint.LastAppliedSequenceNumber))
            throw new InvalidOperationException("Unresolved boundary.");
        var (json, hash) = OrderBookCheckpointSerializer.Serialize(checkpoint);
        CheckpointStarted.TrySetResult();
        if (GateCheckpoint) await ContinueCheckpoint.Task;
        Checkpoints.Add(new StoredOrderBookCheckpoint(Checkpoints.Count + 1,
            checkpoint.LastAppliedSequenceNumber, checkpoint.FormatVersion, checkpoint.CreatedAtUtc, json, hash));
    }
    public Task<IReadOnlyList<StoredOrderBookCheckpoint>> ReadCheckpointBatchAsync(long beforeId, int batchSize)
    {
        if (FailCheckpointRead) throw new IOException("Test checkpoint read failure.");
        return Task.FromResult<IReadOnlyList<StoredOrderBookCheckpoint>>(Checkpoints
            .Where(row => row.Id < beforeId).OrderByDescending(row => row.Id).Take(batchSize).ToArray());
    }
    public Task<bool> IsCheckpointBoundarySafeAsync(long sequenceNumber) => Task.FromResult(
        Commands.Any(row => row.SequenceNumber == sequenceNumber) && !Commands.Any(row =>
            row.SequenceNumber <= sequenceNumber && row.Command is SubmitOrderCommand { IdempotencyKey: not null }
            && row.Result is null));
}
