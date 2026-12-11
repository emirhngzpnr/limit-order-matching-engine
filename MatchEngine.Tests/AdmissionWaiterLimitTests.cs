using System.Threading.Channels;
using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

public class AdmissionWaiterLimitTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("submit")]
    [InlineData("cancel")]
    [InlineData("snapshot")]
    public async Task WaiterLimit_RejectsExcessWithoutDisturbingAcceptedOrWaitingWork(string type)
    {
        var store = new RecordingStore();
        var queue = CreateQueue(store);
        var first = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy);
        var second = new SubmitOrderCommand(Guid.NewGuid(), 3, 100, OrderSide.Buy);
        var accepted = queue.SubmitAsync(first);
        var waiting = queue.SubmitAsync(second);

        Task rejected = type switch
        {
            "submit" => queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Sell)),
            "cancel" => queue.CancelAsync(new CancelOrderCommand(first.OrderId)),
            _ => queue.GetSnapshotAsync()
        };

        try
        {
            // No consumer or clock advance is needed to reject a full waiting area.
            Assert.True(rejected.IsCompleted);
            await Assert.ThrowsAsync<QueueAdmissionLimitException>(() => rejected);
            Assert.False(accepted.IsCompleted);
            Assert.False(waiting.IsCompleted);
        }
        finally
        {
            var consumer = queue.RunAsync();
            try
            {
                await Task.WhenAll(accepted, waiting).WaitAsync(Timeout);
                var snapshot = await queue.GetSnapshotAsync().WaitAsync(Timeout);
                Assert.Equal(new[] { first.OrderId, second.OrderId },
                    snapshot.BuyOrders.Select(order => order.Order.Id));
                Assert.Empty(snapshot.SellOrders);
            }
            finally
            {
                queue.Complete();
                await consumer.WaitAsync(Timeout);
            }
        }

        Assert.Equal(2, store.Commands.Count);
        // A successful waiting write must have released its reservation.
        await Assert.ThrowsAsync<ChannelClosedException>(() => queue.GetSnapshotAsync());
    }

    [Fact]
    public async Task WaiterLimit_ReleasesReservationAfterTimeout()
    {
        var store = new RecordingStore();
        var queue = CreateQueue(store, TimeSpan.FromMilliseconds(20));
        var accepted = queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                // Both attempts get the single wait slot and time out, rather than leaking it.
                await Assert.ThrowsAsync<QueueAdmissionTimeoutException>(() =>
                    queue.GetSnapshotAsync().WaitAsync(Timeout));
            }
        }
        finally
        {
            queue.Complete();
            await Task.WhenAll(accepted, queue.RunAsync()).WaitAsync(Timeout);
        }
        Assert.Single(store.Commands);
    }

    [Fact]
    public async Task WaiterLimit_ReleasesReservationWhenChannelCloses()
    {
        var queue = CreateQueue(new RecordingStore());
        var accepted = queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
        var waiting = queue.GetSnapshotAsync();
        queue.Complete();
        try
        {
            await Assert.ThrowsAsync<ChannelClosedException>(() => waiting.WaitAsync(Timeout));
            await Assert.ThrowsAsync<ChannelClosedException>(() => queue.GetSnapshotAsync());
        }
        finally
        {
            await Task.WhenAll(accepted, queue.RunAsync()).WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task WaiterLimit_AtomicallyBoundsConcurrentAdmissionAttempts()
    {
        const int waitingLimit = 4;
        var store = new RecordingStore();
        var queue = new OrderCommandQueue(new OrderCommandProcessor(store, new OrderBook()),
            capacity: 1, admissionTimeout: Timeout, maxPendingAdmissions: waitingLimit);
        var first = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy);
        var accepted = queue.SubmitAsync(first);
        var commands = Enumerable.Range(0, 32).Select(_ =>
            new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy)).ToArray();
        var attempts = new Task<SubmitOrderResult>[commands.Length];
        Task? consumer = null;
        try
        {
            await Task.WhenAll(commands.Select((command, index) => Task.Run(() =>
            {
                attempts[index] = queue.SubmitAsync(command);
            }))).WaitAsync(Timeout);

            var pending = attempts.Where(task => !task.IsCompleted).ToArray();
            Assert.Equal(waitingLimit, pending.Length);
            foreach (var rejected in attempts.Where(task => task.IsCompleted))
            {
                await Assert.ThrowsAsync<QueueAdmissionLimitException>(() => rejected);
            }

            consumer = queue.RunAsync();
            await Task.WhenAll(pending.Append(accepted)).WaitAsync(Timeout);
            Assert.Equal(waitingLimit + 1, store.Commands.Count);
            var expected = (await Task.WhenAll(pending)).Select(result => result.OrderId)
                .Append(first.OrderId).ToHashSet();
            Assert.True(expected.SetEquals(store.Commands.Cast<SubmitOrderCommand>()
                .Select(command => command.OrderId)));
        }
        finally
        {
            queue.Complete();
            consumer ??= queue.RunAsync();
            await Task.WhenAll(accepted, consumer).WaitAsync(Timeout);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task WaiterLimit_RejectsInvalidConfigurationBeforeRecovery(int limit)
    {
        var store = new RecordingStore();
        Assert.Throws<ArgumentOutOfRangeException>(() => new OrderCommandQueue(
            new OrderCommandProcessor(store, new OrderBook()), maxPendingAdmissions: limit));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            OrderEngine.StartAsync(store, maxPendingAdmissions: limit));
        Assert.Equal(0, store.ReadCount);
    }

    private static OrderCommandQueue CreateQueue(RecordingStore store, TimeSpan? timeout = null)
        => new(new OrderCommandProcessor(store, new OrderBook()), capacity: 1,
            admissionTimeout: timeout ?? Timeout, maxPendingAdmissions: 1);

    private sealed class RecordingStore : IOrderCommandStore
    {
        public List<OrderCommand> Commands { get; } = new();
        public int ReadCount { get; private set; }
        public Task AppendAsync(OrderCommand command)
        {
            Commands.Add(command);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long after, int size)
        {
            ReadCount++;
            return Task.FromResult<IReadOnlyList<StoredOrderCommand>>(Array.Empty<StoredOrderCommand>());
        }
    }
}
