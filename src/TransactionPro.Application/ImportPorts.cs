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
    Task<ImportJobSnapshot?> GetJobAsync(string operatorId, string realmId, Guid jobId, CancellationToken ct);
    Task<ImportJobSnapshot> TrySubmitAsync(string operatorId, string realmId, Guid jobId, int expectedVersion,
        IReadOnlyList<string> refs, CancellationToken ct, Guid? scheduleRunId = null);
    Task<AttemptSnapshot?> GetAttemptAsync(string operatorId, string realmId, Guid jobId, string refNumber, CancellationToken ct);
    Task<bool> TryRetryAsync(string operatorId, string realmId, Guid jobId, Guid attemptId, CancellationToken ct);
    Task<bool> ReconcileExpiredWorkingAsync(CancellationToken ct);
    Task<ClaimedInvoice?> ClaimNextAsync(CancellationToken ct);
    Task<DateTimeOffset?> TryBeginGuardedPaymentWriteAsync(ClaimedInvoice claim, CancellationToken ct);
    Task<DateTimeOffset?> TryBeginReferenceWriteAsync(ClaimedInvoice claim, string referenceScope, CancellationToken ct);
    Task CompleteAttemptAsync(ClaimedInvoice claim, string state, string? qboId, string? errorCode, string? errorMessage, CancellationToken ct);
    Task<ImportStatus?> GetStatusAsync(string operatorId, string realmId, Guid jobId, CancellationToken ct);
    Task<IReadOnlyList<MappingPresetSnapshot>?> GetMappingsAsync(string operatorId, string realmId, CancellationToken ct);
    Task<Guid?> SaveMappingAsync(string operatorId, string realmId, string name, string region, IReadOnlyDictionary<string, string> fields,
        CancellationToken ct, string entity = "Invoice");
    Task<IReadOnlyList<RealmConnectionSnapshot>> GetConnectionsAsync(string operatorId, CancellationToken ct);
}

public sealed record ImportJobSnapshot(Guid Id, string RealmId, string Status, int PreviewVersion, string PayloadJson, string Entity = "Invoice");
public sealed record AttemptSnapshot(Guid Id, string State);
public sealed record ClaimedInvoice(Guid AttemptId, Guid JobId, string RealmId, DateTimeOffset ClaimedAt,
    PreparedInvoice? Invoice, PreparedBill? Bill = null, PreparedContact? Contact = null, ContactEntity? ContactType = null,
    PreparedCatalogEntry? CatalogEntry = null, CatalogEntity? CatalogType = null,
    PreparedSalesDocument? SalesDocument = null, SalesDocumentEntity? SalesDocumentType = null, PreparedBill? PurchaseOrder = null, PreparedPayment? Payment = null, PaymentImportEntity? PaymentType = null,
    PreparedLedgerDocument? LedgerDocument = null, LedgerImportEntity? LedgerType = null, PreparedBill? VendorCredit = null,
    PreparedTimeActivity? TimeActivity = null, PreparedClassification? Classification = null, ClassificationEntity? ClassificationType = null);
public sealed record AttemptStatus(string RefNumber, string State, string? QboId, string? ErrorCode, string? ErrorMessage);
public sealed record ImportStatus(Guid Id, string Status, int PreviewVersion, string PayloadJson, IReadOnlyList<AttemptStatus> Attempts, string Entity = "Invoice");
public sealed record MappingPresetSnapshot(Guid Id, string Name, string Region, string FieldsJson, string Entity = "Invoice");
public sealed record RealmConnectionSnapshot(string RealmId, bool IsSandbox, DateTimeOffset AccessExpiresAt, bool IsConnected);

public interface IConnectionService
{
    Task<Uri> BeginAsync(string operatorId, Guid? initiatedByUserId, CancellationToken ct);
    Task CompleteAsync(string state, string code, string realmId, CancellationToken ct);
}
