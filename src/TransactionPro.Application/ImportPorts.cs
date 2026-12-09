using TransactionPro.Domain;

namespace TransactionPro.Application;

public interface ITabularReader
{
    TabularDocument Read(Stream input, string fileName, string? sheetName, int maxRows = 50_000);
}

public interface IImportStore
{
    Task<bool> RealmAllowedAsync(string operatorId, string realmId, CancellationToken ct);
    Task<string?> GetPresetFieldsJsonAsync(Guid id, string realmId, Region region, CancellationToken ct);
    Task<(Guid JobId, int PreviewVersion)> SavePreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedInvoice> invoices, CancellationToken ct);
}
