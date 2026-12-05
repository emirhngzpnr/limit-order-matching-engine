namespace MatchEngine.Api.Contracts.OrderBook;

public sealed record OrderBookResponse(
    IReadOnlyList<RestingOrderResponse> BuyOrders,
    IReadOnlyList<RestingOrderResponse> SellOrders);