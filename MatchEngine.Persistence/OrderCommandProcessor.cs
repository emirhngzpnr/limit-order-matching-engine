namespace MatchEngine.Persistence;

public class OrderCommandProcessor
{    private readonly OrderBook _book;
    private readonly IOrderCommandStore _store;
    private bool _requiresRecovery;
    private readonly int _checkpointEveryCommands;
    private long _lastAppliedSequenceNumber;
    private int _commandsSinceCheckpoint;
    public bool RequiresRecovery => _requiresRecovery;
    public OrderBookCounts GetObservedCounts() => _book.GetCounts();

    public OrderCommandProcessor(
        IOrderCommandStore store,
        OrderBook book,
        int checkpointEveryCommands = 0,
        long lastAppliedSequenceNumber = 0)
    {
        _store = store;
        _book = book;
        ArgumentOutOfRangeException.ThrowIfNegative(checkpointEveryCommands);
        ArgumentOutOfRangeException.ThrowIfNegative(lastAppliedSequenceNumber);
        if (checkpointEveryCommands > 0 && store is not IOrderCheckpointStore)
            throw new ArgumentException("Configured checkpointing requires a checkpoint-capable store.");
        _checkpointEveryCommands = checkpointEveryCommands;
        _lastAppliedSequenceNumber = lastAppliedSequenceNumber;
    }

    public async Task<SubmitOrderResult> SubmitAsync(
      SubmitOrderCommand command)
    {
        if (_requiresRecovery)
        {
            throw new InvalidOperationException(
                "İşlemeye devam etmeden önce motor geri yüklenmelidir.");
        }

        ArgumentNullException.ThrowIfNull(command);

        var order = new Order(
            command.OrderId,
            command.Quantity,
            command.LimitPrice,
            command.Side);

        var key = command.IdempotencyKey;

        var idempotentStore = _store as IIdempotentOrderCommandStore;

        if (key.HasValue)
        {
            if (key.Value == Guid.Empty)
            {
                throw new ArgumentException(
                    "Idempotency anahtarı boş olamaz.",
                    nameof(command));
            }

            if (idempotentStore is null)
            {
                throw new InvalidOperationException(
                    "Kayıt bileşeni idempotency işlemlerini desteklemiyor.");
            }
        }

        if (key.HasValue)
        {
            // Lookup failures still require recovery. Successful retries bypass active-ID validation.
            _requiresRecovery = true;
            var existingCommand = await idempotentStore!
                .FindSubmitByIdempotencyKeyAsync(key.Value);

            if (existingCommand is not null)
            {
                if (!existingCommand.HasSamePayloadAs(command))
                {
                    // İstek çakışması motorun durumunu bozmadı.
                    _requiresRecovery = false;

                    throw new IdempotencyConflictException(key.Value);
                }

                var existingResult = await idempotentStore!
                    .FindSubmitResultByIdempotencyKeyAsync(key.Value);

                if (existingResult is null)
                {
                    throw new InvalidOperationException(
                        "Komut kayıtlı ancak sonucu eksik. " +
                        "Motor geri yüklenmelidir.");
                }

                _requiresRecovery = false;

                return existingResult;
            }

            _requiresRecovery = false;
        }

        // The single consumer prevents book mutation between preflight and application.
        _book.ValidateSubmit(order);

        // Any failure from append onward may leave durable/in-memory state uncertain.
        _requiresRecovery = true;
        var sequence = await AppendAsync(command);

        IReadOnlyList<Trade> trades;
        var matchingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var matchingOutcome = "error";
        using (var activity = Diagnostics.MatchingDiagnostics.Activities.StartActivity("matching.submit"))
        {
            try
            {
                trades = _book.Submit(order);
                matchingOutcome = "success";
                activity?.SetTag("trades.count", trades.Count);
            }
            catch (Exception exception)
            {
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, exception.GetType().Name);
                throw;
            }
            finally
            {
                activity?.SetTag("outcome", matchingOutcome);
                Diagnostics.MatchingDiagnostics.Record(order.Side == OrderSide.Buy ? "buy" : "sell", matchingOutcome,
                    System.Diagnostics.Stopwatch.GetElapsedTime(matchingStarted));
            }
        }

        var result = new SubmitOrderResult(
            command.OrderId,
            trades);

        if (key.HasValue)
        {
            await idempotentStore!.SaveSubmitResultAsync(
                key.Value,
                result);
        }

        await CompleteCommandAsync(sequence);
        _requiresRecovery = false;
        return result;
    }

    public async Task<bool> CancelAsync(CancelOrderCommand command)
    {
        if (_requiresRecovery)
        {
            throw new InvalidOperationException(
                "İşlemeye devam etmeden önce motor geri yüklenmelidir.");
        }

        ArgumentNullException.ThrowIfNull(command);

        _book.ValidateCancel(command.OrderId);
        _requiresRecovery = true;

        var sequence = await AppendAsync(command);

        var cancelled = _book.Cancel(command.OrderId);

        await CompleteCommandAsync(sequence);
        _requiresRecovery = false;

        return cancelled;
    }

    private async Task<long> AppendAsync(OrderCommand command)
    {
        if (_store is IOrderCheckpointStore sequenced) return await sequenced.AppendSequencedAsync(command);
        await _store.AppendAsync(command);
        return 0;
    }

    private async Task CompleteCommandAsync(long sequence)
    {
        if (_store is not IOrderCheckpointStore checkpoints) return;
        if (sequence <= _lastAppliedSequenceNumber)
            throw new InvalidOperationException("Journal append did not return an increasing committed sequence.");
        _lastAppliedSequenceNumber = sequence;
        if (_checkpointEveryCommands == 0 || ++_commandsSinceCheckpoint < _checkpointEveryCommands) return;
        // The single consumer awaits export/save; no mutation may interleave with them.
        using var checkpointActivity = Diagnostics.PersistenceMetrics.Activities.StartActivity("checkpoint.create");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            await checkpoints.SaveCheckpointAsync(_book.ExportCheckpoint(sequence, DateTimeOffset.UtcNow));
            _commandsSinceCheckpoint = 0;
            outcome = "success";
        }
        finally
        {
            Diagnostics.PersistenceMetrics.CompleteActivity(checkpointActivity, outcome);
            Diagnostics.PersistenceMetrics.RecordCheckpoint(outcome, System.Diagnostics.Stopwatch.GetElapsedTime(started));
        }
    }

    public OrderBookSnapshot GetSnapshot(int limit)
    {
        if (_requiresRecovery)
        {
            throw new InvalidOperationException(
                "İşlemeye devam etmeden önce motor geri yüklenmelidir.");
        }

        return _book.GetSnapshot(limit);
    }
}
