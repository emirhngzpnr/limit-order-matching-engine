using MatchEngine.Persistence;
using MatchEngine.Persistence.Serialization;
using MatchEngine.Runtime;
using MatchEngine.Tests.Infrastructure;
using MatchEngine.Tests.Properties;

namespace MatchEngine.Tests;

public class OrderBookCheckpointTests
{
    [Theory]
    [InlineData(OrderSide.Buy)]
    [InlineData(OrderSide.Sell)]
    public void FullExport_RestoresBeyondApiLimitWithPartialFillsAndFifo(OrderSide side)
    {
        var book = new OrderBook();
        var orders = Enumerable.Range(0, 150).Select(_ => new Order(5, 100, side)).ToArray();
        foreach (var order in orders) book.Submit(order);
        var opposite = side == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;
        book.Submit(new Order(2, 100, opposite));
        book.Cancel(orders[50].Id);
        var checkpoint = book.ExportCheckpoint(152, DateTimeOffset.UnixEpoch);
        Assert.Equal(149, checkpoint.BuyOrders.Count + checkpoint.SellOrders.Count);
        var restored = OrderBook.RestoreCheckpoint(checkpoint);
        EqualBooks(book, restored);
        OrderBookStructure.Verify(restored, (ok, detail) => Assert.True(ok, detail));
        var incoming = new Order(4, 100, opposite);
        Assert.Equal(book.Submit(incoming).Select(TradeValue.From), restored.Submit(incoming).Select(TradeValue.From));
        EqualBooks(book, restored);
        Assert.Equal(4, (side == OrderSide.Buy ? restored.GetBuyOrders() : restored.GetSellOrders())[0].RemainingQuantity);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("zero_remaining")]
    [InlineData("over_remaining")]
    [InlineData("duplicate")]
    [InlineData("fifo")]
    [InlineData("side")]
    [InlineData("crossed")]
    [InlineData("zero_id")]
    [InlineData("price")]
    [InlineData("sequence")]
    [InlineData("time")]
    [InlineData("null_list")]
    public void Restore_RejectsInvalidStateInsteadOfMatchingOrRepairingIt(string corruption)
    {
        var book = new OrderBook();
        book.Submit(new Order(5, 100, OrderSide.Buy));
        var checkpoint = book.ExportCheckpoint(1, DateTimeOffset.UnixEpoch);
        var row = checkpoint.BuyOrders[0];
        checkpoint = corruption switch
        {
            "version" => checkpoint with { FormatVersion = 999 },
            "zero_remaining" => checkpoint with { BuyOrders = [row with { RemainingQuantity = 0 }] },
            "over_remaining" => checkpoint with { BuyOrders = [row with { RemainingQuantity = 6 }] },
            "duplicate" => checkpoint with { BuyOrders = [row, row with { FifoPosition = 1 }] },
            "fifo" => checkpoint with { BuyOrders = [row with { FifoPosition = 1 }] },
            "side" => checkpoint with { BuyOrders = [row with { Side = OrderSide.Sell }] },
            "crossed" => checkpoint with { SellOrders = [row with { OrderId = Guid.NewGuid(), Side = OrderSide.Sell }] },
            "zero_id" => checkpoint with { BuyOrders = [row with { OrderId = Guid.Empty }] },
            "price" => checkpoint with { BuyOrders = [row with { LimitPrice = 0 }] },
            "sequence" => checkpoint with { LastAppliedSequenceNumber = -1 },
            "time" => checkpoint with { CreatedAtUtc = default },
            "null_list" => checkpoint with { BuyOrders = null! },
            _ => throw new InvalidOperationException()
        };
        Assert.ThrowsAny<Exception>(() => OrderBook.RestoreCheckpoint(checkpoint));
        Assert.Equal(5, Assert.Single(book.GetBuyOrders()).RemainingQuantity);
    }

    [Fact]
    public void EmptyCheckpoint_RestoresAnEmptyBook()
    {
        var book = OrderBook.RestoreCheckpoint(new OrderBook().ExportCheckpoint(0, DateTimeOffset.UnixEpoch));
        Assert.Empty(book.GetBuyOrders());
        Assert.Empty(book.GetSellOrders());
    }

