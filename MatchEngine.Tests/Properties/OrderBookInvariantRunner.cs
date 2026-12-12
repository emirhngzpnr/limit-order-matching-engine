namespace MatchEngine.Tests.Properties;

internal sealed class InvariantFailure(string property, int step, string detail)
    : Exception($"{property} at command {step}: {detail}")
{
    public string Property { get; } = property;
    public int Step { get; } = step;
}

internal sealed class ScenarioCoverage
{
    public int Trades { get; set; }
    public int PartialFills { get; set; }
    public int MultiTradeSubmissions { get; set; }
    public int SuccessfulCancels { get; set; }
    public int UnknownCancels { get; set; }
    public int BuyTrades { get; set; }
    public int SellTrades { get; set; }
    public int ReusedIds { get; set; }
}

internal static class OrderBookInvariantRunner
{
    private sealed class Accounting(SubmitOrderCommand command)
    {
        public SubmitOrderCommand Command { get; } = command;
        public long Filled { get; set; }
        public long Cancelled { get; set; }
    }

    public static ScenarioCoverage Run(IReadOnlyList<OrderCommand> commands)
    {
        var book = new OrderBook();
        var replay = new OrderBook();
        var reference = new ReferenceOrderBook();
        var accounting = new Dictionary<Guid, Accounting>();
        var allTrades = new List<TradeValue>();
        var replayTrades = new List<TradeValue>();
        var coverage = new ScenarioCoverage();
        var step = -1;
        void Require(bool condition, string property, string detail)
        {
            if (!condition) throw new InvariantFailure(property, step, detail);
        }
        void SameOrders(OrderValue[] expected, OrderValue[] actual, string property) =>
            Require(expected.SequenceEqual(actual), property,
                $"Expected [{string.Join("; ", expected.AsEnumerable())}], actual [{string.Join("; ", actual.AsEnumerable())}].");

        try
        {
            for (step = 0; step < commands.Count; step++)
            {
                switch (commands[step])
                {
                    case SubmitOrderCommand submit:
                    {
                        // Accounting is per submission lifecycle; inactive IDs may be reused.
                        if (accounting.ContainsKey(submit.OrderId)) coverage.ReusedIds++;
                        var expected = reference.Submit(submit);
                        accounting[submit.OrderId] = new Accounting(submit);
                        var actual = book.Submit(new Order(submit.OrderId, submit.Quantity,
                            submit.LimitPrice, submit.Side)).Select(TradeValue.From).ToArray();
                        Require(expected.SequenceEqual(actual), "reference_trades",
                            $"Expected [{string.Join("; ", expected)}], actual [{string.Join("; ", actual.AsEnumerable())}].");
                        foreach (var trade in actual)
                        {
                            Require(trade.Quantity > 0, "positive_trade", trade.ToString());
                            Require(accounting.ContainsKey(trade.BuyId) && accounting.ContainsKey(trade.SellId),
                                "known_trade_ids", trade.ToString());
                            var buy = accounting[trade.BuyId];
                            var sell = accounting[trade.SellId];
                            Require(buy.Command.Side == OrderSide.Buy && sell.Command.Side == OrderSide.Sell,
                                "trade_sides", trade.ToString());
                            Require(buy.Cancelled == 0 && sell.Cancelled == 0, "cancelled_cannot_match", trade.ToString());
                            Require(trade.Price <= buy.Command.LimitPrice && trade.Price >= sell.Command.LimitPrice,
                                "limit_prices", trade.ToString());
                            Require(trade.BuyId == submit.OrderId || trade.SellId == submit.OrderId,
                                "incoming_participates", trade.ToString());
                            buy.Filled += trade.Quantity;
                            sell.Filled += trade.Quantity;
                            Require(buy.Filled <= buy.Command.Quantity && sell.Filled <= sell.Command.Quantity,
                                "no_overfill", trade.ToString());
                        }
                        allTrades.AddRange(actual);
                        coverage.Trades += actual.Length;
                        if (actual.Length > 1) coverage.MultiTradeSubmissions++;
                        if (actual.Length > 0)
                        {
                            if (submit.Side == OrderSide.Buy) coverage.BuyTrades++;
                            else coverage.SellTrades++;
                        }
                        break;
                    }
                    case CancelOrderCommand cancel:
                    {
                        var before = reference.Active.FirstOrDefault(entry => entry.Command.OrderId == cancel.OrderId);
                        var cancelledQuantity = before?.Remaining ?? 0;
                        var expected = reference.Cancel(cancel.OrderId);
                        Require(book.Cancel(cancel.OrderId) == expected, "cancel_result", cancel.ToString());
                        if (expected)
                        {
                            accounting[cancel.OrderId].Cancelled = cancelledQuantity;
                            coverage.SuccessfulCancels++;
                        }
                        else coverage.UnknownCancels++;
                        break;
                    }
                    default: throw new ArgumentException("Unsupported generated command.");
                }

                var replayResult = OrderReplay.ApplyCommand(replay, commands[step]);
                if (replayResult is not null) replayTrades.AddRange(replayResult.Trades.Select(TradeValue.From));
                Require(allTrades.SequenceEqual(replayTrades), "replay_trades", "Trade stream diverged.");

                var buys = book.GetBuyOrders().Select(OrderValue.From).ToArray();
                var sells = book.GetSellOrders().Select(OrderValue.From).ToArray();
                var active = buys.Concat(sells).ToArray();
                var counts = book.GetCounts();
                Require(counts.BuyOrders == buys.Length && counts.SellOrders == sells.Length
                    && counts.BuyPriceLevels == buys.Select(row => row.Price).Distinct().Count()
                    && counts.SellPriceLevels == sells.Select(row => row.Price).Distinct().Count(),
                    "observed_counts", "Book counters differ from complete resting state.");
                Require(active.Select(order => order.Id).Distinct().Count() == active.Length,
                    "unique_active_ids", "Repeated active ID.");
                foreach (var item in active)
                {
                    Require(item.Remaining > 0 && item.Remaining <= item.Quantity,
                        "remaining_range", item.ToString());
                    var account = accounting[item.Id];
                    Require(account.Cancelled == 0, "cancelled_cannot_rest", item.ToString());
                    Require(account.Filled + item.Remaining == account.Command.Quantity,
                        "active_conservation", item.ToString());
                    if (item.Remaining < item.Quantity) coverage.PartialFills++;
                }
                foreach (var (id, account) in accounting)
                {
                    var remaining = active.Where(item => item.Id == id).Sum(item => (long)item.Remaining);
                    Require(account.Filled + account.Cancelled + remaining == account.Command.Quantity,
                        "quantity_conservation", $"Order {id} lost or gained quantity.");
                }
                Require(buys.Length == 0 || sells.Length == 0 ||
                    buys.Max(item => item.Price) < sells.Min(item => item.Price),
                    "uncrossed_book", "Compatible bid and ask remain after matching.");
                SameOrders(reference.Snapshot(OrderSide.Buy), buys, "reference_buys_fifo");
                SameOrders(reference.Snapshot(OrderSide.Sell), sells, "reference_sells_fifo");
                SameOrders(buys, replay.GetBuyOrders().Select(OrderValue.From).ToArray(), "replay_buys");
                SameOrders(sells, replay.GetSellOrders().Select(OrderValue.From).ToArray(), "replay_sells");
                OrderBookStructure.Verify(book, (condition, detail) => Require(condition, "index_levels", detail));

                var limit = 1 + step % OrderBook.MaxSnapshotOrdersPerSide;
                var limited = book.GetSnapshot(limit);
                SameOrders(buys.Take(limit).ToArray(), limited.BuyOrders.Select(OrderValue.From).ToArray(), "limited_buys");
                SameOrders(sells.Take(limit).ToArray(), limited.SellOrders.Select(OrderValue.From).ToArray(), "limited_sells");
                if (step % 17 == 0)
                {
                    // Continue replay from restored resting state, including subsequent fills/FIFO.
                    replay = OrderBook.RestoreCheckpoint(book.ExportCheckpoint(step + 1, DateTimeOffset.UnixEpoch));
                    SameOrders(buys, replay.GetBuyOrders().Select(OrderValue.From).ToArray(), "checkpoint_buys");
                    SameOrders(sells, replay.GetSellOrders().Select(OrderValue.From).ToArray(), "checkpoint_sells");
                    OrderBookStructure.Verify(replay,
                        (condition, detail) => Require(condition, "checkpoint_index_levels", detail));
                }
            }

            // Exercise both bulk and incremental replay APIs, including a nonempty prefix.
            var restored = OrderReplay.Replay(commands);
            var split = commands.Count / 2;
            var continued = OrderReplay.Replay(commands.Take(split));
            OrderReplay.Apply(continued, commands.Skip(split));
            foreach (var recovered in new[] { restored, continued })
            {
                SameOrders(book.GetBuyOrders().Select(OrderValue.From).ToArray(),
                    recovered.GetBuyOrders().Select(OrderValue.From).ToArray(), "bulk_replay_buys");
                SameOrders(book.GetSellOrders().Select(OrderValue.From).ToArray(),
                    recovered.GetSellOrders().Select(OrderValue.From).ToArray(), "bulk_replay_sells");
                OrderBookStructure.Verify(recovered,
                    (condition, detail) => Require(condition, "recovered_index_levels", detail));
            }
            return coverage;
        }
        catch (InvariantFailure) { throw; }
        catch (Exception exception)
        {
            throw new InvariantFailure("execution_" + exception.GetType().Name, step, exception.ToString());
        }
    }
}
