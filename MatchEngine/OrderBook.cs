
namespace MatchEngine
{
    public class OrderBook
    {
        private readonly LinkedList<RestingOrder> _buyOrders = new();
        private readonly LinkedList<RestingOrder> _sellOrders = new();

        private readonly Dictionary<Guid, LinkedListNode<RestingOrder>>
            _ordersById = new();
        public const int MaxSnapshotOrdersPerSide = 100;

        public IReadOnlyList<Trade> Submit(Order order)
        {

            ArgumentNullException.ThrowIfNull(order);

            if (order.Side != OrderSide.Buy &&
                order.Side != OrderSide.Sell)
            {
                throw new ArgumentOutOfRangeException(nameof(order.Side));
            }

            if (_ordersById.ContainsKey(order.Id))
            {
                throw new ArgumentException(
                    "Aynı kimlikle bekleyen bir emir zaten bulunuyor.",
                    nameof(order));
            }

            #region     Alış İşlemleri
            if (order.Side == OrderSide.Buy)
            {
                var incomingBuy = new RestingOrder(order);
                var trades = new List<Trade>();

                while (incomingBuy.RemainingQuantity > 0)
                {
                    var sellOrder = _sellOrders
                        .Where(sell => sell.Order.LimitPrice <= order.LimitPrice)
                        .OrderBy(sell => sell.Order.LimitPrice)
                        .FirstOrDefault();

                    if (sellOrder == null)
                    {
                        break;
                    }

                    int filledQuantity = Math.Min(
                        incomingBuy.RemainingQuantity,
                        sellOrder.RemainingQuantity);

                    incomingBuy.Fill(filledQuantity);
                    sellOrder.Fill(filledQuantity);

                    trades.Add(new Trade(sellOrder.Order.LimitPrice, filledQuantity, sellOrder.Order.Id, order.Id));

                    if (sellOrder.RemainingQuantity == 0)
                    {
                        RemoveRestingOrder(
                            _ordersById[sellOrder.Order.Id]);
                    }
                }

                if (incomingBuy.RemainingQuantity > 0)
                {
                    AddRestingOrder(incomingBuy);
                }

                return trades;
            }
            #endregion

            #region  Satış İşlemleri
            else if (order.Side == OrderSide.Sell)
            {
                var incomingSell = new RestingOrder(order);
                var trades = new List<Trade>();

                while (incomingSell.RemainingQuantity > 0)
                {
                    var buyOrder = _buyOrders.Where(
                  buy =>
                  buy.Order.LimitPrice >= order.LimitPrice
                  )
                  .OrderByDescending(buy => buy.Order.LimitPrice)
                  .FirstOrDefault();

                    if (buyOrder == null)
                    {
                        break;
                    }
                    int filledQuantity = Math.Min(
                        incomingSell.RemainingQuantity,
                        buyOrder.RemainingQuantity);

                    incomingSell.Fill(filledQuantity);
                    buyOrder.Fill(filledQuantity);

                    trades.Add(new Trade(buyOrder.Order.LimitPrice, filledQuantity, order.Id, buyOrder.Order.Id));

                    if (buyOrder.RemainingQuantity == 0)
                    {
                        RemoveRestingOrder(
                            _ordersById[buyOrder.Order.Id]);
                    }
                }


                if (incomingSell.RemainingQuantity > 0)
                {
                    AddRestingOrder(incomingSell);
                }
                return trades;

            }
            #endregion

            return Array.Empty<Trade>();
        }

        public bool Cancel(Guid orderId)
        {
            if (!_ordersById.TryGetValue(orderId, out var node))
            {
                return false;
            }

            RemoveRestingOrder(node);

            return true;
        }
        public OrderSnapshot[] GetBuyOrders()
        {
            return _buyOrders
                   .Select(buy => new OrderSnapshot(buy.Order, buy.RemainingQuantity))
                   .ToArray();
        }
        public OrderSnapshot[] GetSellOrders()
        {
            return _sellOrders
                    .Select(sell => new OrderSnapshot(sell.Order, sell.RemainingQuantity))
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

            var buyOrders = _buyOrders
                .OrderByDescending(order => order.Order.LimitPrice)
                .Take(limit)
                .Select(order => new OrderSnapshot(
                    order.Order,
                    order.RemainingQuantity))
                .ToArray();

            var sellOrders = _sellOrders
                .OrderBy(order => order.Order.LimitPrice)
                .Take(limit)
                .Select(order => new OrderSnapshot(
                    order.Order,
                    order.RemainingQuantity))
                .ToArray();

            return new OrderBookSnapshot(
                buyOrders,
                sellOrders);
        }

        private void AddRestingOrder(RestingOrder order)
        {
            var targetList = order.Order.Side == OrderSide.Buy
                ? _buyOrders
                : _sellOrders;

            var node = targetList.AddLast(order);

            _ordersById.Add(order.Order.Id, node);
        }

        private void RemoveRestingOrder(
          LinkedListNode<RestingOrder> node)
        {
            var list = node.List
                ?? throw new InvalidOperationException(
                    "Emir düğümü bekleyen emir listesinde bulunmuyor.");

            list.Remove(node);

            _ordersById.Remove(node.Value.Order.Id);
        }
    }
}
