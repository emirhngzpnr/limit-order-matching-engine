using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Worker;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _configuration;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Worker(
        ILogger<Worker> logger,
        IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await base.StartAsync(cancellationToken);
        // BackgroundService executes on a background thread in .NET 10. Host startup must
        // still wait for ownership and recovery, rather than advertise a failed worker.
        await _started.Task.WaitAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await RunEngineAsync(stoppingToken); }
        catch (Exception exception)
        {
            _started.TrySetException(exception);
            throw;
        }
    }

    private async Task RunEngineAsync(
        CancellationToken stoppingToken)
    {
        var connectionString =
            _configuration["MATCHENGINE_SQL_CONNECTION"];

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "MATCHENGINE_SQL_CONNECTION ortam değişkenini ayarla.");
        }

        var options = new DbContextOptionsBuilder<MatchEngineDbContext>()
            .UseSqlServer(connectionString)
            .Options;

        await using var context = new MatchEngineDbContext(options);

        var store = new SqlOrderCommandStore(context);

        _logger.LogInformation("Motor başlatılıyor.");

        var engine = await OrderEngine.StartAsync(
            store,
            stoppingToken: stoppingToken,
            checkpointEveryCommands: _configuration.GetValue<int?>("EngineCheckpoint:EveryCommands") ?? 1000);

        _logger.LogInformation("Recovery mode {Mode}: replayed {Commands} commands in {DurationMs} ms.",
            engine.Recovery.Mode, engine.Recovery.CommandsReplayed, engine.Recovery.Duration.TotalMilliseconds);

        _started.TrySetResult();

        try
        {
            _logger.LogInformation("Motor hazır ve çalışıyor.");

            await engine.Completion.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Motorun kapatılması istendi.");
        }
        finally
        {
            await engine.StopAsync();

            _logger.LogInformation("Motor durdu.");
        }
    }
}
