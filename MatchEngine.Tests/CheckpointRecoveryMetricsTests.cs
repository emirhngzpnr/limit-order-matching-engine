using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MatchEngine.Persistence;
using MatchEngine.Tests.Infrastructure;

namespace MatchEngine.Tests;

[Collection("Engine metrics")]
public class CheckpointRecoveryMetricsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Checkpoint_RecordsFullDurationAndFailureWithoutChangingFailStop(bool fail)
    {
        var observed = new ConcurrentQueue<(double Value, object? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, active) =>
        {
            if (instrument.Name == "matchengine.checkpoint.duration") active.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) =>
        {
            Assert.Equal("outcome", Assert.Single(tags.ToArray()).Key);
            observed.Enqueue((value, tags[0].Value));
        });
        listener.Start();
        var store = new CheckpointTestStore { FailCheckpoint = fail };
        var processor = new OrderCommandProcessor(store, new OrderBook(), checkpointEveryCommands: 1);
        var command = new SubmitOrderCommand(Guid.NewGuid(), 1, 100, OrderSide.Buy);
        if (fail) await Assert.ThrowsAsync<IOException>(() => processor.SubmitAsync(command));
        else await processor.SubmitAsync(command);
        var sample = Assert.Single(observed);
        Assert.True(sample.Value >= 0);
        Assert.Equal(fail ? "error" : "success", sample.Outcome);
        Assert.Equal(fail, processor.RequiresRecovery);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_RecordsSecondsAndBoundedModeOutcomeTags(bool fail)
    {
        var observed = new ConcurrentQueue<(double Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, active) =>
        {
            if (instrument.Meter.Name == "MatchEngine.Persistence" && instrument.Name == "matchengine.recovery.duration")
            {
                Assert.Equal("s", instrument.Unit);
                active.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, value, tags, _) => observed.Enqueue((value, tags.ToArray())));
        listener.Start();
        var recovery = new OrderBookRecovery(new CheckpointTestStore { FailCheckpointRead = fail });
        if (fail) await Assert.ThrowsAsync<IOException>(() => recovery.RestoreStateAsync());
        else await recovery.RestoreStateAsync();
        var sample = Assert.Single(observed);
        Assert.True(sample.Value >= 0);
        Assert.Equal(2, sample.Tags.Length);
        Assert.Equal("full", sample.Tags.Single(tag => tag.Key == "mode").Value);
        Assert.Equal(fail ? "error" : "success", sample.Tags.Single(tag => tag.Key == "outcome").Value);
    }
}
