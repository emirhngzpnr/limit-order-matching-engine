namespace MatchEngine;

public sealed record SubmitOrderResult(
    Guid OrderId,
    IReadOnlyList<Trade> Trades);