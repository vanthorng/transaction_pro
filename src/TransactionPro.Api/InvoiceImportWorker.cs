using TransactionPro.Infrastructure;

public sealed class InvoiceImportWorker(IServiceScopeFactory scopes, ILogger<InvoiceImportWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var worked = await scope.ServiceProvider.GetRequiredService<ImportService>().RunOneAsync(stoppingToken);
                await Task.Delay(worked ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Import worker cycle failed"); await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        }
    }
}
