using TransactionPro.Infrastructure;

public sealed class ImportScheduleWorker(IServiceScopeFactory scopes, ILogger<ImportScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var worked = await scope.ServiceProvider.GetRequiredService<ImportScheduleRunner>().TickAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(worked ? 1 : 2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("Import schedule worker cycle failed with {ErrorType}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
