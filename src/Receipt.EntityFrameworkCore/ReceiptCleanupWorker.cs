using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Receipt.EntityFrameworkCore;

public sealed class ReceiptCleanupWorker<TDbContext> : BackgroundService
    where TDbContext : DbContext
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ReceiptCleanupWorker<TDbContext>> _logger;
    private readonly ReceiptMeter _meter;
    private readonly TimeSpan _interval = TimeSpan.FromMinutes(15);

    public ReceiptCleanupWorker(
        IServiceProvider serviceProvider,
        ILogger<ReceiptCleanupWorker<TDbContext>> logger,
        ReceiptMeter meter
    )
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _meter = meter;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(_interval, stoppingToken);

            try
            {
                using var scope = _serviceProvider.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<TDbContext>();
                var clock = scope.ServiceProvider.GetRequiredService<IReceiptClock>();

                var deleted = await ReceiptRecordCleanup.DeleteExpiredAsync(
                    dbContext,
                    clock.UtcNow,
                    500,
                    stoppingToken
                );

                if (deleted > 0)
                {
                    _logger.LogInformation("[{Event}] deleted={Count}", "cleanup.deleted", deleted);
                    _meter.ReceiptsExpired.Add(deleted);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Receipt cleanup cycle failed");
            }
        }
    }
}
