using System.Diagnostics;
using System.Text.Json;
using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Tests;

public class CheckpointCrashRecoveryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("DuringCheckpoint")]
    [InlineData("AfterCheckpoint")]
    [InlineData("BeforeSaveResult")]
    public async Task ProcessTermination_UsesOnlyCommittedCompleteCheckpoint(string boundary)
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("Set MATCHENGINE_SQL_CONNECTION.");
        var connection = new SqlConnectionStringBuilder(configured)
        { InitialCatalog = $"MatchEngineTest_Crash_{Guid.NewGuid():N}" }.ConnectionString;
        var options = new DbContextOptionsBuilder<MatchEngineDbContext>().UseSqlServer(connection).Options;
        var sale = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        var buy = new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid());
        try
        {
            await using (var setup = new MatchEngineDbContext(options))
            {
                await setup.Database.MigrateAsync();
                var initial = await OrderEngine.StartAsync(new SqlOrderCommandStore(setup), checkpointEveryCommands: 1);
                try { await initial.SubmitAsync(sale); }
                finally { await initial.StopAsync(); }
                Assert.Equal(1, await setup.OrderBookCheckpoints.CountAsync());
            }
            using (var child = StartProbe(boundary, connection, buy))
            {
                var errors = child.StandardError.ReadToEndAsync();
                try
                {
                    Assert.Equal("CRASH_READY:" + boundary,
                        await child.StandardOutput.ReadLineAsync().WaitAsync(Timeout));
                    Assert.False(child.HasExited);
                    await using var observation = new MatchEngineDbContext(options);
                    // Dirty read is confined to this isolated test to prove the uncommitted row exists.
                    var inserted = await observation.Database.SqlQueryRaw<int>(
                        "SELECT COUNT(*) AS [Value] FROM OrderBookCheckpoints WITH (READUNCOMMITTED)").SingleAsync();
                    Assert.Equal(boundary == "BeforeSaveResult" ? 1 : 2, inserted);
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(Timeout);
                    Assert.NotEqual(0, child.ExitCode);
                }
                finally
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(Timeout);
                    await errors.WaitAsync(Timeout);
                }
            }
            await using (var afterCrash = new MatchEngineDbContext(options))
            {
                Assert.Equal(boundary == "AfterCheckpoint" ? 2 : 1,
                    await afterCrash.OrderBookCheckpoints.CountAsync());
                var persisted = await afterCrash.OrderCommands.SingleAsync(row => row.OrderId == buy.OrderId);
                Assert.Equal(boundary != "BeforeSaveResult", persisted.ResultJson is not null);
            }
            using (var recovered = StartProbe("RecoverAndRetry", connection, buy))
            {
                var output = recovered.StandardOutput.ReadToEndAsync();
                var errors = recovered.StandardError.ReadToEndAsync();
                try
                {
                    await recovered.WaitForExitAsync().WaitAsync(Timeout);
                    Assert.True(recovered.ExitCode == 0, await errors);
                    var text = (await output).Trim();
                    Assert.StartsWith("RECOVERED:", text);
                    using var json = JsonDocument.Parse(text["RECOVERED:".Length..]);
                    var report = json.RootElement;
                    Assert.Equal("checkpoint", report.GetProperty("Recovery").GetProperty("Mode").GetString());
                    Assert.Equal(boundary == "AfterCheckpoint" ? 0 : 1,
                        report.GetProperty("Recovery").GetProperty("CommandsReplayed").GetInt64());
                    foreach (var name in new[] { "BeforeRetry", "AfterRetry" })
                    {
                        var sell = Assert.Single(report.GetProperty(name).GetProperty("SellOrders").EnumerateArray());
                        Assert.Equal(3, sell.GetProperty("RemainingQuantity").GetInt32());
                        Assert.Equal(sale.OrderId, sell.GetProperty("Order").GetProperty("Id").GetGuid());
                    }
                    var retry = JsonSerializer.Deserialize<SubmitOrderResult>(report.GetProperty("RetryResult"))!;
                    Assert.Equal(buy.OrderId, retry.OrderId);
                    Assert.Equal(2, Assert.Single(retry.Trades).Quantity);
                }
                finally
                {
                    if (!recovered.HasExited) recovered.Kill(entireProcessTree: true);
                    await recovered.WaitForExitAsync().WaitAsync(Timeout);
                    await Task.WhenAll(output, errors).WaitAsync(Timeout);
                }
            }
            await using var verify = new MatchEngineDbContext(options);
            Assert.Equal(2, await verify.OrderCommands.CountAsync());
            Assert.Equal(2, await verify.OrderCommands.CountAsync(row => row.ResultJson != null));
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
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.Combine(directory, "MatchEngine.Tests.runtimeconfig.json"),
            "--depsfile", Path.Combine(directory, "MatchEngine.Tests.deps.json"), Path.Combine(directory, "MatchEngine.CrashProbe.dll"), mode })
            start.ArgumentList.Add(argument);
        start.Environment["MATCHENGINE_SQL_CONNECTION"] = connection;
        start.Environment["MATCHENGINE_CRASH_PROBE_COMMAND"] = JsonSerializer.Serialize(command);
        return Process.Start(start) ?? throw new InvalidOperationException("Probe startup failed.");
    }
}
