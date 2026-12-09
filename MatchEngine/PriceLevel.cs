namespace MatchEngine
{
    internal sealed class PriceLevel
    {
        public int Price { get; }

        public LinkedList<RestingOrder> Orders { get; } = new();

        public PriceLevel(int price)
        {
            Price = price;
        }
    }
}