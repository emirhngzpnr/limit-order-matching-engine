namespace MatchEngine.Persistence;

public class OrderBookRecovery
{
    private readonly IOrderCommandStore _store;

    public OrderBookRecovery(IOrderCommandStore  store)
    {
        _store = store;
    }

    public async Task<OrderBook> RestoreAsync(int batchSize = 1000)
    {
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        }

        var book = new OrderBook();
        long lastSequenceNumber = 0;

        while (true)
        {
            var batch = await _store.ReadBatchAsync(
                lastSequenceNumber,
                batchSize);

            if (batch.Count == 0)
            {
                break;
            }

            foreach (var item in batch)
            {
                SubmitOrderResult? replayResult;
                try
                {
                    replayResult = OrderReplay.ApplyCommand(book, item.Command);
                }
                catch (ArgumentException exception)
                {
                    // Stop at corrupt history; never skip commands or publish a partial book.
                    throw new InvalidOperationException(
                        $"Journal command at sequence {item.SequenceNumber} failed domain validation.",
                        exception);
                }

                if (item.Command is not SubmitOrderCommand submit)
                {
                    continue;
                }

                if (submit.IdempotencyKey is not Guid key)
                {
                    continue;
                }

                if (item.Result is not null)
                {
                    if (item.Result.OrderId != submit.OrderId)
                    {
                        throw new InvalidOperationException(
                            "Kaydedilmiş sonuç ile komutun emir kimliği uyuşmuyor.");
                    }

                    // İlk sonuç korunmalı; tekrar yazma.
                    continue;
                }

                if (_store is not IIdempotentOrderCommandStore idempotentStore)
                {
                    throw new InvalidOperationException(
                        "Eksik sonuçları tamamlamak için " +
                        "idempotency destekleyen kayıt bileşeni gerekiyor.");
                }

                if (replayResult is null)
                {
                    throw new InvalidOperationException(
                        "Gönderme komutunun sonucu oluşturulamadı.");
                }

                await idempotentStore.SaveSubmitResultAsync(
                    key,
                    replayResult);
            }

            lastSequenceNumber =
                batch[batch.Count - 1].SequenceNumber;
        }

        return book;
    }
}
