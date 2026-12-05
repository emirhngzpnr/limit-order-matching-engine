using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

public class OrderEngineTests
{
    [Fact]
    public async Task StartAsync_UsesRecoveredOrdersForNewSubmissions()
    {
        var sellId = Guid.NewGuid();

        var store = new InMemoryOrderCommandStore(
            new SubmitOrderCommand(
                sellId, 5, 100, OrderSide.Sell));

        var engine = await OrderEngine.StartAsync(
            store,
            batchSize: 1);

        try
        {
            var firstBuyId = Guid.NewGuid();

            var firstResult = await engine.SubmitAsync(
                new SubmitOrderCommand(
                    firstBuyId, 2, 100, OrderSide.Buy))
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(firstBuyId, firstResult.OrderId);

            var firstTrade = Assert.Single(firstResult.Trades);

            Assert.Equal(100, firstTrade.Price);
            Assert.Equal(2, firstTrade.Quantity);
            Assert.Equal(sellId, firstTrade.SellOrderId);
            Assert.Equal(firstBuyId, firstTrade.BuyOrderId);

            var secondBuyId = Guid.NewGuid();

            var secondResult = await engine.SubmitAsync(
                new SubmitOrderCommand(
                    secondBuyId, 3, 100, OrderSide.Buy))
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(secondBuyId, secondResult.OrderId);

            var secondTrade = Assert.Single(secondResult.Trades);

            Assert.Equal(3, secondTrade.Quantity);
            Assert.Equal(sellId, secondTrade.SellOrderId);
            Assert.Equal(secondBuyId, secondTrade.BuyOrderId);

            // Geçmiş yeniden yazılmamalı; iki yeni komut eklenmeli.
            Assert.Equal(3, store.Commands.Count);
        }
        finally
        {
            await engine.StopAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task StopAsync_RejectsNewCommandsAfterShutdown()
    {
        var store = new InMemoryOrderCommandStore();

        var engine = await OrderEngine.StartAsync(store);

        await engine.StopAsync()
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(engine.Completion.IsCompletedSuccessfully);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.GetSnapshotAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.SubmitAsync(
                new SubmitOrderCommand(
                    Guid.NewGuid(), 5, 100, OrderSide.Buy)));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => engine.CancelAsync(
                new CancelOrderCommand(Guid.NewGuid())));

        Assert.Empty(store.Commands);
    }

    private sealed class InMemoryOrderCommandStore : IOrderCommandStore
    {
        public List<StoredOrderCommand> Commands { get; } = new();

        public InMemoryOrderCommandStore(params OrderCommand[] history)
        {
            foreach (var command in history)
            {
                Commands.Add(
                    new StoredOrderCommand(
                        Commands.Count + 1,
                        command));
            }
        }

        public Task AppendAsync(OrderCommand command)
        {
            Commands.Add(
                new StoredOrderCommand(
                    Commands.Count + 1,
                    command));

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            var batch = Commands
                .Where(item =>
                    item.SequenceNumber > afterSequenceNumber)
                .OrderBy(item => item.SequenceNumber)
                .Take(batchSize)
                .ToArray();

            return Task.FromResult<IReadOnlyList<StoredOrderCommand>>(
                batch);
        }
    }

    [Fact]
    public async Task StartAsync_WaitsForRecoveryBeforeReturningEngine()
    {
        var store = new BlockingRecoveryOrderCommandStore();

        var startupTask = OrderEngine.StartAsync(store);

        var timeout = TimeSpan.FromSeconds(10);

        try
        {
            // Geri yüklemenin okumaya ulaştığından emin ol.
            await store.ReadStarted.WaitAsync(timeout);

            // Okuma henüz tamamlanmadı, motor hazır dönmemeli.
            Assert.False(startupTask.IsCompleted);

            store.CompleteRead();

            var engine = await startupTask.WaitAsync(timeout);

            // Hazır motorun tüketicisi çalışmaya devam etmeli.
            Assert.False(engine.Completion.IsCompleted);
        }
        finally
        {
            // Assertion başarısız olsa da bekleyen okumayı serbest bırak.
            store.CompleteRead();

            var engine = await startupTask.WaitAsync(timeout);

            await engine.StopAsync().WaitAsync(timeout);
        }
    }
    private sealed class BlockingRecoveryOrderCommandStore
    : IOrderCommandStore
    {
        private readonly TaskCompletionSource<bool> _readStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource<
            IReadOnlyList<StoredOrderCommand>> _readResult =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadStarted => _readStarted.Task;

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            _readStarted.TrySetResult(true);

            return _readResult.Task;
        }

        public void CompleteRead()
        {
            _readResult.TrySetResult(
                Array.Empty<StoredOrderCommand>());
        }

        public Task AppendAsync(OrderCommand command)
        {
            throw new NotSupportedException(
                "Bu testte yeni komut kaydı kullanılmıyor.");
        }
    }
}
