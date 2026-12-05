namespace Filo.Api.Infrastructure
{
    /// <summary>
    /// Periodically retries S3 deletions that failed when their record was
    /// deleted (see <see cref="StorageCleanupService"/>).
    /// </summary>
    public class StorageCleanupWorker : BackgroundService
    {
        private const int BatchSize = 100;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<StorageCleanupWorker> _logger;
        private readonly TimeSpan _interval;

        public StorageCleanupWorker(
            IServiceScopeFactory scopeFactory,
            IConfiguration configuration,
            ILogger<StorageCleanupWorker> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;

            var minutes = configuration.GetValue<double?>("StorageCleanup:IntervalMinutes") ?? 10;
            _interval = TimeSpan.FromMinutes(Math.Max(1, minutes));
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            using var timer = new PeriodicTimer(_interval);

            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        var cleanup = scope.ServiceProvider.GetRequiredService<StorageCleanupService>();

                        int attempted = await cleanup.ProcessDueAsync(BatchSize, _interval, stoppingToken);

                        if (attempted > 0)
                            _logger.LogInformation("Storage cleanup: retried {Count} pending deletion(s).", attempted);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        // e.g. the database is unreachable; try again next tick.
                        _logger.LogError(ex, "Storage cleanup: retry pass failed.");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
        }
    }
}
