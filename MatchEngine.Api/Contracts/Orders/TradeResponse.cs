namespace MatchEngine.Api.Contracts.Orders;

public sealed record TradeResponse(
    Guid BuyOrderId,
    Guid SellOrderId,
    int Price,
    int Quantity);