using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

[Collection("Engine metrics")]
public class AdmissionMetricsTests
{
    [Theory]
    [InlineData("submit", "timeout")]
    [InlineData("cancel", "timeout")]
    [InlineData("snapshot", "timeout")]
    [InlineData("submit", "waiter_limit")]
    [InlineData("cancel", "waiter_limit")]
    [InlineData("snapshot", "waiter_limit")]
    public async Task Admission_RecordsOneRejectionWithoutCountingItAsProcessed(string type, string reason)
    {
        var samples = new ConcurrentQueue<Sample>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Runtime" &&
                instrument.Name is "matchengine.requests.admission.rejected" or "matchengine.requests.processed")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            samples.Enqueue(new Sample(instrument.Name, value, tags.ToArray())));
        listener.Start();

        var queue = new OrderCommandQueue(new OrderCommandProcessor(new Store(), new OrderBook()),
            capacity: 1,
            admissionTimeout: reason == "timeout" ? TimeSpan.FromMilliseconds(20) : TimeSpan.FromSeconds(10),
            maxPendingAdmissions: 1);
        var first = queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
        Task? waiting = reason == "waiter_limit" ? queue.GetSnapshotAsync() : null;
        Task rejected = type switch
        {
            "submit" => queue.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 100, OrderSide.Buy)),
            "cancel" => queue.CancelAsync(new CancelOrderCommand(Guid.NewGuid())),
            _ => queue.GetSnapshotAsync()
        };
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            if (reason == "timeout")
                await Assert.ThrowsAsync<QueueAdmissionTimeoutException>(() => rejected.WaitAsync(timeout));
            else
                await Assert.ThrowsAsync<QueueAdmissionLimitException>(() => rejected.WaitAsync(timeout));

            var rejection = Assert.Single(samples);
            Assert.Equal("matchengine.requests.admission.rejected", rejection.Name);
            Assert.Equal(1, rejection.Value);
            Assert.Equal(2, rejection.Tags.Length);
            Assert.Contains(rejection.Tags, tag => tag.Key == "request.type" && Equals(tag.Value, type));
            Assert.Contains(rejection.Tags, tag => tag.Key == "reason" && Equals(tag.Value, reason));
        }
        finally
        {
            var consumer = queue.RunAsync();
            try
            {
                await first.WaitAsync(timeout);
                if (waiting is not null) await waiting.WaitAsync(timeout);
            }
            finally
            {
                queue.Complete();
                await consumer.WaitAsync(timeout);
            }
        }
        Assert.Single(samples, sample => sample.Name == "matchengine.requests.admission.rejected");
        Assert.Equal(waiting is null ? 1 : 2,
            samples.Where(sample => sample.Name == "matchengine.requests.processed").Sum(sample => sample.Value));
    }

    [Fact]
    public async Task Admission_ClosureDoesNotCountAsOverload()
    {
        long count = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "matchengine.requests.admission.rejected" &&
                instrument.Meter.Name == "MatchEngine.Runtime") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref count, value));
        listener.Start();
        var queue = new OrderCommandQueue(new OrderCommandProcessor(new Store(), new OrderBook()));
        queue.Complete();
        await Assert.ThrowsAsync<System.Threading.Channels.ChannelClosedException>(() => queue.GetSnapshotAsync());
        Assert.Equal(0, count);
    }

    private sealed record Sample(string Name, long Value, KeyValuePair<string, object?>[] Tags);
    private sealed class Store : IOrderCommandStore
    {
        public Task AppendAsync(OrderCommand command) => Task.CompletedTask;
        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long after, int size)
            => Task.FromResult<IReadOnlyList<StoredOrderCommand>>(Array.Empty<StoredOrderCommand>());
    }
}
