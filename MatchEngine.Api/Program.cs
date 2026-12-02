using MatchEngine;
using MatchEngine.Api.Hosting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddDbContextFactory<MatchEngineDbContext>(options =>
{
    var connectionString =
        builder.Configuration["MATCHENGINE_SQL_CONNECTION"];

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");
    }

    options.UseSqlServer(connectionString);
});

builder.Services.AddSingleton<EngineHostedService>();

builder.Services.AddHostedService<EngineHostedService>(
    services => services.GetRequiredService<EngineHostedService>());

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapGet("/health/live", () =>
{
    return Results.Ok(new
    {
        status = "alive"
    });
})
.WithName("GetLiveness")
.WithSummary("API uygulamasının yanıt verdiğini kontrol eder.");

app.MapGet("/health/ready", (EngineHostedService engineHost) =>
{
    if (engineHost.IsReady)
    {
        return Results.Ok(new
        {
            status = "ready"
        });
    }

    return Results.Json(
        new { status = "not-ready" },
        statusCode: StatusCodes.Status503ServiceUnavailable);
})
.WithName("GetReadiness")
.WithSummary("Motorun komut kabul etmeye hazır olduğunu kontrol eder.")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status503ServiceUnavailable);

await app.RunAsync();