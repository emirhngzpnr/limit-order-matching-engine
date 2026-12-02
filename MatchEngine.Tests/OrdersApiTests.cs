using System.Net;
using System.Net.Http.Json;
using MatchEngine.Api.Contracts.Orders;
using MatchEngine.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using MatchEngine.Api.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace MatchEngine.Tests;

public class OrdersApiTests : IAsyncLifetime
{
    private readonly DbContextOptions<MatchEngineDbContext> _options;
    private readonly OrdersApiFactory _factory;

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

        _options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(testConnectionString)
            .Options;

        _factory = new OrdersApiFactory(testConnectionString);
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
        using var sellResponse = await _client.PostAsJsonAsync(
            "/orders",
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

        using var buyResponse = await _client.PostAsJsonAsync(
            "/orders",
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

        using var response = await _client.PostAsync(
            "/orders",
            content);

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

        using var response = await _client.PostAsJsonAsync(
            "/orders",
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
}