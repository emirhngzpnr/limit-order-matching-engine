using System.Threading.Channels;
using MatchEngine.Api.Contracts.Orders;
using MatchEngine.Api.Hosting;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;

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
    StatusCodes.Status409Conflict)]
    [ProducesResponseType(
        typeof(ProblemDetails),
        StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(
    typeof(ProblemDetails),
    StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<SubmitOrderResponse>> Submit(
    [FromBody] SubmitOrderRequest request,
    [FromHeader(Name = "Idempotency-Key"), Required]
    string? idempotencyKey)
    {
        if (!Guid.TryParse(idempotencyKey, out var key) ||
            key == Guid.Empty)
        {
            ModelState.AddModelError(
                "Idempotency-Key",
                "Boş olmayan, geçerli bir GUID gönderilmelidir.");

            return ValidationProblem();
        }

        var command = new SubmitOrderCommand(
            Guid.NewGuid(),
            request.Quantity,
            request.LimitPrice,
            request.Side!.Value,
            key);

        try
        {
            var engine = _engineHost.Engine;

            var result = await engine.SubmitAsync(command);

            var tradeResponses = result.Trades
                .Select(trade => new TradeResponse(
                    BuyOrderId: trade.BuyOrderId,
                    SellOrderId: trade.SellOrderId,
                    Price: trade.Price,
                    Quantity: trade.Quantity))
                .ToArray();

            var response = new SubmitOrderResponse(
                result.OrderId,
                tradeResponses);

            return Ok(response);
        }
        catch (IdempotencyConflictException)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Idempotency anahtarı çakışması.",
                detail:
                    "Bu anahtar daha önce farklı emir içeriğiyle kullanıldı.");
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

    [HttpDelete("{orderId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(
    typeof(ProblemDetails),
    StatusCodes.Status400BadRequest)]
    [ProducesResponseType(
    typeof(ProblemDetails),
    StatusCodes.Status404NotFound)]
    [ProducesResponseType(
    typeof(ProblemDetails),
    StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType(
    typeof(ProblemDetails),
    StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> Cancel([FromRoute] Guid orderId)
    {
        if (orderId == Guid.Empty)
        {
            return Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Geçersiz emir kimliği.",
                detail: "Emir kimliği boş olamaz.");
        }

        try
        {
            var engine = _engineHost.Engine;

            var cancelled = await engine.CancelAsync(
                new CancelOrderCommand(orderId));

            if (!cancelled)
            {
                return Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Bekleyen emir bulunamadı.",
                    detail:
                        "Bu kimlikle iptal edilebilecek bekleyen emir yok.");
            }

            return NoContent();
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