namespace MatchEngine.Runtime.Queuing;

internal abstract record QueuedOrderCommand;

internal sealed record QueuedSubmitOrder(
    SubmitOrderCommand Command,
    TaskCompletionSource<IReadOnlyList<Trade>> Completion)
    : QueuedOrderCommand;

internal sealed record QueuedCancelOrder(
    CancelOrderCommand Command,
    TaskCompletionSource<bool> Completion)
    : QueuedOrderCommand;