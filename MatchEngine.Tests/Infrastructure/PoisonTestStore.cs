using MatchEngine.Persistence;

namespace MatchEngine.Tests.Infrastructure;

internal sealed class PoisonTestStore : IIdempotentOrderCommandStore
{
    public List<OrderCommand> Commands { get; } = new();
    public Dictionary<Guid, SubmitOrderResult> Results { get; } = new();
    public string? FailOn { get; set; }
    public Action<OrderCommand>? AfterAppend { get; set; }
    public IOException Failure { get; } = new("Injected journal failure.");
    public int AppendAttempts { get; private set; }

    public Task AppendAsync(OrderCommand command)
    {
        AppendAttempts++;
        FailIfRequested("append");
        Commands.Add(command);
        AfterAppend?.Invoke(command);
        return Task.CompletedTask;
    }

    public Task<SubmitOrderCommand?> FindSubmitByIdempotencyKeyAsync(Guid key)
    {
        FailIfRequested("lookup");
        return Task.FromResult(Commands.OfType<SubmitOrderCommand>()
            .SingleOrDefault(command => command.IdempotencyKey == key));
    }

    public Task<SubmitOrderResult?> FindSubmitResultByIdempotencyKeyAsync(Guid key)
    {
        FailIfRequested("result_lookup");
        return Task.FromResult(Results.GetValueOrDefault(key));
    }

    public Task SaveSubmitResultAsync(Guid key, SubmitOrderResult result)
    {
        FailIfRequested("save_result");
        Results.Add(key, result);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long after, int size)
    {
        var rows = Commands.Select((command, index) => new StoredOrderCommand(index + 1, command,
                command is SubmitOrderCommand { IdempotencyKey: Guid key }
                    ? Results.GetValueOrDefault(key) : null))
            .Where(row => row.SequenceNumber > after).Take(size).ToArray();
        return Task.FromResult<IReadOnlyList<StoredOrderCommand>>(rows);
    }

    private void FailIfRequested(string operation)
    {
        if (FailOn == operation) throw Failure;
    }
}
