using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MatchEngine.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MatchEngine.Tests;

[Collection("Engine metrics")]
public class PersistenceMetricsTests
{
    [Fact]
    public async Task AppendAsync_RecordsDurationWhenSaveSucceeds()
    {
        var connectionString =
            Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException(
                "MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");

        var connectionBuilder =
            new SqlConnectionStringBuilder(connectionString)
            {
                InitialCatalog = $"MatchEngine_Metrics_{Guid.NewGuid():N}"
            };

        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connectionBuilder.ConnectionString)
            .Options;

        await using var context = new MatchEngineDbContext(options);

        try
        {
            await context.Database.MigrateAsync();

            var measurements = new ConcurrentQueue<(
                double Value,
                KeyValuePair<string, object?>[] Tags)>();

            using var listener = new MeterListener();

            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == "MatchEngine.Persistence" &&
                    instrument.Name ==
                        "matchengine.persistence.operation.duration")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            };

            listener.SetMeasurementEventCallback<double>(
                (instrument, value, tags, state) =>
                {
                    measurements.Enqueue((
                        value,
                        tags.ToArray()));
                });

            listener.Start();

            var store = new SqlOrderCommandStore(context);

            var command = new SubmitOrderCommand(
                Guid.NewGuid(),
                5,
                100,
                OrderSide.Buy);

            await store.AppendAsync(command);

            var measurement = Assert.Single(measurements);

            Assert.True(measurement.Value >= 0);

            var tags = measurement.Tags.ToDictionary(
                tag => tag.Key,
                tag => tag.Value);

            Assert.Equal(2, tags.Count);
            Assert.Equal("append_command", tags["operation"]);
            Assert.Equal("success", tags["outcome"]);

            var savedCommand = await context.OrderCommands
                .AsNoTracking()
                .SingleAsync(entity => entity.OrderId == command.OrderId);

            Assert.Equal(command.OrderId, savedCommand.OrderId);
            Assert.Equal(5, savedCommand.Quantity);
            Assert.Equal(100, savedCommand.LimitPrice);
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task AppendAsync_RecordsDurationWhenSaveFails()
    {
        var measurements = new ConcurrentQueue<(
            double Value,
            KeyValuePair<string, object?>[] Tags)>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Persistence" &&
                instrument.Name ==
                    "matchengine.persistence.operation.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<double>(
            (instrument, value, tags, state) =>
            {
                measurements.Enqueue((
                    value,
                    tags.ToArray()));
            });

        listener.Start();

        var interceptor = new FailingSaveChangesInterceptor();

        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(
                "Server=unused.invalid;Database=Unused;Integrated Security=True;")
            .AddInterceptors(interceptor)
            .Options;

        await using var context = new MatchEngineDbContext(options);

        var store = new SqlOrderCommandStore(context);

        var command = new SubmitOrderCommand(
            Guid.NewGuid(),
            5,
            100,
            OrderSide.Buy);

        var exception = await Assert.ThrowsAsync<IOException>(
            () => store.AppendAsync(command));

        Assert.Same(interceptor.Failure, exception);

        var measurement = Assert.Single(measurements);

        Assert.True(measurement.Value >= 0);

        var tags = measurement.Tags.ToDictionary(
            tag => tag.Key,
            tag => tag.Value);

        Assert.Equal(2, tags.Count);
        Assert.Equal("append_command", tags["operation"]);
        Assert.Equal("error", tags["outcome"]);
    }

    private sealed class FailingSaveChangesInterceptor
    : SaveChangesInterceptor
    {
        public IOException Failure { get; } =
            new("Test için SaveChanges hatası.");

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromException<InterceptionResult<int>>(Failure);
        }
    }
}