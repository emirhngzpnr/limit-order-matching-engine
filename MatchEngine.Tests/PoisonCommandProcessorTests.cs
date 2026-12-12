using MatchEngine.Persistence;
using MatchEngine.Tests.Infrastructure;

namespace MatchEngine.Tests;

public class PoisonCommandProcessorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateActiveId_IsRejectedBeforeAppendAndProcessorRemainsUsable(bool keyed)
    {
        var store = new PoisonTestStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell,
            keyed ? Guid.NewGuid() : null);
        await processor.SubmitAsync(original);

        await Assert.ThrowsAsync<ArgumentException>(() => processor.SubmitAsync(
            new SubmitOrderCommand(original.OrderId, 2, 100, OrderSide.Buy,
                keyed ? Guid.NewGuid() : null)));

        Assert.Single(store.Commands);
        Assert.False(processor.RequiresRecovery);
        AssertRemaining(book, original.OrderId, 5);
        var result = await processor.SubmitAsync(new SubmitOrderCommand(
            Guid.NewGuid(), 2, 100, OrderSide.Buy));
        Assert.Equal(2, Assert.Single(result.Trades).Quantity);
        AssertRemaining(book, original.OrderId, 3);
    }

    [Theory]
    [InlineData("empty_id")]
    [InlineData("zero_quantity")]
    [InlineData("negative_quantity")]
    [InlineData("zero_price")]
    [InlineData("negative_price")]
    [InlineData("negative_side")]
    [InlineData("unknown_side")]
    public async Task InvalidSubmit_DoesNotAppendOrMutateAndDoesNotRequireRecovery(string kind)
    {
        var store = new PoisonTestStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell);
        await processor.SubmitAsync(original);
        var invalid = InvalidSubmit(kind);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => processor.SubmitAsync(invalid));
        Assert.Single(store.Commands);
        Assert.False(processor.RequiresRecovery);
        AssertRemaining(book, original.OrderId, 5);
        await processor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
        AssertRemaining(book, original.OrderId, 4);
    }

    [Fact]
    public async Task Cancel_RejectsEmptyIdBeforeAppendButPreservesUnknownIdBehavior()
    {
        var store = new PoisonTestStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);
        await Assert.ThrowsAsync<ArgumentException>(() => processor.CancelAsync(new CancelOrderCommand(Guid.Empty)));
        Assert.Empty(store.Commands);
        Assert.False(processor.RequiresRecovery);

        var unknown = new CancelOrderCommand(Guid.NewGuid());
        Assert.False(await processor.CancelAsync(unknown));
        Assert.Equal<OrderCommand>(unknown, Assert.Single(store.Commands));
        Assert.False(processor.RequiresRecovery);
        await processor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
        Assert.Single(book.GetBuyOrders());
    }

    [Fact]
    public async Task EmptyIdempotencyKey_IsStillRejectedWithoutPoisoningTheProcessor()
    {
        var store = new PoisonTestStore();
        var processor = new OrderCommandProcessor(store, new OrderBook());
        await Assert.ThrowsAsync<ArgumentException>(() => processor.SubmitAsync(
            new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy, Guid.Empty)));
        Assert.Empty(store.Commands);
        Assert.False(processor.RequiresRecovery);
        await processor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
        Assert.Single(store.Commands);
    }

    [Theory]
    [InlineData("original")]
    [InlineData("fresh")]
    [InlineData("other_active")]
    public async Task IdempotentRetry_ReturnsStoredResultBeforeActiveIdValidation(string candidate)
    {
        var store = new PoisonTestStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);
        var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        var original = await processor.SubmitAsync(command);
        var other = new SubmitOrderCommand(Guid.NewGuid(), 1, 90, OrderSide.Buy);
        await processor.SubmitAsync(other);
        var candidateId = candidate switch
        {
            "original" => command.OrderId,
            "other_active" => other.OrderId,
            _ => Guid.NewGuid()
        };

        var retry = await processor.SubmitAsync(command with { OrderId = candidateId });
        Assert.Same(original, retry);
        Assert.Equal(2, store.Commands.Count);
        Assert.False(processor.RequiresRecovery);
        Assert.Equal(5, Assert.Single(book.GetSellOrders()).RemainingQuantity);
        Assert.Equal(other.OrderId, Assert.Single(book.GetBuyOrders()).Order.Id);
    }

    [Theory]
    [InlineData(6, 100, OrderSide.Sell)]
    [InlineData(5, 101, OrderSide.Sell)]
    [InlineData(5, 100, OrderSide.Buy)]
    public async Task ConflictingRetry_RemainsConflictEvenWhenCandidateIdIsActive(int quantity, int price, OrderSide side)
    {
        var store = new PoisonTestStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);
        var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        await processor.SubmitAsync(command);
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => processor.SubmitAsync(
            command with { Quantity = quantity, LimitPrice = price, Side = side }));
        Assert.Single(store.Commands);
        Assert.False(processor.RequiresRecovery);
        AssertRemaining(book, command.OrderId, 5);
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("append")]
    [InlineData("save_result")]
    [InlineData("result_lookup")]
    public async Task UnexpectedStoreFailure_PreservesFailStop(string stage)
    {
        var store = new PoisonTestStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);
        var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        if (stage == "result_lookup") await processor.SubmitAsync(command);
        store.FailOn = stage;
        var failure = await Assert.ThrowsAsync<IOException>(() => processor.SubmitAsync(command));
        Assert.Same(store.Failure, failure);
        Assert.True(processor.RequiresRecovery);
        var attempts = store.AppendAttempts;
        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.SubmitAsync(
            new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy)));
        Assert.Equal(attempts, store.AppendAttempts);
    }

    [Fact]
    public async Task ApplicationFailureAfterAppend_IsNotMisclassifiedAsExpectedValidation()
    {
        var store = new PoisonTestStore();
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);
        var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell);
        // Deliberately violate single ownership after preflight to inject an application failure.
        store.AfterAppend = _ => book.Submit(new Order(command.OrderId, 1, 100, OrderSide.Sell));

        await Assert.ThrowsAsync<ArgumentException>(() => processor.SubmitAsync(command));
        Assert.Single(store.Commands);
        Assert.True(processor.RequiresRecovery);
        await Assert.ThrowsAsync<InvalidOperationException>(() => processor.CancelAsync(new CancelOrderCommand(command.OrderId)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InactiveId_CanBeReusedAfterCancellationOrFullFill(bool filled)
    {
        var store = new PoisonTestStore();
        var processor = new OrderCommandProcessor(store, new OrderBook());
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell);
        await processor.SubmitAsync(original);
        if (filled)
            await processor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
        else
            Assert.True(await processor.CancelAsync(new CancelOrderCommand(original.OrderId)));
        await processor.SubmitAsync(original with { IdempotencyKey = Guid.NewGuid() });
        Assert.False(processor.RequiresRecovery);
        var restored = await new OrderBookRecovery(store).RestoreAsync(batchSize: 1);
        AssertRemaining(restored, original.OrderId, 5);
        Assert.Equal(3, store.Commands.Count);
    }

    internal static SubmitOrderCommand InvalidSubmit(string kind)
    {
        var command = new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid());
        return kind switch
        {
            "empty_id" => command with { OrderId = Guid.Empty },
            "zero_quantity" => command with { Quantity = 0 },
            "negative_quantity" => command with { Quantity = -1 },
            "zero_price" => command with { LimitPrice = 0 },
            "negative_price" => command with { LimitPrice = -1 },
            "negative_side" => command with { Side = (OrderSide)(-1) },
            "unknown_side" => command with { Side = (OrderSide)2 },
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    private static void AssertRemaining(OrderBook book, Guid id, int quantity)
    {
        var resting = Assert.Single(book.GetSellOrders());
        Assert.Equal(id, resting.Order.Id);
        Assert.Equal(quantity, resting.RemainingQuantity);
        Assert.Empty(book.GetBuyOrders());
    }
}
