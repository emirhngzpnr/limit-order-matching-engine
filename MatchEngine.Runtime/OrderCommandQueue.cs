using System.Threading.Channels;
using MatchEngine.Persistence;
using MatchEngine.Runtime.Queuing;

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

    public async Task<IReadOnlyList<Trade>> SubmitAsync(
        SubmitOrderCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var completion =
            new TaskCompletionSource<IReadOnlyList<Trade>>(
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
                try
                {
                    switch (request)
                    {
                        case QueuedSubmitOrder submit:
                            {
                                var trades = await _processor.SubmitAsync(
                                    submit.Command);

                                submit.Completion.TrySetResult(trades);
                                break;
                            }

                        case QueuedCancelOrder cancel:
                            {
                                var cancelled = await _processor.CancelAsync(
                                    cancel.Command);

                                cancel.Completion.TrySetResult(cancelled);
                                break;
                            }

                        default:
                            throw new InvalidOperationException(
                                "Desteklenmeyen kuyruk isteği.");
                    }
                }
                catch (Exception exception)
                {
                    FailRequest(request, exception);

                    if (_processor.RequiresRecovery)
                    {
                        throw;
                    }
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
        }
    }

    public void Complete()
    {
        _channel.Writer.TryComplete();
    }   
}