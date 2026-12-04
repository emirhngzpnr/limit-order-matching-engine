namespace MatchEngine;

public class OrderReplay
{
    public static OrderBook Replay(IEnumerable<OrderCommand> commands)
    {
        var book = new OrderBook();

        Apply(book, commands);

        return book;
    }

    public static void Apply(
        OrderBook book,
        IEnumerable<OrderCommand> commands)
    {
        foreach (var command in commands)
        {
            ApplyCommand(book, command);
        }
    }

    public static SubmitOrderResult? ApplyCommand(
        OrderBook book,
        OrderCommand command)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(command);

        switch (command)
        {
            case SubmitOrderCommand submit:
                {
                    var order = new Order(
                        submit.OrderId,
                        submit.Quantity,
                        submit.LimitPrice,
                        submit.Side);

                    var trades = book.Submit(order);

                    return new SubmitOrderResult(
                        submit.OrderId,
                        trades);
                }

            case CancelOrderCommand cancel:
                book.Cancel(cancel.OrderId);
                return null;

            default:
                throw new ArgumentException(
                    "Desteklenmeyen komut türü.",
                    nameof(command));
        }
    }
}