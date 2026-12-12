using System.Data.Common;
using MatchEngine.Api.Hosting;
using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MatchEngine.Tests;

public class SqlJournalOwnershipTests : IAsyncLifetime
{
    private const string Resource = "MatchEngine:dbo.OrderCommands:writer";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private readonly string _connectionString;

    public SqlJournalOwnershipTests()
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("Set MATCHENGINE_SQL_CONNECTION.");
        _connectionString = new SqlConnectionStringBuilder(configured)
        { InitialCatalog = $"MatchEngineTest_Ownership_{Guid.NewGuid():N}" }.ConnectionString;
    }

    private DbContextOptions<MatchEngineDbContext> Options(string? connection = null,
        DbCommandInterceptor? interceptor = null, bool retries = false)
    {
        var builder = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connection ?? _connectionString, sql =>
            { if (retries) sql.EnableRetryOnFailure(); });
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return builder.Options;
    }

    public async Task InitializeAsync()
    {
        await using var setup = new MatchEngineDbContext(Options());
        await setup.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        await using var cleanup = new MatchEngineDbContext(Options());
        await cleanup.Database.EnsureDeletedAsync();
    }

    [Fact]
    public async Task ConcurrentStartup_AllowsExactlyOneWriterAndSuccessorRecovers()
    {
        await using var first = new MatchEngineDbContext(Options());
        await using var second = new MatchEngineDbContext(Options());
        var attempts = await Task.WhenAll(TryStart(first), TryStart(second)).WaitAsync(Timeout);
        var winner = Assert.Single(attempts, attempt => attempt.Engine is not null).Engine!;
        try
        {
            var loser = Assert.Single(attempts, attempt => attempt.Error is not null);
            Assert.Equal(51001, Assert.IsType<SqlException>(loser.Error).Number);
            var sell = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
            await winner.SubmitAsync(sell);
            await winner.StopAsync().WaitAsync(Timeout);

            await using var nextContext = new MatchEngineDbContext(Options());
            var next = await OrderEngine.StartAsync(new SqlOrderCommandStore(nextContext));
            try
            {
                var resting = Assert.Single((await next.GetSnapshotAsync()).SellOrders);
                Assert.Equal(sell.OrderId, resting.Order.Id);
                Assert.Equal(5, resting.RemainingQuantity);
                Assert.Single((await next.SubmitAsync(new SubmitOrderCommand(
                    Guid.NewGuid(), 2, 100, OrderSide.Buy))).Trades);
            }
            finally { await next.StopAsync(); }
        }
        finally { await winner.StopAsync(); }
    }

    private static async Task<(OrderEngine? Engine, Exception? Error)> TryStart(MatchEngineDbContext context)
    {
        try { return (await OrderEngine.StartAsync(new SqlOrderCommandStore(context)), null); }
        catch (Exception exception) { return (null, exception); }
    }

    [Fact]
    public async Task ApiLoser_IsNeverReadyAndWorkerUsesTheSameOwnership()
    {
        using var owner = ApiHost();
        using var contender = ApiHost();
        var ownerService = owner.Services.GetRequiredService<EngineHostedService>();
        var loserService = contender.Services.GetRequiredService<EngineHostedService>();
        await owner.StartAsync().WaitAsync(Timeout);
        try
        {
            var failure = await Assert.ThrowsAsync<SqlException>(() => contender.StartAsync());
            Assert.Equal(51001, failure.Number);
            Assert.False(loserService.IsReady);
            Assert.Throws<InvalidOperationException>(() => loserService.Engine);

            var builder = Host.CreateApplicationBuilder();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            { ["MATCHENGINE_SQL_CONNECTION"] = _connectionString });
            builder.Services.AddHostedService<MatchEngine.Worker.Worker>();
            using var workerHost = builder.Build();
            var workerFailure = await Assert.ThrowsAsync<SqlException>(() => workerHost.StartAsync());
            Assert.Equal(51001, workerFailure.Number);
            await workerHost.StopAsync();
            Assert.True(ownerService.IsReady);
            await ownerService.Engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 3, 100, OrderSide.Sell));
            await using var check = new MatchEngineDbContext(Options());
            Assert.Equal(1, await check.OrderCommands.CountAsync());
        }
        finally
        {
            await contender.StopAsync();
            await owner.StopAsync();
        }

        using var successor = ApiHost();
        await successor.StartAsync();
        try
        {
            var service = successor.Services.GetRequiredService<EngineHostedService>();
            Assert.True(service.IsReady);
            Assert.Equal(3, Assert.Single((await service.Engine.GetSnapshotAsync()).SellOrders).RemainingQuantity);
        }
        finally { await successor.StopAsync(); }
    }

    private IHost ApiHost()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDbContextFactory<MatchEngineDbContext>(options => options.UseSqlServer(_connectionString));
        builder.Services.AddSingleton<EngineHostedService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<EngineHostedService>());
        return builder.Build();
    }

    [Theory]
    [InlineData("release", "submit")]
    [InlineData("release", "retry")]
    [InlineData("release", "cancel")]
    [InlineData("kill", "submit")]
    [InlineData("close_reopen", "submit")]
    public async Task LostOwnership_CannotWriteEvenAfterAnotherEngineStarts(string failure, string operation)
    {
        await using var context = new MatchEngineDbContext(Options());
        var store = new SqlOrderCommandStore(context);
        var engine = await OrderEngine.StartAsync(store);
        var connection = (SqlConnection)context.Database.GetDbConnection();
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        await engine.SubmitAsync(original);
        if (failure == "release")
        {
            await using var release = connection.CreateCommand();
            release.CommandText = $"EXEC sys.sp_releaseapplock @Resource=N'{Resource}', @LockOwner='Session', @DbPrincipal='public';";
            await release.ExecuteNonQueryAsync();
        }
        else if (failure == "kill")
        {
            await using var getId = connection.CreateCommand();
            getId.CommandText = "SELECT CONVERT(int, @@SPID);";
            var sessionId = (int)(await getId.ExecuteScalarAsync())!;
            await using var admin = new SqlConnection(_connectionString);
            await admin.OpenAsync();
            await using var kill = admin.CreateCommand();
            kill.CommandText = $"KILL {sessionId};";
            await kill.ExecuteNonQueryAsync();
        }
        else
        {
            await connection.CloseAsync();
            // Explicitly opening SqlConnection bypasses EF's opening interceptor, but cannot
            // revive the store's latched ownership or pass the client/session identity check.
            await connection.OpenAsync();
        }

        await using var nextContext = new MatchEngineDbContext(Options());
        var successor = await OrderEngine.StartAsync(new SqlOrderCommandStore(nextContext));
        var forbidden = new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy);
        try
        {
            Task request = operation switch
            {
                "retry" => engine.SubmitAsync(original with { OrderId = forbidden.OrderId }),
                "cancel" => engine.CancelAsync(new CancelOrderCommand(original.OrderId)),
                _ => engine.SubmitAsync(forbidden)
            };
            await Assert.ThrowsAnyAsync<Exception>(() => request.WaitAsync(Timeout));
            await Assert.ThrowsAnyAsync<Exception>(() => engine.Completion.WaitAsync(Timeout));
            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.GetSnapshotAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(forbidden));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AcquireOwnershipAsync());
            await Assert.ThrowsAnyAsync<Exception>(() => engine.StopAsync());

            await successor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy));
            await using var verify = new MatchEngineDbContext(Options());
            Assert.Equal(2, await verify.OrderCommands.CountAsync());
            Assert.False(await verify.OrderCommands.AnyAsync(row => row.OrderId == forbidden.OrderId));
            Assert.Equal(3, Assert.Single((await successor.GetSnapshotAsync()).SellOrders).RemainingQuantity);
        }
        finally
        {
            await successor.StopAsync();
            try { await engine.StopAsync(); } catch { /* The failure is asserted above. */ }
        }
    }

    [Fact]
    public async Task SeparateDatabases_DoNotBlockEachOther()
    {
        var otherString = new SqlConnectionStringBuilder(_connectionString)
        { InitialCatalog = $"MatchEngineTest_Ownership_{Guid.NewGuid():N}" }.ConnectionString;
        await using var otherContext = new MatchEngineDbContext(Options(otherString));
        try
        {
            await otherContext.Database.MigrateAsync();
            await using var context = new MatchEngineDbContext(Options());
            var first = await OrderEngine.StartAsync(new SqlOrderCommandStore(context));
            var other = await OrderEngine.StartAsync(new SqlOrderCommandStore(otherContext));
            try
            {
                await first.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
                await other.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Sell));
                Assert.Single((await first.GetSnapshotAsync()).BuyOrders);
                Assert.Single((await other.GetSnapshotAsync()).SellOrders);
            }
            finally { await other.StopAsync(); await first.StopAsync(); }
        }
        finally { await otherContext.Database.EnsureDeletedAsync(); }
    }

    [Fact]
    public async Task OwnershipSession_IsNonpooledAndCannotBeReopenedThroughEf()
    {
        await using var context = new MatchEngineDbContext(Options());
        var store = new SqlOrderCommandStore(context);
        var connection = (SqlConnection)context.Database.GetDbConnection();
        connection.RetryLogicProvider = SqlConfigurableRetryFactory.CreateFixedRetryProvider(
            new SqlRetryLogicOption { NumberOfTries = 2, DeltaTime = TimeSpan.FromMilliseconds(10) });
        var engine = await OrderEngine.StartAsync(store);
        var settings = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.False(settings.Pooling);
        Assert.Equal(0, settings.ConnectRetryCount);
        Assert.False(settings.MultipleActiveResultSets);
        Assert.Equal(1, connection.RetryLogicProvider.RetryLogic.NumberOfTries);
        await connection.CloseAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Database.OpenConnectionAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendAsync(
            new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy)));
        await engine.StopAsync();
    }

    [Fact]
    public async Task RetryingExecutionStrategy_IsRejectedBeforeRecovery()
    {
        await using var context = new MatchEngineDbContext(Options(retries: true));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OrderEngine.StartAsync(new SqlOrderCommandStore(context)));
        Assert.Contains("retry", failure.Message, StringComparison.OrdinalIgnoreCase);
        await using var normal = new MatchEngineDbContext(Options());
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(normal));
        await engine.StopAsync();
    }

    [Fact]
    public async Task LowLevelWriters_CannotBypassAnEngineOwner()
    {
        await using var context = new MatchEngineDbContext(Options());
        var owner = await OrderEngine.StartAsync(new SqlOrderCommandStore(context));
        var keyed = new SubmitOrderCommand(Guid.NewGuid(), 3, 100, OrderSide.Sell, Guid.NewGuid());
        try
        {
            await owner.SubmitAsync(keyed);
            await using var raw = new MatchEngineDbContext(Options());
            var writer = new SqlOrderCommandStore(raw);
            Assert.Equal(51001, (await Assert.ThrowsAsync<SqlException>(() => writer.AppendAsync(
                new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy)))).Number);
            Assert.Equal(51001, (await Assert.ThrowsAsync<SqlException>(() => writer.SaveSubmitResultAsync(
                keyed.IdempotencyKey!.Value, new SubmitOrderResult(keyed.OrderId, [])))).Number);
            Assert.Equal(1, await raw.OrderCommands.CountAsync());
        }
        finally { await owner.StopAsync(); }
    }

    [Fact]
    public async Task Shutdown_HoldsOwnershipUntilAcceptedWritesAndResultsAreDrained()
    {
        var gate = new InsertGate();
        await using var context = new MatchEngineDbContext(Options(interceptor: gate));
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(context));
        try
        {
            var first = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid()));
            await gate.Started.Task.WaitAsync(Timeout);
            var second = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid()));
            var shutdown = engine.StopAsync();
            Assert.False(shutdown.IsCompleted);
            await using var contenderContext = new MatchEngineDbContext(Options());
            Assert.Equal(51001, (await Assert.ThrowsAsync<SqlException>(() =>
                OrderEngine.StartAsync(new SqlOrderCommandStore(contenderContext)))).Number);
            gate.Release.TrySetResult();
            await Task.WhenAll(first, second, shutdown).WaitAsync(Timeout);
            await using var successorContext = new MatchEngineDbContext(Options());
            var successor = await OrderEngine.StartAsync(new SqlOrderCommandStore(successorContext));
            try
            {
                Assert.Equal(3, Assert.Single((await successor.GetSnapshotAsync()).SellOrders).RemainingQuantity);
                Assert.Equal(2, await successorContext.OrderCommands.CountAsync(row => row.ResultJson != null));
            }
            finally { await successor.StopAsync(); }
        }
        finally { gate.Release.TrySetResult(); await engine.StopAsync(); }
    }

    private sealed class InsertGate : DbCommandInterceptor
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _used;
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [OrderCommands]", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _used, 1) == 0)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }
}
