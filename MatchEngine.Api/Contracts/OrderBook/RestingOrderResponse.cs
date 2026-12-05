namespace MatchEngine.Api.Contracts.OrderBook;

public sealed record RestingOrderResponse(
    Guid OrderId,
    OrderSide Side,
    int Quantity,
    int RemainingQuantity,
    int LimitPrice);