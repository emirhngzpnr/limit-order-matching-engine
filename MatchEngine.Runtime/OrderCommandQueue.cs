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
    private int _consumerStarted;

    public OrderCommandQueue(
        OrderCommandProcessor processor,
        int capacity = 1000)
    {
        ArgumentNullException.ThrowIfNull(processor);

        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _processor = processor;

        var options = new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        };

        _channel = Channel.CreateBounded<QueuedOrderCommand>(options);
    }

    public async Task<SubmitOrderResult> SubmitAsync(
     SubmitOrderCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var completion = new TaskCompletionSource<SubmitOrderResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var request = new QueuedSubmitOrder(command, completion);

        await _channel.Writer.WriteAsync(request);

        return await completion.Task;
    }

    public async Task<bool> CancelAsync(CancelOrderCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var request = new QueuedCancelOrder(command, completion);

        await _channel.Writer.WriteAsync(request);

        return await completion.Task;
    }

    public async Task RunAsync()
    {
        if (Interlocked.Exchange(ref _consumerStarted, 1) != 0)
        {
            throw new InvalidOperationException(
                "Bu kuyruk için tüketici zaten başlatıldı.");
        }

        try
        {
            await foreach (var request in _channel.Reader.ReadAllAsync())
            {
                string requestType = request switch
                {
                    QueuedSubmitOrder => "submit",
                    QueuedCancelOrder => "cancel",
                    QueuedGetSnapshot => "snapshot",
                    _ => "unknown"
                };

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
                    FailRequest(request, exception);

                    if (_processor.RequiresRecovery)
                    {
                        throw;
                    }
                }

                finally
                {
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

        await _channel.Writer.WriteAsync(request);

        return await completion.Task;
    }

    public void Complete()
    {
        _channel.Writer.TryComplete();
    }   
}