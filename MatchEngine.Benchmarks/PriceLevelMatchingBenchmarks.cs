using BenchmarkDotNet.Attributes;

namespace MatchEngine.Benchmarks;

[MemoryDiagnoser]
public class PriceLevelMatchingBenchmarks
{
    private const int TotalOrders = 1000;
    private const int BestSellPrice = 100;

    private OrderBook _book = null!;
    private Order _buyOrder = null!;
    private Order[] _bestLevelOrders = null!;

    private int _nextOrderIndex;

    [Params(1, 10, 100, 1000)]
    public int PriceLevels { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _book = new OrderBook();
        _nextOrderIndex = 0;

        int ordersPerLevel = TotalOrders / PriceLevels;

        _bestLevelOrders = new Order[ordersPerLevel];

        for (int levelIndex = 0; levelIndex < PriceLevels; levelIndex++)
        {
            int price = BestSellPrice + levelIndex;

            for (int orderIndex = 0;
                 orderIndex < ordersPerLevel;
                 orderIndex++)
            {
                var sell = new Order(
                    quantity: 1,
                    limitPrice: price,
                    side: OrderSide.Sell);

                _book.Submit(sell);

                if (levelIndex == 0)
                {
                    _bestLevelOrders[orderIndex] = sell;
                }
            }
        }

        _buyOrder = new Order(
            quantity: 1,
            limitPrice: BestSellPrice,
            side: OrderSide.Buy);
    }

    [Benchmark]
    public IReadOnlyList<Trade> MatchBestPriceAndRestoreBook()
    {
        var orderToRestore = _bestLevelOrders[_nextOrderIndex];

        var trades = _book.Submit(_buyOrder);

        _book.Submit(orderToRestore);

        _nextOrderIndex++;

        if (_nextOrderIndex == _bestLevelOrders.Length)
        {
            _nextOrderIndex = 0;
        }

        return trades;
    }

    [GlobalCleanup]
    public void VerifyFinalState()
    {
        var sells = _book.GetSellOrders();

        if (sells.Length != TotalOrders ||
            _book.GetBuyOrders().Length != 0)
        {
            throw new InvalidOperationException(
                "Benchmark sırasında defter büyüklüğü korunmadı.");
        }

        var bestLevelOrders = sells
            .Where(order => order.Order.LimitPrice == BestSellPrice)
            .ToArray();

        if (bestLevelOrders.Length != _bestLevelOrders.Length ||
            bestLevelOrders[0].Order.Id !=
                _bestLevelOrders[_nextOrderIndex].Id)
        {
            throw new InvalidOperationException(
                "En iyi fiyat seviyesindeki emir sayısı veya FIFO sırası bozuldu.");
        }

        if (sells.Select(order => order.Order.Id).Distinct().Count()
            != TotalOrders)
        {
            throw new InvalidOperationException(
                "Benchmark sırasında emir kimlikleri tekrarlandı.");
        }
    }
}