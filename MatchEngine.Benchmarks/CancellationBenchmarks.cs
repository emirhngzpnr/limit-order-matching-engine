using BenchmarkDotNet.Attributes;

namespace MatchEngine.Benchmarks;

[MemoryDiagnoser]
public class CancellationBenchmarks
{
    private OrderBook _book = null!;
    private Order[] _sellOrders = null!;
    private Order _tailOrder = null!;

    private int _nextHeadIndex;

    [Params(100, 1000)]
    public int WaitingOrders { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _book = new OrderBook();
        _sellOrders = new Order[WaitingOrders];
        _nextHeadIndex = 0;

        for (var i = 0; i < WaitingOrders; i++)
        {
            var order = new Order(
                quantity: 1,
                limitPrice: 100,
                side: OrderSide.Sell);

            _sellOrders[i] = order;
            _book.Submit(order);
        }

        _tailOrder = _sellOrders[WaitingOrders - 1];
    }

    [Benchmark]
    public bool CancelHeadAndRestoreBook()
    {
        var order = _sellOrders[_nextHeadIndex];

        var cancelled = _book.Cancel(order.Id);

        if (!cancelled)
        {
            throw new InvalidOperationException(
                "Baştaki emir iptal edilemedi.");
        }

        _book.Submit(order);

        _nextHeadIndex++;

        if (_nextHeadIndex == _sellOrders.Length)
        {
            _nextHeadIndex = 0;
        }

        return cancelled;
    }

    [Benchmark]
    public bool CancelTailAndRestoreBook()
    {
        var cancelled = _book.Cancel(_tailOrder.Id);

        if (!cancelled)
        {
            throw new InvalidOperationException(
                "Sondaki emir iptal edilemedi.");
        }

        _book.Submit(_tailOrder);

        return cancelled;
    }

    [GlobalCleanup]
    public void VerifyFinalState()
    {
        var sells = _book.GetSellOrders();

        if (sells.Length != WaitingOrders ||
            _book.GetBuyOrders().Length != 0)
        {
            throw new InvalidOperationException(
                "Beklenen defter büyüklüğü korunmadı.");
        }

        if (sells.Select(order => order.Order.Id).Distinct().Count()
            != WaitingOrders)
        {
            throw new InvalidOperationException(
                "Defterde yinelenen emir kimliği oluştu.");
        }

        if (sells[0].Order.Id != _sellOrders[_nextHeadIndex].Id)
        {
            throw new InvalidOperationException(
                "Beklenen emir sırası korunmadı.");
        }
    }
}