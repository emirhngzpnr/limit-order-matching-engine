using System.Collections;
using System.Reflection;

namespace MatchEngine.Tests.Properties;

// Private structure checks stay in tests; renames intentionally require updating this adapter.
internal static class OrderBookStructure
{
    private static readonly FieldInfo Index = Field("_ordersById");
    private static readonly FieldInfo Buys = Field("_buyLevels");
    private static readonly FieldInfo Sells = Field("_sellLevels");

    private static FieldInfo Field(string name) => typeof(OrderBook).GetField(
        name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException($"OrderBook field {name} was not found.");

    private static object? Read(object value, string property) => value.GetType()
        .GetProperty(property)?.GetValue(value);

    public static void Verify(OrderBook book, Action<bool, string> require)
    {
        var index = (IDictionary)Index.GetValue(book)!;
        var nodes = new Dictionary<Guid, object>();
        foreach (var (field, side) in new[] { (Buys, OrderSide.Buy), (Sells, OrderSide.Sell) })
        {
            var levels = (IDictionary)field.GetValue(book)!;
            foreach (DictionaryEntry pair in levels)
            {
                var level = pair.Value!;
                var price = (int)Read(level, "Price")!;
                require(price == (int)pair.Key, "Level key differs from its price.");
                var list = Read(level, "Orders")!;
                var count = (int)Read(list, "Count")!;
                require(count > 0, "An empty price level remains in the book.");
                var node = Read(list, "First");
                object? previous = null;
                var visited = 0;
                while (node is not null)
                {
                    require(++visited <= count, "Linked list cycle or incorrect count.");
                    require(ReferenceEquals(Read(node, "List"), list), "Node belongs to another list.");
                    require(ReferenceEquals(Read(node, "Previous"), previous), "Broken previous-node link.");
                    var resting = Read(node, "Value")!;
                    var order = (Order)Read(resting, "Order")!;
                    require(order.Side == side && order.LimitPrice == price, "Order is in the wrong level.");
                    var remaining = (int)Read(resting, "RemainingQuantity")!;
                    require(remaining > 0 && remaining <= order.Quantity, "Invalid resting quantity.");
                    require(nodes.TryAdd(order.Id, node), "ID occurs in multiple level nodes.");
                    require(index.Contains(order.Id) && ReferenceEquals(index[order.Id], node),
                        "Level node is missing or different in the ID index.");
                    previous = node;
                    node = Read(node, "Next");
                }
                require(visited == count && ReferenceEquals(Read(list, "Last"), previous),
                    "List count or tail differs from its traversed nodes.");
            }
        }
        require(index.Count == nodes.Count, "ID index contains orphaned entries.");
        foreach (DictionaryEntry item in index)
            require(nodes.TryGetValue((Guid)item.Key, out var node) && ReferenceEquals(node, item.Value),
                "ID index entry has no matching level node.");
    }
}
