using System.Diagnostics;
using System.Text.Json;
using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Tests;

public class EngineCrashRecoveryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("AfterAppend")]
    [InlineData("BeforeSaveResult")]
    public async Task ProcessTermination_RepairsMissingResultAndPreventsDuplicateFill(string boundary)
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");
        var builder = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = $"MatchEngineTest_Crash_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(builder.ConnectionString).Options;
        var sell = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell);
        var buy = new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid());

        try
        {
            await using (var setup = new MatchEngineDbContext(options))
            {
                await setup.Database.MigrateAsync();
                await new SqlOrderCommandStore(setup).AppendAsync(sell);
            }

            using (var crashedProcess = StartProbe(boundary, builder.ConnectionString, buy))
            {
                var errorTask = crashedProcess.StandardError.ReadToEndAsync();
                try
                {
                    var marker = await crashedProcess.StandardOutput.ReadLineAsync()
                        .WaitAsync(Timeout);
                    Assert.Equal("CRASH_READY:" + boundary, marker);
                    Assert.False(crashedProcess.HasExited);

                    // The paused child still owns the journal. Only process termination may
                    // make ownership available to the independent recovery process below.
                    await using (var contender = new MatchEngineDbContext(options))
                    {
                        var ownershipFailure = await Assert.ThrowsAsync<SqlException>(() =>
                            OrderEngine.StartAsync(new SqlOrderCommandStore(contender)));
                        Assert.Equal(51001, ownershipFailure.Number);
                    }

                    // Independently verify the crash window before terminating the process.
                    await using (var beforeCrash = new MatchEngineDbContext(options))
                    {
                        var rows = await beforeCrash.OrderCommands.AsNoTracking()
                            .OrderBy(row => row.SequenceNumber).ToArrayAsync();
                        Assert.Equal(new[] { sell.OrderId, buy.OrderId },
                            rows.Select(row => row.OrderId));
                        Assert.Equal(buy.IdempotencyKey, rows[1].IdempotencyKey);
                        Assert.Null(rows[1].ResultJson);
                    }

                    // This is an OS process kill, with no StopAsync or disposal in the child.
                    crashedProcess.Kill(entireProcessTree: true);
                    await crashedProcess.WaitForExitAsync().WaitAsync(Timeout);
                    Assert.NotEqual(0, crashedProcess.ExitCode);
                }
                finally
                {
                    await StopOwnedProbeAsync(crashedProcess);
                    await errorTask.WaitAsync(Timeout);
                }
            }

            // SQL state survives termination; no parent engine/book is reused.
            await using (var afterCrash = new MatchEngineDbContext(options))
            {
                var row = await afterCrash.OrderCommands.AsNoTracking()
                    .SingleAsync(row => row.OrderId == buy.OrderId);
                Assert.Null(row.ResultJson);
            }

            using (var recoveredProcess = StartProbe("RecoverAndRetry", builder.ConnectionString, buy))
            {
                var outputTask = recoveredProcess.StandardOutput.ReadToEndAsync();
                var errorTask = recoveredProcess.StandardError.ReadToEndAsync();
                try
                {
                    await recoveredProcess.WaitForExitAsync().WaitAsync(Timeout);
                    var error = await errorTask.WaitAsync(Timeout);
                    Assert.True(recoveredProcess.ExitCode == 0, error);
                    var output = (await outputTask.WaitAsync(Timeout)).Trim();
                    Assert.StartsWith("RECOVERED:", output);
                    using var report = JsonDocument.Parse(output["RECOVERED:".Length..]);
                    Assert.True(report.RootElement.GetProperty("StoppedCleanly").GetBoolean());
                    AssertSnapshot(report.RootElement.GetProperty("BeforeRetry"), sell.OrderId);
                    AssertSnapshot(report.RootElement.GetProperty("AfterRetry"), sell.OrderId);
                    var result = report.RootElement.GetProperty("RetryResult")
                        .Deserialize<SubmitOrderResult>();
                    Assert.NotNull(result);
                    AssertResult(result, sell.OrderId, buy.OrderId);
                }
                finally
                {
                    await StopOwnedProbeAsync(recoveredProcess);
                    await Task.WhenAll(outputTask, errorTask).WaitAsync(Timeout);
                }
            }

            await using var verification = new MatchEngineDbContext(options);
            var store = new SqlOrderCommandStore(verification);
            var repaired = await store.FindSubmitResultByIdempotencyKeyAsync(buy.IdempotencyKey!.Value);
            Assert.NotNull(repaired);
            AssertResult(repaired, sell.OrderId, buy.OrderId);
            // Recovery repairs the result; retry does not append another command.
            Assert.Equal(2, await verification.OrderCommands.CountAsync());
        }
        finally
        {
            await using var cleanup = new MatchEngineDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    private static Process StartProbe(string mode, string connection, SubmitOrderCommand command)
    {
        var directory = AppContext.BaseDirectory;
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // The test dependency graph contains the referenced executable and SQL dependencies.
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.Combine(directory, "MatchEngine.Tests.runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(Path.Combine(directory, "MatchEngine.Tests.deps.json"));
        start.ArgumentList.Add(Path.Combine(directory, "MatchEngine.CrashProbe.dll"));
        start.ArgumentList.Add(mode);
        start.Environment["MATCHENGINE_SQL_CONNECTION"] = connection;
        start.Environment["MATCHENGINE_CRASH_PROBE_COMMAND"] = JsonSerializer.Serialize(command);
        return Process.Start(start) ?? throw new InvalidOperationException("Crash probe did not start.");
    }

    private static async Task StopOwnedProbeAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
        await process.WaitForExitAsync().WaitAsync(Timeout);
    }

    private static void AssertSnapshot(JsonElement snapshot, Guid sellId)
    {
        Assert.Equal(0, snapshot.GetProperty("BuyOrders").GetArrayLength());
        var sells = snapshot.GetProperty("SellOrders");
        Assert.Equal(1, sells.GetArrayLength());
        Assert.Equal(3, sells[0].GetProperty("RemainingQuantity").GetInt32());
        var order = sells[0].GetProperty("Order");
        Assert.Equal(sellId, order.GetProperty("Id").GetGuid());
        Assert.Equal(5, order.GetProperty("Quantity").GetInt32());
        Assert.Equal(100, order.GetProperty("LimitPrice").GetInt32());
    }

    private static void AssertResult(SubmitOrderResult result, Guid sellId, Guid buyId)
    {
        Assert.Equal(buyId, result.OrderId);
        var trade = Assert.Single(result.Trades);
        Assert.Equal(sellId, trade.SellOrderId);
        Assert.Equal(buyId, trade.BuyOrderId);
        Assert.Equal(100, trade.Price);
        Assert.Equal(2, trade.Quantity);
    }
}
