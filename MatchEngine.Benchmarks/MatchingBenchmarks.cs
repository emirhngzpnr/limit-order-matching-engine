using BenchmarkDotNet.Attributes;

namespace MatchEngine.Benchmarks;

[MemoryDiagnoser]
public class MatchingBenchmarks
{
    private OrderBook _book = null!;
    private Order _buyOrder = null!;
    private Order[] _sellOrders = null!;

    private int _nextSellIndex;

    [Params(100, 1000)]
    public int WaitingOrders { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _book = new OrderBook();
        _sellOrders = new Order[WaitingOrders];
        _nextSellIndex = 0;

        for (var i = 0; i < WaitingOrders; i++)
        {
            var sell = new Order(
                quantity: 1,
                limitPrice: 100,
                side: OrderSide.Sell);

            _sellOrders[i] = sell;

            _book.Submit(sell);
        }

        _buyOrder = new Order(
            quantity: 1,
            limitPrice: 100,
            side: OrderSide.Buy);
    }

    [Benchmark]
    public IReadOnlyList<Trade> MatchBuyAndRestoreBook()
    {
        var sellToRestore = _sellOrders[_nextSellIndex];

        var trades = _book.Submit(_buyOrder);

        _book.Submit(sellToRestore);

        _nextSellIndex++;

        if (_nextSellIndex == _sellOrders.Length)
        {
            _nextSellIndex = 0;
        }

        return trades;
    }

    [GlobalCleanup]
    public void VerifyFinalState()
    {
        var sells = _book.GetSellOrders();

        if (sells.Length != WaitingOrders ||
            _book.GetBuyOrders().Length != 0)
        {
            throw new InvalidOperationException(
                "Benchmark sırasında beklenen defter büyüklüğü korunmadı.");
        }

        if (sells[0].Order.Id != _sellOrders[_nextSellIndex].Id)
        {
            throw new InvalidOperationException(
                "Benchmark sırasında beklenen FIFO sırası korunmadı.");
        }
    }
}