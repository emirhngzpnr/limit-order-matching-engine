using MatchEngine.Persistence;
using MatchEngine.Runtime;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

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

    [Fact]
    public async Task Queue_RecordsWaitingDurationBeforeProcessing()
    {
        var measurements = new ConcurrentQueue<Measurement>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Runtime" &&
                instrument.Name == "matchengine.request.wait.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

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

        long beforeSubmit = Stopwatch.GetTimestamp();

        // Tüketici henüz çalışmıyor.
        var submitTask = queue.SubmitAsync(
            new SubmitOrderCommand(
                Guid.NewGuid(),
                5,
                100,
                OrderSide.Buy));

        long afterSubmit = Stopwatch.GetTimestamp();

        queue.Complete();

        long beforeConsumerStart = Stopwatch.GetTimestamp();

        var consumerTask = queue.RunAsync();

        await Task.WhenAll(submitTask, consumerTask)
            .WaitAsync(TimeSpan.FromSeconds(10));

        long afterCompletion = Stopwatch.GetTimestamp();

        var measurement = Assert.Single(measurements);

        Assert.Equal(
            "matchengine.request.wait.duration",
            measurement.Name);

        double minimumWait = Stopwatch.GetElapsedTime(
            afterSubmit,
            beforeConsumerStart).TotalSeconds;

        double maximumWait = Stopwatch.GetElapsedTime(
            beforeSubmit,
            afterCompletion).TotalSeconds;

        Assert.InRange(
            measurement.Value,
            minimumWait,
            maximumWait);

        var tags = measurement.Tags.ToDictionary(
            tag => tag.Key,
            tag => tag.Value);

        Assert.Single(tags);
        Assert.Equal("submit", tags["request.type"]);
    }

    [Fact]
    public async Task Queue_RecordsWaitForRequestSubmittedToFullChannel()
    {
        var measurements = new ConcurrentQueue<Measurement>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Runtime" &&
                instrument.Name == "matchengine.request.wait.duration")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };

        listener.SetMeasurementEventCallback<double>(
            (instrument, value, tags, state) =>
            {
                measurements.Enqueue(new Measurement(
                    instrument.Name,
                    value,
                    tags.ToArray()));
            });

        listener.Start();

        var store = new BlockingCommandStore();

        var processor = new OrderCommandProcessor(
            store,
            new OrderBook());

        var queue = new OrderCommandQueue(processor, capacity: 1);
        var timeout = TimeSpan.FromSeconds(10);

        // Tüketici başlamadığı için ilk istek kanalı doldurur.
        var submitTask = queue.SubmitAsync(
            new SubmitOrderCommand(
                Guid.NewGuid(),
                5,
                100,
                OrderSide.Buy));

        long beforeSnapshot = Stopwatch.GetTimestamp();

        // Kanal dolu: bu isteğin WriteAsync çağrısı bekleyecek.
        var snapshotTask = queue.GetSnapshotAsync(limit: 10);

        long afterSnapshot = Stopwatch.GetTimestamp();

        var consumerTask = queue.RunAsync();

        long beforeRelease = 0;

        try
        {
            await store.AppendStarted.Task.WaitAsync(timeout);

            Assert.False(snapshotTask.IsCompleted);

            beforeRelease = Stopwatch.GetTimestamp();

            store.AllowAppend.TrySetResult(true);

            await Task.WhenAll(submitTask, snapshotTask)
                .WaitAsync(timeout);
        }
        finally
        {
            store.AllowAppend.TrySetResult(true);
            queue.Complete();

            await consumerTask.WaitAsync(timeout);
        }

        long afterCompletion = Stopwatch.GetTimestamp();

        Assert.Equal(2, measurements.Count);

        var snapshotWait = Assert.Single(
            measurements,
            measurement => measurement.Tags.Any(tag =>
                tag.Key == "request.type" &&
                Equals(tag.Value, "snapshot")));

        double minimumWait = Stopwatch.GetElapsedTime(
            afterSnapshot,
            beforeRelease).TotalSeconds;

        double maximumWait = Stopwatch.GetElapsedTime(
            beforeSnapshot,
            afterCompletion).TotalSeconds;

        Assert.InRange(
            snapshotWait.Value,
            minimumWait,
            maximumWait);

        var snapshot = await snapshotTask;

        Assert.Single(snapshot.BuyOrders);
        Assert.Empty(snapshot.SellOrders);
    }
    private sealed class BlockingCommandStore : IOrderCommandStore
    {
        public TaskCompletionSource<bool> AppendStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> AllowAppend { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task AppendAsync(OrderCommand command)
        {
            AppendStarted.TrySetResult(true);

            await AllowAppend.Task;
        }

        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(
            long afterSequenceNumber,
            int batchSize)
        {
            throw new NotSupportedException();
        }
    }
}