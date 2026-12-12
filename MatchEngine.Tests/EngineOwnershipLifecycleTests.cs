using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

public class EngineOwnershipLifecycleTests
{
    [Fact]
    public async Task OwnershipPrecedesRecoveryAndOutlivesAcceptedCommands()
    {
        var store = new OwnedStore();
        var engine = await OrderEngine.StartAsync(store);
        Assert.Equal(new[] { "acquire", "read" }, store.Events);
        var first = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Sell));
        await store.Appending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
        var stop = engine.StopAsync();
        Assert.False(stop.IsCompleted);
        Assert.Equal(0, store.Releases);
        store.Continue.TrySetResult();
        await Task.WhenAll(first, second, stop).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "acquire", "read", "append", "append", "release" }, store.Events);
        await engine.StopAsync();
        Assert.Equal(1, store.Releases);
    }

    [Fact]
    public async Task FailedRecoveryReleasesOwnershipAndPublishesNoEngine()
    {
        var store = new OwnedStore { FailRecovery = true };
        await Assert.ThrowsAsync<IOException>(() => OrderEngine.StartAsync(store));
        Assert.Equal(new[] { "acquire", "read", "release" }, store.Events);
        Assert.Equal(1, store.Releases);
    }

    [Fact]
    public async Task FailedAcquisitionDoesNotReadJournal()
    {
        var store = new OwnedStore { FailAcquisition = true };
        await Assert.ThrowsAsync<IOException>(() => OrderEngine.StartAsync(store));
        Assert.Equal(new[] { "acquire" }, store.Events);
        Assert.Equal(0, store.Releases);
    }

    private sealed class OwnedStore : IOrderCommandStore, IOrderEngineOwnership, IAsyncDisposable
    {
        public List<string> Events { get; } = [];
        public bool FailAcquisition { get; init; }
        public bool FailRecovery { get; init; }
        public int Releases { get; private set; }
        public TaskCompletionSource Appending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _owned;

        public ValueTask<IAsyncDisposable> AcquireOwnershipAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("acquire");
            if (FailAcquisition) throw new IOException("Test acquisition failure.");
            _owned = true;
            return ValueTask.FromResult<IAsyncDisposable>(this);
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long afterSequenceNumber, int batchSize)
        {
            Assert.True(_owned);
            Events.Add("read");
            if (FailRecovery) throw new IOException("Test recovery failure.");
            return Task.FromResult<IReadOnlyList<StoredOrderCommand>>([]);
        }

        public async Task AppendAsync(OrderCommand command)
        {
            Assert.True(_owned);
            Events.Add("append");
            Appending.TrySetResult();
            await Continue.Task;
            Assert.True(_owned);
        }

        public ValueTask DisposeAsync()
        {
            _owned = false;
            Releases++;
            Events.Add("release");
            return ValueTask.CompletedTask;
        }
    }
}
