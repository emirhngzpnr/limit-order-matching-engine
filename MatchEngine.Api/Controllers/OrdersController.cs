using System.Threading.Channels;
using MatchEngine.Api.Contracts.Orders;
using MatchEngine.Api.Hosting;
using Microsoft.AspNetCore.Mvc;

namespace MatchEngine.Api.Controllers;

[ApiController]
[Route("orders")]
public sealed class OrdersController : ControllerBase
{
    private readonly EngineHostedService _engineHost;

    public OrdersController(EngineHostedService engineHost)
    {
        _engineHost = engineHost;
    }

    [HttpPost]
    [ProducesResponseType(
        typeof(SubmitOrderResponse),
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
    public async Task<ActionResult<SubmitOrderResponse>> Submit(
        [FromBody] SubmitOrderRequest request)
    {
        var command = new SubmitOrderCommand(
            Guid.NewGuid(),
            request.Quantity,
            request.LimitPrice,
            request.Side!.Value);

        try
        {
            var engine = _engineHost.Engine;

            var trades = await engine.SubmitAsync(command);

            var tradeResponses = trades
                .Select(trade => new TradeResponse(
                    BuyOrderId: trade.BuyOrderId,
                    SellOrderId: trade.SellOrderId,
                    Price: trade.Price,
                    Quantity: trade.Quantity))
                .ToArray();

            var response = new SubmitOrderResponse(
                command.OrderId,
                tradeResponses);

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

    private ObjectResult EngineUnavailable()
    {
        return Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Motor kullanılamıyor.",
            detail: "Motor şu anda yeni komut kabul edemiyor.");
    }
}