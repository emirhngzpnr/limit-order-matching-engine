namespace MatchEngine.Runtime.Queuing;

internal abstract record QueuedOrderCommand;

internal sealed record QueuedSubmitOrder(
    SubmitOrderCommand Command,
    TaskCompletionSource<SubmitOrderResult> Completion)
    : QueuedOrderCommand;

internal sealed record QueuedCancelOrder(
    CancelOrderCommand Command,
    TaskCompletionSource<bool> Completion)
    : QueuedOrderCommand;

internal sealed record QueuedGetSnapshot(
    int Limit,
    TaskCompletionSource<OrderBookSnapshot> Completion)
    : QueuedOrderCommand;