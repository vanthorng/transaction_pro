namespace TransactionPro.Application;

public sealed record PlanDefinition(string Key, string Availability, int CompanyLimit,
    int? MonthlyRecordLimit, decimal? Price, IReadOnlyList<string> Intervals, IReadOnlyList<string> Features);

public static class PlanCatalog
{
    public const int TrialCompanyLimit = 1;
    private static readonly IReadOnlyList<string> Features =
        ["InvoiceImport", "BillImport", "EstimateImport", "PurchaseOrderImport", "PaymentImport", "BillPaymentImport", "JournalEntryImport", "DepositImport", "SalesReceiptImport", "CreditMemoImport", "CustomerImport", "VendorImport", "ItemImport", "AccountImport", "InvoiceExport", "CustomerExport", "BillExport", "SalesReceiptExport", "CreditMemoExport", "EstimateExport", "PurchaseOrderExport", "PaymentExport", "BillPaymentExport", "VendorExport",
            "RefundReceiptImport", "VendorCreditImport", "TransferImport", "ExpenseImport", "CreditCardCreditImport",
            "ItemExport", "AccountExport", "JournalEntryExport", "DepositExport", "RefundReceiptExport", "VendorCreditExport", "TransferExport", "ExpenseExport", "CreditCardCreditExport",
            "ClassExport", "DepartmentExport", "EmployeeExport", "TermExport", "InvoiceDelete", "BillDelete", "SalesReceiptDelete", "CreditMemoDelete", "EstimateDelete", "PurchaseOrderDelete", "PaymentDelete", "BillPaymentDelete",
            "RefundReceiptDelete", "VendorCreditDelete", "TransferDelete", "CustomerDeactivate", "VendorDeactivate", "ItemDeactivate",
            "AccountDeactivate", "CustomerReactivate", "VendorReactivate", "ItemReactivate", "AccountReactivate",
            "ExportSchedules", "ImportSchedules", "DeleteSchedules", "DeactivationSchedules", "ReactivationSchedules", "InvoiceUpdate", "BillUpdate", "SalesReceiptUpdate", "CreditMemoUpdate", "EstimateUpdate", "PurchaseOrderUpdate", "CustomerUpdate", "VendorUpdate", "ItemUpdate", "AccountUpdate", "UpdateSchedules", "TeamManagement"];

    private static readonly IReadOnlyList<PlanDefinition> Plans =
    [
        new("trial", "Available", TrialCompanyLimit, null, 0m, ["Trial"], Features),
        new("essentials", "ComingSoon", 1, null, null, ["Monthly", "Annual"], Features),
        new("growth", "ComingSoon", 3, null, null, ["Monthly", "Annual"], Features),
        new("premium", "ComingSoon", 5, null, null, ["Monthly", "Annual"], Features)
    ];

    public static IReadOnlyList<PlanDefinition> GetAll() => Plans;

    public static bool IsPaidSelection(string planKey, string interval) =>
        Plans.Skip(1).Any(x => x.Key == planKey && x.Intervals.Contains(interval, StringComparer.Ordinal));
}

public sealed record EntitlementSnapshot(string Status, bool CanStartWork, int CompanyCount,
    int CompanyLimit, int? MonthlyRecordLimit, DateTimeOffset? TrialEndsAt, int DaysRemaining);
