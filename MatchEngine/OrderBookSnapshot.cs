namespace MatchEngine;

public sealed record OrderBookSnapshot(
    IReadOnlyList<OrderSnapshot> BuyOrders,
    IReadOnlyList<OrderSnapshot> SellOrders);