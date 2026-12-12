namespace MatchEngine
{
    public class OrderBook
    {
        public const int MaxSnapshotOrdersPerSide = 100;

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
