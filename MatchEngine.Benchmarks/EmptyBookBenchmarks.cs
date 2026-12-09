using BenchmarkDotNet.Attributes;

namespace MatchEngine.Benchmarks;

[MemoryDiagnoser]
public class EmptyBookBenchmarks
{
    private Order _buyOrder = null!;

    [GlobalSetup]
    public void Setup()
    {
        _buyOrder = new Order(
            quantity: 5,
            limitPrice: 100,
            side: OrderSide.Buy);
    }

    [Benchmark]
    public OrderBook CreateBookAndSubmitBuy()
    {
        var book = new OrderBook();

        book.Submit(_buyOrder);

        return book;
    }
}