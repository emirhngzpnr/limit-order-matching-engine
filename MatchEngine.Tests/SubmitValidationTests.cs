namespace MatchEngine.Tests;

public class SubmitValidationTests
{
    [Fact]
    public void ValidateSubmit_IsReadOnlyAndDoesNotReserveAnIdOrConsumeLiquidity()
    {
        var book = new OrderBook();
        var first = new Order(5, 100, OrderSide.Sell);
        var second = new Order(3, 100, OrderSide.Sell);
        book.Submit(first);
        book.Submit(second);
        var incoming = new Order(2, 101, OrderSide.Buy);
        var before = book.GetSnapshot(10);

        book.ValidateSubmit(incoming);
        book.ValidateSubmit(incoming);
        Assert.Equal(before.SellOrders.ToArray(), book.GetSellOrders());
        Assert.Empty(book.GetBuyOrders());

        var trade = Assert.Single(book.Submit(incoming));
        Assert.Equal(100, trade.Price);
        Assert.Equal(first.Id, trade.SellOrderId);
        Assert.Equal(new[] { 3, 3 }, book.GetSellOrders().Select(order => order.RemainingQuantity));
    }

    [Theory]
    [InlineData(OrderSide.Buy)]
    [InlineData(OrderSide.Sell)]
    public void ValidateSubmit_RejectsAnActiveIdWithoutChangingEitherSide(OrderSide side)
    {
        var book = new OrderBook();
        var original = new Order(5, 100, side);
        book.Submit(original);
        var before = book.GetSnapshot(10);
        var duplicate = new Order(original.Id, 2, 100,
            side == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy);
        Assert.Throws<ArgumentException>(() => book.ValidateSubmit(duplicate));
        Assert.Throws<ArgumentException>(() => book.Submit(duplicate));
        Assert.Equal(before.BuyOrders.ToArray(), book.GetBuyOrders());
        Assert.Equal(before.SellOrders.ToArray(), book.GetSellOrders());
    }

    [Theory]
    [InlineData("empty_id")]
    [InlineData("zero_quantity")]
    [InlineData("negative_quantity")]
    [InlineData("zero_price")]
    [InlineData("negative_price")]
    [InlineData("negative_side")]
    [InlineData("unknown_side")]
    public void DirectSubmission_CannotBypassImmutableOrderValidation(string kind)
    {
        var book = new OrderBook();
        book.Submit(new Order(5, 100, OrderSide.Sell));
        var before = book.GetSnapshot(10);
        var invalid = PoisonCommandProcessorTests.InvalidSubmit(kind);
        Assert.ThrowsAny<ArgumentException>(() => book.Submit(new Order(
            invalid.OrderId, invalid.Quantity, invalid.LimitPrice, invalid.Side)));
        Assert.Equal(before.SellOrders.ToArray(), book.GetSellOrders());
        Assert.Empty(book.GetBuyOrders());
    }

    [Fact]
    public void Validation_RejectsNullAndEmptyCancellationWithoutMutation()
    {
        var book = new OrderBook();
        var order = new Order(5, 100, OrderSide.Buy);
        book.Submit(order);
        Assert.Throws<ArgumentNullException>(() => book.ValidateSubmit(null!));
        Assert.Throws<ArgumentNullException>(() => book.Submit(null!));
        Assert.Throws<ArgumentException>(() => book.ValidateCancel(Guid.Empty));
        Assert.Throws<ArgumentException>(() => book.Cancel(Guid.Empty));
        book.ValidateCancel(Guid.NewGuid());
        Assert.False(book.Cancel(Guid.NewGuid()));
        Assert.Equal(order.Id, Assert.Single(book.GetBuyOrders()).Order.Id);
    }
}
