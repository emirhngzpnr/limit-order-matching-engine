using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.EntityFrameworkCore;

namespace MatchEngine.Api.Hosting;

public sealed class EngineHostedService : IHostedService
{
    private readonly IDbContextFactory<MatchEngineDbContext> _contextFactory;
    private readonly ILogger<EngineHostedService> _logger;
    private readonly IHostApplicationLifetime _applicationLifetime;

    private MatchEngineDbContext? _context;
    private OrderEngine? _engine;
    private Task? _monitorTask;

    private int _stopping;

    public EngineHostedService(
        IDbContextFactory<MatchEngineDbContext> contextFactory,
        ILogger<EngineHostedService> logger,
        IHostApplicationLifetime applicationLifetime)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _applicationLifetime = applicationLifetime;
    }

    public bool IsReady
    {
        get
        {
            var engine = Volatile.Read(ref _engine);

            return Volatile.Read(ref _stopping) == 0
                && engine is not null
                && !engine.Completion.IsCompleted;
        }
    }

    public OrderEngine Engine
    {
        get
        {
            var engine = Volatile.Read(ref _engine);

            if (Volatile.Read(ref _stopping) != 0 ||
                engine is null ||
                engine.Completion.IsCompleted)
            {
                throw new InvalidOperationException(
                    "Motor emir kabul etmeye hazır değil.");
            }

            return engine;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Motor geri yükleniyor.");

        var context = await _contextFactory.CreateDbContextAsync(
            cancellationToken);

        OrderEngine engine;

        try
        {
            var store = new SqlOrderCommandStore(context);

            engine = await OrderEngine.StartAsync(
                store,
                stoppingToken: cancellationToken);
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }

        _context = context;

        Volatile.Write(ref _engine, engine);

        _monitorTask = MonitorEngineAsync(engine);

        _logger.LogInformation("Motor hazır.");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _stopping, 1);

        _logger.LogInformation("Motor durduruluyor.");

        try
        {
            var engine = Volatile.Read(ref _engine);

            if (engine is not null)
            {
                await engine.StopAsync();
            }
        }
        finally
        {
            if (_monitorTask is not null)
            {
                await _monitorTask;
            }

            if (_context is not null)
            {
                await _context.DisposeAsync();
                _context = null;
            }
        }

        _logger.LogInformation("Motor durdu.");
    }

    private async Task MonitorEngineAsync(OrderEngine engine)
    {
        try
        {
            await engine.Completion;

            if (Volatile.Read(ref _stopping) == 0)
            {
                _logger.LogError("Motor beklenmedik şekilde durdu.");

                _applicationLifetime.StopApplication();
            }
        }
        catch (Exception exception)
        {
            _logger.LogCritical(
                exception,
                "Motor hata nedeniyle durdu. Uygulama kapatılıyor.");

            _applicationLifetime.StopApplication();
        }
    }
}