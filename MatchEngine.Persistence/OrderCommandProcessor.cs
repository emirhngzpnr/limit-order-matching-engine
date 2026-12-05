namespace MatchEngine.Persistence;

public class OrderCommandProcessor
{    private readonly OrderBook _book;
    private readonly IOrderCommandStore _store;
    private bool _requiresRecovery;
    public bool RequiresRecovery => _requiresRecovery;

    public OrderCommandProcessor(
        IOrderCommandStore store,
        OrderBook book)
    {
        _store = store;
        _book = book;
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

        if (command.Side != OrderSide.Buy &&
            command.Side != OrderSide.Sell)
        {
            throw new ArgumentOutOfRangeException(nameof(command.Side));
        }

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

        // Bundan sonraki kayıt/uygulama hatalarında işlemeye devam etme.
        _requiresRecovery = true;

        if (key.HasValue)
        {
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
        }

        await _store.AppendAsync(command);

        var trades = _book.Submit(order);

        var result = new SubmitOrderResult(
            command.OrderId,
            trades);

        if (key.HasValue)
        {
            await idempotentStore!.SaveSubmitResultAsync(
                key.Value,
                result);
        }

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

        _requiresRecovery = true;

        await _store.AppendAsync(command);

        var cancelled = _book.Cancel(command.OrderId);

        _requiresRecovery = false;

        return cancelled;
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