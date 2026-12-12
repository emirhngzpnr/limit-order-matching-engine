

namespace MatchEngine
{
    internal class RestingOrder
    {
        public Order Order { get; }
        public int RemainingQuantity { get; private set; }
        public RestingOrder(Order order)
            : this(order, order.Quantity)
        {
        }
        internal RestingOrder(Order order, int remainingQuantity)
        {
            if (remainingQuantity <= 0 || remainingQuantity > order.Quantity)
                throw new ArgumentOutOfRangeException(nameof(remainingQuantity));
            Order = order;
            RemainingQuantity = remainingQuantity;
        }
        public void Fill(int quantity)
        {
            if(quantity<=0 || quantity > RemainingQuantity)
            {
                throw new ArgumentOutOfRangeException(nameof(quantity),
                    "Geçersiz İşlem Miktarı");
            }

            RemainingQuantity -= quantity;
        }
    }
}
