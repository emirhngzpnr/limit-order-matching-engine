using Microsoft.AspNetCore.Mvc.Filters;

namespace MatchEngine.Tests.Infrastructure;

public sealed class ThrowingTestActionFilter : IAsyncActionFilter
{
    public const string ErrorMessage =
        "Yalnızca logda kalması gereken test hata ayrıntısı.";

    public async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next)
    {
        var shouldThrow = context.HttpContext.Request
            .Headers["X-Test-Throw"]
            .ToString();

        if (shouldThrow == "true")
        {
            throw new InvalidOperationException(ErrorMessage);
        }

        await next();
    }
}