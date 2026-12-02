using System.ComponentModel.DataAnnotations;

namespace MatchEngine.Api.Contracts.Orders;

public sealed class SubmitOrderRequest
{
    [Range(1, int.MaxValue)]
    public int Quantity { get; init; }

    [Range(1, int.MaxValue)]
    public int LimitPrice { get; init; }

    [Required]
    [EnumDataType(typeof(OrderSide))]
    public OrderSide? Side { get; init; }
}