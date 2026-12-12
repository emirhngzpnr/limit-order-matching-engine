using System.Diagnostics.Metrics;

namespace MatchEngine.Runtime.Diagnostics;

internal sealed class EngineGaugeState(Func<int> depth, Func<int> pending, int capacity) : IDisposable
{
    private static readonly object RegistryLock = new();
    private static readonly List<WeakReference<EngineGaugeState>> Registry = [];
    private int _buy, _sell, _buyLevels, _sellLevels;
    private bool _disposed;

    internal void Publish(OrderBookCounts counts)
    {
        Volatile.Write(ref _buy, counts.BuyOrders);
        Volatile.Write(ref _sell, counts.SellOrders);
        Volatile.Write(ref _buyLevels, counts.BuyPriceLevels);
        Volatile.Write(ref _sellLevels, counts.SellPriceLevels);
    }

    internal static EngineGaugeState Register(Func<int> depth, Func<int> pending, int capacity)
    {
        var state = new EngineGaugeState(depth, pending, capacity);
        lock (RegistryLock)
        {
            Registry.RemoveAll(reference => !reference.TryGetTarget(out _));
            Registry.Add(new(state));
        }
        return state;
    }

    private long Value(string field) => field switch
    {
        "depth" => depth(), "pending" => pending(), "capacity" => capacity,
        "buy" => Volatile.Read(ref _buy), "sell" => Volatile.Read(ref _sell),
        "buy_levels" => Volatile.Read(ref _buyLevels), "sell_levels" => Volatile.Read(ref _sellLevels),
        _ => throw new ArgumentException("Unknown gauge.")
    };

    internal static long Observe(string field)
    {
        lock (RegistryLock)
        {
            long total = 0;
            Registry.RemoveAll(reference => !reference.TryGetTarget(out var state) || state._disposed);
            foreach (var reference in Registry)
                if (reference.TryGetTarget(out var state)) total += state.Value(field);
            return total;
        }
    }

    internal static IEnumerable<Measurement<long>> ObserveSides(bool levels) =>
    [new(Observe(levels ? "buy_levels" : "buy"), new KeyValuePair<string, object?>("side", "buy")),
     new(Observe(levels ? "sell_levels" : "sell"), new KeyValuePair<string, object?>("side", "sell"))];

    public void Dispose()
    {
        lock (RegistryLock) _disposed = true;
    }
}
