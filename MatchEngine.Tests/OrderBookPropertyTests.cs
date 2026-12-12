using System.Collections;
using System.Reflection;
using MatchEngine.Tests.Properties;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace MatchEngine.Tests;

public class OrderBookPropertyTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> SeedsAndShapes()
    {
        foreach (var seed in new[] { 0, 1, 42, 20261212, -1, int.MinValue, int.MaxValue, 8675309 })
            foreach (var shape in Enum.GetValues<ScenarioShape>())
                yield return [seed, shape.ToString()];
    }

    [Theory]
    [MemberData(nameof(SeedsAndShapes))]
    public void GeneratedCommands_PreserveInvariantsAndMatchReference(int seed, string shape)
    {
        var commands = OrderScenario.Generate(seed, Enum.Parse<ScenarioShape>(shape), 256);
        var coverage = Check(seed, shape, commands);
        // Guard against a generator that accidentally produces only trivial nonmatching books.
        Assert.True(coverage.Trades > 0);
        Assert.True(coverage.PartialFills > 0);
        Assert.True(coverage.SuccessfulCancels > 0);
        Assert.True(coverage.UnknownCancels > 0);
        Assert.True(coverage.BuyTrades > 0 && coverage.SellTrades > 0);
        output.WriteLine($"Trades={coverage.Trades}, partial observations={coverage.PartialFills}, " +
            $"multi-trade submits={coverage.MultiTradeSubmissions}, cancels={coverage.SuccessfulCancels}, " +
            $"unknown cancels={coverage.UnknownCancels}");
    }

    [Theory]
    [InlineData(OrderSide.Buy)]
    [InlineData(OrderSide.Sell)]
    public void GeneratedFifoSweep_CancelsPartialOrderAndReusesInactiveId(OrderSide restingSide)
    {
        const int seed = 314159;
        var commands = new List<OrderCommand>();
        var opposite = restingSide == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;
        // Worse levels arrive first. Several orders share each level.
        var ordinal = 1;
        for (var level = 5; level >= 0; level--)
        {
            var price = restingSide == OrderSide.Sell ? 100 + level : 100 - level;
            for (var position = 0; position < 4; position++)
                commands.Add(new SubmitOrderCommand(OrderScenario.Id(seed, ordinal++),
                    3 + position, price, restingSide));
        }
        var bestId = ((SubmitOrderCommand)commands[20]).OrderId;
        commands.Add(new SubmitOrderCommand(OrderScenario.Id(seed, ordinal++), 1, 100, opposite));
        commands.Add(new CancelOrderCommand(bestId));
        commands.Add(new CancelOrderCommand(bestId));
        // Reusing a cancelled ID starts a fresh lifecycle at the tail of its price level.
        commands.Add(new SubmitOrderCommand(bestId, 7, 100, restingSide));
        var sweepPrice = restingSide == OrderSide.Sell ? 105 : 95;
        var sweepId = OrderScenario.Id(seed, ordinal++);
        commands.Add(new SubmitOrderCommand(sweepId, 500, sweepPrice, opposite));
        // The first resting ID was fully filled by the sweep and can also be reused.
        commands.Add(new SubmitOrderCommand(((SubmitOrderCommand)commands[0]).OrderId,
            2, sweepPrice, restingSide));
        var coverage = Check(seed, $"fifo-sweep-{restingSide}", commands.ToArray());
        Assert.True(coverage.MultiTradeSubmissions > 0);
        Assert.Equal(2, coverage.ReusedIds);
        Assert.Equal(1, coverage.SuccessfulCancels);
        Assert.Equal(1, coverage.UnknownCancels);
    }

    [Theory]
    [InlineData(OrderSide.Buy)]
    [InlineData(OrderSide.Sell)]
    public void BoundaryQuantitiesAndPrices_ConserveQuantityWithoutOverflow(OrderSide side)
    {
        const int seed = 271828;
        var opposite = side == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;
        OrderCommand[] commands =
        [
            new SubmitOrderCommand(OrderScenario.Id(seed, 1), int.MaxValue, 1, side),
            new SubmitOrderCommand(OrderScenario.Id(seed, 2), int.MaxValue - 1, 1, opposite),
            new CancelOrderCommand(OrderScenario.Id(seed, 1)),
            new SubmitOrderCommand(OrderScenario.Id(seed, 1), int.MaxValue, int.MaxValue, side),
            new SubmitOrderCommand(OrderScenario.Id(seed, 3), int.MaxValue, int.MaxValue, opposite),
            new CancelOrderCommand(OrderScenario.Id(seed, 1))
        ];
        Check(seed, $"boundaries-{side}", commands);
    }

    [Fact]
    public void EmptySequence_HasIdenticalReplayAndEmptyStructures() => Check(0, "empty", []);

    [Fact]
    public void Generator_IsDeterministicIncludingOrderIdentities()
    {
        var first = OrderScenario.Generate(42, ScenarioShape.Mixed, 256);
        Assert.Equal(first, OrderScenario.Generate(42, ScenarioShape.Mixed, 256));
        Assert.False(first.SequenceEqual(OrderScenario.Generate(43, ScenarioShape.Mixed, 256)));
    }

    [Fact]
    public void Shrinker_ProducesDeletionMinimalReproducibleSequence()
    {
        var commands = OrderScenario.Generate(42, ScenarioShape.Mixed, 64);
        var first = commands.OfType<SubmitOrderCommand>().First();
        var last = commands.OfType<SubmitOrderCommand>().Last();
        bool Fails(OrderCommand[] candidate) => candidate.Contains(first) && candidate.Contains(last);
        var minimal = OrderScenario.Minimize(commands, Fails);
        Assert.Equal(new OrderCommand[] { first, last }, minimal);
        Assert.True(Fails(minimal));
        for (var index = 0; index < minimal.Length; index++)
            Assert.False(Fails(minimal.Where((_, position) => position != index).ToArray()));
        Assert.Equal(minimal, OrderScenario.Minimize(commands, Fails));
        Assert.Contains(first.OrderId.ToString(), OrderScenario.Format(minimal));
    }

    [Theory]
    [InlineData("missing_index")]
    [InlineData("orphaned_index")]
    [InlineData("missing_levels")]
    public void StructureInspector_DetectsDeliberateIndexLevelCorruption(string corruption)
    {
        var book = new OrderBook();
        var id = OrderScenario.Id(7, 1);
        book.Submit(new Order(id, 5, 100, OrderSide.Buy));
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var index = (IDictionary)typeof(OrderBook).GetField("_ordersById", flags)!.GetValue(book)!;
        switch (corruption)
        {
            case "missing_index": index.Remove(id); break;
            case "orphaned_index": index.Add(OrderScenario.Id(7, 2), index[id]); break;
            case "missing_levels":
                ((IDictionary)typeof(OrderBook).GetField("_buyLevels", flags)!.GetValue(book)!).Clear();
                break;
        }
        Assert.Throws<InvariantFailure>(() => OrderBookStructure.Verify(book,
            (condition, detail) =>
            {
                if (!condition) throw new InvariantFailure("index_levels", 0, detail);
            }));
    }

    private ScenarioCoverage Check(int seed, string shape, OrderCommand[] commands)
    {
        output.WriteLine($"Seed={seed}; shape={shape}; commands={commands.Length}");
        try { return OrderBookInvariantRunner.Run(commands); }
        catch (InvariantFailure original)
        {
            bool SameFailure(OrderCommand[] candidate)
            {
                try { OrderBookInvariantRunner.Run(candidate); return false; }
                catch (InvariantFailure failure) { return failure.Property == original.Property; }
            }
            // Anything after the failing command cannot explain that failure.
            var prefix = commands.Take(Math.Min(commands.Length, original.Step + 1)).ToArray();
            var minimal = OrderScenario.Minimize(prefix, SameFailure);
            InvariantFailure reproduced;
            try
            {
                OrderBookInvariantRunner.Run(minimal);
                throw new XunitException("Counterexample did not reproduce.");
            }
            catch (InvariantFailure failure) { reproduced = failure; }
            throw new XunitException($"Seed={seed}; shape={shape}; original commands={commands.Length}; " +
                $"deletion-1-minimal commands={minimal.Length}.{Environment.NewLine}" +
                $"Original: {original.Message}{Environment.NewLine}" +
                $"Minimized: {reproduced.Message}{Environment.NewLine}" +
                $"OrderCommand[] commands = [{Environment.NewLine}{OrderScenario.Format(minimal)}{Environment.NewLine}];");
        }
    }
}
