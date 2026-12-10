using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using MatchEngine.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MatchEngine.Tests;

[Collection("Engine metrics")]
public class IdempotencyMetricsTests
{
    [Fact]
    public async Task Operations_RecordMissesSuccessAndRejectedOverwrite()
    {
        var connectionString = Environment.GetEnvironmentVariable("MATCHENGINE_SQL_CONNECTION")
            ?? throw new InvalidOperationException("MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");
        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            InitialCatalog = $"MatchEngine_Metrics_{Guid.NewGuid():N}"
        };
        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(builder.ConnectionString).Options;
        await using var context = new MatchEngineDbContext(options);

        try
        {
            await context.Database.MigrateAsync();
            var measurements = new ConcurrentQueue<Measurement>();
            using var listener = Listen(measurements);
            var store = new SqlOrderCommandStore(context);
            var key = Guid.NewGuid();
            var command = new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy, key);

            await store.AppendAsync(command);
            Assert.Null(await store.FindSubmitByIdempotencyKeyAsync(Guid.NewGuid()));
            var found = await store.FindSubmitByIdempotencyKeyAsync(key);
            Assert.NotNull(found);
            Assert.Equal(command, found);
            Assert.Null(await store.FindSubmitResultByIdempotencyKeyAsync(key));

            var result = new SubmitOrderResult(command.OrderId, Array.Empty<Trade>());
            await store.SaveSubmitResultAsync(key, result);
            var savedJson = await context.OrderCommands.AsNoTracking()
                .Where(entity => entity.OrderId == command.OrderId)
                .Select(entity => entity.ResultJson).SingleAsync();

            var restored = await store.FindSubmitResultByIdempotencyKeyAsync(key);
            Assert.NotNull(restored);
            Assert.Equal(command.OrderId, restored.OrderId);
            Assert.Empty(restored.Trades);
            Assert.Null(await store.FindSubmitResultByIdempotencyKeyAsync(Guid.NewGuid()));

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.SaveSubmitResultAsync(key, result));
            var afterRejectedOverwrite = await context.OrderCommands.AsNoTracking()
                .Where(entity => entity.OrderId == command.OrderId)
                .Select(entity => entity.ResultJson).SingleAsync();
            Assert.Equal(savedJson, afterRejectedOverwrite);

            Assert.Equal(8, measurements.Count);
            Assert.Equal(2, measurements.Count(m => GetTag(m, "operation") == "find_submit"));
            Assert.Equal(3, measurements.Count(m => GetTag(m, "operation") == "find_submit_result"));
            Assert.Single(measurements, m => GetTag(m, "operation") == "append_command");
            Assert.Single(measurements, m => GetTag(m, "operation") == "save_submit_result" &&
                GetTag(m, "outcome") == "success");
            var error = Assert.Single(measurements, m => GetTag(m, "outcome") == "error");
            Assert.Equal("save_submit_result", GetTag(error, "operation"));
            Assert.All(measurements, m =>
            {
                Assert.True(m.Value >= 0);
                Assert.Equal(2, m.Tags.Length);
                if (GetTag(m, "operation") != "save_submit_result")
                {
                    Assert.Equal("success", GetTag(m, "outcome"));
                }
            });
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    [Theory]
    [InlineData("find_submit")]
    [InlineData("find_submit_result")]
    [InlineData("save_submit_result")]
    public async Task Operations_RecordConnectionFailureAndPreserveException(string operation)
    {
        var measurements = new ConcurrentQueue<Measurement>();
        using var listener = Listen(measurements);
        var interceptor = new FailingConnectionInterceptor();
        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Unused;Integrated Security=True;")
            .AddInterceptors(interceptor).Options;
        await using var context = new MatchEngineDbContext(options);
        var store = new SqlOrderCommandStore(context);
        var key = Guid.NewGuid();
        var result = new SubmitOrderResult(Guid.NewGuid(), Array.Empty<Trade>());

        Func<Task> action = operation switch
        {
            "find_submit" => () => store.FindSubmitByIdempotencyKeyAsync(key),
            "find_submit_result" => () => store.FindSubmitResultByIdempotencyKeyAsync(key),
            "save_submit_result" => () => store.SaveSubmitResultAsync(key, result),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        var exception = await Assert.ThrowsAsync<IOException>(action);
        Assert.Same(interceptor.Failure, exception);
        var measurement = Assert.Single(measurements);
        Assert.True(measurement.Value >= 0);
        Assert.Equal(2, measurement.Tags.Length);
        Assert.Equal(operation, GetTag(measurement, "operation"));
        Assert.Equal("error", GetTag(measurement, "outcome"));
    }

    private static MeterListener Listen(ConcurrentQueue<Measurement> measurements)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Persistence" &&
                instrument.Name == "matchengine.persistence.operation.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) =>
            measurements.Enqueue(new Measurement(value, tags.ToArray())));
        listener.Start();
        return listener;
    }

    private static string GetTag(Measurement measurement, string key) =>
        Assert.Single(measurement.Tags, tag => tag.Key == key).Value?.ToString()
        ?? throw new InvalidOperationException("Missing metric tag.");

    private sealed record Measurement(double Value, KeyValuePair<string, object?>[] Tags);

    private sealed class FailingConnectionInterceptor : DbConnectionInterceptor
    {
        public IOException Failure { get; } = new("Test connection failure.");

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<InterceptionResult>(Failure);
    }
}
