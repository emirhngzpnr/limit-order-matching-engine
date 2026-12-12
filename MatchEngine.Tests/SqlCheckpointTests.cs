using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MatchEngine.Persistence;
using MatchEngine.Persistence.Serialization;
using MatchEngine.Runtime;
using MatchEngine.Tests.Properties;
using MatchEngine.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Tests;

public class SqlCheckpointTests : IAsyncLifetime
{
    private readonly DbContextOptions<MatchEngineDbContext> _options;
    public SqlCheckpointTests()
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("Set MATCHENGINE_SQL_CONNECTION.");
        var connection = new SqlConnectionStringBuilder(configured)
        { InitialCatalog = $"MatchEngineTest_Checkpoint_{Guid.NewGuid():N}" };
        _options = new DbContextOptionsBuilder<MatchEngineDbContext>().UseSqlServer(connection.ConnectionString).Options;
    }
    public async Task InitializeAsync()
    {
        await using var context = new MatchEngineDbContext(_options);
        await context.Database.MigrateAsync();
    }
    public async Task DisposeAsync()
    {
        await using var context = new MatchEngineDbContext(_options);
        await context.Database.EnsureDeletedAsync();
    }

    [Fact]
    public async Task CheckpointAndTail_EqualFullReplayAndPreserveOldRetryResults()
    {
        var first = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
        var second = new SubmitOrderCommand(Guid.NewGuid(), 4, 100, OrderSide.Sell);
        var buy = new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid());
        var cancelled = new SubmitOrderCommand(Guid.NewGuid(), 1, 110, OrderSide.Sell);
        await using (var context = new MatchEngineDbContext(_options))
        {
            var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(context), checkpointEveryCommands: 3);
            try
            {
                await engine.SubmitAsync(first);
                await engine.SubmitAsync(second);
                await engine.SubmitAsync(buy); // Checkpoint contains first=3, second=4, in FIFO order.
                await engine.SubmitAsync(cancelled);
                await engine.CancelAsync(new CancelOrderCommand(cancelled.OrderId));
            }
            finally { await engine.StopAsync(); }
        }
        await using var fullContext = new MatchEngineDbContext(_options);
        var fullStore = new SqlOrderCommandStore(fullContext);
        RecoveredOrderBook full;
        await using (await fullStore.AcquireOwnershipAsync())
        {
            full = await new OrderBookRecovery(fullStore).RestoreStateAsync(batchSize: 1, useCheckpoints: false);
            Assert.Equal(5, full.Statistics.CommandsReplayed);
        }
        await using var restartContext = new MatchEngineDbContext(_options);
        var restarted = await OrderEngine.StartAsync(new SqlOrderCommandStore(restartContext), batchSize: 1);
        try
        {
            Assert.Equal("checkpoint", restarted.Recovery.Mode);
            Assert.Equal(3, restarted.Recovery.CheckpointSequenceNumber);
            Assert.Equal(2, restarted.Recovery.CommandsReplayed);
            var snapshot = await restarted.GetSnapshotAsync();
            Assert.Equal(new[] { first.OrderId, second.OrderId }, snapshot.SellOrders.Select(row => row.Order.Id));
            Assert.Equal(new[] { 3, 4 }, snapshot.SellOrders.Select(row => row.RemainingQuantity));
            Assert.DoesNotContain(snapshot.SellOrders, row => row.Order.Id == cancelled.OrderId);
            Assert.Equal(full.Book.GetSellOrders().Select(OrderValue.From), snapshot.SellOrders.Select(OrderValue.From));
            var retry = await restarted.SubmitAsync(buy with { OrderId = Guid.NewGuid() });
            Assert.Equal(buy.OrderId, retry.OrderId);
            var oldTrade = Assert.Single(retry.Trades);
            Assert.Equal(first.OrderId, oldTrade.SellOrderId);
            Assert.Equal(2, oldTrade.Quantity);
            Assert.Equal(5, await restartContext.OrderCommands.CountAsync());
            var following = await restarted.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
            Assert.Equal(new[] { first.OrderId, second.OrderId }, following.Trades.Select(trade => trade.SellOrderId));
            Assert.Equal(new[] { 3, 2 }, following.Trades.Select(trade => trade.Quantity));
        }
        finally { await restarted.StopAsync(); }
    }

    [Theory]
    [InlineData("json")]
    [InlineData("version")]
    [InlineData("hash")]
    [InlineData("state")]
    [InlineData("future_boundary")]
    public async Task InvalidLatestCheckpoint_FallsBackToOlderValidState(string corruption)
    {
        await SeedTwoCheckpoints();
        await using (var context = new MatchEngineDbContext(_options))
        {
            var row = await context.OrderBookCheckpoints.OrderByDescending(cp => cp.Id).FirstAsync();
            var id = row.Id;
            if (corruption == "version")
                await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE OrderBookCheckpoints SET FormatVersion=999 WHERE Id={id}");
            else if (corruption == "json")
                await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE OrderBookCheckpoints SET PayloadJson={"{"} WHERE Id={id}");
            else if (corruption == "hash")
                await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE OrderBookCheckpoints SET PayloadHash={new byte[32]} WHERE Id={id}");
            else
            {
                var cp = JsonSerializer.Deserialize<OrderBookCheckpoint>(row.PayloadJson)!;
                cp = corruption == "state" ? cp with { SellOrders = [cp.SellOrders[0] with { RemainingQuantity = 0 }] }
                    : cp with { LastAppliedSequenceNumber = 999999 };
                var json = JsonSerializer.Serialize(cp);
                var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
                await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE OrderBookCheckpoints SET PayloadJson={json}, PayloadHash={hash}, SequenceNumber={cp.LastAppliedSequenceNumber} WHERE Id={id}");
            }
        }
        await using var restart = new MatchEngineDbContext(_options);
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(restart));
        try
        {
            Assert.Equal("checkpoint", engine.Recovery.Mode);
            Assert.Equal(1, engine.Recovery.CheckpointSequenceNumber);
            Assert.Equal(1, engine.Recovery.RejectedCheckpoints);
            Assert.Equal(1, engine.Recovery.CommandsReplayed);
            Assert.Equal(3, Assert.Single((await engine.GetSnapshotAsync()).SellOrders).RemainingQuantity);
            Assert.Equal(2, await restart.OrderBookCheckpoints.CountAsync());
            Assert.Equal(2, await restart.OrderCommands.CountAsync());
        }
        finally { await engine.StopAsync(); }
    }

    [Fact]
    public async Task AllCheckpointsCorrupt_UsesFullReplayWithoutDeletingAnything()
    {
        await SeedTwoCheckpoints();
        await using (var corrupt = new MatchEngineDbContext(_options))
            await corrupt.Database.ExecuteSqlRawAsync("UPDATE OrderBookCheckpoints SET FormatVersion=999");
        await using var context = new MatchEngineDbContext(_options);
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(context));
        try
        {
            Assert.Equal("full", engine.Recovery.Mode);
            Assert.Equal(2, engine.Recovery.RejectedCheckpoints);
            Assert.Equal(2, engine.Recovery.CommandsReplayed);
            Assert.Equal(3, Assert.Single((await engine.GetSnapshotAsync()).SellOrders).RemainingQuantity);
            Assert.Equal(2, await context.OrderBookCheckpoints.CountAsync());
        }
        finally { await engine.StopAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingResultBehindCheckpoint_RejectsBoundaryAndRepairsBeforeReady(bool allMissing)
    {
        await SeedTwoCheckpoints();
        await using (var corrupt = new MatchEngineDbContext(_options))
            await corrupt.Database.ExecuteSqlRawAsync(allMissing
                ? "UPDATE OrderCommands SET ResultJson=NULL"
                : "UPDATE OrderCommands SET ResultJson=NULL WHERE SequenceNumber=2");
        await using var context = new MatchEngineDbContext(_options);
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(context));
        try
        {
            Assert.Equal(allMissing ? "full" : "checkpoint", engine.Recovery.Mode);
            Assert.Equal(allMissing ? 0 : 1, engine.Recovery.CheckpointSequenceNumber);
            Assert.Equal(2, await context.OrderCommands.CountAsync(row => row.ResultJson != null));
            Assert.Equal(3, Assert.Single((await engine.GetSnapshotAsync()).SellOrders).RemainingQuantity);
        }
        finally { await engine.StopAsync(); }
    }

    [Fact]
    public async Task CannotSaveCheckpointAcrossAnUnresolvedIdempotencyResult()
    {
        await using var context = new MatchEngineDbContext(_options);
        var store = new SqlOrderCommandStore(context);
        await using (await store.AcquireOwnershipAsync())
        {
            var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid());
            var sequence = await store.AppendSequencedAsync(command);
            var book = OrderReplay.Replay([command]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveCheckpointAsync(
                book.ExportCheckpoint(sequence, DateTimeOffset.UtcNow)));
            Assert.Empty(await context.OrderBookCheckpoints.ToArrayAsync());
        }
        await using var recoveredContext = new MatchEngineDbContext(_options);
        var recovered = await OrderEngine.StartAsync(new SqlOrderCommandStore(recoveredContext));
        try { Assert.Equal(1, await recoveredContext.OrderCommands.CountAsync(row => row.ResultJson != null)); }
        finally { await recovered.StopAsync(); }
    }

    [Fact]
    public async Task RolledBackIdentityGap_UsesTheActualCommittedAppendSequence()
    {
        long gap;
        await using (var context = new MatchEngineDbContext(_options))
        {
            await using var tx = await context.Database.BeginTransactionAsync();
            gap = await new SqlOrderCommandStore(context).AppendSequencedAsync(new CancelOrderCommand(Guid.NewGuid()));
            await tx.RollbackAsync();
        }
        await using var writer = new MatchEngineDbContext(_options);
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(writer), checkpointEveryCommands: 1);
        try
        {
            await engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
            var journalSequence = await writer.OrderCommands.Select(row => row.SequenceNumber).SingleAsync();
            Assert.True(journalSequence > gap);
            Assert.Equal(journalSequence, await writer.OrderBookCheckpoints.Select(cp => cp.SequenceNumber).SingleAsync());
        }
        finally { await engine.StopAsync(); }
    }

    private async Task SeedTwoCheckpoints()
    {
        await using var context = new MatchEngineDbContext(_options);
        var engine = await OrderEngine.StartAsync(new SqlOrderCommandStore(context), checkpointEveryCommands: 1);
        try
        {
            await engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Sell, Guid.NewGuid()));
            await engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy, Guid.NewGuid()));
            Assert.Equal(2, await context.OrderBookCheckpoints.CountAsync());
        }
        finally { await engine.StopAsync(); }
    }

    [Fact]
    public async Task Api_ExportsItsInitialRecoveryDurationBeforeAnyOrderRequest()
    {
        await using var settings = new MatchEngineDbContext(_options);
        await using var factory = new OrdersApiFactory(settings.Database.GetConnectionString()!);
        using var client = factory.CreateClient();
        var metrics = await client.GetStringAsync("/metrics");
        Assert.Contains("matchengine_recovery_duration_seconds_count", metrics);
        Assert.Contains("mode=\"full\"", metrics);
        Assert.Contains("outcome=\"success\"", metrics);
    }
}
