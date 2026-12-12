using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MatchEngine.Persistence;
using MatchEngine.Persistence.Mapping;
using MatchEngine.Persistence.Serialization;
using MatchEngine.Runtime;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Benchmarks;

// An opt-in SQL experiment, separate from the existing BenchmarkDotNet core benchmarks.
internal static class CheckpointStudy
{
    private sealed record Sample(double Milliseconds, long AllocatedBytes, long ReplayedCommands = 0);
    private sealed record Summary(int Samples, double MeanMs, double MedianMs, double P95Ms,
        double MeanAllocatedBytes, long ReplayedCommands);
    private static Summary Summarize(List<Sample> samples)
    {
        var sorted = samples.Select(sample => sample.Milliseconds).Order().ToArray();
        return new Summary(samples.Count, sorted.Average(), sorted[sorted.Length / 2],
            sorted[(int)Math.Ceiling(sorted.Length * .95) - 1], samples.Average(sample => (double)sample.AllocatedBytes),
            samples[0].ReplayedCommands);
    }

    public static async Task RunAsync(string reportPath)
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("Set MATCHENGINE_SQL_CONNECTION outside tracked files.");
        var reports = new List<object>();
        foreach (var active in new[] { 100, 1000 })
        {
            var total = active * 21;
            var tail = active * 2;
            var prefixLength = total - tail;
            var connection = new SqlConnectionStringBuilder(configured)
            { InitialCatalog = $"MatchEngineTest_Study_{Guid.NewGuid():N}" }.ConnectionString;
            var options = new DbContextOptionsBuilder<MatchEngineDbContext>().UseSqlServer(connection).Options;
            var commands = new List<SubmitOrderCommand>();
            for (var index = 0; index < active; index++)
                commands.Add(new SubmitOrderCommand(Guid.NewGuid(), 5, 200, OrderSide.Sell));
            while (commands.Count < total)
            {
                commands.Add(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
                commands.Add(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Sell));
            }
            try
            {
                long checkpointSequence;
                // Bulk setup is outside all measurements and has no concurrent engine writers.
                await using (var seed = new MatchEngineDbContext(options))
                {
                    await seed.Database.MigrateAsync();
                    var entities = commands.Select(OrderCommandMapper.FromSubmit).ToArray();
                    seed.OrderCommands.AddRange(entities);
                    await seed.SaveChangesAsync();
                    if (!entities.Select(row => row.SequenceNumber).SequenceEqual(
                        entities.Select(row => row.SequenceNumber).Order()))
                        throw new InvalidOperationException("Bulk seed did not preserve the intended command order.");
                    checkpointSequence = entities[prefixLength - 1].SequenceNumber;
                }
                var prefix = OrderReplay.Replay(commands.Take(prefixLength));
                var checkpoint = prefix.ExportCheckpoint(checkpointSequence, DateTimeOffset.UtcNow);
                var checkpointWrites = new List<Sample>();
                await using (var writer = new MatchEngineDbContext(options))
                {
                    var store = new SqlOrderCommandStore(writer);
                    await using var ownership = await store.AcquireOwnershipAsync();
                    await store.SaveCheckpointAsync(checkpoint); // Warm up serialization/SQL.
                    for (var iteration = 0; iteration < 5; iteration++)
                    {
                        var allocated = GC.GetTotalAllocatedBytes(true);
                        var started = Stopwatch.GetTimestamp();
                        await store.SaveCheckpointAsync(prefix.ExportCheckpoint(checkpointSequence, DateTimeOffset.UtcNow));
                        checkpointWrites.Add(new Sample(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                            GC.GetTotalAllocatedBytes(true) - allocated));
                    }
                }
                var full = new List<Sample>();
                var incremental = new List<Sample>();
                for (var iteration = -1; iteration < 5; iteration++)
                {
                    // Alternate order to reduce a fixed first/second SQL-cache bias.
                    foreach (var useCheckpoint in iteration % 2 == 0 ? new[] { false, true } : new[] { true, false })
                    {
                        await using var context = new MatchEngineDbContext(options);
                        var store = new SqlOrderCommandStore(context);
                        await using var ownership = await store.AcquireOwnershipAsync();
                        var allocated = GC.GetTotalAllocatedBytes(true);
                        var started = Stopwatch.GetTimestamp();
                        var recovered = await new OrderBookRecovery(store).RestoreStateAsync(256, useCheckpoint);
                        var sample = new Sample(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                            GC.GetTotalAllocatedBytes(true) - allocated, recovered.Statistics.CommandsReplayed);
                        var sells = recovered.Book.GetSellOrders();
                        if (sells.Length != active || recovered.Book.GetBuyOrders().Length != 0
                            || !sells.Select(order => order.Order.Id).SequenceEqual(commands.Take(active).Select(cmd => cmd.OrderId))
                            || sells.Any(order => order.RemainingQuantity != 5))
                            throw new InvalidOperationException("Measured recovery produced incorrect state.");
                        if (iteration >= 0) (useCheckpoint ? incremental : full).Add(sample);
                        GC.KeepAlive(recovered.Book);
                    }
                }

                var matching = new List<object>();
                foreach (var frequency in new[] { 0, 10, 1 })
                {
                    await using var context = new MatchEngineDbContext(options);
                    var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(context), checkpointEveryCommands: frequency);
                    var samples = new List<Sample>();
                    try
                    {
                        for (var iteration = -5; iteration < 50; iteration++)
                        {
                            await engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
                            var command = new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Sell);
                            var allocated = GC.GetTotalAllocatedBytes(true);
                            var started = Stopwatch.GetTimestamp();
                            var result = await engine.SubmitAsync(command);
                            var sample = new Sample(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                                GC.GetTotalAllocatedBytes(true) - allocated);
                            if (result.Trades.Count != 1 || result.Trades[0].Quantity != 1)
                                throw new InvalidOperationException("Measured request did not execute the expected match.");
                            if (iteration >= 0) samples.Add(sample);
                        }
                        matching.Add(new { EveryCommands = frequency, MatchedRequest = Summarize(samples), RawSamples = samples });
                    }
                    finally { await engine.StopAsync(); }
                }
                var (payload, _) = OrderBookCheckpointSerializer.Serialize(checkpoint);
                reports.Add(new
                {
                    JournalCommands = total, ActiveOrders = active, CheckpointSequence = checkpointSequence,
                    TailCommands = tail, PayloadUtf8Bytes = Encoding.UTF8.GetByteCount(payload),
                    CheckpointWrite = Summarize(checkpointWrites), FullRecovery = Summarize(full),
                    IncrementalRecovery = Summarize(incremental), Matching = matching,
                    RawCheckpointWrites = checkpointWrites, RawFullRecovery = full, RawIncrementalRecovery = incremental
                });
                Console.WriteLine($"Measured {total} journal commands / {active} active orders.");
            }
            finally
            {
                await using var cleanup = new MatchEngineDbContext(options);
                await cleanup.Database.EnsureDeletedAsync();
            }
        }
        var report = new
        {
            CapturedAtUtc = DateTimeOffset.UtcNow, Framework = RuntimeInformation.FrameworkDescription,
            OS = RuntimeInformation.OSDescription, LogicalProcessors = Environment.ProcessorCount,
            Notes = "Sequential warm-cache local SQL experiment, not a latency guarantee. Recovery excludes ownership acquisition. " +
                "Allocation is process-wide managed allocation, not peak/retained memory or SQL Server memory. " +
                "Datasets are unkeyed, with constant active resting state. Matching includes channel, append and optional checkpoint; excludes HTTP. " +
                "Seeding and correctness assertions are outside timed regions. Checkpoint write includes export, validation, serialization and SQL.",
            DataSets = reports
        };
        var fullPath = Path.GetFullPath(reportPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("Checkpoint study report written.");
    }
}