    [Fact]
    public async Task Consumer_AwaitsCheckpointBeforeMutatingStateOrReleasingShutdown()
    {
        var store = new CheckpointTestStore { GateCheckpoint = true };
        var engine = await OrderEngine.StartAsync(store, checkpointEveryCommands: 1);
        try
        {
            var sale = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
            var first = engine.SubmitAsync(sale);
            await store.CheckpointStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy));
            var stop = engine.StopAsync();
            Assert.Single(store.Commands);
            Assert.NotNull(store.Commands[0].Result);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.False(stop.IsCompleted);
            store.ContinueCheckpoint.TrySetResult();
            await Task.WhenAll(first, second, stop).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new long[] { 3, 6 }, store.Checkpoints.Select(cp => cp.SequenceNumber));
            Assert.True(OrderBookCheckpointSerializer.TryDeserialize(store.Checkpoints[0], out var initial));
            Assert.Equal(5, Assert.Single(initial!.SellOrders).RemainingQuantity);
            var recovered = await new OrderBookRecovery(store).RestoreStateAsync();
            Assert.Equal(6, recovered.LastAppliedSequenceNumber);
            Assert.Equal(0, recovered.Statistics.CommandsReplayed);
            Assert.Equal(3, Assert.Single(recovered.Book.GetSellOrders()).RemainingQuantity);
        }
        finally { store.ContinueCheckpoint.TrySetResult(); await engine.StopAsync(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedResultOrCheckpoint_StopsEngineWithoutSkippingUnresolvedWork(bool failResult)
    {
        var store = new CheckpointTestStore { FailResult = failResult, FailCheckpoint = !failResult };
        var processor = new OrderCommandProcessor(store, new OrderBook(), checkpointEveryCommands: 1);
        var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        await Assert.ThrowsAsync<IOException>(() => processor.SubmitAsync(command));
        Assert.True(processor.RequiresRecovery);
        Assert.Empty(store.Checkpoints);
        Assert.Equal(!failResult, store.Commands[0].Result is not null);
        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.CancelAsync(new CancelOrderCommand(command.OrderId)));
        store.FailResult = store.FailCheckpoint = false;
        var recovered = await new OrderBookRecovery(store).RestoreStateAsync();
        Assert.Equal(5, Assert.Single(recovered.Book.GetSellOrders()).RemainingQuantity);
        Assert.NotNull(store.Commands[0].Result);
    }

    [Fact]
    public async Task Retry_DoesNotAdvanceCheckpointFrequencyOrJournalBoundary()
    {
        var store = new CheckpointTestStore();
        var engine = await OrderEngine.StartAsync(store, checkpointEveryCommands: 2);
        try
        {
            var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
            var original = await engine.SubmitAsync(command);
            Assert.Same(original, await engine.SubmitAsync(command with { OrderId = Guid.NewGuid() }));
            Assert.Empty(store.Checkpoints);
            await engine.CancelAsync(new CancelOrderCommand(Guid.NewGuid()));
            Assert.Equal(6, Assert.Single(store.Checkpoints).SequenceNumber);
            Assert.Equal(2, store.Commands.Count);
        }
        finally { await engine.StopAsync(); }
    }

    [Fact]
    public async Task CheckpointReadStorageFailure_IsNotHiddenByFullReplay()
    {
        var store = new CheckpointTestStore { FailCheckpointRead = true };
        await Assert.ThrowsAsync<IOException>(() => new OrderBookRecovery(store).RestoreStateAsync());
        Assert.Empty(store.ReadCursors);
    }

    internal static void EqualBooks(OrderBook expected, OrderBook actual)
    {
        Assert.Equal(expected.GetBuyOrders().Select(OrderValue.From), actual.GetBuyOrders().Select(OrderValue.From));
        Assert.Equal(expected.GetSellOrders().Select(OrderValue.From), actual.GetSellOrders().Select(OrderValue.From));
    }
}
