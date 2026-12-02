using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Worker;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _configuration;

    public Worker(
        ILogger<Worker> logger,
        IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(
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
            stoppingToken: stoppingToken);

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