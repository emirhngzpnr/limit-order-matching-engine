using MatchEngine.Api.Hosting;
using MatchEngine.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MatchEngine.Tests;

public class EngineHostedServiceTests
{
    [Fact]
    public async Task Host_RestoresEngineAndStopsItOnShutdown()
    {
        var connectionString =
            Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException(
                "MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");

        var connectionBuilder = new SqlConnectionStringBuilder(
            connectionString)
        {
            InitialCatalog = $"MatchEngineTest_Host_{Guid.NewGuid():N}"
        };

        var testConnectionString = connectionBuilder.ConnectionString;

        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(testConnectionString)
            .Options;

        var sellId = Guid.NewGuid();
        var buyId = Guid.NewGuid();

        try
        {
            // Önceki çalışmadan kalan geçmişi hazırla.
            await using (var setupContext =
                new MatchEngineDbContext(options))
            {
                await setupContext.Database.MigrateAsync();

                var store = new SqlOrderCommandStore(setupContext);

                await store.AppendAsync(
                    new SubmitOrderCommand(
                        sellId, 5, 100, OrderSide.Sell));
            }

            // API'nin kullandığı servis kayıtlarıyla bir Host oluştur.
            var builder = Host.CreateApplicationBuilder();

            builder.Services
                .AddDbContextFactory<MatchEngineDbContext>(
                    dbOptions =>
                        dbOptions.UseSqlServer(testConnectionString));

            builder.Services.AddSingleton<EngineHostedService>();

            builder.Services.AddHostedService<EngineHostedService>(
                services =>
                    services.GetRequiredService<EngineHostedService>());

            using var host = builder.Build();

            var engineHost = host.Services
                .GetRequiredService<EngineHostedService>();

            Assert.False(engineHost.IsReady);

            Assert.Throws<InvalidOperationException>(() =>
            {
                _ = engineHost.Engine;
            });

            try
            {
                // StartAsync'i biz değil, Host çağırmalı.
                await host.StartAsync();

                Assert.True(engineHost.IsReady);

                var engine = engineHost.Engine;

                var result = await engine.SubmitAsync(
                    new SubmitOrderCommand(
                        buyId, 2, 100, OrderSide.Buy))
                    .WaitAsync(TimeSpan.FromSeconds(10));

                Assert.Equal(buyId, result.OrderId);

                var trade = Assert.Single(result.Trades);

                Assert.Equal(100, trade.Price);
                Assert.Equal(2, trade.Quantity);
                Assert.Equal(sellId, trade.SellOrderId);
                Assert.Equal(buyId, trade.BuyOrderId);
            }
            finally
            {
                // Test başarısız olsa da çalışan motoru durdur.
                await host.StopAsync();
            }

            Assert.False(engineHost.IsReady);

            Assert.Throws<InvalidOperationException>(() =>
            {
                _ = engineHost.Engine;
            });
        }
        finally
        {
            await using var cleanupContext =
                new MatchEngineDbContext(options);

            await cleanupContext.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Host_DoesNotBecomeReadyWhenStartupFails()
    {
        var builder = Host.CreateApplicationBuilder();

        builder.Services
            .AddSingleton<IDbContextFactory<MatchEngineDbContext>>(
                new FailingContextFactory());

        builder.Services.AddSingleton<EngineHostedService>();

        builder.Services.AddHostedService<EngineHostedService>(
            services =>
                services.GetRequiredService<EngineHostedService>());

        using var host = builder.Build();

        var engineHost = host.Services
            .GetRequiredService<EngineHostedService>();

        var exception = await Assert.ThrowsAsync<IOException>(
            () => host.StartAsync());

        Assert.Equal("Test context oluşturma hatası.", exception.Message);

        Assert.False(engineHost.IsReady);

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = engineHost.Engine;
        });
    }
    private sealed class FailingContextFactory
    : IDbContextFactory<MatchEngineDbContext>
    {
        public MatchEngineDbContext CreateDbContext()
        {
            throw new IOException("Test context oluşturma hatası.");
        }

        public Task<MatchEngineDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default)
        {
            return Task.FromException<MatchEngineDbContext>(
                new IOException("Test context oluşturma hatası."));
        }
    }
}
