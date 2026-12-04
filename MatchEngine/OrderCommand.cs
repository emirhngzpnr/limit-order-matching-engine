using System;
using System.Collections.Generic;
using System.Text;

namespace MatchEngine
{
    public abstract record OrderCommand;
    public sealed record SubmitOrderCommand(
        Guid OrderId,
        int Quantity,
        int LimitPrice,
        OrderSide Side,
        Guid? IdempotencyKey = null
        ) : OrderCommand
    {

        public bool HasSamePayloadAs(SubmitOrderCommand other)
        {
            ArgumentNullException.ThrowIfNull(other);

            return Quantity == other.Quantity
                && LimitPrice == other.LimitPrice
                && Side == other.Side;
        }
    }

    public sealed record CancelOrderCommand(Guid OrderId) : OrderCommand;


}
