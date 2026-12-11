using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MatchEngine.Api.Hosting;
using MatchEngine.Persistence;
using MatchEngine.Tests.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MatchEngine.Tests;

[Collection("Engine metrics")]
public class QueueAdmissionApiTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("Buy", false)]
    [InlineData("Sell", false)]
    [InlineData("Cancel", false)]
    [InlineData("Snapshot", false)]
    [InlineData("Buy", true)]
    [InlineData("Sell", true)]
    [InlineData("Cancel", true)]
    [InlineData("Snapshot", true)]
    public async Task FullQueue_Returns503AndRetryAfterWithoutApplyingRejectedRequest(
        string requestType, bool waitingLimitReached)
    {
        var configured = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");
        var connection = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = $"MatchEngineTest_Admission_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connection.ConnectionString).Options;
        var gate = new FirstInsertGate();

        try
        {
            await using (var setup = new MatchEngineDbContext(options))
            {
                await setup.Database.MigrateAsync();
            }

            using var rootFactory = new OrdersApiFactory(connection.ConnectionString);
            await using var factory = rootFactory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IDbContextFactory<MatchEngineDbContext>>();
                    services.AddSingleton<IDbContextFactory<MatchEngineDbContext>>(
                        new GatedContextFactory(new DbContextOptionsBuilder<MatchEngineDbContext>()
                            .UseSqlServer(connection.ConnectionString).AddInterceptors(gate).Options));
                    services.Configure<EngineQueueOptions>(queue =>
                    {
                        queue.Capacity = 1;
                        queue.MaxPendingAdmissions = 1;
                        queue.AdmissionTimeout = waitingLimitReached
                            ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(100);
                    });
                });
            });
            using var client = factory.CreateClient();
            client.Timeout = Timeout;
            var service = factory.Services.GetRequiredService<EngineHostedService>();
            var engine = service.Engine;
            var rejectedKey = Guid.NewGuid().ToString();

            try
            {
                // Real HTTP request reaches SQL and keeps the consumer occupied.
                using var firstRequest = CreatePost("Buy", Guid.NewGuid().ToString());
                var firstResponseTask = client.SendAsync(firstRequest);
                await gate.InsertStarted.WaitAsync(Timeout);

                // Fill the slot through the engine to establish admission synchronously.
                var second = new SubmitOrderCommand(Guid.NewGuid(), 3, 101, OrderSide.Buy, Guid.NewGuid());
                var secondTask = engine.SubmitAsync(second);
                Task<OrderBookSnapshot>? waitingAdmission = waitingLimitReached
                    ? engine.GetSnapshotAsync() : null;

                using var rejectedRequest = requestType switch
                {
                    "Buy" or "Sell" => CreatePost(requestType, rejectedKey),
                    "Cancel" => new HttpRequestMessage(HttpMethod.Delete, $"/orders/{Guid.NewGuid()}"),
                    _ => new HttpRequestMessage(HttpMethod.Get, "/order-book?limit=10")
                };
                using var rejectedResponse = await client.SendAsync(rejectedRequest);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, rejectedResponse.StatusCode);
                Assert.Equal(TimeSpan.FromSeconds(1), rejectedResponse.Headers.RetryAfter?.Delta);
                Assert.Equal("application/problem+json", rejectedResponse.Content.Headers.ContentType?.MediaType);
                using var problem = JsonDocument.Parse(await rejectedResponse.Content.ReadAsStringAsync());
                Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
                Assert.Equal("Motor şu anda yoğun.", problem.RootElement.GetProperty("title").GetString());
                Assert.True(problem.RootElement.TryGetProperty("traceId", out _));
                Assert.True(service.IsReady);
                var metrics = await client.GetStringAsync("/metrics");
                var rejectionLine = Assert.Single(metrics.Split('\n'), line =>
                    line.StartsWith("matchengine_requests_admission_rejected_total{", StringComparison.Ordinal));
                Assert.EndsWith("} 1", rejectionLine.Trim());
                Assert.Contains(waitingLimitReached ? "reason=\"waiter_limit\"" : "reason=\"timeout\"", rejectionLine);
                var requestTypeLabel = requestType switch
                {
                    "Buy" or "Sell" => "submit",
                    "Cancel" => "cancel",
                    _ => "snapshot"
                };
                Assert.Contains($"request_type=\"{requestTypeLabel}\"", rejectionLine);
                Assert.DoesNotContain(rejectedKey, metrics);
                Assert.False(firstResponseTask.IsCompleted);
                Assert.False(secondTask.IsCompleted);
                if (waitingAdmission is not null)
                {
                    // Rejection must not wait for the already-pending request's timer to expire.
                    Assert.False(waitingAdmission.IsCompleted);
                }

                gate.Release();
                using var firstResponse = await firstResponseTask.WaitAsync(Timeout);
                Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
                await secondTask.WaitAsync(Timeout);
                if (waitingAdmission is not null)
                {
                    var snapshot = await waitingAdmission.WaitAsync(Timeout);
                    Assert.Equal(2, snapshot.BuyOrders.Count);
                    Assert.Empty(snapshot.SellOrders);
                }
                await engine.GetSnapshotAsync().WaitAsync(Timeout); // Drain barrier for any ghost write.

                await using (var verification = new MatchEngineDbContext(options))
                {
                    Assert.Equal(2, await verification.OrderCommands.CountAsync());
                    Assert.Equal(2, await verification.OrderCommands.CountAsync(row => row.ResultJson != null));
                    Assert.False(await verification.OrderCommands.AnyAsync(row => row.IdempotencyKey == Guid.Parse(rejectedKey)));
                }

                if (requestType is "Buy" or "Sell")
                {
                    // The rejected key can be retried after capacity is available.
                    using var retry = CreatePost(requestType, rejectedKey);
                    using var response = await client.SendAsync(retry);
                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    using var duplicate = CreatePost(requestType, rejectedKey);
                    using var duplicateResponse = await client.SendAsync(duplicate);
                    Assert.Equal(HttpStatusCode.OK, duplicateResponse.StatusCode);
                    Assert.Equal(await response.Content.ReadAsStringAsync(),
                        await duplicateResponse.Content.ReadAsStringAsync());
                    await using var verification = new MatchEngineDbContext(options);
                    Assert.Equal(3, await verification.OrderCommands.CountAsync());
                    Assert.Equal(1, await verification.OrderCommands.CountAsync(row => row.IdempotencyKey == Guid.Parse(rejectedKey)));
                }
            }
            finally
            {
                gate.Release();
                await service.StopAsync(CancellationToken.None).WaitAsync(Timeout);
            }
        }
        finally
        {
            gate.Release();
            await using var cleanup = new MatchEngineDbContext(options);
            await cleanup.Database.EnsureDeletedAsync();
        }
    }

    private static HttpRequestMessage CreatePost(string side, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/orders")
        {
            Content = JsonContent.Create(new { quantity = 2, limitPrice = 100, side })
        };
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private sealed class GatedContextFactory(DbContextOptions<MatchEngineDbContext> options)
        : IDbContextFactory<MatchEngineDbContext>
    {
        public MatchEngineDbContext CreateDbContext() => new(options);
        public Task<MatchEngineDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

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
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [OrderCommands]", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref _blocked, 1, 0) == 0)
            {
                _started.TrySetResult(true);
                await _release.Task.WaitAsync(Timeout, cancellationToken);
            }
            return result;
        }
    }
}
