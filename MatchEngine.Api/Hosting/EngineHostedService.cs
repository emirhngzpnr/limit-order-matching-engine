using MatchEngine.Persistence;
using MatchEngine.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MatchEngine.Api.Hosting;

public sealed class EngineHostedService : IHostedService
{
    private readonly IDbContextFactory<MatchEngineDbContext> _contextFactory;
    private readonly ILogger<EngineHostedService> _logger;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly EngineQueueOptions _queueOptions;
    private readonly EngineCheckpointOptions _checkpointOptions;

    private MatchEngineDbContext? _context;
    private OrderEngine? _engine;
    private Task? _monitorTask;
    private readonly object _shutdownLock = new();
    private Task? _shutdownTask;
    private CancellationTokenRegistration _stoppingRegistration;

    private int _stopping;

    public EngineHostedService(
        IDbContextFactory<MatchEngineDbContext> contextFactory,
        ILogger<EngineHostedService> logger,
        IHostApplicationLifetime applicationLifetime,
        IOptions<EngineQueueOptions> queueOptions,
        IOptions<EngineCheckpointOptions>? checkpointOptions = null)
    {
        _contextFactory = contextFactory;
        _logger = logger;
        _applicationLifetime = applicationLifetime;
        _queueOptions = queueOptions.Value;
        _checkpointOptions = checkpointOptions?.Value ?? new EngineCheckpointOptions();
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
                capacity: _queueOptions.Capacity,
                stoppingToken: cancellationToken,
                admissionTimeout: _queueOptions.AdmissionTimeout,
                maxPendingAdmissions: _queueOptions.MaxPendingAdmissions,
                checkpointEveryCommands: _checkpointOptions.EveryCommands);
            _logger.LogInformation("Recovery mode {Mode}: replayed {Commands} commands in {DurationMs} ms; rejected {Rejected} checkpoints.",
                engine.Recovery.Mode, engine.Recovery.CommandsReplayed, engine.Recovery.Duration.TotalMilliseconds,
                engine.Recovery.RejectedCheckpoints);
        }
        catch
        {
            await context.DisposeAsync();
            throw;
        }

        _context = context;

        Volatile.Write(ref _engine, engine);

        _monitorTask = MonitorEngineAsync(engine);

        // Close admission before Kestrel waits for its active HTTP requests to finish.
        _stoppingRegistration = _applicationLifetime.ApplicationStopping.Register(() =>
        {
            Interlocked.Exchange(ref _stopping, 1);
            _ = engine.StopAsync(); // Completion is already observed by MonitorEngineAsync.
        });

        _logger.LogInformation("Motor hazır.");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _stopping, 1);

        Task shutdown;
        lock (_shutdownLock)
        {
            if (_shutdownTask is null)
            {
                _logger.LogInformation("Motor durduruluyor.");
                _shutdownTask = DrainAndDisposeAsync();
                _ = ObserveShutdownFailureAsync(_shutdownTask);
            }
            shutdown = _shutdownTask;
        }

        try
        {
            // Cancel only this caller's wait, never dispose a context still in use.
            await shutdown.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogCritical(
                "Motorun kapanışını bekleme süresi iptal edildi. " +
                "Kabul edilmiş işlemlerin tamamlandığı garanti edilemiyor. " +
                "Tüketici ve context temizliği arka planda devam ediyor.");
            throw;
        }
    }

    private async Task DrainAndDisposeAsync()
    {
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
            try
            {
                if (_monitorTask is not null)
                {
                    await _monitorTask;
                }
            }
            finally
            {
                _stoppingRegistration.Dispose();
                var context = Interlocked.Exchange(ref _context, null);
                if (context is not null)
                {
                    await context.DisposeAsync();
                }
            }
        }

        _logger.LogInformation("Motor durdu.");
    }

    private async Task ObserveShutdownFailureAsync(Task shutdown)
    {
        try
        {
            await shutdown;
        }
        catch (Exception exception)
        {
            // Observe failures even if StopAsync's caller already stopped waiting.
            _logger.LogError(exception, "Motor kapanışı veya context temizliği başarısız oldu.");
        }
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
