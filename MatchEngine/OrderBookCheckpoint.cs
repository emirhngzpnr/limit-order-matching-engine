namespace MatchEngine;

public sealed record CheckpointOrder(Guid OrderId, int OriginalQuantity, int RemainingQuantity,
    int LimitPrice, OrderSide Side, int FifoPosition);

// This is complete recovery state, not the bounded API snapshot contract.
public sealed record OrderBookCheckpoint(int FormatVersion, long LastAppliedSequenceNumber,
    DateTimeOffset CreatedAtUtc, IReadOnlyList<CheckpointOrder> BuyOrders,
    IReadOnlyList<CheckpointOrder> SellOrders)
{
    public const int CurrentFormatVersion = 1;
}
