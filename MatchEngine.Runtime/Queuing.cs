using System.Diagnostics;

namespace MatchEngine.Runtime.Queuing;

internal abstract record QueuedOrderCommand
{
    public ActivityContext ParentContext { get; } = Activity.Current?.Context ?? default;
    public DateTimeOffset CreatedAtUtc { get; } = DateTimeOffset.UtcNow;
    public long CreatedAtTimestamp { get; } =
        Stopwatch.GetTimestamp();
}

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
