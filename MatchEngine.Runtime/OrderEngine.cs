using MatchEngine.Persistence;

namespace MatchEngine.Runtime;

public sealed class OrderEngine
{
    private readonly OrderCommandQueue _queue;
    private readonly Task _consumerTask;

    private int _stopRequested;

    private OrderEngine(
        IOrderCommandStore store,
        OrderBook book,
        int capacity,
        TimeSpan? admissionTimeout,
        int maxPendingAdmissions,
        IAsyncDisposable? ownership)
    {
        var processor = new OrderCommandProcessor(store, book);

        _queue = new OrderCommandQueue(processor, capacity, admissionTimeout, maxPendingAdmissions);
        _consumerTask = RunAndReleaseAsync(ownership);
    }

    public Task Completion => _consumerTask;

    public static async Task<OrderEngine> StartAsync(
        IOrderCommandStore store,
        int capacity = 1000,
        int batchSize = 1000,
        CancellationToken stoppingToken = default,
        TimeSpan? admissionTimeout = null,
        int maxPendingAdmissions = 100)
    {
        ArgumentNullException.ThrowIfNull(store);

        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPendingAdmissions);
        var resolvedAdmissionTimeout = OrderCommandQueue.ResolveAdmissionTimeout(admissionTimeout);
        stoppingToken.ThrowIfCancellationRequested();

        IAsyncDisposable? ownership = null;
        try
        {
            if (store is IOrderEngineOwnership owner)
                ownership = await owner.AcquireOwnershipAsync(stoppingToken);

            var recovery = new OrderBookRecovery(store);
            var book = await recovery.RestoreAsync(batchSize);
            stoppingToken.ThrowIfCancellationRequested();

            return new OrderEngine(store, book, capacity, resolvedAdmissionTimeout, maxPendingAdmissions, ownership);
        }
        catch
        {
            if (ownership is not null) await ownership.DisposeAsync();
            throw;
        }
    }

    private async Task RunAndReleaseAsync(IAsyncDisposable? ownership)
    {
        try { await _queue.RunAsync(); }
        finally
        {
            // Completion/StopAsync includes the drain and release, even on consumer failure.
            if (ownership is not null) await ownership.DisposeAsync();
        }
    }

    public async Task<SubmitOrderResult> SubmitAsync(
        SubmitOrderCommand command)
    {
        ThrowIfUnavailable();

        return await _queue.SubmitAsync(command);
    }

    public async Task<bool> CancelAsync(CancelOrderCommand command)
    {
        ThrowIfUnavailable();

        return await _queue.CancelAsync(command);
    }

    public async Task<OrderBookSnapshot> GetSnapshotAsync(int limit = 50)
    {
        ThrowIfUnavailable();

        return await _queue.GetSnapshotAsync(limit);
    }

    public Task StopAsync()
    {
        Interlocked.Exchange(ref _stopRequested, 1);

        _queue.Complete();

        return _consumerTask;
    }

    private void ThrowIfUnavailable()
    {
        if (Volatile.Read(ref _stopRequested) != 0 ||
            _consumerTask.IsCompleted)
        {
            throw new InvalidOperationException(
                "Motor yeni komut kabul etmiyor.");
        }
    }
}
