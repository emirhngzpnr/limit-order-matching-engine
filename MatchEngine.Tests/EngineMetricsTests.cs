using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

[CollectionDefinition("Engine metrics", DisableParallelization = true)]
public class EngineMetricsCollection
{
}

[Collection("Engine metrics")]
public class EngineMetricsTests
{
    [Fact]
    public async Task Queue_RecordsMetricsForSuccessfulSubmit()
    {
        var measurements = new ConcurrentQueue<Measurement>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Runtime" &&
                (instrument.Name == "matchengine.requests.processed" ||
                 instrument.Name == "matchengine.request.processing.duration"))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, state) =>
            {
                measurements.Enqueue(new Measurement(
                    instrument.Name,
                    value,
                    tags.ToArray()));
            });

        listener.SetMeasurementEventCallback<double>(
            (instrument, value, tags, state) =>
            {
                measurements.Enqueue(new Measurement(
                    instrument.Name,
                    value,
                    tags.ToArray()));
            });

        listener.Start();

        var processor = new OrderCommandProcessor(
            new InMemoryCommandStore(),
            new OrderBook());

        var queue = new OrderCommandQueue(processor);

        var consumerTask = queue.RunAsync();

        try
        {
            await queue.SubmitAsync(
                new SubmitOrderCommand(
                    Guid.NewGuid(),
                    5,
                    100,
                    OrderSide.Buy))
                .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            queue.Complete();

            await consumerTask.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var count = Assert.Single(
            measurements, measurement =>
                measurement.Name == "matchengine.requests.processed");

        Assert.Equal(1d, count.Value);

        var duration = Assert.Single(
            measurements, measurement =>
                measurement.Name ==
                "matchengine.request.processing.duration");

        Assert.True(duration.Value >= 0);

        Assert.Equal(2, measurements.Count);

        foreach (var measurement in measurements)
        {
            var tags = measurement.Tags.ToDictionary(
                tag => tag.Key,
                tag => tag.Value);

            Assert.Equal(2, tags.Count);
            Assert.Equal("submit", tags["request.type"]);
            Assert.Equal("success", tags["outcome"]);
        }
    }

    [Fact]
    public async Task Queue_RecordsMetricsWhenPersistenceFails()
    {
        var measurements = new ConcurrentQueue<Measurement>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Runtime" &&
                (instrument.Name == "matchengine.requests.processed" ||
                 instrument.Name == "matchengine.request.processing.duration"))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<long>(
            (instrument, value, tags, state) =>
            {
                measurements.Enqueue(new Measurement(
                    instrument.Name,
                    value,
                    tags.ToArray()));
            });

        listener.SetMeasurementEventCallback<double>(
            (instrument, value, tags, state) =>
            {
                measurements.Enqueue(new Measurement(
                    instrument.Name,
                    value,
                    tags.ToArray()));
            });

        listener.Start();

        var book = new OrderBook();

        var processor = new OrderCommandProcessor(
            new FailingCommandStore(),
            book);

        var queue = new OrderCommandQueue(processor);

        // Tüketici başlamadan isteği kuyruğa bırak.
        var submitTask = queue.SubmitAsync(
            new SubmitOrderCommand(
                Guid.NewGuid(),
                5,
                100,
                OrderSide.Buy));

        queue.Complete();

        var consumerTask = queue.RunAsync();

        var timeout = TimeSpan.FromSeconds(10);

        await Assert.ThrowsAsync<IOException>(
            () => submitTask.WaitAsync(timeout));

        await Assert.ThrowsAsync<IOException>(
            () => consumerTask.WaitAsync(timeout));

        Assert.True(processor.RequiresRecovery);
        Assert.Empty(book.GetBuyOrders());

        var count = Assert.Single(
            measurements, measurement =>
                measurement.Name == "matchengine.requests.processed");

        Assert.Equal(1d, count.Value);

        var duration = Assert.Single(
            measurements, measurement =>
                measurement.Name ==
                "matchengine.request.processing.duration");

        Assert.True(duration.Value >= 0);

        Assert.Equal(2, measurements.Count);

        foreach (var measurement in measurements)
        {
            var tags = measurement.Tags.ToDictionary(
                tag => tag.Key,
                tag => tag.Value);

            Assert.Equal(2, tags.Count);
            Assert.Equal("submit", tags["request.type"]);
            Assert.Equal("error", tags["outcome"]);
        }
    }
    private sealed record Measurement(
        string Name,
        double Value,
        KeyValuePair<string, object?>[] Tags);

    private sealed class InMemoryCommandStore : IOrderCommandStore
    {
        public Task AppendAsync(OrderCommand command)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            throw new NotSupportedException();
        }
    }
    private sealed class FailingCommandStore : IOrderCommandStore
    {
        public Task AppendAsync(OrderCommand command)
        {
            return Task.FromException(
                new IOException("Test için kayıt hatası."));
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            throw new NotSupportedException();
        }
    }
}