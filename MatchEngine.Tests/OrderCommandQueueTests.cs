using MatchEngine.Persistence;
using MatchEngine.Runtime;
using System.Threading.Channels;
namespace MatchEngine.Tests;

public class OrderCommandQueueTests
{
    [Fact]
    public async Task Queue_ProcessesSubmitAndCancelCommandsInOrder()
    {
        var store = new RecordingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor, capacity: 3);

        var sellId = Guid.NewGuid();
        var buyId = Guid.NewGuid();

        var sellCommand = new SubmitOrderCommand(
            sellId, 5, 100, OrderSide.Sell);

        var buyCommand = new SubmitOrderCommand(
            buyId, 2, 100, OrderSide.Buy);

        var cancelCommand = new CancelOrderCommand(sellId);

        // Tüketiciyi başlat, çalışmasını temsil eden Task'ı sakla.
        var consumerTask = queue.RunAsync();

        // Sonuçlarını hemen beklemeden üç isteği sırayla gönder.
        var sellTask = queue.SubmitAsync(sellCommand);
        var buyTask = queue.SubmitAsync(buyCommand);
        var cancelTask = queue.CancelAsync(cancelCommand);

        // Yeni istek girişini kapat; içeridekiler işlenmeye devam eder.
        queue.Complete();

        // Hem isteklerin hem tüketicinin tamamlanmasını bekle.
        await Task.WhenAll(
            sellTask,
            buyTask,
            cancelTask,
            consumerTask)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var sellResult = await sellTask;
        var buyResult = await buyTask;
        var cancelled = await cancelTask;

        Assert.Equal(sellId, sellResult.OrderId);
        Assert.Empty(sellResult.Trades);

        Assert.Equal(buyId, buyResult.OrderId);

        var trade = Assert.Single(buyResult.Trades);

        Assert.Equal(100, trade.Price);
        Assert.Equal(2, trade.Quantity);
        Assert.Equal(sellId, trade.SellOrderId);
        Assert.Equal(buyId, trade.BuyOrderId);

        Assert.True(cancelled);

        Assert.Empty(book.GetSellOrders());
        Assert.Empty(book.GetBuyOrders());

