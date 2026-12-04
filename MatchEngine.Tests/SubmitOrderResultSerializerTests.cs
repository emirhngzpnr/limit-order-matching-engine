using MatchEngine.Persistence.Serialization;

namespace MatchEngine.Tests;

public class SubmitOrderResultSerializerTests
{
    [Fact]
    public void Serialization_PreservesOrderIdAndTradeDetails()
    {
        var buyId = Guid.NewGuid();
        var sellId = Guid.NewGuid();

        var original = new SubmitOrderResult(
            buyId,
            new[]
            {
                new Trade(
                    price: 100,
                    quantity: 2,
                    sellOrderId: sellId,
                    buyOrderId: buyId)
            });

        var json = SubmitOrderResultSerializer.Serialize(original);

        var restored = SubmitOrderResultSerializer.Deserialize(json);

        Assert.Equal(buyId, restored.OrderId);

        var trade = Assert.Single(restored.Trades);

        Assert.Equal(100, trade.Price);
        Assert.Equal(2, trade.Quantity);
        Assert.Equal(sellId, trade.SellOrderId);
        Assert.Equal(buyId, trade.BuyOrderId);
    }

    [Fact]
    public void Serialization_PreservesEmptyTradeList()
    {
        var orderId = Guid.NewGuid();

        var original = new SubmitOrderResult(
            orderId,
            Array.Empty<Trade>());

        var json = SubmitOrderResultSerializer.Serialize(original);

        var restored = SubmitOrderResultSerializer.Deserialize(json);

        Assert.Equal(orderId, restored.OrderId);
        Assert.Empty(restored.Trades);
    }
}