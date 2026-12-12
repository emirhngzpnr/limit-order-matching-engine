using System.Buffers.Binary;

namespace MatchEngine.Tests.Properties;

internal enum ScenarioShape { Mixed, DenseFifo, SparsePrices, CancellationHeavy, Sweep }

internal static class OrderScenario
{
    // Explicit PRNG algorithm avoids dependence on System.Random's implementation version.
    private sealed class Generator(int seed)
    {
        private uint _state = unchecked((uint)seed) ^ 0x9E3779B9u;
        public int Next(int exclusiveMax)
        {
            _state = unchecked(_state * 1664525u + 1013904223u);
            return (int)((_state >> 8) % (uint)exclusiveMax);
        }
    }

    public static Guid Id(int seed, int ordinal)
    {
        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(bytes, seed);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[4..], ordinal);
        bytes[15] = 1;
        return new Guid(bytes);
    }

    public static OrderCommand[] Generate(int seed, ScenarioShape shape, int length)
    {
        var random = new Generator(seed);
        var reference = new ReferenceOrderBook();
        var commands = new List<OrderCommand>();
        var nextId = 1;
        while (commands.Count < length)
        {
            OrderCommand command;
            var cancelPercent = shape == ScenarioShape.CancellationHeavy ? 60 : 25;
            if (random.Next(100) < cancelPercent)
            {
                var id = reference.Active.Count > 0 && random.Next(4) != 0
                    ? reference.Active[random.Next(reference.Active.Count)].Command.OrderId
                    : Id(seed, -nextId++);
                command = new CancelOrderCommand(id);
                reference.Cancel(id);
            }
            else
            {
                var side = random.Next(2) == 0 ? OrderSide.Buy : OrderSide.Sell;
                var price = shape switch
                {
                    ScenarioShape.DenseFifo => 100,
                    ScenarioShape.SparsePrices => 1 + random.Next(40) * 1000,
                    _ => 95 + random.Next(11)
                };
                var quantity = shape == ScenarioShape.Sweep ? 1 + random.Next(80) : 1 + random.Next(12);
                // Bias toward crossing or partially filling an actual resting order.
                if (reference.Active.Count > 0 && random.Next(3) == 0)
                {
                    var target = reference.Active[random.Next(reference.Active.Count)];
                    side = target.Command.Side == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;
                    price = target.Command.LimitPrice;
                    quantity = 1 + random.Next(target.Remaining + 2);
                }
                var submit = new SubmitOrderCommand(Id(seed, nextId++), quantity, price, side);
                reference.Submit(submit);
                command = submit;
            }
            commands.Add(command);
        }
        return commands.ToArray();
    }

    // Chunk removal followed by single deletion to a fixed point gives a deletion-1-minimal
    // counterexample for the same failure category, not a globally shortest/value-minimal case.
    public static OrderCommand[] Minimize(OrderCommand[] commands, Func<OrderCommand[], bool> fails)
    {
        var current = commands;
        for (var chunk = Math.Max(1, current.Length / 2); chunk >= 1; chunk /= 2)
        {
            var changed = true;
            while (changed)
            {
                changed = false;
                for (var start = 0; start < current.Length; start += chunk)
                {
                    var candidate = current.Take(start).Concat(current.Skip(start + chunk)).ToArray();
                    if (!fails(candidate)) continue;
                    current = candidate;
                    changed = true;
                    break;
                }
            }
        }
        return current;
    }

    public static string Format(IEnumerable<OrderCommand> commands) => string.Join(
        Environment.NewLine, commands.Select(command => command switch
        {
            SubmitOrderCommand submit =>
                $"new SubmitOrderCommand(Guid.Parse(\"{submit.OrderId}\"), {submit.Quantity}, {submit.LimitPrice}, OrderSide.{submit.Side}),",
            CancelOrderCommand cancel => $"new CancelOrderCommand(Guid.Parse(\"{cancel.OrderId}\")),",
            _ => throw new ArgumentException("Unsupported test command.")
        }));
}
