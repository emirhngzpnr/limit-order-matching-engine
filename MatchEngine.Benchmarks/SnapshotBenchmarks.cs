using BenchmarkDotNet.Attributes;

namespace MatchEngine.Benchmarks;

[MemoryDiagnoser]
public class SnapshotBenchmarks
{
    private OrderBook _book = null!;

    [Params(100, 1000)]
    public int WaitingOrdersPerSide { get; set; }

    [Params(10, OrderBook.MaxSnapshotOrdersPerSide)]
    public int Limit { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _book = new OrderBook();

        for (var i = 0; i < WaitingOrdersPerSide; i++)
        {
            _book.Submit(new Order(
                quantity: 5,
                limitPrice: 10_000 + i,
                side: OrderSide.Buy));

            _book.Submit(new Order(
                quantity: 5,
                limitPrice: 30_000 - i,
                side: OrderSide.Sell));
        }
    }

    [Benchmark]
    public OrderBookSnapshot GetSnapshot()
    {
        return _book.GetSnapshot(Limit);
    }

    [GlobalCleanup]
    public void VerifyFinalState()
    {
        if (_book.GetBuyOrders().Length != WaitingOrdersPerSide ||
            _book.GetSellOrders().Length != WaitingOrdersPerSide)
        {
            throw new InvalidOperationException(
                "Görüntüleme sırasında defter büyüklüğü değişti.");
        }
    }
}