using MatchEngine;
using MatchEngine.Api.Hosting;
using MatchEngine.Runtime;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Serialization;
using MatchEngine.Api.Errors;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using OpenTelemetry.Resources;
using OpenTelemetry.Exporter;
using MatchEngine.Api.Telemetry;
using System.Diagnostics;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOptions<EngineCheckpointOptions>()
    .BindConfiguration("EngineCheckpoint")
    .Validate(options => options.EveryCommands >= 0, "EngineCheckpoint:EveryCommands must not be negative.")
    .ValidateOnStart();

builder.Services.AddOptions<HostOptions>()
    .BindConfiguration("EngineHost")
    .Validate(options => options.ShutdownTimeout > TimeSpan.Zero,
        "EngineHost:ShutdownTimeout pozitif bir süre olmalıdır.")
    .ValidateOnStart();

builder.Services.AddOptions<EngineQueueOptions>()
    .BindConfiguration("EngineQueue")
    .Validate(options => options.Capacity > 0,
        "EngineQueue:Capacity pozitif olmalıdır.")
    .Validate(options => options.MaxPendingAdmissions > 0,
        "EngineQueue:MaxPendingAdmissions pozitif olmalıdır.")
    .Validate(options => options.AdmissionTimeout > TimeSpan.Zero &&
        options.AdmissionTimeout.TotalMilliseconds <= uint.MaxValue - 1,
        "EngineQueue:AdmissionTimeout geçerli, pozitif bir timer süresi olmalıdır.")
    .ValidateOnStart();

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

builder.Services
    .AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(
            new JsonStringEnumConverter(
                allowIntegerValues: false));
    });

builder.Services.AddSingleton<EngineHostedService>();

builder.Services.AddHostedService<EngineHostedService>(
    services => services.GetRequiredService<EngineHostedService>());

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

builder.Services
    .AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("MatchEngine.Api"))
    .WithTracing(tracing =>
    {
        var endpoint = builder.Configuration["Tracing:OtlpEndpoint"];
        var ratio = builder.Configuration.GetValue<double>("Tracing:SamplingRatio", 0.1);
        if (!double.IsFinite(ratio) || ratio < 0 || ratio > 1)
            throw new InvalidOperationException("Tracing:SamplingRatio must be between zero and one.");
        tracing.AddSource("MatchEngine.Runtime", "MatchEngine.Persistence", "MatchEngine.Matching")
            .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(string.IsNullOrEmpty(endpoint) ? 0 : ratio)))
            .AddAspNetCoreInstrumentation(options => options.Filter = context =>
                !context.Request.Path.StartsWithSegments("/metrics") && !context.Request.Path.StartsWithSegments("/health"))
            .AddProcessor(new SafeTraceProcessor());
        if (!string.IsNullOrEmpty(endpoint))
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                throw new InvalidOperationException("Tracing:OtlpEndpoint must be an absolute HTTP(S) traces endpoint.");
            tracing.AddOtlpExporter(options => { options.Endpoint = uri; options.Protocol = OtlpExportProtocol.HttpProtobuf; });
        }
    })
    .WithMetrics(metrics =>
    {
        metrics.AddMeter(
            "MatchEngine.Runtime",
            "MatchEngine.Persistence", "MatchEngine.Matching", "System.Runtime", "Microsoft.AspNetCore.Hosting");

        double[] durationBoundaries =
        {
            0.00001, // 10 mikrosaniye
            0.00005, // 50 mikrosaniye
            0.0001,  // 100 mikrosaniye
            0.0005,  // 500 mikrosaniye
            0.001,   // 1 milisaniye
            0.005,   // 5 milisaniye
            0.01,    // 10 milisaniye
            0.025,   // 25 milisaniye
            0.05,    // 50 milisaniye
            0.1,     // 100 milisaniye
            0.25,
            0.5,
            1,
            2.5,
            5,
            10
        };

        string[] durationMetrics =
        {
            "matchengine.request.processing.duration",
            "matchengine.request.wait.duration",
            "matchengine.recovery.duration",
            "matchengine.matching.duration",
            "matchengine.checkpoint.duration",
            "matchengine.persistence.operation.duration"
        };

        foreach (var metricName in durationMetrics)
        {
            metrics.AddView(
                metricName,
                new ExplicitBucketHistogramConfiguration
                {
                    Boundaries = durationBoundaries
                });
        }

        metrics.AddPrometheusExporter();
    });

var app = builder.Build();

app.Use(async (context, next) =>
{
    var traceId = Activity.Current?.TraceId.ToString();
    if (traceId is not null) context.Response.OnStarting(() =>
    {
        context.Response.Headers["X-Trace-Id"] = traceId;
        return Task.CompletedTask;
    });
    await next(context);
});


app.UseExceptionHandler();

app.MapControllers();

app.MapPrometheusScrapingEndpoint();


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

public partial class Program
{
}
