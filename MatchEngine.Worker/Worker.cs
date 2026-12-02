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
        var recovery = new OrderBookRecovery(store);

        _logger.LogInformation("Emir defteri geri yükleniyor.");

        var book = await recovery.RestoreAsync(batchSize: 1000);

        _logger.LogInformation(
            "Geri yükleme tamamlandı. Alış: {BuyCount}, Satış: {SellCount}",
            book.GetBuyOrders().Length,
            book.GetSellOrders().Length);

        // Açılış sırasında kapanma istendiyse tüketiciyi başlatma.
        stoppingToken.ThrowIfCancellationRequested();

        var processor = new OrderCommandProcessor(store, book);
        var queue = new OrderCommandQueue(processor, capacity: 1000);

        var consumerTask = queue.RunAsync();

        _logger.LogInformation("Motor çalışıyor.");

        try
        {
            await consumerTask.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException)
            when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Motorun kapatılması istendi.");
        }
        finally
        {
            queue.Complete();

            // Kabul edilmiş komutlar tamamlanmadan context'i kapatma.
            await consumerTask;

            _logger.LogInformation("Kuyruk tüketicisi durdu.");
        }
    }
}