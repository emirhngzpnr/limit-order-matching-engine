using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using MatchEngine.Runtime;

namespace MatchEngine.Api.Errors;

public sealed class ApiExceptionHandler : IExceptionHandler
{
    private readonly ILogger<ApiExceptionHandler> _logger;

    public ApiExceptionHandler(ILogger<ApiExceptionHandler> logger)
    {
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var admissionRejected = exception is QueueAdmissionTimeoutException or QueueAdmissionLimitException;
        var statusCode = admissionRejected
            ? StatusCodes.Status503ServiceUnavailable
            : exception is BadHttpRequestException badRequest
            ? badRequest.StatusCode
            : StatusCodes.Status500InternalServerError;

        if (admissionRejected)
        {
            httpContext.Response.Headers.RetryAfter = "1";
            _logger.LogWarning("Motor kuyruğuna giriş reddedildi. Reason: {Reason}; TraceId: {TraceId}",
                exception is QueueAdmissionLimitException ? "waiter_limit" : "timeout",
                httpContext.TraceIdentifier);
        }
        else if (statusCode >= 500)
        {
            _logger.LogError(
                exception,
                "Beklenmeyen API hatası. TraceId: {TraceId}",
                httpContext.TraceIdentifier);
        }
        else
        {
            _logger.LogWarning(
                exception,
                "HTTP isteği reddedildi. TraceId: {TraceId}",
                httpContext.TraceIdentifier);
        }

        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = admissionRejected
                ? "Motor şu anda yoğun."
                : statusCode >= 500
                ? "İşlem sırasında beklenmeyen bir hata oluştu."
                : "HTTP isteği işlenemedi.",
            Detail = admissionRejected
                ? "Bu istek kuyruğa kabul edilmedi. Kısa süre sonra tekrar deneyin."
                : "Hata kaydedildi. İnceleme için traceId kullanılabilir.",
            Instance = httpContext.Request.Path.Value
        };

        problem.Extensions["traceId"] = httpContext.TraceIdentifier;

        await Results.Problem(problem).ExecuteAsync(httpContext);

        return true;
    }
}
