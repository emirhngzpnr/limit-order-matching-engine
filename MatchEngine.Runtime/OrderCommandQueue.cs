using System.Threading.Channels;
using MatchEngine.Persistence;
using MatchEngine.Runtime.Queuing;
using System.Diagnostics;
using MatchEngine.Runtime.Diagnostics;

namespace MatchEngine.Runtime;

public class OrderCommandQueue
{
    private readonly Channel<QueuedOrderCommand> _channel;
    private readonly OrderCommandProcessor _processor;
    private readonly TimeSpan _admissionTimeout;
    private readonly int _maxPendingAdmissions;
    private int _pendingAdmissions;
    private int _consumerStarted;
    private readonly EngineGaugeState _gauges;

    public OrderCommandQueue(
        OrderCommandProcessor processor,
        int capacity = 1000,
        TimeSpan? admissionTimeout = null,
        int maxPendingAdmissions = 100)
    {
        ArgumentNullException.ThrowIfNull(processor);

        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingAdmissions);

        _processor = processor;
        _admissionTimeout = ResolveAdmissionTimeout(admissionTimeout);
        _maxPendingAdmissions = maxPendingAdmissions;

        var options = new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        };

        _channel = Channel.CreateBounded<QueuedOrderCommand>(options);
        _gauges = EngineMetrics.RegisterQueue(() => _channel.Reader.Count,
            () => Volatile.Read(ref _pendingAdmissions), capacity);
        _gauges.Publish(processor.GetObservedCounts());
    }

    public async Task<SubmitOrderResult> SubmitAsync(
     SubmitOrderCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var completion = new TaskCompletionSource<SubmitOrderResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var request = new QueuedSubmitOrder(command, completion);

        await AdmitAsync(request);

        return await completion.Task;
    }

    public async Task<bool> CancelAsync(CancelOrderCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var request = new QueuedCancelOrder(command, completion);

        await AdmitAsync(request);

        return await completion.Task;
    }

    public async Task RunAsync()
    {
        if (Interlocked.Exchange(ref _consumerStarted, 1) != 0)
        {
            throw new InvalidOperationException(
                "Bu kuyruk için tüketici zaten başlatıldı.");
        }

        // The consumer lifetime is not a request span. Each queued item carries its own parent.
        Activity.Current = null;

        try
        {
            await foreach (var request in _channel.Reader.ReadAllAsync())
            {
                string requestType = GetRequestType(request);
                using (var waiting = EngineMetrics.Activities.StartActivity("queue.wait", ActivityKind.Internal,
                    request.ParentContext, startTime: request.CreatedAtUtc))
                    waiting?.SetTag("request.type", requestType);
                using var processing = EngineMetrics.Activities.StartActivity("queue.process", ActivityKind.Consumer,
                    request.ParentContext);
                processing?.SetTag("request.type", requestType);
                processing?.SetTag("queue.depth", _channel.Reader.Count);

                string outcome = "error";

                long startedAt = Stopwatch.GetTimestamp();

                try
                {
                    switch (request)
                    {
                        case QueuedSubmitOrder submit:
                            {
                                var result = await _processor.SubmitAsync(
                                    submit.Command);

                                submit.Completion.TrySetResult(result);
                                break;
                            }

                        case QueuedCancelOrder cancel:
                            {
                                var cancelled = await _processor.CancelAsync(
                                    cancel.Command);

                                cancel.Completion.TrySetResult(cancelled);
                                break;
                            }

                        case QueuedGetSnapshot query:
                            {
                                var snapshot = _processor.GetSnapshot(query.Limit);

                                query.Completion.TrySetResult(snapshot);
                                break;
                            }

                        default:
                            throw new InvalidOperationException(
                                "Desteklenmeyen kuyruk isteği.");
                    }
                    outcome = "success";
                }
                catch (Exception exception)
                {
                    processing?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
                    FailRequest(request, exception);

                    if (_processor.RequiresRecovery)
                    {
                        throw;
                    }
                }

                finally
                {
                    processing?.SetTag("outcome", outcome);
                    _gauges.Publish(_processor.GetObservedCounts());
                    var processingDuration = Stopwatch.GetElapsedTime(startedAt);

                    var waitingDuration = Stopwatch.GetElapsedTime(
                        request.CreatedAtTimestamp,
                        startedAt);

                    EngineMetrics.RecordWaiting(
                        requestType,
                        waitingDuration);

                    EngineMetrics.RecordProcessing(
                        requestType,
                        outcome,
                        processingDuration);
                }

            }
        }
        catch (Exception exception)
        {
            _channel.Writer.TryComplete(exception);

            while (_channel.Reader.TryRead(out var pendingRequest))
            {
                FailRequest(pendingRequest, exception);
            }

            throw;
        }
        finally { _gauges.Dispose(); }
    }

    private static void FailRequest(
    QueuedOrderCommand request,
    Exception exception)
    {
        switch (request)
        {
            case QueuedSubmitOrder submit:
                submit.Completion.TrySetException(exception);
                break;

            case QueuedCancelOrder cancel:
                cancel.Completion.TrySetException(exception);
                break;

            case QueuedGetSnapshot query:
                query.Completion.TrySetException(exception);
                break;
        }
    }

    public async Task<OrderBookSnapshot> GetSnapshotAsync(int limit = 50)
    {
        if (limit < 1 || limit > OrderBook.MaxSnapshotOrdersPerSide)
        {
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                $"Limit 1 ile {OrderBook.MaxSnapshotOrdersPerSide} " +
                "arasında olmalıdır.");
        }

        var completion = new TaskCompletionSource<OrderBookSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var request = new QueuedGetSnapshot(limit, completion);

        await AdmitAsync(request);

        return await completion.Task;
    }

    internal static TimeSpan ResolveAdmissionTimeout(TimeSpan? admissionTimeout)
    {
        var duration = admissionTimeout ?? TimeSpan.FromMilliseconds(250);
        if (duration <= TimeSpan.Zero || duration.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(admissionTimeout));
        }
        return duration;
    }

    private async ValueTask AdmitAsync(QueuedOrderCommand request)
    {
        // No timer allocation when the request can enter immediately.
        if (_channel.Writer.TryWrite(request))
        {
            return;
        }

        if (!TryReserveAdmissionWait())
        {
            EngineMetrics.RecordAdmissionRejected(GetRequestType(request), "waiter_limit");
            throw new QueueAdmissionLimitException();
        }

        try
        {
            using var deadline = new CancellationTokenSource(_admissionTimeout);
            try
            {
                // Cancel the write itself: a rejected request must never be enqueued later.
                await _channel.Writer.WriteAsync(request, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                EngineMetrics.RecordAdmissionRejected(GetRequestType(request), "timeout");
                throw new QueueAdmissionTimeoutException();
            }
        }
        finally
        {
            // Release on admission, timeout or channel closure, not after order execution.
            Interlocked.Decrement(ref _pendingAdmissions);
        }
    }

    private static string GetRequestType(QueuedOrderCommand request) => request switch
    {
        QueuedSubmitOrder => "submit",
        QueuedCancelOrder => "cancel",
        QueuedGetSnapshot => "snapshot",
        _ => "unknown"
    };

    private bool TryReserveAdmissionWait()
    {
        var current = Volatile.Read(ref _pendingAdmissions);
        while (current < _maxPendingAdmissions)
        {
            var observed = Interlocked.CompareExchange(ref _pendingAdmissions, current + 1, current);
            if (observed == current)
            {
                return true;
            }
            current = observed;
        }
        return false;
    }

    public void Complete()
    {
        _channel.Writer.TryComplete();
    }   
}
