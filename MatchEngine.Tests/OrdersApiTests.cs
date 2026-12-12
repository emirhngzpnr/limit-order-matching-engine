using System.Net;
using System.Net.Http.Json;
using MatchEngine.Api.Contracts.Orders;
using MatchEngine.Tests.Infrastructure;
using MatchEngine.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using MatchEngine.Api.Hosting;
using Microsoft.Extensions.DependencyInjection;
using MatchEngine.Api.Contracts.OrderBook;

namespace MatchEngine.Tests;

public class OrdersApiTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions ResponseJsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            Converters =
            {
                new JsonStringEnumConverter(allowIntegerValues: false)
            }
        };

    private readonly DbContextOptions<MatchEngineDbContext> _options;
    private readonly string _testConnectionString;
    private OrdersApiFactory _factory;

    private HttpClient _client = null!;

    public OrdersApiTests()
    {
        var connectionString =
            Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException(
                "MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");

        var connectionBuilder = new SqlConnectionStringBuilder(
            connectionString)
        {
            InitialCatalog = $"MatchEngineTest_Api_{Guid.NewGuid():N}"
        };

        var testConnectionString = connectionBuilder.ConnectionString;
        _testConnectionString = testConnectionString;

        _options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(testConnectionString)
            .Options;

        _factory = new OrdersApiFactory(testConnectionString);
    }

    [Fact]
    public async Task Metrics_ExportsNativeRuntimeAndEmptyQueueBeforeAnyOrder()
    {
        var metrics = await _client.GetStringAsync("/metrics");
        Assert.Contains("# TYPE matchengine_queue_depth gauge", metrics);
        Assert.Contains("# TYPE matchengine_queue_pending_admissions gauge", metrics);
        Assert.Contains("# TYPE matchengine_book_active_orders gauge", metrics);
        Assert.Contains("# TYPE matchengine_book_active_price_levels gauge", metrics);
        Assert.Contains("# TYPE dotnet_thread_pool_queue_length gauge", metrics);
        Assert.Contains("# TYPE dotnet_gc_heap_total_allocated_bytes_total counter", metrics);
        Assert.DoesNotContain("order_id=", metrics, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("idempotency_key=", metrics, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tracing_CorrelatesHttpQueueMatchingAndSqlWithoutBusinessMetricLabels()
    {
        var spans = new System.Collections.Concurrent.ConcurrentQueue<System.Diagnostics.Activity>();
        var traceId = System.Diagnostics.ActivityTraceId.CreateRandom();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("MatchEngine."),
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = span => { if (span.TraceId == traceId) spans.Enqueue(span); }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders");
        var parentId = System.Diagnostics.ActivitySpanId.CreateRandom();
        request.Headers.Add("traceparent", $"00-{traceId}-{parentId}-01");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Content = JsonContent.Create(new { quantity = 1, limitPrice = 100, side = "Buy" });
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(traceId.ToString(), Assert.Single(response.Headers.GetValues("X-Trace-Id")));
        // The response can complete before the final consumer instrumentation; wait for a boundary.
        await _client.GetAsync("/order-book?limit=10");
        var processing = Assert.Single(spans, span => span.OperationName == "queue.process");
        Assert.NotEqual(parentId, processing.ParentSpanId); // HTTP server span sits between them.
        foreach (var name in new[] { "matching.submit", "sql.append_command", "sql.find_submit", "sql.save_submit_result" })
        {
            var child = Assert.Single(spans, span => span.OperationName == name);
            Assert.Equal(processing.SpanId, child.ParentSpanId);
        }
    }

    public async Task InitializeAsync()
    {
        try
        {
            await using var context =
                new MatchEngineDbContext(_options);

            await context.Database.MigrateAsync();

            _client = _factory.CreateClient();
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();

        try
        {
            // API ve motor kapanmadan veritabanını silme.
            await _factory.DisposeAsync();
        }
        finally
        {
            await using var context =
                new MatchEngineDbContext(_options);

            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task PostOrders_MatchesBuyWithWaitingSellAndPersistsCommands()
    {
        using var sellResponse = await PostOrderAsync(
            new
            {
                quantity = 5,
                limitPrice = 100,
                side = "Sell"
            });

        Assert.Equal(HttpStatusCode.OK, sellResponse.StatusCode);

        var sell = await sellResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(sell);
        Assert.NotEqual(Guid.Empty, sell.OrderId);
        Assert.Empty(sell.Trades);

        using var buyResponse = await PostOrderAsync(
            new
            {
                quantity = 2,
                limitPrice = 100,
                side = "Buy"
            });

        Assert.Equal(HttpStatusCode.OK, buyResponse.StatusCode);

        var buy = await buyResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(buy);
        Assert.NotEqual(Guid.Empty, buy.OrderId);
        Assert.NotEqual(sell.OrderId, buy.OrderId);

        var trade = Assert.Single(buy.Trades);

        Assert.Equal(sell.OrderId, trade.SellOrderId);
        Assert.Equal(buy.OrderId, trade.BuyOrderId);
        Assert.Equal(100, trade.Price);
        Assert.Equal(2, trade.Quantity);

        await using var context =
            new MatchEngineDbContext(_options);

        Assert.Equal(2, await context.OrderCommands.CountAsync());
    }

    [Theory]
    [InlineData("""{"quantity":0,"limitPrice":100,"side":"Buy"}""")]
    [InlineData("""{"quantity":-5,"limitPrice":100,"side":"Buy"}""")]
    [InlineData("""{"quantity":5,"limitPrice":0,"side":"Buy"}""")]
    [InlineData("""{"quantity":5,"limitPrice":-100,"side":"Buy"}""")]
    [InlineData("""{"quantity":5,"limitPrice":100}""")]
    [InlineData("""{"quantity":5,"limitPrice":100,"side":null}""")]
    [InlineData("""{"quantity":5,"limitPrice":100,"side":"Unknown"}""")]
    [InlineData("""{"quantity":5,"limitPrice":100,"side":0}""")]
    [InlineData("""{}""")]
    public async Task PostOrders_RejectsInvalidRequestsWithoutPersistingCommands(
    string requestJson)
    {
        using var content = new StringContent(
            requestJson,
            Encoding.UTF8,
            "application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = content
        };

        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        using var response = await _client.SendAsync(request);

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);

        var problem = await response.Content
            .ReadFromJsonAsync<ValidationProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(400, problem.Status);
        Assert.NotEmpty(problem.Errors);

        await using var context =
            new MatchEngineDbContext(_options);

        Assert.Equal(
            0,
            await context.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task PostOrders_Returns503WhenEngineIsStopped()
    {
        var engineHost = _factory.Services
            .GetRequiredService<EngineHostedService>();

        Assert.True(engineHost.IsReady);

        // Motoru durdur, HTTP test sunucusu çalışmaya devam etsin.
        await engineHost.StopAsync(CancellationToken.None);

        Assert.False(engineHost.IsReady);

        using var response = await PostOrderAsync(
            new
            {
                quantity = 5,
                limitPrice = 100,
                side = "Buy"
            });

        Assert.Equal(
            HttpStatusCode.ServiceUnavailable,
            response.StatusCode);

        var problem = await response.Content
            .ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(503, problem.Status);
        Assert.Equal("Motor kullanılamıyor.", problem.Title);

        // Reddedilen istek komut geçmişine eklenmemeli.
        await using var context =
            new MatchEngineDbContext(_options);

        Assert.Equal(
            0,
            await context.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task PostOrders_ReturnsSafeProblemDetailsForUnexpectedErrors()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/orders");

        request.Headers.Add("X-Test-Throw", "true");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        request.Content = JsonContent.Create(new
        {
            quantity = 5,
            limitPrice = 100,
            side = "Buy"
        });

        using var response = await _client.SendAsync(request);

        Assert.Equal(
            HttpStatusCode.InternalServerError,
            response.StatusCode);

        Assert.Equal(
            "application/problem+json",
            response.Content.Headers.ContentType?.MediaType);

        var responseBody = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain(
            ThrowingTestActionFilter.ErrorMessage,
            responseBody);

        Assert.DoesNotContain(
            "System.InvalidOperationException",
            responseBody);

        var problem = await response.Content
            .ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(500, problem.Status);

        Assert.Equal(
            "İşlem sırasında beklenmeyen bir hata oluştu.",
            problem.Title);

        Assert.Equal("/orders", problem.Instance);

        Assert.True(
            problem.Extensions.TryGetValue("traceId", out var traceId));

        Assert.False(
            string.IsNullOrWhiteSpace(traceId?.ToString()));

        await using var context =
            new MatchEngineDbContext(_options);

        Assert.Equal(
            0,
            await context.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task DeleteOrder_CancelsRemainingQuantityAndPreservesCancellationAfterRecovery()
    {
        // 1. Beş adet satış gönder.
        using var sellResponse = await PostOrderAsync(
            new
            {
                quantity = 5,
                limitPrice = 100,
                side = "Sell"
            });

        Assert.Equal(HttpStatusCode.OK, sellResponse.StatusCode);

        var sell = await sellResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(sell);
        Assert.Empty(sell.Trades);

        // 2. İki adedini eşleştir.
        using var buyResponse = await PostOrderAsync(
            new
            {
                quantity = 2,
                limitPrice = 100,
                side = "Buy"
            });

        Assert.Equal(HttpStatusCode.OK, buyResponse.StatusCode);

        var buy = await buyResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(buy);

        var trade = Assert.Single(buy.Trades);

        Assert.Equal(2, trade.Quantity);
        Assert.Equal(100, trade.Price);
        Assert.Equal(sell.OrderId, trade.SellOrderId);
        Assert.Equal(buy.OrderId, trade.BuyOrderId);

        // 3. Satışın kalan kısmını HTTP üzerinden iptal et.
        using var cancelResponse = await _client.DeleteAsync(
            $"/orders/{sell.OrderId}");

        Assert.Equal(
            HttpStatusCode.NoContent,
            cancelResponse.StatusCode);

        // 4. Çalışan motoru durdur.
        var engineHost = _factory.Services
            .GetRequiredService<EngineHostedService>();

        await engineHost.StopAsync(CancellationToken.None);

        // 5. SQL geçmişini yeni context üzerinden oku.
        await using var context =
            new MatchEngineDbContext(_options);

        var store = new SqlOrderCommandStore(context);

        var history = await store.ReadBatchAsync(0, 10);

        Assert.Equal(3, history.Count);

        var cancelCommand = Assert.IsType<CancelOrderCommand>(
            history[2].Command);

        Assert.Equal(sell.OrderId, cancelCommand.OrderId);

        // İptalden önceki geçmiş gerçekten üç adet bırakmalı.
        var beforeCancel = OrderReplay.Replay(
            history.Take(2).Select(item => item.Command));

        var remainingSell = Assert.Single(beforeCancel.GetSellOrders());

        Assert.Equal(sell.OrderId, remainingSell.Order.Id);
        Assert.Equal(3, remainingSell.RemainingQuantity);
        Assert.Empty(beforeCancel.GetBuyOrders());

        // 6. İptal dahil bütün geçmişi geri yükle.
        var recovery = new OrderBookRecovery(store);

        var restoredBook = await recovery.RestoreAsync(batchSize: 1);

        Assert.Empty(restoredBook.GetSellOrders());
        Assert.Empty(restoredBook.GetBuyOrders());
    }

    [Fact]
    public async Task DeleteOrder_Returns404WhenOrderIsNotWaiting()
    {
        var orderId = Guid.NewGuid();

        using var response = await _client.DeleteAsync(
            $"/orders/{orderId}");

        Assert.Equal(
            HttpStatusCode.NotFound,
            response.StatusCode);

        var problem = await response.Content
            .ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(404, problem.Status);
        Assert.Equal("Bekleyen emir bulunamadı.", problem.Title);

        await using var context =
            new MatchEngineDbContext(_options);

        var savedCommand = await context.OrderCommands.SingleAsync();

        Assert.Equal(OrderCommandType.Cancel, savedCommand.CommandType);
        Assert.Equal(orderId, savedCommand.OrderId);
    }

    [Fact]
    public async Task DeleteOrder_Returns404WhenOrderIsFullyFilled()
    {
        using var sellResponse = await PostOrderAsync(
            new
            {
                quantity = 2,
                limitPrice = 100,
                side = "Sell"
            });

        Assert.Equal(HttpStatusCode.OK, sellResponse.StatusCode);

        var sell = await sellResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(sell);
        Assert.Empty(sell.Trades);

        using var buyResponse = await PostOrderAsync(
            new
            {
                quantity = 2,
                limitPrice = 100,
                side = "Buy"
            });

        Assert.Equal(HttpStatusCode.OK, buyResponse.StatusCode);

        var buy = await buyResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(buy);

        var trade = Assert.Single(buy.Trades);

        Assert.Equal(2, trade.Quantity);
        Assert.Equal(sell.OrderId, trade.SellOrderId);
        Assert.Equal(buy.OrderId, trade.BuyOrderId);

        using var cancelResponse = await _client.DeleteAsync(
            $"/orders/{sell.OrderId}");

        Assert.Equal(
            HttpStatusCode.NotFound,
            cancelResponse.StatusCode);

        var problem = await cancelResponse.Content
            .ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(404, problem.Status);

        await using var context =
            new MatchEngineDbContext(_options);

        // İki gönderme ve bir iptal talebi.
        Assert.Equal(3, await context.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task DeleteOrder_Returns400ForEmptyIdWithoutPersistingCommand()
    {
        using var response = await _client.DeleteAsync(
            $"/orders/{Guid.Empty}");

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);

        var problem = await response.Content
            .ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(400, problem.Status);
        Assert.Equal("Geçersiz emir kimliği.", problem.Title);

        await using var context =
            new MatchEngineDbContext(_options);

        Assert.Equal(0, await context.OrderCommands.CountAsync());
    }

    private async Task<HttpResponseMessage> PostOrderAsync<T>(
        T payload,
        Guid? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = JsonContent.Create(payload)
        };

        request.Headers.Add(
            "Idempotency-Key",
            (idempotencyKey ?? Guid.NewGuid()).ToString());

        return await _client.SendAsync(request);
    }

    private async Task RestartApiAsync()
    {
        _client.Dispose();

        // Eski motor tamamen durmadan aynı geçmişle yenisini başlatma.
        await _factory.DisposeAsync();

        _factory = new OrdersApiFactory(_testConnectionString);
        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task PostOrders_ReturnsOriginalResultForRepeatedKey()
    {
        using var sellResponse = await PostOrderAsync(new
        {
            quantity = 5,
            limitPrice = 100,
            side = "Sell"
        });

        Assert.Equal(HttpStatusCode.OK, sellResponse.StatusCode);

        var key = Guid.NewGuid();

        var payload = new
        {
            quantity = 2,
            limitPrice = 100,
            side = "Buy"
        };

        using var firstResponse = await PostOrderAsync(payload, key);
        using var retryResponse = await PostOrderAsync(payload, key);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);

        var first = await firstResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        var retry = await retryResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(first);
        Assert.NotNull(retry);

        Assert.Equal(first.OrderId, retry.OrderId);

        var trade = Assert.Single(first.Trades);

        Assert.Equal(100, trade.Price);
        Assert.Equal(2, trade.Quantity);

        Assert.Equal<TradeResponse>(first.Trades, retry.Trades);

        await using var context =
            new MatchEngineDbContext(_options);

        // Satış ve ilk alış kaydedilir; tekrar yeni kayıt oluşturmamalı.
        Assert.Equal(2, await context.OrderCommands.CountAsync());

        Assert.Equal(
            1,
            await context.OrderCommands.CountAsync(
                command => command.IdempotencyKey == key));
    }

    [Fact]
    public async Task PostOrders_Returns409ForConflictingKeyWithoutStoppingEngine()
    {
        var key = Guid.NewGuid();

        using var firstResponse = await PostOrderAsync(
            new
            {
                quantity = 5,
                limitPrice = 100,
                side = "Buy"
            },
            key);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        using var conflictResponse = await PostOrderAsync(
            new
            {
                quantity = 6,
                limitPrice = 100,
                side = "Buy"
            },
            key);

        Assert.Equal(
            HttpStatusCode.Conflict,
            conflictResponse.StatusCode);

        var problem = await conflictResponse.Content
            .ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(409, problem.Status);
        Assert.Equal("Idempotency anahtarı çakışması.", problem.Title);

        await using var context =
            new MatchEngineDbContext(_options);

        Assert.Equal(1, await context.OrderCommands.CountAsync());

        // Çakışmadan sonra başka bir talep işlenebilmeli.
        using var nextResponse = await PostOrderAsync(new
        {
            quantity = 1,
            limitPrice = 100,
            side = "Buy"
        });

        Assert.Equal(HttpStatusCode.OK, nextResponse.StatusCode);

        Assert.Equal(2, await context.OrderCommands.CountAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task PostOrders_RejectsInvalidIdempotencyKeyWithoutPersisting(
    string? headerValue)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "/orders");

        request.Content = JsonContent.Create(new
        {
            quantity = 5,
            limitPrice = 100,
            side = "Buy"
        });

        if (headerValue is not null)
        {
            Assert.True(request.Headers.TryAddWithoutValidation(
                "Idempotency-Key",
                headerValue));
        }

        using var response = await _client.SendAsync(request);

        Assert.Equal(
            HttpStatusCode.BadRequest,
            response.StatusCode);

        var problem = await response.Content
            .ReadFromJsonAsync<ValidationProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(400, problem.Status);
        Assert.NotEmpty(problem.Errors);

        await using var context =
            new MatchEngineDbContext(_options);

        Assert.Equal(0, await context.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task PostOrders_ReturnsOriginalResultAfterApiRestartAndCancellation()
    {
        using var sellResponse = await PostOrderAsync(new
        {
            quantity = 5,
            limitPrice = 100,
            side = "Sell"
        });

        Assert.Equal(HttpStatusCode.OK, sellResponse.StatusCode);

        var sell = await sellResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(sell);
        Assert.Empty(sell.Trades);

        var key = Guid.NewGuid();

        var payload = new
        {
            quantity = 2,
            limitPrice = 100,
            side = "Buy"
        };

        using var firstResponse = await PostOrderAsync(payload, key);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);

        var first = await firstResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(first);

        var firstTrade = Assert.Single(first.Trades);

        Assert.Equal(2, firstTrade.Quantity);
        Assert.Equal(100, firstTrade.Price);
        Assert.Equal(sell.OrderId, firstTrade.SellOrderId);
        Assert.Equal(first.OrderId, firstTrade.BuyOrderId);

        // Satışın kalan üç adedini kaldır.
        using var cancelResponse = await _client.DeleteAsync(
            $"/orders/{sell.OrderId}");

        Assert.Equal(
            HttpStatusCode.NoContent,
            cancelResponse.StatusCode);

        await RestartApiAsync();

        using var readyResponse = await _client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, readyResponse.StatusCode);

        using var retryResponse = await PostOrderAsync(payload, key);

        Assert.Equal(HttpStatusCode.OK, retryResponse.StatusCode);

        var retry = await retryResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(retry);
        Assert.Equal(first.OrderId, retry.OrderId);
        Assert.Equal<TradeResponse>(first.Trades, retry.Trades);

        await using var context = new MatchEngineDbContext(_options);

        // Satış, alış ve iptal; tekrar isteği yeni komut oluşturmamalı.
        Assert.Equal(3, await context.OrderCommands.CountAsync());

        Assert.Equal(
            1,
            await context.OrderCommands.CountAsync(
                command => command.IdempotencyKey == key));
    }

    [Fact]
    public async Task GetOrderBook_ReturnsBestOrdersWithinLimitWithoutPersistingQuery()
    {
        var orders = new[]
        {
        new { quantity = 5, limitPrice = 99, side = "Buy" },
        new { quantity = 5, limitPrice = 101, side = "Buy" },
        new { quantity = 5, limitPrice = 105, side = "Sell" },
        new { quantity = 5, limitPrice = 104, side = "Sell" }
    };

        foreach (var order in orders)
        {
            using var response = await PostOrderAsync(order);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var snapshotResponse = await _client.GetAsync(
            "/order-book?limit=1");

        Assert.Equal(HttpStatusCode.OK, snapshotResponse.StatusCode);

        var snapshot = await snapshotResponse.Content
            .ReadFromJsonAsync<OrderBookResponse>(ResponseJsonOptions);

        Assert.NotNull(snapshot);

        var buy = Assert.Single(snapshot.BuyOrders);
        var sell = Assert.Single(snapshot.SellOrders);

        Assert.Equal(101, buy.LimitPrice);
        Assert.Equal(OrderSide.Buy, buy.Side);

        Assert.Equal(104, sell.LimitPrice);
        Assert.Equal(OrderSide.Sell, sell.Side);

        await using var context =
            new MatchEngineDbContext(_options);

        // Dört gönderme kaydı; görüntüleme yeni komut eklememeli.
        Assert.Equal(4, await context.OrderCommands.CountAsync());
    }

    [Fact]
    public async Task GetOrderBook_ReflectsPartialFillAndCancellation()
    {
        using var sellResponse = await PostOrderAsync(new
        {
            quantity = 5,
            limitPrice = 100,
            side = "Sell"
        });

        Assert.Equal(HttpStatusCode.OK, sellResponse.StatusCode);

        var sell = await sellResponse.Content
            .ReadFromJsonAsync<SubmitOrderResponse>();

        Assert.NotNull(sell);

        using var buyResponse = await PostOrderAsync(new
        {
            quantity = 2,
            limitPrice = 100,
            side = "Buy"
        });

        Assert.Equal(HttpStatusCode.OK, buyResponse.StatusCode);

        using var beforeCancelResponse = await _client.GetAsync(
            "/order-book");

        Assert.Equal(HttpStatusCode.OK, beforeCancelResponse.StatusCode);

        var beforeCancel = await beforeCancelResponse.Content
            .ReadFromJsonAsync<OrderBookResponse>(ResponseJsonOptions);

        Assert.NotNull(beforeCancel);
        Assert.Empty(beforeCancel.BuyOrders);

        var waitingSell = Assert.Single(beforeCancel.SellOrders);

        Assert.Equal(sell.OrderId, waitingSell.OrderId);
        Assert.Equal(5, waitingSell.Quantity);
        Assert.Equal(3, waitingSell.RemainingQuantity);

        using var cancelResponse = await _client.DeleteAsync(
            $"/orders/{sell.OrderId}");

        Assert.Equal(HttpStatusCode.NoContent, cancelResponse.StatusCode);

        using var afterCancelResponse = await _client.GetAsync(
            "/order-book");

        Assert.Equal(HttpStatusCode.OK, afterCancelResponse.StatusCode);

        var afterCancel = await afterCancelResponse.Content
            .ReadFromJsonAsync<OrderBookResponse>(ResponseJsonOptions);

        Assert.NotNull(afterCancel);
        Assert.Empty(afterCancel.BuyOrders);
        Assert.Empty(afterCancel.SellOrders);

        await using var context =
            new MatchEngineDbContext(_options);

        // Satış, alış ve iptal. İki GET isteği kayıt oluşturmamalı.
        Assert.Equal(3, await context.OrderCommands.CountAsync());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("101")]
    [InlineData("abc")]
    public async Task GetOrderBook_Returns400ForInvalidLimit(string limit)
    {
        using var response = await _client.GetAsync(
            $"/order-book?limit={limit}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var problem = await response.Content
            .ReadFromJsonAsync<ValidationProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(400, problem.Status);
        Assert.NotEmpty(problem.Errors);
    }

    [Fact]
    public async Task GetOrderBook_Returns503WhenEngineIsStopped()
    {
        var engineHost = _factory.Services
            .GetRequiredService<EngineHostedService>();

        await engineHost.StopAsync(CancellationToken.None);

        using var response = await _client.GetAsync("/order-book");

        Assert.Equal(
            HttpStatusCode.ServiceUnavailable,
            response.StatusCode);

        var problem = await response.Content
            .ReadFromJsonAsync<ProblemDetails>();

        Assert.NotNull(problem);
        Assert.Equal(503, problem.Status);
        Assert.Equal("Motor kullanılamıyor.", problem.Title);
    }

    [Fact]
    public async Task GetMetrics_ExportsRuntimeAndPersistenceMeasurements()
    {
        using var orderResponse = await PostOrderAsync(
            new
            {
                quantity = 5,
                limitPrice = 100,
                side = "Buy"
            });

        Assert.Equal(HttpStatusCode.OK, orderResponse.StatusCode);

        // Aynı kuyruktaki bu istek, önceki submit işleminin
        // finally bloğu tamamlandıktan sonra işlenebilir.
        using var snapshotResponse = await _client.GetAsync(
            "/order-book?limit=10");

        Assert.Equal(HttpStatusCode.OK, snapshotResponse.StatusCode);

        using var metricsResponse = await _client.GetAsync("/metrics");

        Assert.Equal(HttpStatusCode.OK, metricsResponse.StatusCode);

        var content = await metricsResponse.Content.ReadAsStringAsync();

        var lines = content.Split(
            '\n',
            StringSplitOptions.RemoveEmptyEntries);

        Assert.Contains(lines, line =>
            line.StartsWith(
                "matchengine_requests_processed",
                StringComparison.Ordinal) &&
            line.Contains("request_type=\"submit\"") &&
            line.Contains("outcome=\"success\""));

        string[] histogramNames =
        {
        "matchengine_request_processing_duration_seconds",
        "matchengine_request_wait_duration_seconds",
        "matchengine_persistence_operation_duration_seconds"
    };

        foreach (var histogramName in histogramNames)
        {
            Assert.Contains(lines, line =>
                line.StartsWith(
                    histogramName + "_count{",
                    StringComparison.Ordinal));

            Assert.Contains(lines, line =>
                line.StartsWith(
                    histogramName + "_bucket{",
                    StringComparison.Ordinal) &&
                line.Contains("le=\"0.005\""));
        }

        Assert.Contains(lines, line =>
            line.StartsWith(
                "matchengine_persistence_operation_duration_seconds_count{",
                StringComparison.Ordinal) &&
            line.Contains("operation=\"append_command\"") &&
            line.Contains("outcome=\"success\""));

        foreach (var operation in new[] { "find_submit", "save_submit_result" })
        {
            Assert.Contains(lines, line =>
                line.StartsWith(
                    "matchengine_persistence_operation_duration_seconds_count{",
                    StringComparison.Ordinal) &&
                line.Contains($"operation=\"{operation}\"") &&
                line.Contains("outcome=\"success\""));
        }
    }
}
