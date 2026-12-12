using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Tests;

public class PoisonCommandSqlTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly DbContextOptions<MatchEngineDbContext> _options;

    public PoisonCommandSqlTests()
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");
        var connection = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = $"MatchEngineTest_Poison_{Guid.NewGuid():N}"
        };
        _options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connection.ConnectionString).Options;
    }

    public async Task InitializeAsync()
    {
        try
        {
            await using var context = new MatchEngineDbContext(_options);
            await context.Database.MigrateAsync();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await using var context = new MatchEngineDbContext(_options);
        await context.Database.EnsureDeletedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateActiveId_IsNotJournaledAndSqlRestartSucceeds(bool keyed)
    {
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell,
            keyed ? Guid.NewGuid() : null);
        await using (var context = new MatchEngineDbContext(_options))
        {
            var book = new OrderBook();
            var processor = new OrderCommandProcessor(new SqlOrderCommandStore(context), book);
            await processor.SubmitAsync(original);
            await Assert.ThrowsAsync<ArgumentException>(() => processor.SubmitAsync(
                new SubmitOrderCommand(original.OrderId, 2, 100, OrderSide.Buy,
                    keyed ? Guid.NewGuid() : null)));
            Assert.False(processor.RequiresRecovery);
            Assert.Equal(1, await context.OrderCommands.CountAsync());
            Assert.Equal(5, Assert.Single(book.GetSellOrders()).RemainingQuantity);
            Assert.Empty(book.GetBuyOrders());

            await processor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
            Assert.False(processor.RequiresRecovery);
        }

        await using var restartedContext = new MatchEngineDbContext(_options);
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(restartedContext), batchSize: 1);
        try
        {
            var snapshot = await engine.GetSnapshotAsync().WaitAsync(Timeout);
            var remaining = Assert.Single(snapshot.SellOrders);
            Assert.Equal(original.OrderId, remaining.Order.Id);
            Assert.Equal(4, remaining.RemainingQuantity);
            Assert.Empty(snapshot.BuyOrders);
            if (keyed)
            {
                // The original order is still active; both retry candidate identities are valid.
                foreach (var id in new[] { original.OrderId, Guid.NewGuid() })
                {
                    var retry = await engine.SubmitAsync(original with { OrderId = id }).WaitAsync(Timeout);
                    Assert.Equal(original.OrderId, retry.OrderId);
                    Assert.Empty(retry.Trades);
                }
                var conflict = original with { Quantity = 6 };
                await Assert.ThrowsAsync<IdempotencyConflictException>(() => engine.SubmitAsync(conflict));
                Assert.False(engine.Completion.IsCompleted);
            }
            Assert.Equal(2, await restartedContext.OrderCommands.CountAsync());
        }
        finally
        {
            await engine.StopAsync().WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task InvalidValuesAndEmptyCancel_LeaveJournalAndBookUnchanged()
    {
        await using var context = new MatchEngineDbContext(_options);
        var book = new OrderBook();
        var store = new SqlOrderCommandStore(context);
        var processor = new OrderCommandProcessor(store, book);
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell);
        await processor.SubmitAsync(original);
        foreach (var kind in new[] { "empty_id", "zero_quantity", "negative_quantity", "zero_price",
                     "negative_price", "negative_side", "unknown_side" })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() =>
                processor.SubmitAsync(PoisonCommandProcessorTests.InvalidSubmit(kind)));
            Assert.False(processor.RequiresRecovery);
            Assert.Equal(1, await context.OrderCommands.CountAsync());
            Assert.Equal(5, Assert.Single(book.GetSellOrders()).RemainingQuantity);
        }
        await Assert.ThrowsAsync<ArgumentException>(() => processor.CancelAsync(new CancelOrderCommand(Guid.Empty)));
        Assert.False(processor.RequiresRecovery);
        Assert.Equal(1, await context.OrderCommands.CountAsync());
        Assert.False(await processor.CancelAsync(new CancelOrderCommand(Guid.NewGuid())));
        Assert.Equal(5, Assert.Single(book.GetSellOrders()).RemainingQuantity);
        await processor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy));
        Assert.Equal(3, await context.OrderCommands.CountAsync());

        await using var recoveredContext = new MatchEngineDbContext(_options);
        var recovered = await new OrderBookRecovery(new SqlOrderCommandStore(recoveredContext)).RestoreAsync(1);
        Assert.Equal(3, Assert.Single(recovered.GetSellOrders()).RemainingQuantity);
        Assert.Empty(recovered.GetBuyOrders());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusingAnInactiveId_RemainsValidInSqlHistory(bool filled)
    {
        await using var context = new MatchEngineDbContext(_options);
        var processor = new OrderCommandProcessor(new SqlOrderCommandStore(context), new OrderBook());
        var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell);
        await processor.SubmitAsync(original);
        if (filled)
            await processor.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
        else
            Assert.True(await processor.CancelAsync(new CancelOrderCommand(original.OrderId)));
        await processor.SubmitAsync(original with { IdempotencyKey = Guid.NewGuid() });
        Assert.False(processor.RequiresRecovery);

        await using var restart = new MatchEngineDbContext(_options);
        var recovered = await new OrderBookRecovery(new SqlOrderCommandStore(restart)).RestoreAsync(1);
        var remaining = Assert.Single(recovered.GetSellOrders());
        Assert.Equal(original.OrderId, remaining.Order.Id);
        Assert.Equal(5, remaining.RemainingQuantity);
        Assert.Equal(3, await restart.OrderCommands.CountAsync());
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("empty_id")]
    [InlineData("empty_cancel")]
    [InlineData("zero_quantity")]
    [InlineData("negative_quantity")]
    [InlineData("zero_price")]
    [InlineData("negative_price")]
    [InlineData("negative_side")]
    [InlineData("unknown_side")]
    public async Task ExistingPoisonHistory_StopsAtItsSequenceWithoutDeletingOrSkipping(string kind)
    {
        await using (var writer = new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(writer);
            var original = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell);
            await store.AppendAsync(original);
            // Intentionally bypass the processor to model legacy corrupt journal data.
            OrderCommand poison = kind switch
            {
                "duplicate" => original with { Side = OrderSide.Buy },
                "empty_cancel" => new CancelOrderCommand(Guid.Empty),
                _ => PoisonCommandProcessorTests.InvalidSubmit(kind) with { IdempotencyKey = null }
            };
            await store.AppendAsync(poison);
            await store.AppendAsync(new CancelOrderCommand(original.OrderId));
        }

        await using var reader = new MatchEngineDbContext(_options);
        var before = await reader.OrderCommands.AsNoTracking().OrderBy(row => row.SequenceNumber).ToArrayAsync();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OrderEngine.StartAsync(new SqlOrderCommandStore(reader), batchSize: 1));
        Assert.Contains($"sequence {before[1].SequenceNumber}", failure.Message);
        Assert.IsAssignableFrom<ArgumentException>(failure.InnerException);
        var after = await reader.OrderCommands.AsNoTracking().OrderBy(row => row.SequenceNumber).ToArrayAsync();
        Assert.Equal(before.Select(row => row.SequenceNumber), after.Select(row => row.SequenceNumber));
        Assert.Equal(before.Select(row => row.OrderId), after.Select(row => row.OrderId));
        Assert.All(after, row => Assert.Null(row.ResultJson));
        Assert.Equal(3, after.Length);
    }

    [Fact]
    public async Task RealSqlAppendFailure_StillStopsTheEngine()
    {
        await using var context = new MatchEngineDbContext(_options);
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(context));
        try
        {
            // Only this fixture's generated database is modified.
            await using (var fault = new MatchEngineDbContext(_options))
                await fault.Database.ExecuteSqlRawAsync("DROP TABLE [OrderCommands]");
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => engine.SubmitAsync(
                new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy)).WaitAsync(Timeout));
            Assert.Equal(208, Assert.IsType<SqlException>(error.InnerException).Number);
            await Assert.ThrowsAsync<DbUpdateException>(() => engine.Completion.WaitAsync(Timeout));
            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.GetSnapshotAsync());
        }
        finally
        {
            try { await engine.StopAsync().WaitAsync(Timeout); }
            catch (DbUpdateException) { /* The asserted consumer failure is observed again on stop. */ }
        }
    }

    [Fact]
    public async Task RealSqlResultFailure_RequiresRecoveryAndLeavesARepairableValidCommand()
    {
        var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        await using (var context = new MatchEngineDbContext(_options))
        {
            await context.Database.ExecuteSqlRawAsync(
                "ALTER TABLE [OrderCommands] ADD CONSTRAINT [CK_PoisonTest_Results] CHECK ([ResultJson] IS NULL)");
            var processor = new OrderCommandProcessor(new SqlOrderCommandStore(context), new OrderBook());
            var error = await Assert.ThrowsAsync<SqlException>(() => processor.SubmitAsync(command));
            Assert.Equal(547, error.Number);
            Assert.True(processor.RequiresRecovery);
            Assert.Null((await context.OrderCommands.AsNoTracking().SingleAsync()).ResultJson);
            await Assert.ThrowsAsync<InvalidOperationException>(() => processor.SubmitAsync(command));
            await context.Database.ExecuteSqlRawAsync(
                "ALTER TABLE [OrderCommands] DROP CONSTRAINT [CK_PoisonTest_Results]");
        }

        await using var restart = new MatchEngineDbContext(_options);
        var store = new SqlOrderCommandStore(restart);
        var restored = await new OrderBookRecovery(store).RestoreAsync(1);
        Assert.Equal(5, Assert.Single(restored.GetSellOrders()).RemainingQuantity);
        Assert.NotNull(await store.FindSubmitResultByIdempotencyKeyAsync(command.IdempotencyKey!.Value));
        Assert.Equal(1, await restart.OrderCommands.CountAsync());
    }
}
