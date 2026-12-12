namespace MatchEngine
{
    public class OrderBook
    {
        public const int MaxSnapshotOrdersPerSide = 100;
        private int _buyOrderCount;
        private int _sellOrderCount;

        // Read only on the single consumer; scrape callbacks use separately published values.
        public OrderBookCounts GetCounts() => new(_buyOrderCount, _sellOrderCount, _buyLevels.Count, _sellLevels.Count);

        // Alış fiyatları: yüksekten düşüğe.
        private readonly SortedDictionary<int, PriceLevel> _buyLevels =
            new(Comparer<int>.Create(
                (first, second) => second.CompareTo(first)));

        // Satış fiyatları: düşükten yükseğe.
        private readonly SortedDictionary<int, PriceLevel> _sellLevels =
            new();

        // Emir kimliğinden doğrudan listedeki düğüme ulaşırız.
        private readonly Dictionary<Guid, LinkedListNode<RestingOrder>>
            _ordersById = new();

        // Read-only preflight. Callers must serialize validation, persistence and application.
        public void ValidateSubmit(Order order)
        {
            ArgumentNullException.ThrowIfNull(order);
            // Immutable order values are validated by the Order constructor.
            if (_ordersById.ContainsKey(order.Id))
            {
                throw new ArgumentException(
                    "Aynı kimlikle bekleyen bir emir zaten bulunuyor.",
                    nameof(order));
            }
        }

        public IReadOnlyList<Trade> Submit(Order order)
        {
            ValidateSubmit(order);

            bool isBuy = order.Side == OrderSide.Buy;

            var oppositeLevels = isBuy
                ? _sellLevels
                : _buyLevels;

            var incoming = new RestingOrder(order);
            var trades = new List<Trade>();

            while (incoming.RemainingQuantity > 0 &&
                   oppositeLevels.Count > 0)
            {
                var bestLevel = oppositeLevels.First().Value;

                bool pricesMatch = isBuy
                    ? bestLevel.Price <= order.LimitPrice
                    : bestLevel.Price >= order.LimitPrice;

                if (!pricesMatch)
                {
                    break;
                }

                var restingNode = bestLevel.Orders.First
                    ?? throw new InvalidOperationException(
                        "Fiyat seviyesi boş olmamalıdır.");

                var resting = restingNode.Value;

                int filledQuantity = Math.Min(
                    incoming.RemainingQuantity,
                    resting.RemainingQuantity);

                incoming.Fill(filledQuantity);
                resting.Fill(filledQuantity);

                trades.Add(new Trade(
                    price: bestLevel.Price,
                    quantity: filledQuantity,
                    sellOrderId: isBuy ? resting.Order.Id : order.Id,
                    buyOrderId: isBuy ? order.Id : resting.Order.Id));

                if (resting.RemainingQuantity == 0)
                {
                    RemoveRestingOrder(restingNode);
                }
            }

            if (incoming.RemainingQuantity > 0)
            {
                AddRestingOrder(incoming);
            }

            return trades;
        }

        public void ValidateCancel(Guid orderId)
        {
            if (orderId == Guid.Empty)
            {
                throw new ArgumentException("Order ID must not be empty.", nameof(orderId));
            }
        }

        public bool Cancel(Guid orderId)
        {
            ValidateCancel(orderId);
            if (!_ordersById.TryGetValue(orderId, out var node))
            {
                return false;
            }

            RemoveRestingOrder(node);

            return true;
        }

        public OrderSnapshot[] GetBuyOrders()
        {
            return EnumerateOrders(_buyLevels)
                .Select(order => new OrderSnapshot(
                    order.Order,
                    order.RemainingQuantity))
                .ToArray();
        }

        public OrderSnapshot[] GetSellOrders()
        {
            return EnumerateOrders(_sellLevels)
                .Select(order => new OrderSnapshot(
                    order.Order,
                    order.RemainingQuantity))
                .ToArray();
        }

        public OrderBookSnapshot GetSnapshot(int limit)
        {
            if (limit < 1 || limit > MaxSnapshotOrdersPerSide)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(limit),
                    $"Limit 1 ile {MaxSnapshotOrdersPerSide} arasında olmalıdır.");
            }

            var buys = EnumerateOrders(_buyLevels)
                .Take(limit)
                .Select(order => new OrderSnapshot(
                    order.Order,
                    order.RemainingQuantity))
                .ToArray();

            var sells = EnumerateOrders(_sellLevels)
                .Take(limit)
                .Select(order => new OrderSnapshot(
                    order.Order,
                    order.RemainingQuantity))
                .ToArray();

            return new OrderBookSnapshot(buys, sells);
        }

        public OrderBookCheckpoint ExportCheckpoint(long lastAppliedSequenceNumber, DateTimeOffset createdAtUtc)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(lastAppliedSequenceNumber);
            if (createdAtUtc == default || createdAtUtc.Offset != TimeSpan.Zero)
                throw new ArgumentException("A nondefault UTC checkpoint time is required.", nameof(createdAtUtc));
            if (lastAppliedSequenceNumber == 0 && _ordersById.Count != 0)
                throw new ArgumentException("Nonempty state requires a journal boundary.");

            static IReadOnlyList<CheckpointOrder> Export(SortedDictionary<int, PriceLevel> levels) =>
                Array.AsReadOnly(levels.Values.SelectMany(level => level.Orders.Select((resting, position) =>
                    new CheckpointOrder(resting.Order.Id, resting.Order.Quantity, resting.RemainingQuantity,
                        resting.Order.LimitPrice, resting.Order.Side, position))).ToArray());

            return new OrderBookCheckpoint(OrderBookCheckpoint.CurrentFormatVersion,
                lastAppliedSequenceNumber, createdAtUtc, Export(_buyLevels), Export(_sellLevels));
        }

        public static OrderBook RestoreCheckpoint(OrderBookCheckpoint checkpoint)
        {
            var book = new OrderBook();
            ReadCheckpoint(checkpoint, book.AddRestingOrder);
            return book;
        }

        public static void ValidateCheckpoint(OrderBookCheckpoint checkpoint) =>
            ReadCheckpoint(checkpoint, static _ => { });

        private static void ReadCheckpoint(OrderBookCheckpoint checkpoint, Action<RestingOrder> accept)
        {
            ArgumentNullException.ThrowIfNull(checkpoint);
            if (checkpoint.FormatVersion != OrderBookCheckpoint.CurrentFormatVersion)
                throw new NotSupportedException("Unsupported checkpoint format version.");
            ArgumentOutOfRangeException.ThrowIfNegative(checkpoint.LastAppliedSequenceNumber);
            if (checkpoint.CreatedAtUtc == default || checkpoint.CreatedAtUtc.Offset != TimeSpan.Zero)
                throw new ArgumentException("Invalid checkpoint UTC time.");
            ArgumentNullException.ThrowIfNull(checkpoint.BuyOrders);
            ArgumentNullException.ThrowIfNull(checkpoint.SellOrders);
            // Isolate restoration from subsequent mutations of deserialized list containers.
            var buys = checkpoint.BuyOrders.ToArray();
            var sells = checkpoint.SellOrders.ToArray();
            if (checkpoint.LastAppliedSequenceNumber == 0 && (buys.Length != 0 || sells.Length != 0))
                throw new ArgumentException("Nonempty checkpoint has no journal boundary.");
            var ids = new HashSet<Guid>();
            foreach (var (orders, side) in new[] { (buys, OrderSide.Buy), (sells, OrderSide.Sell) })
            {
                int? previousPrice = null;
                var position = 0;
                foreach (var row in orders)
                {
                    ArgumentNullException.ThrowIfNull(row);
                    var order = new Order(row.OrderId, row.OriginalQuantity, row.LimitPrice, row.Side);
                    if (row.Side != side || !ids.Add(row.OrderId))
                        throw new ArgumentException("Invalid checkpoint side or duplicate active ID.");
                    if (row.LimitPrice != previousPrice)
                    {
                        if (previousPrice.HasValue && (side == OrderSide.Buy
                                ? row.LimitPrice >= previousPrice.Value : row.LimitPrice <= previousPrice.Value))
                            throw new ArgumentException("Checkpoint price levels are not ordered.");
                        previousPrice = row.LimitPrice;
                        position = 0;
                    }
                    if (row.FifoPosition != position++)
                        throw new ArgumentException("Checkpoint FIFO positions are not contiguous.");
                    accept(new RestingOrder(order, row.RemainingQuantity));
                }
            }
            if (buys.Length > 0 && sells.Length > 0 && buys[0].LimitPrice >= sells[0].LimitPrice)
                throw new ArgumentException("Checkpoint contains a crossed resting book.");
        }

        private void AddRestingOrder(RestingOrder resting)
        {
            var levels = resting.Order.Side == OrderSide.Buy
                ? _buyLevels
                : _sellLevels;

            int price = resting.Order.LimitPrice;

            if (!levels.TryGetValue(price, out var level))
            {
                level = new PriceLevel(price);
                levels.Add(price, level);
            }

            var node = level.Orders.AddLast(resting);

            _ordersById.Add(resting.Order.Id, node);
            if (resting.Order.Side == OrderSide.Buy) _buyOrderCount++;
            else _sellOrderCount++;
        }

        private void RemoveRestingOrder(
            LinkedListNode<RestingOrder> node)
        {
            var resting = node.Value;

            var levels = resting.Order.Side == OrderSide.Buy
                ? _buyLevels
                : _sellLevels;

            var level = levels[resting.Order.LimitPrice];

            level.Orders.Remove(node);
            _ordersById.Remove(resting.Order.Id);
            if (resting.Order.Side == OrderSide.Buy) _buyOrderCount--;
            else _sellOrderCount--;

            if (level.Orders.Count == 0)
            {
                levels.Remove(level.Price);
            }
        }

        private static IEnumerable<RestingOrder> EnumerateOrders(
            SortedDictionary<int, PriceLevel> levels)
        {
            return levels.Values.SelectMany(level => level.Orders);
        }
    }
}
