using MatchEngine.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

public class OrderCommandIdempotencyTests : IAsyncLifetime
{
    private readonly DbContextOptions<MatchEngineDbContext> _options;

    public OrderCommandIdempotencyTests()
    {
        var connectionString =
            Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException(
                "MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");

        var connectionBuilder = new SqlConnectionStringBuilder(
            connectionString)
        {
            InitialCatalog =
                $"MatchEngineTest_Idempotency_{Guid.NewGuid():N}"
        };

        _options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connectionBuilder.ConnectionString)
            .Options;
    }

    public async Task InitializeAsync()
    {
        try
        {
            await using var context =
                new MatchEngineDbContext(_options);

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
        await using var context =
            new MatchEngineDbContext(_options);

        await context.Database.EnsureDeletedAsync();
    }

    [Fact]
    public async Task AppendAsync_PreservesIdempotencyKeyWhenReadBack()
    {
        var key = Guid.NewGuid();

        var command = new SubmitOrderCommand(
            Guid.NewGuid(),
            5,
            100,
            OrderSide.Buy,
            key);

        await using (var writeContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(writeContext);

            await store.AppendAsync(command);
        }

        await using var readContext =
            new MatchEngineDbContext(_options);

        var readStore = new SqlOrderCommandStore(readContext);

        var batch = await readStore.ReadBatchAsync(0, 10);

        var saved = Assert.Single(batch);

        var restoredCommand = Assert.IsType<SubmitOrderCommand>(
            saved.Command);

        Assert.Equal(key, restoredCommand.IdempotencyKey);
        Assert.Equal(command, restoredCommand);
    }

    [Fact]
    public async Task AppendAsync_RejectsDuplicateIdempotencyKey()
    {
        var key = Guid.NewGuid();
        var firstOrderId = Guid.NewGuid();

        var firstCommand = new SubmitOrderCommand(
            firstOrderId,
            5,
            100,
            OrderSide.Buy,
            key);

        var duplicateCommand = new SubmitOrderCommand(
            Guid.NewGuid(),
            5,
            100,
            OrderSide.Buy,
            key);

        await using (var firstContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(firstContext);

            await store.AppendAsync(firstCommand);
        }

        await using (var duplicateContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(duplicateContext);

            var exception = await Assert.ThrowsAsync<DbUpdateException>(
                () => store.AppendAsync(duplicateCommand));

            var sqlException = Assert.IsType<SqlException>(
                exception.InnerException);

            Assert.Contains(
                sqlException.Number,
                new[] { 2601, 2627 });
        }

        await using var verificationContext =
            new MatchEngineDbContext(_options);

        var saved = await verificationContext.OrderCommands
            .AsNoTracking()
            .SingleAsync();

        Assert.Equal(key, saved.IdempotencyKey);
        Assert.Equal(firstOrderId, saved.OrderId);
    }

    [Fact]
    public async Task FindSubmitByIdempotencyKeyAsync_ReturnsOriginalCommand()
    {
        var key = Guid.NewGuid();

        var command = new SubmitOrderCommand(
            Guid.NewGuid(),
            5,
            100,
            OrderSide.Buy,
            key);

        await using (var writeContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(writeContext);

            await store.AppendAsync(command);
        }

        await using var readContext =
            new MatchEngineDbContext(_options);

        var readStore = new SqlOrderCommandStore(readContext);

        var found = await readStore.FindSubmitByIdempotencyKeyAsync(key);

        Assert.NotNull(found);
        Assert.Equal(command, found);
    }

    [Fact]
    public async Task FindSubmitByIdempotencyKeyAsync_ReturnsNullForUnknownKey()
    {
        await using var context =
            new MatchEngineDbContext(_options);

        var store = new SqlOrderCommandStore(context);

        var found = await store.FindSubmitByIdempotencyKeyAsync(
            Guid.NewGuid());

        Assert.Null(found);
    }

    [Fact]
    public async Task SaveSubmitResultAsync_PreservesResultWhenReadBack()
    {
        var key = Guid.NewGuid();
        var buyId = Guid.NewGuid();
        var sellId = Guid.NewGuid();

        var command = new SubmitOrderCommand(
            buyId, 5, 100, OrderSide.Buy, key);

        var result = new SubmitOrderResult(
            buyId,
            new[]
            {
            new Trade(
                price: 100,
                quantity: 2,
                sellOrderId: sellId,
                buyOrderId: buyId)
            });

        await using (var writeContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(writeContext);

            await store.AppendAsync(command);
            await store.SaveSubmitResultAsync(key, result);
        }

        await using var readContext =
            new MatchEngineDbContext(_options);

        var readStore = new SqlOrderCommandStore(readContext);

        var restored = await readStore
            .FindSubmitResultByIdempotencyKeyAsync(key);

        Assert.NotNull(restored);
        Assert.Equal(buyId, restored.OrderId);

        var trade = Assert.Single(restored.Trades);

        Assert.Equal(100, trade.Price);
        Assert.Equal(2, trade.Quantity);
        Assert.Equal(sellId, trade.SellOrderId);
        Assert.Equal(buyId, trade.BuyOrderId);

        // Sonuç kaydetmek yeni bir komut satırı oluşturmamalı.
        Assert.Equal(1, await readContext.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task SaveSubmitResultAsync_DoesNotOverwriteExistingResult()
    {
        var key = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        var command = new SubmitOrderCommand(
            orderId, 5, 100, OrderSide.Buy, key);

        var originalResult = new SubmitOrderResult(
            orderId,
            Array.Empty<Trade>());

        var replacementResult = new SubmitOrderResult(
            orderId,
            new[]
            {
            new Trade(
                price: 100,
                quantity: 1,
                sellOrderId: Guid.NewGuid(),
                buyOrderId: orderId)
            });

        await using (var writeContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(writeContext);

            await store.AppendAsync(command);

            await store.SaveSubmitResultAsync(key, originalResult);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveSubmitResultAsync(
                    key, replacementResult));
        }

        await using var readContext =
            new MatchEngineDbContext(_options);

        var readStore = new SqlOrderCommandStore(readContext);

        var restored = await readStore
            .FindSubmitResultByIdempotencyKeyAsync(key);

        Assert.NotNull(restored);
        Assert.Equal(orderId, restored.OrderId);

        // İlk kaydedilen sonuç korunmuş olmalı.
        Assert.Empty(restored.Trades);
    }

    [Fact]
    public async Task SaveSubmitResultAsync_RejectsMismatchedOrderId()
    {
        var key = Guid.NewGuid();
        var originalOrderId = Guid.NewGuid();

        var command = new SubmitOrderCommand(
            originalOrderId, 5, 100, OrderSide.Buy, key);

        var wrongResult = new SubmitOrderResult(
            Guid.NewGuid(),
            Array.Empty<Trade>());

        await using (var writeContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(writeContext);

            await store.AppendAsync(command);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveSubmitResultAsync(key, wrongResult));
        }

        await using var readContext =
            new MatchEngineDbContext(_options);

        var readStore = new SqlOrderCommandStore(readContext);

        var result = await readStore
            .FindSubmitResultByIdempotencyKeyAsync(key);

        Assert.Null(result);

        var savedCommand = await readStore
            .FindSubmitByIdempotencyKeyAsync(key);

        Assert.NotNull(savedCommand);
        Assert.Equal(originalOrderId, savedCommand.OrderId);
    }

    [Fact]
    public async Task SubmitAsync_ReturnsOriginalResultWithoutApplyingRetry()
    {
        await using var context =
            new MatchEngineDbContext(_options);

        var store = new SqlOrderCommandStore(context);
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var sellId = Guid.NewGuid();
        var firstBuyId = Guid.NewGuid();
        var retryBuyId = Guid.NewGuid();
        var key = Guid.NewGuid();

        await processor.SubmitAsync(
            new SubmitOrderCommand(
                sellId, 5, 100, OrderSide.Sell));

        var firstResult = await processor.SubmitAsync(
            new SubmitOrderCommand(
                firstBuyId, 2, 100, OrderSide.Buy, key));

        var retryResult = await processor.SubmitAsync(
            new SubmitOrderCommand(
                retryBuyId, 2, 100, OrderSide.Buy, key));

        // Tekrar isteğine yeni kimlik değil, ilk kimlik dönmeli.
        Assert.Equal(firstBuyId, firstResult.OrderId);
        Assert.Equal(firstBuyId, retryResult.OrderId);
        Assert.NotEqual(retryBuyId, retryResult.OrderId);

        var firstTrade = Assert.Single(firstResult.Trades);
        var retryTrade = Assert.Single(retryResult.Trades);

        Assert.Equal(2, firstTrade.Quantity);
        Assert.Equal(100, firstTrade.Price);
        Assert.Equal(sellId, firstTrade.SellOrderId);
        Assert.Equal(firstBuyId, firstTrade.BuyOrderId);

        Assert.Equal(firstTrade.Quantity, retryTrade.Quantity);
        Assert.Equal(firstTrade.Price, retryTrade.Price);
        Assert.Equal(firstTrade.SellOrderId, retryTrade.SellOrderId);
        Assert.Equal(firstTrade.BuyOrderId, retryTrade.BuyOrderId);

        // Tekrar uygulanmış olsaydı satıştan yalnızca bir adet kalırdı.
        var waitingSell = Assert.Single(book.GetSellOrders());

        Assert.Equal(sellId, waitingSell.Order.Id);
        Assert.Equal(3, waitingSell.RemainingQuantity);
        Assert.Empty(book.GetBuyOrders());

        // Satış ve ilk alış: toplam iki komut.
        Assert.Equal(2, await context.OrderCommands.CountAsync());

        Assert.False(processor.RequiresRecovery);
    }

    [Theory]
    [InlineData(3, 100, OrderSide.Buy)]
    [InlineData(2, 101, OrderSide.Buy)]
    [InlineData(2, 100, OrderSide.Sell)]
    public async Task SubmitAsync_RejectsConflictingPayloadWithoutStoppingProcessor(
    int quantity,
    int limitPrice,
    OrderSide side)
    {
        await using var context =
            new MatchEngineDbContext(_options);

        var store = new SqlOrderCommandStore(context);
        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        var sellId = Guid.NewGuid();
        var key = Guid.NewGuid();

        await processor.SubmitAsync(
            new SubmitOrderCommand(
                sellId, 5, 100, OrderSide.Sell));

        await processor.SubmitAsync(
            new SubmitOrderCommand(
                Guid.NewGuid(), 2, 100, OrderSide.Buy, key));

        var exception =
            await Assert.ThrowsAsync<IdempotencyConflictException>(
                () => processor.SubmitAsync(
                    new SubmitOrderCommand(
                        Guid.NewGuid(),
                        quantity,
                        limitPrice,
                        side,
                        key)));

        Assert.Equal(key, exception.IdempotencyKey);

        Assert.False(processor.RequiresRecovery);

        var waitingSell = Assert.Single(book.GetSellOrders());

        Assert.Equal(3, waitingSell.RemainingQuantity);
        Assert.Empty(book.GetBuyOrders());

        Assert.Equal(2, await context.OrderCommands.CountAsync());

        // Çakışma, sonraki geçerli istekleri engellememeli.
        var nextResult = await processor.SubmitAsync(
            new SubmitOrderCommand(
                Guid.NewGuid(), 1, 100, OrderSide.Buy));

        var nextTrade = Assert.Single(nextResult.Trades);

        Assert.Equal(1, nextTrade.Quantity);

        var remainingSell = Assert.Single(book.GetSellOrders());

        Assert.Equal(2, remainingSell.RemainingQuantity);
    }


    [Fact]
    public async Task SubmitAsync_RequiresRecoveryWhenStoredResultIsMissing()
    {
        await using var context =
            new MatchEngineDbContext(_options);

        var store = new SqlOrderCommandStore(context);

        var key = Guid.NewGuid();
        var originalOrderId = Guid.NewGuid();

        // Komut kaydedilmiş ama henüz sonucu yazılmamış.
        await store.AppendAsync(
            new SubmitOrderCommand(
                originalOrderId, 2, 100, OrderSide.Buy, key));

        var book = new OrderBook();
        var processor = new OrderCommandProcessor(store, book);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.SubmitAsync(
                new SubmitOrderCommand(
                    Guid.NewGuid(), 2, 100, OrderSide.Buy, key)));

        Assert.True(processor.RequiresRecovery);

        Assert.Empty(book.GetBuyOrders());
        Assert.Empty(book.GetSellOrders());

        Assert.Equal(1, await context.OrderCommands.CountAsync());

        // Kurtarma yapılmadan başka komut da kabul edilmemeli.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => processor.SubmitAsync(
                new SubmitOrderCommand(
                    Guid.NewGuid(), 1, 100, OrderSide.Sell)));

        Assert.Equal(1, await context.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task RestoreAsync_RepairsMissingResultAndMakesRetrySafe()
    {
        var sellId = Guid.NewGuid();
        var buyId = Guid.NewGuid();
        var key = Guid.NewGuid();

        // Komutlar kayıtlı, fakat alışın sonucu eksik.
        await using (var writeContext =
            new MatchEngineDbContext(_options))
        {
            var store = new SqlOrderCommandStore(writeContext);

            await store.AppendAsync(
                new SubmitOrderCommand(
                    sellId, 5, 100, OrderSide.Sell));

            await store.AppendAsync(
                new SubmitOrderCommand(
                    buyId, 2, 100, OrderSide.Buy, key));
        }

        await using var recoveryContext =
            new MatchEngineDbContext(_options);

        var recoveryStore = new SqlOrderCommandStore(recoveryContext);

        var missingResult = await recoveryStore
            .FindSubmitResultByIdempotencyKeyAsync(key);

        Assert.Null(missingResult);

        var recovery = new OrderBookRecovery(recoveryStore);

        var restoredBook = await recovery.RestoreAsync(batchSize: 1);

        // Defter doğru duruma gelmeli.
        var waitingSell = Assert.Single(restoredBook.GetSellOrders());

        Assert.Equal(sellId, waitingSell.Order.Id);
        Assert.Equal(3, waitingSell.RemainingQuantity);
        Assert.Empty(restoredBook.GetBuyOrders());

        // Recovery eksik sonucu SQL'e yazmış olmalı.
        var repairedResult = await recoveryStore
            .FindSubmitResultByIdempotencyKeyAsync(key);

        Assert.NotNull(repairedResult);
        Assert.Equal(buyId, repairedResult.OrderId);

        var repairedTrade = Assert.Single(repairedResult.Trades);

        Assert.Equal(100, repairedTrade.Price);
        Assert.Equal(2, repairedTrade.Quantity);
        Assert.Equal(sellId, repairedTrade.SellOrderId);
        Assert.Equal(buyId, repairedTrade.BuyOrderId);

        // Bir kez daha recovery çalıştırılabilmeli.
        // Artık kayıtlı olan sonuç tekrar yazılmamalı.
        var secondBook = await recovery.RestoreAsync(batchSize: 1);

        var processor = new OrderCommandProcessor(
            recoveryStore,
            secondBook);

        var retryOrderId = Guid.NewGuid();

        var retryResult = await processor.SubmitAsync(
            new SubmitOrderCommand(
                retryOrderId, 2, 100, OrderSide.Buy, key));

        // Yeni kimlik yerine ilk emrin sonucu dönmeli.
        Assert.Equal(buyId, retryResult.OrderId);
        Assert.NotEqual(retryOrderId, retryResult.OrderId);

        var retryTrade = Assert.Single(retryResult.Trades);

        Assert.Equal(repairedTrade.Price, retryTrade.Price);
        Assert.Equal(repairedTrade.Quantity, retryTrade.Quantity);
        Assert.Equal(repairedTrade.SellOrderId, retryTrade.SellOrderId);
        Assert.Equal(repairedTrade.BuyOrderId, retryTrade.BuyOrderId);

        // Tekrar isteği ikinci kez eşleşme oluşturmamalı.
        var remainingSell = Assert.Single(secondBook.GetSellOrders());

        Assert.Equal(3, remainingSell.RemainingQuantity);
        Assert.Empty(secondBook.GetBuyOrders());

        Assert.Equal(
            2,
            await recoveryContext.OrderCommands.CountAsync());

        Assert.False(processor.RequiresRecovery);
    }

    [Fact]
    public async Task Engine_ProcessesConcurrentRetriesOnlyOnce()
    {
        await using var context =
            new MatchEngineDbContext(_options);

        var store = new SqlOrderCommandStore(context);

        var sellId = Guid.NewGuid();
        var key = Guid.NewGuid();

        // Motor açılınca geri yüklenecek satış.
        await store.AppendAsync(
            new SubmitOrderCommand(
                sellId, 5, 100, OrderSide.Sell));

        var engine = await OrderEngine.StartAsync(
            store,
            capacity: 4,
            batchSize: 1,
            // This test checks retry serialization, not the production admission budget.
            admissionTimeout: TimeSpan.FromSeconds(10));

        try
        {
            // Aynı talep, fakat her denemede farklı üretilmiş emir kimliği.
            var commands = Enumerable.Range(0, 10)
                .Select(_ => new SubmitOrderCommand(
                    Guid.NewGuid(),
                    2,
                    100,
                    OrderSide.Buy,
                    key))
                .ToArray();

            var start = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var tasks = commands
                .Select(command => Task.Run(async () =>
                {
                    await start.Task;

                    return await engine.SubmitAsync(command);
                }))
                .ToArray();

            start.SetResult(true);

            var results = await Task.WhenAll(tasks)
                .WaitAsync(TimeSpan.FromSeconds(10));

            // Bütün sonuçlar tek bir emir kimliğini taşımalı.
            var originalOrderId = Assert.Single(
                results.Select(result => result.OrderId).Distinct());

            Assert.Contains(
                originalOrderId,
                commands.Select(command => command.OrderId));

            Assert.All(results, result =>
            {
                Assert.Equal(originalOrderId, result.OrderId);

                var trade = Assert.Single(result.Trades);

                Assert.Equal(100, trade.Price);
                Assert.Equal(2, trade.Quantity);
                Assert.Equal(sellId, trade.SellOrderId);
                Assert.Equal(originalOrderId, trade.BuyOrderId);
            });

            // Bir satış ve bir alış kaydı olmalı.
            Assert.Equal(2, await context.OrderCommands.CountAsync());

            Assert.Equal(
                1,
                await context.OrderCommands.CountAsync(
                    command => command.IdempotencyKey == key));

            // Satıştan hâlâ üç adet kalmış olmalı.
            // Bunu yeni bir alışla kalan miktarı eşleştirerek doğrula.
            var nextBuyId = Guid.NewGuid();

            var nextResult = await engine.SubmitAsync(
                new SubmitOrderCommand(
                    nextBuyId, 3, 100, OrderSide.Buy))
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(nextBuyId, nextResult.OrderId);

            var nextTrade = Assert.Single(nextResult.Trades);

            Assert.Equal(3, nextTrade.Quantity);
            Assert.Equal(100, nextTrade.Price);
            Assert.Equal(sellId, nextTrade.SellOrderId);
            Assert.Equal(nextBuyId, nextTrade.BuyOrderId);

            Assert.Equal(3, await context.OrderCommands.CountAsync());
        }
        finally
        {
            await engine.StopAsync()
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
