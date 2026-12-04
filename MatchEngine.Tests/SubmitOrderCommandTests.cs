namespace MatchEngine.Tests;

public class SubmitOrderCommandTests
{
    [Fact]
    public void HasSamePayloadAs_IgnoresDifferentOrderIds()
    {
        var key = Guid.NewGuid();

        var original = new SubmitOrderCommand(
            Guid.NewGuid(),
            5,
            100,
            OrderSide.Buy,
            key);

        var retry = new SubmitOrderCommand(
            Guid.NewGuid(),
            5,
            100,
            OrderSide.Buy,
            key);

        Assert.NotEqual(original.OrderId, retry.OrderId);

        Assert.True(original.HasSamePayloadAs(retry));
    }

    [Theory]
    [InlineData(6, 100, OrderSide.Buy)]
    [InlineData(5, 101, OrderSide.Buy)]
    [InlineData(5, 100, OrderSide.Sell)]
    public void HasSamePayloadAs_RejectsDifferentOrderDetails(
        int quantity,
        int limitPrice,
        OrderSide side)
    {
        var key = Guid.NewGuid();

        var original = new SubmitOrderCommand(
            Guid.NewGuid(),
            5,
            100,
            OrderSide.Buy,
            key);

        var changed = new SubmitOrderCommand(
            Guid.NewGuid(),
            quantity,
            limitPrice,
            side,
            key);

        Assert.False(original.HasSamePayloadAs(changed));
    }
}