        Assert.Collection(
            store.Commands,
            command => Assert.Equal<OrderCommand>(sellCommand, command),
            command => Assert.Equal<OrderCommand>(buyCommand, command),
            command => Assert.Equal<OrderCommand>(cancelCommand, command));
    }

    [Fact]
    public async Task Queue_FailsPendingRequestsWhenPersistenceFails()
    {
        var store = new FailingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor, capacity: 3);

        var sellId = Guid.NewGuid();

        // Tüketici başlamadan üç isteği kuyruğa yerleştir.
        var firstTask = queue.SubmitAsync(
            new SubmitOrderCommand(
                sellId, 5, 100, OrderSide.Sell));

        var secondTask = queue.SubmitAsync(
            new SubmitOrderCommand(
                Guid.NewGuid(), 2, 100, OrderSide.Buy));

        var cancelTask = queue.CancelAsync(
            new CancelOrderCommand(sellId));

        // İlk isteğin kayıt işlemi hata verecek.
        var consumerTask = queue.RunAsync();

        var timeout = TimeSpan.FromSeconds(10);

        await Assert.ThrowsAsync<IOException>(
            () => firstTask.WaitAsync(timeout));

        await Assert.ThrowsAsync<IOException>(
            () => secondTask.WaitAsync(timeout));

        await Assert.ThrowsAsync<IOException>(
            () => cancelTask.WaitAsync(timeout));

        await Assert.ThrowsAsync<IOException>(
            () => consumerTask.WaitAsync(timeout));

        // Yalnızca ilk komut kaydedilmeye çalışılmış olmalı.
        Assert.Equal(1, store.AppendCallCount);

        Assert.True(processor.RequiresRecovery);

        Assert.Empty(book.GetSellOrders());
        Assert.Empty(book.GetBuyOrders());
    }

    [Fact]
    public async Task Queue_ProcessesConcurrentSubmissionsWithoutOverlappingWrites()
    {
        var store = new ConcurrencyCheckingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor, capacity: 4,
            admissionTimeout: TimeSpan.FromSeconds(10));

        var commands = Enumerable.Range(0, 20)
            .Select(_ => new SubmitOrderCommand(
                Guid.NewGuid(),
                5,
                100,
                OrderSide.Buy))
            .ToArray();

        var start = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var consumerTask = queue.RunAsync();

        var submissionTasks = commands
            .Select(command => Task.Run(async () =>
            {
                await start.Task;

                return await queue.SubmitAsync(command);
            }))
            .ToArray();

        SubmitOrderResult[] results;

        try
        {
            // Bütün görevlerin ilerlemesine izin ver.
            start.SetResult(true);

            results = await Task.WhenAll(submissionTasks)
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            queue.Complete();

            await consumerTask.WaitAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(20, store.AppendCallCount);
        Assert.False(store.OverlapDetected);

        // Bütün emirler alış olduğu için eşleşme olmamalı.
        Assert.All(results, result => Assert.Empty(result.Trades));

        Assert.Equal(
            commands.Select(command => command.OrderId),
            results.Select(result => result.OrderId));

        var waitingOrders = book.GetBuyOrders();

        Assert.Equal(20, waitingOrders.Length);
        Assert.Empty(book.GetSellOrders());

        Assert.All(
            waitingOrders,
            order => Assert.Equal(5, order.RemainingQuantity));

        // Gönderdiğimiz bütün emirler, kendi kimlikleriyle bulunmalı.
        var expectedIds = commands
            .Select(command => command.OrderId)
            .ToHashSet();

        var actualIds = waitingOrders
            .Select(order => order.Order.Id)
            .ToHashSet();

        Assert.True(expectedIds.SetEquals(actualIds));
    }
    private sealed class RecordingOrderCommandStore : IOrderCommandStore
    {
        public List<OrderCommand> Commands { get; } = new();

        public Task AppendAsync(OrderCommand command)
        {
            Commands.Add(command);

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            throw new NotSupportedException(
                "Bu testte geçmiş okuma kullanılmıyor.");
        }
    }
    private sealed class FailingOrderCommandStore : IOrderCommandStore
    {
        public int AppendCallCount { get; private set; }

        public Task AppendAsync(OrderCommand command)
        {
            AppendCallCount++;

            return Task.FromException(
                new IOException("Test kayıt hatası."));
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            throw new NotSupportedException(
                "Bu testte geçmiş okuma kullanılmıyor.");
        }
    }
    private sealed class ConcurrencyCheckingOrderCommandStore
    : IOrderCommandStore
    {
        private int _activeWrites;
        private int _appendCallCount;
        private int _overlapDetected;

        public int AppendCallCount => Volatile.Read(ref _appendCallCount);

        public bool OverlapDetected =>
            Volatile.Read(ref _overlapDetected) != 0;

        public async Task AppendAsync(OrderCommand command)
        {
            var activeWrites = Interlocked.Increment(ref _activeWrites);

            try
            {
                if (activeWrites > 1)
                {
                    Interlocked.Exchange(ref _overlapDetected, 1);
                }

                // Metodun asenkron olarak devam etmesini sağla.
                await Task.Yield();

                Interlocked.Increment(ref _appendCallCount);
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            throw new NotSupportedException(
                "Bu testte geçmiş okuma kullanılmıyor.");
        }
    }

    [Fact]
    public async Task Queue_WaitsWhenFullAndRejectsBlockedWriteOnCompletion()
    {
        var store = new RecordingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor, capacity: 1);

        var firstCommand = new SubmitOrderCommand(
            Guid.NewGuid(), 5, 100, OrderSide.Buy);

        var secondCommand = new SubmitOrderCommand(
            Guid.NewGuid(), 3, 100, OrderSide.Buy);

        // Tüketici henüz başlamadı. İlk istek kuyruğu doldurur.
        var firstTask = queue.SubmitAsync(firstCommand);

        // Kuyruk dolu olduğu için ikinci istek içeri girmeyi bekler.
        var blockedTask = queue.SubmitAsync(secondCommand);

        // Yeni girişleri kapat. İçeri girememiş istek reddedilmeli.
        queue.Complete();

        await Assert.ThrowsAsync<ChannelClosedException>(
            () => blockedTask.WaitAsync(TimeSpan.FromSeconds(10)));

        // Daha önce kabul edilmiş ilk istek işlenebilmeli.
        var consumerTask = queue.RunAsync();

        await Task.WhenAll(firstTask, consumerTask)
            .WaitAsync(TimeSpan.FromSeconds(10));

        var firstResult = await firstTask;

        Assert.Equal(firstCommand.OrderId, firstResult.OrderId);
        Assert.Empty(firstResult.Trades);

        var recordedCommand = Assert.Single(store.Commands);
        Assert.Equal<OrderCommand>(firstCommand, recordedCommand);

        var waitingBuy = Assert.Single(book.GetBuyOrders());
        Assert.Equal(firstCommand.OrderId, waitingBuy.Order.Id);
        Assert.Equal(5, waitingBuy.RemainingQuantity);
    }

    [Fact]
    public async Task Queue_RejectsStartingConsumerTwice()
    {
        var store = new RecordingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor);

        var consumerTask = queue.RunAsync();

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => queue.RunAsync()
                    .WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            queue.Complete();

            await consumerTask.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Queue_RejectsNewRequestsAfterCompletion()
    {
        var store = new RecordingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor);

        queue.Complete();

        await Assert.ThrowsAsync<ChannelClosedException>(
            () => queue.GetSnapshotAsync()
                .WaitAsync(TimeSpan.FromSeconds(10)));

        await Assert.ThrowsAsync<ChannelClosedException>(
            () => queue.SubmitAsync(
                new SubmitOrderCommand(
                    Guid.NewGuid(), 5, 100, OrderSide.Buy))
                .WaitAsync(TimeSpan.FromSeconds(10)));

        await Assert.ThrowsAsync<ChannelClosedException>(
            () => queue.CancelAsync(
                new CancelOrderCommand(Guid.NewGuid()))
                .WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Empty(store.Commands);
        Assert.Empty(book.GetBuyOrders());
        Assert.Empty(book.GetSellOrders());
    }

    [Fact]
    public async Task Queue_CapturesSnapshotsInOrderWithoutPersistingQueries()
    {
        var store = new RecordingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor, capacity: 6);

        var sellCommand = new SubmitOrderCommand(
            Guid.NewGuid(), 5, 100, OrderSide.Sell);

        var buyCommand = new SubmitOrderCommand(
            Guid.NewGuid(), 2, 100, OrderSide.Buy);

        var cancelCommand = new CancelOrderCommand(
            sellCommand.OrderId);

        // Tüketici başlamadan işlem sırasını hazırla.
        var sellTask = queue.SubmitAsync(sellCommand);
        var beforeMatchTask = queue.GetSnapshotAsync();

        var buyTask = queue.SubmitAsync(buyCommand);
        var afterMatchTask = queue.GetSnapshotAsync();

        var cancelTask = queue.CancelAsync(cancelCommand);
        var afterCancelTask = queue.GetSnapshotAsync();

        queue.Complete();

        var consumerTask = queue.RunAsync();

        await Task.WhenAll(
            sellTask,
            beforeMatchTask,
            buyTask,
            afterMatchTask,
            cancelTask,
            afterCancelTask,
            consumerTask)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty((await sellTask).Trades);
        Assert.Equal(2, Assert.Single((await buyTask).Trades).Quantity);
        Assert.True(await cancelTask);

        var beforeMatch = await beforeMatchTask;
        var afterMatch = await afterMatchTask;
        var afterCancel = await afterCancelTask;

        var originalSell = Assert.Single(beforeMatch.SellOrders);

        Assert.Equal(sellCommand.OrderId, originalSell.Order.Id);
        Assert.Equal(5, originalSell.RemainingQuantity);
        Assert.Empty(beforeMatch.BuyOrders);

        var partiallyFilledSell = Assert.Single(afterMatch.SellOrders);

        Assert.Equal(sellCommand.OrderId, partiallyFilledSell.Order.Id);
        Assert.Equal(3, partiallyFilledSell.RemainingQuantity);
        Assert.Empty(afterMatch.BuyOrders);

        Assert.Empty(afterCancel.SellOrders);
        Assert.Empty(afterCancel.BuyOrders);

        // Yalnızca satış, alış ve iptal kaydedilmeli.
        Assert.Collection(
            store.Commands,
            command => Assert.Equal<OrderCommand>(sellCommand, command),
            command => Assert.Equal<OrderCommand>(buyCommand, command),
            command => Assert.Equal<OrderCommand>(cancelCommand, command));
    }

    [Fact]
    public async Task Queue_FailsPendingSnapshotWhenPersistenceFails()
    {
        var store = new FailingOrderCommandStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var queue = new OrderCommandQueue(processor, capacity: 2);

        var submitTask = queue.SubmitAsync(
            new SubmitOrderCommand(
                Guid.NewGuid(), 5, 100, OrderSide.Sell));

        var snapshotTask = queue.GetSnapshotAsync();

        var consumerTask = queue.RunAsync();

        var timeout = TimeSpan.FromSeconds(10);

        await Assert.ThrowsAsync<IOException>(
            () => submitTask.WaitAsync(timeout));

        await Assert.ThrowsAsync<IOException>(
            () => snapshotTask.WaitAsync(timeout));

        await Assert.ThrowsAsync<IOException>(
            () => consumerTask.WaitAsync(timeout));

        Assert.Equal(1, store.AppendCallCount);
        Assert.True(processor.RequiresRecovery);

        Assert.Empty(book.GetBuyOrders());
        Assert.Empty(book.GetSellOrders());
    }

}
