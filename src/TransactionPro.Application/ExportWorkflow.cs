namespace TransactionPro.Application;

public sealed record ExportCommand(Guid OrganizationId, string RealmId, ExportSpec Spec,
    DateOnly? From, DateOnly? To, Guid? ScheduleId = null);

public sealed class ExportRowLimitException(int limit) : Exception($"Export exceeds the {limit:N0} row limit")
{
    public int Limit { get; } = limit;
}

public interface IExportStore
{
    Task<Guid> StartAsync(ExportCommand command, CancellationToken ct);
    Task CompleteAsync(Guid id, string csv, CancellationToken ct);
    Task FailAsync(Guid id, string error, CancellationToken ct);
}

public sealed class ExportWorkflow(IExportGateway gateway, IExportStore store)
{
    public async Task<Guid> RunAsync(ExportCommand command, CancellationToken ct)
    {
        var jobId = await store.StartAsync(command, ct);
        await RunExistingAsync(jobId, command, ct);
        return jobId;
    }

    public async Task RunExistingAsync(Guid jobId, ExportCommand command, CancellationToken ct)
    {
        try
        {
            var rows = await gateway.QueryAsync(command.RealmId, command.Spec, command.From, command.To, ct);
            var csv = ExportCsv.Write(command.Spec.Fields, rows);
            await store.CompleteAsync(jobId, csv, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.FailAsync(jobId, ex is ExportRowLimitException ? ex.Message : "QBO export failed; check the connection and retry", ct);
            throw;
        }
    }
}
