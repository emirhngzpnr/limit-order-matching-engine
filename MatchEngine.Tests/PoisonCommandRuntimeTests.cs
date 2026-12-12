using MatchEngine.Runtime;
using MatchEngine.Tests.Infrastructure;

namespace MatchEngine.Tests;

public class PoisonCommandRuntimeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("duplicate")]
    [InlineData("empty_id")]
    [InlineData("zero_quantity")]
    [InlineData("negative_quantity")]
    [InlineData("zero_price")]
    [InlineData("negative_price")]
    [InlineData("negative_side")]
    [InlineData("unknown_side")]
    [InlineData("empty_cancel")]
    public async Task ExpectedDomainFailure_DoesNotStopConsumerOrPoisonRestart(string kind)
    {
        var store = new PoisonTestStore();
        var engine = await OrderEngine.StartAsync(store);
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        try
        {
            await engine.SubmitAsync(original).WaitAsync(Timeout);
            Task invalid = kind switch
            {
                "duplicate" => engine.SubmitAsync(new SubmitOrderCommand(
                    original.OrderId, 2, 100, OrderSide.Buy, Guid.NewGuid())),
                "empty_cancel" => engine.CancelAsync(new CancelOrderCommand(Guid.Empty)),
                _ => engine.SubmitAsync(PoisonCommandProcessorTests.InvalidSubmit(kind))
            };
            await Assert.ThrowsAnyAsync<ArgumentException>(() => invalid.WaitAsync(Timeout));
            Assert.False(engine.Completion.IsCompleted);
            Assert.Single(store.Commands);
            var unchanged = await engine.GetSnapshotAsync().WaitAsync(Timeout);
            Assert.Equal(5, Assert.Single(unchanged.SellOrders).RemainingQuantity);

            var valid = await engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy))
                .WaitAsync(Timeout);
            Assert.Equal(2, Assert.Single(valid.Trades).Quantity);
        }
        finally
        {
            await engine.StopAsync().WaitAsync(Timeout);
        }

        var restarted = await OrderEngine.StartAsync(store, batchSize: 1);
        try
        {
            var snapshot = await restarted.GetSnapshotAsync().WaitAsync(Timeout);
            var remaining = Assert.Single(snapshot.SellOrders);
            Assert.Equal(original.OrderId, remaining.Order.Id);
            Assert.Equal(3, remaining.RemainingQuantity);
            Assert.Empty(snapshot.BuyOrders);
            var retry = await restarted.SubmitAsync(original with { OrderId = Guid.NewGuid() }).WaitAsync(Timeout);
            Assert.Equal(original.OrderId, retry.OrderId);
            Assert.Equal(2, store.Commands.Count);
        }
        finally
        {
            await restarted.StopAsync().WaitAsync(Timeout);
        }
    }

    [Theory]
    [InlineData("append")]
    [InlineData("save_result")]
    public async Task UnexpectedPersistenceFailure_StillStopsConsumer(string stage)
    {
        var store = new PoisonTestStore { FailOn = stage };
        var engine = await OrderEngine.StartAsync(store);
        try
        {
            var failure = await Assert.ThrowsAsync<IOException>(() => engine.SubmitAsync(
                new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy, Guid.NewGuid())).WaitAsync(Timeout));
            Assert.Same(store.Failure, failure);
            await Assert.ThrowsAsync<IOException>(() => engine.Completion.WaitAsync(Timeout));
            Assert.True(engine.Completion.IsFaulted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.GetSnapshotAsync());
            Assert.Equal(1, store.AppendAttempts);
        }
        finally
        {
            await Assert.ThrowsAsync<IOException>(() => engine.StopAsync().WaitAsync(Timeout));
        }
    }
}
