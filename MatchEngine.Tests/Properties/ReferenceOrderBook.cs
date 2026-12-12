namespace MatchEngine.Tests.Properties;

// Deliberately slow: arrival-ordered list and full scans, no production matching helpers.
internal sealed class ReferenceOrderBook
{
    internal sealed class Entry(SubmitOrderCommand command, long arrival)
    {
        public SubmitOrderCommand Command { get; } = command;
        public long Arrival { get; } = arrival;
        public int Remaining { get; set; } = command.Quantity;
    }

    private readonly List<Entry> _active = [];
    private long _arrival;
    public IReadOnlyList<Entry> Active => _active;

    public IReadOnlyList<TradeValue> Submit(SubmitOrderCommand command)
    {
        if (_active.Any(entry => entry.Command.OrderId == command.OrderId))
            throw new ArgumentException("Duplicate active ID in generated sequence.");

        var remaining = command.Quantity;
        var trades = new List<TradeValue>();
        while (remaining > 0)
        {
            Entry? best = null;
            foreach (var candidate in _active)
            {
                var resting = candidate.Command;
                if (resting.Side == command.Side) continue;
                var compatible = command.Side == OrderSide.Buy
                    ? resting.LimitPrice <= command.LimitPrice
                    : resting.LimitPrice >= command.LimitPrice;
                if (!compatible) continue;

                // Equal prices keep the first entry encountered in arrival order.
                if (best is null || (command.Side == OrderSide.Buy
                    ? resting.LimitPrice < best.Command.LimitPrice
                    : resting.LimitPrice > best.Command.LimitPrice))
                    best = candidate;
            }

            if (best is null) break;
            var filled = remaining < best.Remaining ? remaining : best.Remaining;
            trades.Add(new TradeValue(
                command.Side == OrderSide.Buy ? command.OrderId : best.Command.OrderId,
                command.Side == OrderSide.Sell ? command.OrderId : best.Command.OrderId,
                best.Command.LimitPrice, filled));
            remaining -= filled;
            best.Remaining -= filled;
            if (best.Remaining == 0) _active.Remove(best);
        }

        if (remaining > 0)
            _active.Add(new Entry(command, _arrival++) { Remaining = remaining });
        return trades;
    }

    public bool Cancel(Guid id)
    {
        var entry = _active.Find(item => item.Command.OrderId == id);
        return entry is not null && _active.Remove(entry);
    }

    public OrderValue[] Snapshot(OrderSide side)
    {
        var entries = _active.Where(entry => entry.Command.Side == side);
        return (side == OrderSide.Buy
                ? entries.OrderByDescending(entry => entry.Command.LimitPrice)
                : entries.OrderBy(entry => entry.Command.LimitPrice))
            .ThenBy(entry => entry.Arrival)
            .Select(entry => new OrderValue(entry.Command.OrderId, side,
                entry.Command.Quantity, entry.Command.LimitPrice, entry.Remaining)).ToArray();
    }
}

internal sealed record TradeValue(Guid BuyId, Guid SellId, int Price, int Quantity)
{
    public static TradeValue From(Trade trade) =>
        new(trade.BuyOrderId, trade.SellOrderId, trade.Price, trade.Quantity);
}

internal sealed record OrderValue(Guid Id, OrderSide Side, int Quantity, int Price, int Remaining)
{
    public static OrderValue From(OrderSnapshot snapshot) => new(snapshot.Order.Id,
        snapshot.Order.Side, snapshot.Order.Quantity, snapshot.Order.LimitPrice,
        snapshot.RemainingQuantity);
}
