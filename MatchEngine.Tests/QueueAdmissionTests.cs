using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

public class QueueAdmissionTests
{
    [Theory]
    [InlineData("submit")]
    [InlineData("cancel")]
    [InlineData("snapshot")]
    public async Task Admission_TimeoutRejectsWriteWithoutApplyingItLater(string requestType)
    {
        var store = new RecordingStore();
        var book = new OrderBook();
        var queue = new OrderCommandQueue(new OrderCommandProcessor(store, book),
            capacity: 1, admissionTimeout: TimeSpan.FromMilliseconds(20));
        var first = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy);

        // No consumer yet: the first write succeeds and fills the only slot.
        var accepted = queue.SubmitAsync(first);
        Task rejected = requestType switch
        {
            "submit" => queue.SubmitAsync(new SubmitOrderCommand(
                Guid.NewGuid(), 2, 100, OrderSide.Sell)),
            "cancel" => queue.CancelAsync(new CancelOrderCommand(first.OrderId)),
            _ => queue.GetSnapshotAsync()
        };
        var timeout = TimeSpan.FromSeconds(10);

        try
        {
            await Assert.ThrowsAsync<QueueAdmissionTimeoutException>(
                () => rejected.WaitAsync(timeout));

            // Already accepted work survives a wait longer than the admission budget.
            Assert.False(accepted.IsCompleted);
        }
        finally
        {
            // Open capacity before closing admission: a forgotten pending write would run.
            var consumer = queue.RunAsync();
            try
            {
                await accepted.WaitAsync(timeout);
                var snapshot = await queue.GetSnapshotAsync().WaitAsync(timeout);
                var waiting = Assert.Single(snapshot.BuyOrders);
                Assert.Equal(first.OrderId, waiting.Order.Id);
                Assert.Equal(5, waiting.RemainingQuantity);
                Assert.Empty(snapshot.SellOrders);
            }
            finally
            {
                queue.Complete();
                await consumer.WaitAsync(timeout);
            }
        }

        Assert.Equal(first.OrderId, (await accepted).OrderId);
        Assert.Equal<OrderCommand>(first, Assert.Single(store.Commands));
    }

    [Fact]
    public async Task Admission_AcceptsWaitingWriteWhenCapacityOpens()
    {
        var store = new RecordingStore();
        var queue = new OrderCommandQueue(new OrderCommandProcessor(store, new OrderBook()),
            capacity: 1, admissionTimeout: TimeSpan.FromSeconds(10));
        var first = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy);
        var second = new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy);
        var accepted = queue.SubmitAsync(first);
        var waiting = queue.SubmitAsync(second);
        Assert.False(waiting.IsCompleted);

        var consumer = queue.RunAsync();
        try
        {
            await Task.WhenAll(accepted, waiting).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(second.OrderId, (await waiting).OrderId);
            Assert.Equal(new[] { first.OrderId, second.OrderId },
                store.Commands.Cast<SubmitOrderCommand>().Select(command => command.OrderId));
        }
        finally
        {
            queue.Complete();
            await consumer.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Admission_DoesNotCancelAcceptedWorkAfterWaitingForCapacity()
    {
        var store = new RecordingStore(blockAppends: true);
        var queue = new OrderCommandQueue(new OrderCommandProcessor(store, new OrderBook()),
            capacity: 1, admissionTimeout: TimeSpan.FromMilliseconds(500));
        var first = queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
        var second = queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy));

        // Reading the first item opens a slot for the waiting second write.
        var consumer = queue.RunAsync();
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            await store.AppendStarted.WaitAsync(timeout);
            // A later admission timeout proves the earlier budget has elapsed, without sleep.
            await Assert.ThrowsAsync<QueueAdmissionTimeoutException>(() =>
                queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy))
                    .WaitAsync(timeout));
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);

            store.Release();
            await Task.WhenAll(first, second).WaitAsync(timeout);
            Assert.Equal(2, store.Commands.Count);
        }
        finally
        {
            store.Release();
            queue.Complete();
            await consumer.WaitAsync(timeout);
        }
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(4294967295d)]
    public async Task Admission_RejectsInvalidTimerDuration(double milliseconds)
    {
        var store = new RecordingStore();
        Assert.Throws<ArgumentOutOfRangeException>(() => new OrderCommandQueue(
            new OrderCommandProcessor(store, new OrderBook()),
            admissionTimeout: TimeSpan.FromMilliseconds(milliseconds)));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => OrderEngine.StartAsync(
            store, admissionTimeout: TimeSpan.FromMilliseconds(milliseconds)));
        Assert.Equal(0, store.ReadCount);
    }

    private sealed class RecordingStore(bool blockAppends = false) : IOrderCommandStore
    {
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task AppendStarted => _started.Task;
        public void Release() => _release.TrySetResult(true);
        public List<OrderCommand> Commands { get; } = new();
        public int ReadCount { get; private set; }
        public async Task AppendAsync(OrderCommand command)
        {
            if (blockAppends)
            {
                _started.TrySetResult(true);
                await _release.Task;
            }
            Commands.Add(command);
        }
        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long after, int size)
        {
            ReadCount++;
            return Task.FromResult<IReadOnlyList<StoredOrderCommand>>(Array.Empty<StoredOrderCommand>());
        }
    }
}
