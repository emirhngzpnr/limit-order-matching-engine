using System.ComponentModel.DataAnnotations;
using System.Threading.Channels;
using MatchEngine.Api.Contracts.OrderBook;
using MatchEngine.Api.Hosting;
using Microsoft.AspNetCore.Mvc;

namespace MatchEngine.Api.Controllers;

[ApiController]
[Route("order-book")]
public sealed class OrderBookController : ControllerBase
{
    private readonly EngineHostedService _engineHost;

    public OrderBookController(EngineHostedService engineHost)
    {
        _engineHost = engineHost;
    }

    [HttpGet]
    [ProducesResponseType(
        typeof(OrderBookResponse),
        StatusCodes.Status200OK)]
    [ProducesResponseType(
        typeof(ValidationProblemDetails),
        StatusCodes.Status400BadRequest)]
    [ProducesResponseType(
        typeof(ProblemDetails),
        StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(
        typeof(ProblemDetails),
        StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<OrderBookResponse>> Get(
        [FromQuery]
        [Range(1, global::MatchEngine.OrderBook.MaxSnapshotOrdersPerSide)]
        int limit = 50)
    {
        try
        {
            var engine = _engineHost.Engine;

            var snapshot = await engine.GetSnapshotAsync(limit);

            var response = new OrderBookResponse(
                snapshot.BuyOrders.Select(ToResponse).ToArray(),
                snapshot.SellOrders.Select(ToResponse).ToArray());

            return Ok(response);
        }
        catch (InvalidOperationException)
            when (!_engineHost.IsReady)
        {
            return EngineUnavailable();
        }
        catch (ChannelClosedException)
        {
            return EngineUnavailable();
        }
    }

    private static RestingOrderResponse ToResponse(
        OrderSnapshot snapshot)
    {
        return new RestingOrderResponse(
            OrderId: snapshot.Order.Id,
            Side: snapshot.Order.Side,
            Quantity: snapshot.Order.Quantity,
            RemainingQuantity: snapshot.RemainingQuantity,
            LimitPrice: snapshot.Order.LimitPrice);
    }

    private ObjectResult EngineUnavailable()
    {
        return Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Motor kullanılamıyor.",
            detail: "Motor şu anda emir defteri görüntüsü sunamıyor.");
    }
}