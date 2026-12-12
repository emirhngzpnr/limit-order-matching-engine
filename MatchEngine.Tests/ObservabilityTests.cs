using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using MatchEngine.Api.Telemetry;
using MatchEngine.Persistence;
using MatchEngine.Runtime;

namespace MatchEngine.Tests;

[Collection("Engine metrics")]
public class ObservabilityTests
{
    [Fact]
    public async Task Gauges_SeparateBufferedAdmissionAndActiveWorkAndClearOnStop()
    {
        GC.Collect();
        var values = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, active) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Runtime" && instrument.IsObservable)
                active.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            var side = tags.ToArray().SingleOrDefault(tag => tag.Key == "side").Value;
            Assert.All(tags.ToArray(), tag => Assert.Equal("side", tag.Key));
            values[instrument.Name + (side is null ? "" : ":" + side)] = value;
        });
        listener.Start();
        var store = new BlockingStore();
        var engine = await OrderEngine.StartAsync(store, capacity: 1, admissionTimeout: TimeSpan.FromSeconds(10));
        try
        {
            var first = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 5, 100, OrderSide.Buy));
            await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var buffered = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 3, 99, OrderSide.Buy));
            var pending = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 2, 110, OrderSide.Sell));
            listener.RecordObservableInstruments();
            Assert.Equal(1, values["matchengine.queue.depth"]);
            Assert.Equal(1, values["matchengine.queue.pending_admissions"]);
            Assert.Equal(1, values["matchengine.queue.capacity"]);
            Assert.Equal(0, values["matchengine.book.active_orders:buy"]);
            store.Release.TrySetResult();
            await Task.WhenAll(first, buffered, pending).WaitAsync(TimeSpan.FromSeconds(10));
            await engine.GetSnapshotAsync(); // A consumer boundary after published mutations.
            listener.RecordObservableInstruments();
            Assert.Equal(0, values["matchengine.queue.depth"]);
            Assert.Equal(0, values["matchengine.queue.pending_admissions"]);
            Assert.Equal(2, values["matchengine.book.active_orders:buy"]);
            Assert.Equal(1, values["matchengine.book.active_orders:sell"]);
            Assert.Equal(2, values["matchengine.book.active_price_levels:buy"]);
        }
        finally { store.Release.TrySetResult(); await engine.StopAsync(); }
        listener.RecordObservableInstruments();
        Assert.All(values, item => Assert.Equal(0, item.Value));
    }

    [Fact]
    public async Task Channel_PreservesEachProducerContextWithoutStartupOrPreviousRequestLeak()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("MatchEngine.") || source.Name == "Telemetry.Test",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("Telemetry.Test");
        using var startup = source.StartActivity("unrelated.startup");
        var store = new BlockingStore();
        var engine = await OrderEngine.StartAsync(store);
        try
        {
            Task<SubmitOrderResult> first;
            ActivityContext firstParent;
            using (var parent = source.StartActivity("http.first", ActivityKind.Server,
                new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded)))
            {
                firstParent = parent!.Context;
                first = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy));
            }
            await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Task<SubmitOrderResult> second;
            ActivityContext secondParent;
            using (var parent = source.StartActivity("http.second", ActivityKind.Server,
                new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded)))
            {
                secondParent = parent!.Context;
                second = engine.SubmitAsync(new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Sell));
            }
            store.Release.TrySetResult();
            await Task.WhenAll(first, second);
            await engine.StopAsync();
            foreach (var parent in new[] { firstParent, secondParent })
            {
                var processing = Assert.Single(spans, span => span.OperationName == "queue.process" && span.TraceId == parent.TraceId);
                Assert.Equal(parent.SpanId, processing.ParentSpanId);
                var matching = Assert.Single(spans, span => span.OperationName == "matching.submit" && span.TraceId == parent.TraceId);
                Assert.Equal(processing.SpanId, matching.ParentSpanId);
                Assert.Single(spans, span => span.OperationName == "queue.wait" && span.TraceId == parent.TraceId);
            }
            Assert.NotEqual(firstParent.TraceId, secondParent.TraceId);
            Assert.Same(startup, Activity.Current);
        }
        finally { store.Release.TrySetResult(); await engine.StopAsync(); }
    }

    [Fact]
    public void HttpTraceSanitizer_RemovesConcreteUrlsButRetainsRouteTemplates()
    {
        using var activity = new Activity("request").Start();
        activity.SetTag("url.full", "http://localhost/orders/secret");
        activity.SetTag("url.path", "/orders/secret");
        activity.SetTag("http.route", "/orders/{orderId}");
        new SafeTraceProcessor().OnEnd(activity);
        Assert.Null(activity.GetTagItem("url.full"));
        Assert.Null(activity.GetTagItem("url.path"));
        Assert.Equal("/orders/{orderId}", activity.GetTagItem("http.route"));
    }

    private sealed class BlockingStore : IOrderCommandStore
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task AppendAsync(OrderCommand command) { Started.TrySetResult(); await Release.Task; }
        public Task<IReadOnlyList<StoredOrderCommand>> ReadBatchAsync(long afterSequenceNumber, int batchSize) =>
            Task.FromResult<IReadOnlyList<StoredOrderCommand>>([]);
    }
}
