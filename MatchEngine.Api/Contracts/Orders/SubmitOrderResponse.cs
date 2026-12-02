namespace MatchEngine.Api.Contracts.Orders;

public sealed record SubmitOrderResponse(
    Guid OrderId,
    IReadOnlyList<TradeResponse> Trades);