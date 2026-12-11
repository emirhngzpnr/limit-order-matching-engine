using System.Threading.Channels;
using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

public class EngineBackpressureTests
{
    [Fact]
    public async Task StopAsync_RejectsCapacityWaiterButDrainsAcceptedRequests()
    {
        var store = new BlockingAppendStore();
        var engine = await OrderEngine.StartAsync(store, capacity: 1);
        var timeout = TimeSpan.FromSeconds(10);
        var first = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy);
        var second = new SubmitOrderCommand(Guid.NewGuid(), 3, 100, OrderSide.Buy);
        var third = new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy);
        try
        {
            var firstTask = engine.SubmitAsync(first);
            await store.AppendStarted.WaitAsync(timeout);

            // First is in processing; second fills the only channel slot.
            var secondTask = engine.SubmitAsync(second);
            var blockedTask = engine.SubmitAsync(third);
            Assert.False(blockedTask.IsCompleted);

            var shutdown = engine.StopAsync();

            await Assert.ThrowsAsync<ChannelClosedException>(
                () => blockedTask.WaitAsync(timeout));
            Assert.False(shutdown.IsCompleted);
            Assert.False(firstTask.IsCompleted);
            Assert.False(secondTask.IsCompleted);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => engine.SubmitAsync(third));

            store.Release();
            await Task.WhenAll(firstTask, secondTask, shutdown).WaitAsync(timeout);
            Assert.True(engine.Completion.IsCompletedSuccessfully);
            Assert.Equal(new[] { first.OrderId, second.OrderId },
                store.Commands.Cast<SubmitOrderCommand>().Select(command => command.OrderId));
            Assert.Equal(first.OrderId, (await firstTask).OrderId);
            Assert.Equal(second.OrderId, (await secondTask).OrderId);
        }
        finally
        {
            store.Release();
            await engine.StopAsync().WaitAsync(timeout);
        }
    }

    private sealed class BlockingAppendStore : IOrderCommandStore
    {
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task AppendStarted => _started.Task;
        public List<OrderCommand> Commands { get; } = new();
        public void Release() => _release.TrySetResult(true);

        public async Task AppendAsync(OrderCommand command)
        {
            _started.TrySetResult(true);
            await _release.Task;
            Commands.Add(command);
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long after, int size)
            => Task.FromResult<IReadOnlyList<StoredOrderCommand>>(Array.Empty<StoredOrderCommand>());
    }
}
