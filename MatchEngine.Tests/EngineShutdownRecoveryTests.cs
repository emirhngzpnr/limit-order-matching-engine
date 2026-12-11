using System.Data.Common;
using MatchEngine.Api.Hosting;
using MatchEngine.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MatchEngine.Tests;

public class EngineShutdownRecoveryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Host_DrainsAcceptedRequestsAndRestoresStateAndResultsAfterRestart()
    {
        var connectionString =
            Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException(
                "MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");

        var connectionBuilder = new SqlConnectionStringBuilder(connectionString)
        {
            InitialCatalog = $"MatchEngineTest_Shutdown_{Guid.NewGuid():N}"
        };

        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connectionBuilder.ConnectionString)
            .Options;

        var sell = new SubmitOrderCommand(
            Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        var buy = new SubmitOrderCommand(
            Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid());

        var gate = new FirstInsertGate();

        try
        {
            await using (var setup = new MatchEngineDbContext(options))
            {
                await setup.Database.MigrateAsync();
            }

            using (var host = CreateHost(connectionBuilder.ConnectionString, gate))
            {
                var service = host.Services.GetRequiredService<EngineHostedService>();

                try
                {
                    await host.StartAsync().WaitAsync(Timeout);
                    var engine = service.Engine;

                    var sellTask = engine.SubmitAsync(sell);
                    await gate.InsertStarted.WaitAsync(Timeout);

                    // SQL yazımı beklerken bu iki istek kanala kabul edilir.
                    var buyTask = engine.SubmitAsync(buy);
                    var snapshotTask = engine.GetSnapshotAsync();

                    var stopTask = host.StopAsync();

                    Assert.False(service.IsReady);
                    Assert.False(stopTask.IsCompleted);
                    Assert.False(engine.Completion.IsCompleted);
                    Assert.False(sellTask.IsCompleted);
                    Assert.False(buyTask.IsCompleted);
                    Assert.False(snapshotTask.IsCompleted);

                    // Eski motor referansını tutan çağıran da yeni iş gönderememeli.
                    await Assert.ThrowsAsync<InvalidOperationException>(
                        () => engine.SubmitAsync(new SubmitOrderCommand(
                            Guid.NewGuid(), 1, 100, OrderSide.Buy)));
                    await Assert.ThrowsAsync<InvalidOperationException>(
                        () => engine.CancelAsync(new CancelOrderCommand(sell.OrderId)));
                    await Assert.ThrowsAsync<InvalidOperationException>(
                        () => engine.GetSnapshotAsync());

                    gate.Release();

                    await Task.WhenAll(sellTask, buyTask, snapshotTask, stopTask)
                        .WaitAsync(Timeout);

                    Assert.True(engine.Completion.IsCompletedSuccessfully);
                    Assert.Empty((await sellTask).Trades);
                    AssertTrade(await buyTask, sell, buy);
                    AssertRemainingSell(await snapshotTask, sell.OrderId);
                    Assert.False(service.IsReady);
                }
                finally
                {
                    // Assertion başarısız olsa da SQL beklemesini ve motoru bırakma.
                    gate.Release();
                    await host.StopAsync().WaitAsync(Timeout);
                }
            }

            // Yeni Host ve DbContext: önceki motorun belleğine erişilmez.
            using (var restoredHost = CreateHost(connectionBuilder.ConnectionString))
            {
                try
                {
                    await restoredHost.StartAsync().WaitAsync(Timeout);
                    var service = restoredHost.Services
                        .GetRequiredService<EngineHostedService>();
                    Assert.True(service.IsReady);

                    var engine = service.Engine;
                    AssertRemainingSell(
                        await engine.GetSnapshotAsync().WaitAsync(Timeout), sell.OrderId);

                    // Aynı anahtarla tekrar gönderim eski sonucu döndürmeli.
                    var retryResult = await engine.SubmitAsync(buy).WaitAsync(Timeout);
                    AssertTrade(retryResult, sell, buy);
                    AssertRemainingSell(
                        await engine.GetSnapshotAsync().WaitAsync(Timeout), sell.OrderId);
                }
                finally
                {
                    await restoredHost.StopAsync().WaitAsync(Timeout);
                }
            }

            await using var verification = new MatchEngineDbContext(options);
            var rows = await verification.OrderCommands.AsNoTracking()
                .OrderBy(row => row.SequenceNumber).ToArrayAsync();

            // Snapshot, kapanış, replay ve tekrar istek yeni komut eklememeli.
            Assert.Equal(new[] { sell.OrderId, buy.OrderId },
                rows.Select(row => row.OrderId));
            Assert.All(rows, row => Assert.False(string.IsNullOrWhiteSpace(row.ResultJson)));
        }
        finally
        {
            gate.Release();
            await using var cleanup = new MatchEngineDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task StopAsync_CancelsDeadlineWaitWithoutDisposingActiveContext()
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");
        var connection = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = $"MatchEngineTest_Shutdown_{Guid.NewGuid():N}"
        };
        var setupOptions = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connection.ConnectionString).Options;
        var gate = new FirstInsertGate();
        var factory = new TrackingContextFactory(new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connection.ConnectionString).AddInterceptors(gate).Options);

        try
        {
            await using (var setup = new MatchEngineDbContext(setupOptions))
            {
                await setup.Database.MigrateAsync();
            }

            var builder = Host.CreateApplicationBuilder();
            builder.Services.AddSingleton<IDbContextFactory<MatchEngineDbContext>>(factory);
            builder.Services.AddSingleton<EngineHostedService>();
            builder.Services.AddHostedService<EngineHostedService>(services =>
                services.GetRequiredService<EngineHostedService>());
            using var host = builder.Build();
            var service = host.Services.GetRequiredService<EngineHostedService>();

            try
            {
                await host.StartAsync().WaitAsync(Timeout);
                var engine = service.Engine;
                var sell = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
                var buy = new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid());
                var sellTask = engine.SubmitAsync(sell);
                await gate.InsertStarted.WaitAsync(Timeout);
                var buyTask = engine.SubmitAsync(buy);

                // Host stopping is signalled before individual hosted services are stopped.
                host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                Assert.False(service.IsReady);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => engine.GetSnapshotAsync());

                using var deadline = new CancellationTokenSource();
                var stopTask = service.StopAsync(deadline.Token);
                Assert.False(stopTask.IsCompleted);
                Assert.False(service.IsReady);

                // Deterministically signal deadline expiry instead of sleeping 30 seconds.
                deadline.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => stopTask.WaitAsync(Timeout));

                Assert.False(engine.Completion.IsCompleted);
                Assert.False(sellTask.IsCompleted);
                Assert.False(buyTask.IsCompleted);
                Assert.NotNull(factory.Context);
                Assert.Equal(0, factory.Context.DisposeCount);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => engine.GetSnapshotAsync());

                // A later StopAsync joins the same drain, not a second disposal operation.
                var laterStop = service.StopAsync(CancellationToken.None);
                Assert.False(laterStop.IsCompleted);
                gate.Release();
                await Task.WhenAll(sellTask, buyTask, laterStop).WaitAsync(Timeout);

                AssertTrade(await buyTask, sell, buy);
                Assert.True(engine.Completion.IsCompletedSuccessfully);
                Assert.False(service.IsReady);
                Assert.Equal(1, factory.Context.DisposeCount);
                await service.StopAsync(CancellationToken.None).WaitAsync(Timeout);
                Assert.Equal(1, factory.Context.DisposeCount);

                await using var verification = new MatchEngineDbContext(setupOptions);
                Assert.Equal(2, await verification.OrderCommands.CountAsync());
                Assert.Equal(2, await verification.OrderCommands.CountAsync(row => row.ResultJson != null));
            }
            finally
            {
                gate.Release();
                await host.StopAsync().WaitAsync(Timeout);
            }
        }
        finally
        {
            gate.Release();
            await using var cleanup = new MatchEngineDbContext(setupOptions);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    private sealed class TrackingContextFactory(DbContextOptions<MatchEngineDbContext> options)
        : IDbContextFactory<MatchEngineDbContext>
    {
        public TrackingContext? Context { get; private set; }

        public MatchEngineDbContext CreateDbContext()
            => Context = new TrackingContext(options);

        public Task<MatchEngineDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private sealed class TrackingContext(DbContextOptions<MatchEngineDbContext> options)
        : MatchEngineDbContext(options)
    {
        private int _disposeCount;
        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public override async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            await base.DisposeAsync();
        }
    }

    private static IHost CreateHost(string connectionString, FirstInsertGate? gate = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDbContextFactory<MatchEngineDbContext>(options =>
        {
            options.UseSqlServer(connectionString);
            if (gate is not null)
            {
                options.AddInterceptors(gate);
            }
        });
        builder.Services.AddSingleton<EngineHostedService>();
        builder.Services.AddHostedService<EngineHostedService>(services =>
            services.GetRequiredService<EngineHostedService>());
        return builder.Build();
    }

    private static void AssertTrade(
        SubmitOrderResult result, SubmitOrderCommand sell, SubmitOrderCommand buy)
    {
        Assert.Equal(buy.OrderId, result.OrderId);
        var trade = Assert.Single(result.Trades);
        Assert.Equal(sell.OrderId, trade.SellOrderId);
        Assert.Equal(buy.OrderId, trade.BuyOrderId);
        Assert.Equal(100, trade.Price);
        Assert.Equal(2, trade.Quantity);
    }

    private static void AssertRemainingSell(OrderBookSnapshot snapshot, Guid sellId)
    {
        Assert.Empty(snapshot.BuyOrders);
        var remaining = Assert.Single(snapshot.SellOrders);
        Assert.Equal(sellId, remaining.Order.Id);
        Assert.Equal(5, remaining.Order.Quantity);
        Assert.Equal(100, remaining.Order.LimitPrice);
        Assert.Equal(3, remaining.RemainingQuantity);
    }

    // Sadece testin ilk INSERT'ünü durdurur; gerçek SQL kaydı yine çalışır.
    private sealed class FirstInsertGate : DbCommandInterceptor
    {
        private readonly TaskCompletionSource<bool> _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _blocked;

        public Task InsertStarted => _started.Task;
        public void Release() => _release.TrySetResult(true);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [OrderCommands]",
                    StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref _blocked, 1, 0) == 0)
            {
                _started.TrySetResult(true);
                await _release.Task.WaitAsync(Timeout, cancellationToken);
            }

            return result;
        }
    }
}
