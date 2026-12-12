using System.Text.Json;
using System.Text.RegularExpressions;
using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MatchEngine.CrashProbe;

// Test-only executable. No HTTP endpoints or production crash switches.
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length != 1 ||
                args[0] is not ("AfterAppend" or "BeforeSaveResult" or "RecoverAndRetry" or "DuringCheckpoint" or "AfterCheckpoint"))
            {
                throw new ArgumentException("Unknown probe mode.");
            }

            var connectionString = Environment.GetEnvironmentVariable(
                "MATCHENGINE_SQL_CONNECTION")
                ?? throw new InvalidOperationException("Missing test connection.");
            var builder = new SqlConnectionStringBuilder(connectionString);
            if (!Regex.IsMatch(builder.InitialCatalog,
                    "^MatchEngineTest_Crash_[a-f0-9]{32}$"))
            {
                throw new InvalidOperationException("Only isolated crash-test databases are allowed.");
            }

            var command = JsonSerializer.Deserialize<SubmitOrderCommand>(
                Environment.GetEnvironmentVariable("MATCHENGINE_CRASH_PROBE_COMMAND")
                ?? throw new InvalidOperationException("Missing test command."))
                ?? throw new InvalidOperationException("Invalid test command.");

            var optionsBuilder = new DbContextOptionsBuilder<MatchEngineDbContext>().UseSqlServer(connectionString);
            if (args[0] == "DuringCheckpoint") optionsBuilder.AddInterceptors(new UncommittedCheckpointGate());
            var options = optionsBuilder.Options;
            await using var context = new MatchEngineDbContext(options);
            var store = new SqlOrderCommandStore(context);

            if (args[0] == "RecoverAndRetry")
            {
                var engine = await OrderEngine.StartAsync(store, batchSize: 1);
                try
                {
                    var beforeRetry = await engine.GetSnapshotAsync();
                    // API retries generate a new candidate ID but reuse the key/payload.
                    var retryResult = await engine.SubmitAsync(command with
                    {
                        OrderId = Guid.NewGuid()
                    });
                    var afterRetry = await engine.GetSnapshotAsync();
                    await engine.StopAsync();

                    Console.WriteLine("RECOVERED:" + JsonSerializer.Serialize(new
                    {
                        BeforeRetry = beforeRetry,
                        RetryResult = retryResult,
                        AfterRetry = afterRetry,
                        Recovery = engine.Recovery,
                        StoppedCleanly = engine.Completion.IsCompletedSuccessfully
                    }));
                }
                finally
                {
                    await engine.StopAsync();
                }
                return 0;
            }

            var gate = new CrashBoundaryStore(store, command.OrderId, args[0]);
            var crashEngine = await OrderEngine.StartAsync(gate, batchSize: 1, checkpointEveryCommands: 1);
            await crashEngine.SubmitAsync(command);
            // The parent must kill this process while the boundary is blocked.
            throw new InvalidOperationException("Crash boundary was not reached.");
        }
        catch (Exception exception)
        {
            // Connection details and raw SQL must not leak through child output.
            Console.Error.WriteLine($"Crash probe failed: {exception.GetType().Name}");
            return 1;
        }
    }

    private sealed class CrashBoundaryStore(
        IIdempotentOrderCommandStore inner,
        Guid targetOrderId,
        string mode) : IIdempotentOrderCommandStore, IOrderEngineOwnership, IOrderCheckpointStore
    {
        public ValueTask<IAsyncDisposable> AcquireOwnershipAsync(CancellationToken cancellationToken = default)
            => ((IOrderEngineOwnership)inner).AcquireOwnershipAsync(cancellationToken);

        public Task AppendAsync(OrderCommand command) => AppendSequencedAsync(command);

        public async Task<long> AppendSequencedAsync(OrderCommand command)
        {
            var sequence = await ((IOrderCheckpointStore)inner).AppendSequencedAsync(command);
            if (mode == "AfterAppend" &&
                command is SubmitOrderCommand submit && submit.OrderId == targetOrderId)
            {
                await WaitForTerminationAsync(mode);
            }
            return sequence;
        }

        public async Task SaveCheckpointAsync(OrderBookCheckpoint checkpoint)
        {
            await ((IOrderCheckpointStore)inner).SaveCheckpointAsync(checkpoint);
            if (mode == "AfterCheckpoint") await WaitForTerminationAsync(mode);
        }

        public Task<IReadOnlyList<StoredOrderBookCheckpoint>> ReadCheckpointBatchAsync(long beforeId, int batchSize)
            => ((IOrderCheckpointStore)inner).ReadCheckpointBatchAsync(beforeId, batchSize);

        public Task<bool> IsCheckpointBoundarySafeAsync(long sequenceNumber)
            => ((IOrderCheckpointStore)inner).IsCheckpointBoundarySafeAsync(sequenceNumber);

        public async Task SaveSubmitResultAsync(Guid key, SubmitOrderResult result)
        {
            if (mode == "BeforeSaveResult" && result.OrderId == targetOrderId)
            {
                await WaitForTerminationAsync(mode);
            }
            await inner.SaveSubmitResultAsync(key, result);
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long after, int size)
            => inner.ReadBatchAsync(after, size);

        public Task<SubmitOrderCommand?> FindSubmitByIdempotencyKeyAsync(Guid key)
            => inner.FindSubmitByIdempotencyKeyAsync(key);

        public Task<SubmitOrderResult?> FindSubmitResultByIdempotencyKeyAsync(Guid key)
            => inner.FindSubmitResultByIdempotencyKeyAsync(key);

        private static async Task WaitForTerminationAsync(string boundary)
        {
            Console.WriteLine("CRASH_READY:" + boundary);
            await Console.Out.FlushAsync();
            await new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously).Task;
        }
    }

    // Test-only explicit transaction: pause after checkpoint INSERT but before COMMIT.
    private sealed class UncommittedCheckpointGate : SaveChangesInterceptor
    {
        private bool _checkpoint;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var context = (MatchEngineDbContext)eventData.Context!;
            if (context.ChangeTracker.Entries<OrderBookCheckpointEntity>().Any(entry => entry.State == EntityState.Added))
            {
                await context.Database.BeginTransactionAsync(cancellationToken);
                _checkpoint = true;
            }
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (_checkpoint)
            {
                Console.WriteLine("CRASH_READY:DuringCheckpoint");
                await Console.Out.FlushAsync();
                await new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
            }
            return result;
        }
    }
}
